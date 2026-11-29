using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SprtTool;

internal static class Referee
{
    private static readonly object Sync = new();
    private static readonly long[] Ptn = new long[5];
    private static long _win, _draw, _loss, _pairs;
    private static int _next;
    private static volatile bool _stop;
    private static volatile bool _quit;   // second Ctrl+C: engines are killed, so failures after this are not the engines' fault
    private static readonly object Gate = new();   // cool-down: guards the five fields below
    private static int _active, _idle;             // slots still working, slots waiting at the gate
    private static DateTime _windowEnd, _restEnd;   // UTC; end of the current work window, end of the current rest
    private static bool _resting, _drainLogged;
    private static SprtState _final = SprtState.Continue;
    private static StreamWriter _log = null;
    private static readonly Stopwatch _clock = new();
    private static int _planned;   // pairs this test plays: the lesser of MaxPairs and the openings count
    private static int _discarded, _consecutiveFailures;
    private static string _abort;  // set when the run stops because games keep failing
    private const int MaxConsecutiveFailures = 10;
    private static TestState _state;
    private static string _statePath;
    private static double[] _score;  // candidate score per game, NaN = not played. Game g is opening g / 2, even g = candidate White
    private static long _gamesDone, _gamesResumed;
    private static double _priorSeconds;

    public static int Run(SprtConfig c, SprtPaths p)
    {
        // The file is sorted by popularity. Keep the top MaxPairs, then shuffle once with a fixed seed
        // so an early stop does not test only the most popular lines.
        var all = File.ReadAllLines(p.OpeningsFile)
            .Where(l => l.Length > 0)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(short.Parse).ToArray())
            .ToArray();
        var openings = all.Take(c.MaxPairs).ToArray();
        new Random(c.OpeningShuffleSeed).Shuffle(openings);

        var state = OpenState(c, p, openings, out int declinedExit);
        if (state == null) return declinedExit;

        ResetState();
        _planned = openings.Length;
        _state = state;
        _statePath = p.StateFile;
        _score = new double[openings.Length * 2];
        Array.Fill(_score, double.NaN);
        for (int k = 0; k < state.Games.Length; k++)
            if (state.Games[k] >= 0 && state.Games[k] < _score.Length) _score[state.Games[k]] = state.Scores[k];
        for (int g = 0; g < _score.Length; g++)
        {
            if (double.IsNaN(_score[g])) continue;
            _gamesDone++;
            Count(_score[g]);
            if (g % 2 == 0 && !double.IsNaN(_score[g + 1]))
            {
                Ptn[(int)Math.Round((_score[g] + _score[g + 1]) * 2)]++;
                _pairs++;
            }
        }
        _gamesResumed = _gamesDone;
        _priorSeconds = state.TotalSeconds;
        _clock.Restart();
        using var log = new StreamWriter(p.LogFile, true) { AutoFlush = true };
        _log = log;
        int presses = 0;
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (Interlocked.Increment(ref presses) == 1)
            {
                e.Cancel = true;
                _stop = true;
                Both("Stopping after the games in progress. Progress is saved. Press Ctrl+C again to quit at once.");
            }
            else
            {
                _quit = true;
                Log("Quit at once: engines killed, games in progress will be replayed on the next run.");
                PlayerProc.KillAll();   // e.Cancel stays false, so the tool ends
            }
        };
        Console.CancelKeyPress += onCancel;

        Log($"--- Run started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---");
        Both($"SPRT H0 elo0={c.Elo0}, H1 elo1={c.Elo1}, alpha={c.Alpha}, beta={c.Beta}; depth {c.Depth}; {openings.Length:N0} openings (shuffled, seed {c.OpeningShuffleSeed}), each played twice with colours swapped; {c.Concurrency} games at a time = {c.Concurrency * 2} engine processes; no verdict before {c.MinPairs:N0} pairs");
        Both(_gamesResumed > 0
            ? $"Resuming {Path.GetFileName(p.StateFile)}: {_pairs:N0} pairs and {_gamesDone:N0} games already played in {Progress.Clock(TimeSpan.FromSeconds(_priorSeconds))}."
            : $"Progress is saved in {Path.GetFileName(p.StateFile)} after every game.");
        Both($"Status is printed after every pair (2 games). ETA is for the remaining {_score.Length - _gamesResumed:N0} games, so it is an upper bound; SPRT may stop earlier.");
        bool cooling = c.WorkMinutes > 0 && c.SleepMinutes > 0;
        if (cooling) Both($"Cool-down: new games start for {c.WorkMinutes} min, then the games in progress finish and the tool rests {c.SleepMinutes} min. The ETA includes the rests.");
        if (openings.Length < c.MaxPairs)
            Both($"Warning: only {openings.Length:N0} openings available, fewer than MaxPairs ({c.MaxPairs:N0}). The test stops when they run out and may be inconclusive. No opening is repeated.");

        int slots = Math.Max(1, c.Concurrency);
        _active = slots;
        _windowEnd = DateTime.UtcNow + TimeSpan.FromMinutes(c.WorkMinutes);
        try
        {
            var tasks = Enumerable.Range(0, slots)
                .Select(slot => Task.Factory.StartNew(() => Slot(slot, c, p, openings), TaskCreationOptions.LongRunning))
                .ToArray();
            Task.WaitAll(tasks);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        lock (Sync) Save();   // also stores the play time of this run
        PrintStatus(c);
        if (_abort != null) Both(_abort);
        Both(Verdict(_final));
        if (_discarded > 0) Both($"Discarded games (desync or setup error, not scored): {_discarded:N0}. They are retried on the next run, but a desync repeats every time, so check the log. Crashes and timeouts are scored as a loss for the engine that was moving.");
        Both($"Finished in {Progress.Clock(_clock.Elapsed)} (total {Progress.Clock(TimeSpan.FromSeconds(_priorSeconds) + _clock.Elapsed)})");
        return ExitCode(_final);
    }

    private static string Verdict(SprtState state) => state switch
    {
        SprtState.AcceptH1 => "H1 accepted: candidate is stronger. Promote it.",
        SprtState.AcceptH0 => "H0 accepted: no gain. Reject it.",
        _ => "Inconclusive (pair cap or stopped). Treat as neutral."
    };

    private static int ExitCode(SprtState state) => state == SprtState.AcceptH1 ? 0 : state == SprtState.AcceptH0 ? 1 : 2;

    // Returns the saved progress when it matches this test, a fresh state when there is none or the user restarts,
    // and null when the user keeps the saved progress untouched (exit is then the code to return).
    private static TestState OpenState(SprtConfig c, SprtPaths p, short[][] openings, out int exit)
    {
        exit = 2;
        var fresh = new TestState { Settings = SettingsKey(c, openings), Builds = BuildsKey(p) };
        var saved = TestState.Load(p.StateFile, out bool unreadable);
        if (saved == null && !unreadable) return fresh;

        string problem = unreadable ? "The saved progress file cannot be read."
            : saved.Settings != fresh.Settings ? "The settings or the openings changed since the progress was saved (Depth, MaxPlies, Elo0, Elo1, Alpha, Beta, adjudication, openings file or MaxPairs)."
            : saved.Builds != fresh.Builds ? "The baseline or candidate files changed since the progress was saved."
            : null;
        if (problem != null)
        {
            Console.WriteLine(problem);
            Console.WriteLine($"Saved progress: {p.StateFile}");
            return Menu.Confirm("Delete the saved progress and start this test from the beginning?") ? fresh : null;
        }

        var finished = saved.Games.ToHashSet();
        int savedPairs = finished.Count(g => g % 2 == 0 && finished.Contains(g + 1));
        if (saved.FinalState != SprtState.Continue || savedPairs >= openings.Length)
        {
            Console.WriteLine($"This test is already finished after {savedPairs:N0} pairs: {Verdict(saved.FinalState)}");
            if (Menu.Confirm("Start it again from the beginning?")) return fresh;
            exit = ExitCode(saved.FinalState);
            return null;
        }
        return saved;
    }

    // Anything that changes the meaning of the saved counts makes the progress unusable.
    private static string SettingsKey(SprtConfig c, short[][] openings)
    {
        var pool = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', openings.Select(o => string.Join(' ', o)))))).Substring(0, 16);
        return FormattableString.Invariant($"v2;depth={c.Depth};maxPlies={c.MaxPlies};elo0={c.Elo0};elo1={c.Elo1};alpha={c.Alpha};beta={c.Beta};adjScore={c.AdjudicateScore};adjPlies={c.AdjudicatePlies};openings={openings.Length}:{pool}");
    }

    // Names, sizes and times of the engine files. Rebuilding or redeploying baseline or candidate between runs changes it.
    private static string BuildsKey(SprtPaths p)
    {
        var sb = new StringBuilder();
        foreach (var dir in new[] { p.BaselineDir, p.CandidateDir })
        {
            var files = Directory.GetFiles(dir, "*.dll").Concat(Directory.GetFiles(dir, "*.exe")).Concat(Directory.GetFiles(dir, "*.json"));
            var config = Path.Combine(dir, "Config");
            if (Directory.Exists(config)) files = files.Concat(Directory.GetFiles(config, "*.json"));
            foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(file);
                sb.Append($"{Path.GetRelativePath(dir, file)}|{info.Length}|{info.LastWriteTimeUtc.Ticks};");
            }
            sb.Append('#');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).Substring(0, 16);
    }

    // Called under Sync. The file is replaced as a whole, so a crash never leaves half a state.
    private static void Save()
    {
        try
        {
            var played = Enumerable.Range(0, _score.Length).Where(g => !double.IsNaN(_score[g])).ToArray();
            _state.Games = played;
            _state.Scores = played.Select(g => _score[g]).ToArray();
            _state.Final = _final.ToString();
            _state.TotalSeconds = _priorSeconds + _clock.Elapsed.TotalSeconds;
            var temp = $"{_statePath}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state));
            File.Move(temp, _statePath, true);
        }
        catch (Exception e)
        {
            Both($"Warning: progress could not be saved: {e.Message}");
        }
    }

    // Cool-down gate, passed before every game. After WorkMinutes no slot starts a new game. Each slot waits here until the
    // games in progress are finished, then the last one rests SleepMinutes and a new work window starts.
    // Games are fixed depth, so rests change the run time, not the result. Returns false when the run is stopping.
    private static bool WaitForWindow(SprtConfig c)
    {
        if (c.WorkMinutes <= 0 || c.SleepMinutes <= 0) return !_stop;
        lock (Gate)
        {
            _idle++;
            try
            {
                while (!_stop)
                {
                    var now = DateTime.UtcNow;
                    if (now < _windowEnd || Volatile.Read(ref _next) >= _score.Length) return true;   // nothing left to rest for
                    if (!_drainLogged)
                    {
                        _drainLogged = true;
                        Both("Cooling: no new games, waiting for the games in progress to finish");
                    }
                    if (_resting)
                    {
                        if (now >= _restEnd)
                        {
                            _resting = false;
                            _drainLogged = false;
                            _windowEnd = now + TimeSpan.FromMinutes(c.WorkMinutes);
                            Both("Cooling over: games start again");
                            Monitor.PulseAll(Gate);
                            return true;
                        }
                    }
                    else if (_idle >= _active)
                    {
                        _resting = true;
                        _restEnd = now + TimeSpan.FromMinutes(c.SleepMinutes);
                        Both($"Cooling: all games finished, resting until {DateTime.Now.AddMinutes(c.SleepMinutes):HH:mm:ss}");
                    }
                    Monitor.Wait(Gate, 250);
                }
                return false;
            }
            finally { _idle--; }
        }
    }

    // A slot that is done must not be waited for at the gate.
    private static void LeaveGate()
    {
        lock (Gate)
        {
            _active--;
            Monitor.PulseAll(Gate);
        }
    }

    // The menu can run the test more than once in the same process, so every run starts from zero.
    private static void ResetState()
    {
        Array.Clear(Ptn);
        _win = _draw = _loss = _pairs = 0;
        _gamesDone = _gamesResumed = 0;
        _next = 0;
        _stop = false;
        _quit = false;
        _resting = _drainLogged = false;
        _idle = 0;
        _final = SprtState.Continue;
        _discarded = _consecutiveFailures = 0;
        _abort = null;
    }

    // The queue holds two games per opening, candidate White then candidate Black, next to each other.
    // Each slot plays one game at a time, so Concurrency games run at once.
    private static void Slot(int slot, SprtConfig c, SprtPaths p, short[][] openings)
    {
        var timeout = TimeSpan.FromSeconds(c.ReplyTimeoutSeconds);
        try
        {
            while (WaitForWindow(c))
            {
                int g = Interlocked.Increment(ref _next) - 1;
                if (g >= _score.Length) break;
                if (!double.IsNaN(_score[g])) continue;   // played in an earlier run
                int opening = g / 2;
                bool candidateWhite = g % 2 == 0;
                Log($"game {g} (opening {opening}, candidate {(candidateWhite ? "White" : "Black")}): started");
                try
                {
                    Record(c, g, PlayFreshGame(slot, c, p, timeout, openings[opening], candidateWhite));
                }
                catch (Exception e)
                {
                    Discard(g, e);
                }
            }
        }
        finally
        {
            LeaveGate();
        }
    }

    // A game that cannot be attributed to one engine (desync, setup, protocol error) is logged and not scored.
    private static void Discard(int game, Exception e)
    {
        lock (Sync)
        {
            _discarded++;
            Log($"game {game}: DISCARDED {e.GetType().Name}: {e.Message}");
            NoteFailure(e.Message);
        }
    }

    // Failures in a row (discarded games and forfeits) mean the engines or the machine are broken, so stop. Call under Sync.
    private static void NoteFailure(string reason)
    {
        if (++_consecutiveFailures >= MaxConsecutiveFailures && _final == SprtState.Continue && _abort == null)
        {
            _abort = $"Stopped: {MaxConsecutiveFailures} games in a row failed or forfeited. Last error: {reason}";
            _stop = true;
        }
    }

    // Every game starts new engine processes, so no history or move-ordering state carries over between games.
    private static GameOutcome PlayFreshGame(int slot, SprtConfig c, SprtPaths p, TimeSpan timeout, short[] opening, bool candidateWhite)
    {
        using var cand = new PlayerProc($"cand{slot}", p.CandidateDir, c.ExeName, timeout);
        using var baseline = new PlayerProc($"base{slot}", p.BaselineDir, c.ExeName, timeout);
        cand.WaitReady();       // both engines start up together; the waits overlap
        baseline.WaitReady();
        try
        {
            return candidateWhite
                ? PlayGame(cand, baseline, opening, c)
                : PlayGame(baseline, cand, opening, c);
        }
        finally
        {
            cand.RequestExit();      // both engines are asked to quit before either is waited on
            baseline.RequestExit();
        }
    }

    private static GameOutcome PlayGame(PlayerProc white, PlayerProc black, short[] opening, SprtConfig c)
    {
        white.Ask("NEW");
        black.Ask("NEW");
        var moves = new StringBuilder();
        foreach (var key in opening)
        {
            string h1 = white.Ask($"APPLY {key}")[1], h2 = black.Ask($"APPLY {key}")[1];
            if (h1 != h2) throw new InvalidOperationException($"Position hash differs after opening move {key}");
            moves.Append(key).Append(' ');
        }

        bool whiteToMove = opening.Length % 2 == 0;
        int streak = 0, streakSign = 0;
        for (int ply = opening.Length; ply < c.MaxPlies; ply++)
        {
            var mover = whiteToMove ? white : black;
            var other = whiteToMove ? black : white;
            string[] reply;
            try
            {
                reply = mover.Ask($"GO {c.Depth}");
            }
            catch (Exception e) when (!_quit)
            {
                // Timeout, crash or @@ERR while searching: the side to move forfeits. Desyncs further down are blamed on nobody.
                return new GameOutcome(whiteToMove ? 0.0 : 1.0, $"forfeit {mover.Name}: {e.GetType().Name} {e.Message}", ply, moves.ToString(), Forfeit: true);
            }

            if (reply[0] == "END")
            {
                // The side to move has no move: Mate = it lost, anything else (Pat, repetition, 50 moves, Draw) = draw.
                double score = reply[1] == "Mate" ? (whiteToMove ? 0.0 : 1.0) : 0.5;
                return new GameOutcome(score, reply[1], ply, moves.ToString());
            }

            if (reply[0] != "MOVE" || reply.Length < 5)
                throw new InvalidOperationException($"Unexpected reply to GO at ply {ply}: {string.Join(' ', reply)}");

            // MOVE <key> <score for side to move> <hash after move> <text>
            string key = reply[1];
            int value = int.Parse(reply[2]);
            string hashAfter = other.Ask($"APPLY {key}")[1];
            if (hashAfter != reply[3]) throw new InvalidOperationException($"Desync at ply {ply} after {reply[4]}");
            moves.Append(reply[4]).Append(' ');

            int whiteValue = whiteToMove ? value : -value;
            int sign = c.AdjudicatePlies > 0 && c.AdjudicateScore > 0 && Math.Abs(whiteValue) >= c.AdjudicateScore ? Math.Sign(whiteValue) : 0;
            streak = sign == 0 ? 0 : sign == streakSign ? streak + 1 : 1;
            streakSign = sign;
            if (sign != 0 && streak >= c.AdjudicatePlies)
                return new GameOutcome(sign > 0 ? 1.0 : 0.0, "adjudicated", ply, moves.ToString());

            whiteToMove = !whiteToMove;
        }
        return new GameOutcome(0.5, "max plies", c.MaxPlies, moves.ToString());
    }

    private static void Record(SprtConfig c, int game, GameOutcome outcome)
    {
        bool candidateWhite = game % 2 == 0;
        double s = candidateWhite ? outcome.WhiteScore : 1.0 - outcome.WhiteScore;   // candidate score
        lock (Sync)
        {
            if (outcome.Forfeit) NoteFailure(outcome.Reason); else _consecutiveFailures = 0;
            if (_final != SprtState.Continue) return;   // decision already made, ignore games that finished late
            Log($"game {game} (opening {game / 2}, candidate {(candidateWhite ? "White" : "Black")}): candidate {s} ({outcome.Reason}, {outcome.Plies} plies)");
            Log($"  {outcome.Moves}");

            _score[game] = s;
            _gamesDone++;
            Count(s);

            // A pair is scored when both games of the opening are finished, whatever order they ended in.
            double partner = _score[game ^ 1];
            bool pairDone = !double.IsNaN(partner);
            if (pairDone)
            {
                Ptn[(int)Math.Round((s + partner) * 2)]++;
                _pairs++;
                var (_, _, _, state) = Sprt.Evaluate(Ptn, c.Elo0, c.Elo1, c.Alpha, c.Beta);
                bool decided = state != SprtState.Continue && _pairs >= c.MinPairs;
                if (decided || _pairs >= _planned) { _final = decided ? state : SprtState.Continue; _stop = true; }
            }
            Save();
            if (pairDone) PrintStatus(c);
        }
    }

    private static void Count(double score)
    {
        if (score == 1.0) _win++; else if (score == 0.0) _loss++; else _draw++;
    }

    private static void PrintStatus(SprtConfig c)
    {
        var (llr, lower, upper, _) = Sprt.Evaluate(Ptn, c.Elo0, c.Elo1, c.Alpha, c.Beta);
        var (elo, err) = Sprt.Estimate(Ptn);
        long total = _score.Length;
        double fraction = total > 0 ? (double)_gamesDone / total : 0;
        long runTotal = total - _gamesResumed;
        double runFraction = runTotal > 0 ? (double)(_gamesDone - _gamesResumed) / runTotal : 0;   // elapsed time covers this run only
        Both($"[{Progress.Clock(_clock.Elapsed)}] {_pairs:N0} of {_planned:N0} pairs, {_gamesDone:N0} of {total:N0} games ({100 * fraction:F1}%) | ETA {Progress.Remaining(runFraction, _clock.Elapsed)}");
        Both($"W-D-L {_win}-{_draw}-{_loss} | ptnml [{string.Join(", ", Ptn)}] | LLR {llr:F2} [{lower:F2}, {upper:F2}] | Elo {elo:F1} +/- {err:F1}");
    }

    // Console and log get the same line. The log is AutoFlush, so each line reaches disk immediately.
    private static void Both(string text)
    {
        Console.WriteLine(text);
        Log(text);
    }

    private static void Log(string text)
    {
        lock (Sync) _log.WriteLine(text);
    }
}
