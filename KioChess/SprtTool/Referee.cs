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
    private static SprtState _final = SprtState.Continue;
    private static StreamWriter _log = null;
    private static readonly Stopwatch _clock = new();
    private static int _planned;   // pairs this test plays: the lesser of MaxPairs and the openings count
    private static int _discarded, _consecutiveFailures;
    private static string _abort;  // set when the run stops because pairs keep failing
    private const int MaxConsecutiveFailures = 10;
    private static TestState _state;
    private static string _statePath;
    private static bool[] _done;     // scored openings, indexed like the shuffled pool
    private static long _resumed;    // pairs already scored when this run started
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
        Array.Copy(state.Ptn, Ptn, Ptn.Length);
        _win = state.Win;
        _draw = state.Draw;
        _loss = state.Loss;
        _done = new bool[openings.Length];
        foreach (var i in state.Done)
            if (i >= 0 && i < _done.Length) _done[i] = true;
        _pairs = _done.Count(d => d);
        _resumed = _pairs;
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
                Both("Stopping after the openings in progress. Progress is saved. Press Ctrl+C again to quit at once.");
            }
            else
            {
                Log("Quit at once: engines killed, openings in progress will be replayed on the next run.");
                PlayerProc.KillAll();   // e.Cancel stays false, so the tool ends
            }
        };
        Console.CancelKeyPress += onCancel;

        Log($"--- Run started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---");
        Both($"SPRT H0 elo0={c.Elo0}, H1 elo1={c.Elo1}, alpha={c.Alpha}, beta={c.Beta}; depth {c.Depth}; {openings.Length:N0} openings (shuffled, seed {c.OpeningShuffleSeed}); {c.Concurrency} openings at a time, 2 games each = {c.Concurrency * 4} engine processes");
        Both(_resumed > 0
            ? $"Resuming {Path.GetFileName(p.StateFile)}: {_resumed:N0} of {_planned:N0} pairs already played in {Progress.Clock(TimeSpan.FromSeconds(_priorSeconds))}."
            : $"Progress is saved in {Path.GetFileName(p.StateFile)} after every opening.");
        Both($"Status is printed after every opening (2 games). ETA is for the remaining {_planned - _resumed:N0} pairs, so it is an upper bound; SPRT may stop earlier.");
        if (openings.Length < c.MaxPairs)
            Both($"Warning: only {openings.Length:N0} openings available, fewer than MaxPairs ({c.MaxPairs:N0}). The test stops when they run out and may be inconclusive. No opening is repeated.");

        try
        {
            var tasks = Enumerable.Range(0, Math.Max(1, c.Concurrency))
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
        if (_discarded > 0) Both($"Discarded pairs (failed, not scored): {_discarded:N0}. They are played again on the next run.");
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

        if (saved.FinalState != SprtState.Continue || saved.Done.Length >= openings.Length)
        {
            Console.WriteLine($"This test is already finished after {saved.Done.Length:N0} pairs, W-D-L {saved.Win}-{saved.Draw}-{saved.Loss}: {Verdict(saved.FinalState)}");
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
        return FormattableString.Invariant($"depth={c.Depth};maxPlies={c.MaxPlies};elo0={c.Elo0};elo1={c.Elo1};alpha={c.Alpha};beta={c.Beta};adjScore={c.AdjudicateScore};adjPlies={c.AdjudicatePlies};openings={openings.Length}:{pool}");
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
            _state.Ptn = (long[])Ptn.Clone();
            _state.Win = _win;
            _state.Draw = _draw;
            _state.Loss = _loss;
            _state.Done = Enumerable.Range(0, _done.Length).Where(i => _done[i]).ToArray();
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

    // The menu can run the test more than once in the same process, so every run starts from zero.
    private static void ResetState()
    {
        Array.Clear(Ptn);
        _win = _draw = _loss = _pairs = 0;
        _next = 0;
        _stop = false;
        _final = SprtState.Continue;
        _discarded = _consecutiveFailures = 0;
        _abort = null;
    }

    private static void Slot(int slot, SprtConfig c, SprtPaths p, short[][] openings)
    {
        var timeout = TimeSpan.FromSeconds(c.ReplyTimeoutSeconds);
        while (!_stop)
        {
            int i = Interlocked.Increment(ref _next) - 1;
            if (i >= openings.Length) break;
            if (_done[i]) continue;   // scored in an earlier run
            Log($"opening {i}: started");
            // Both games of one opening run at the same time: candidate as White and as Black.
            var asWhite = Task.Factory.StartNew(() => PlayFreshGame(slot, c, p, timeout, openings[i], candidateWhite: true), TaskCreationOptions.LongRunning);
            var asBlack = Task.Factory.StartNew(() => PlayFreshGame(slot, c, p, timeout, openings[i], candidateWhite: false), TaskCreationOptions.LongRunning);
            try
            {
                Task.WaitAll(asWhite, asBlack);   // wait for both, so no engine is left running after a failure
                Record(c, i, asWhite.Result, asBlack.Result);
            }
            catch (Exception e)
            {
                Discard(i, e is AggregateException ae ? ae.InnerException ?? ae : e);
            }
        }
    }

    // A failed pair is logged and not scored. Failures in a row mean the engines or setup are broken, so stop.
    private static void Discard(int opening, Exception e)
    {
        lock (Sync)
        {
            _discarded++;
            Log($"opening {opening}: DISCARDED {e.GetType().Name}: {e.Message}");
            if (++_consecutiveFailures >= MaxConsecutiveFailures && _final == SprtState.Continue && _abort == null)
            {
                _abort = $"Stopped: {MaxConsecutiveFailures} pairs in a row failed. Last error: {e.Message}";
                _stop = true;
            }
        }
    }

    // Every game starts new engine processes, so no history or move-ordering state carries over between games.
    private static GameOutcome PlayFreshGame(int slot, SprtConfig c, SprtPaths p, TimeSpan timeout, short[] opening, bool candidateWhite)
    {
        string colour = candidateWhite ? "w" : "b";
        using var cand = new PlayerProc($"cand{slot}{colour}", p.CandidateDir, c.ExeName, timeout);
        using var baseline = new PlayerProc($"base{slot}{colour}", p.BaselineDir, c.ExeName, timeout);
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
            var reply = mover.Ask($"GO {c.Depth}");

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
            int sign = c.AdjudicatePlies > 0 && Math.Abs(whiteValue) >= c.AdjudicateScore ? Math.Sign(whiteValue) : 0;
            streak = sign == 0 ? 0 : sign == streakSign ? streak + 1 : 1;
            streakSign = sign;
            if (sign != 0 && streak >= c.AdjudicatePlies)
                return new GameOutcome(sign > 0 ? 1.0 : 0.0, "adjudicated", ply, moves.ToString());

            whiteToMove = !whiteToMove;
        }
        return new GameOutcome(0.5, "max plies", c.MaxPlies, moves.ToString());
    }

    private static void Record(SprtConfig c, int opening, GameOutcome g1, GameOutcome g2)
    {
        double s1 = g1.WhiteScore;          // candidate as White
        double s2 = 1.0 - g2.WhiteScore;    // candidate as Black
        lock (Sync)
        {
            _consecutiveFailures = 0;
            if (_final != SprtState.Continue) return;   // decision already made, ignore pairs that finished late
            _log.WriteLine($"opening {opening}: cand-white {s1} ({g1.Reason}, {g1.Plies} plies) | cand-black {s2} ({g2.Reason}, {g2.Plies} plies)");
            _log.WriteLine($"  W: {g1.Moves}");
            _log.WriteLine($"  B: {g2.Moves}");

            Ptn[(int)Math.Round((s1 + s2) * 2)]++;
            foreach (var s in new[] { s1, s2 })
            {
                if (s == 1.0) _win++; else if (s == 0.0) _loss++; else _draw++;
            }
            _pairs++;
            _done[opening] = true;

            var (_, _, _, state) = Sprt.Evaluate(Ptn, c.Elo0, c.Elo1, c.Alpha, c.Beta);
            if (state != SprtState.Continue || _pairs >= _planned) { _final = state; _stop = true; }
            Save();
            PrintStatus(c);
        }
    }

    private static void PrintStatus(SprtConfig c)
    {
        var (llr, lower, upper, _) = Sprt.Evaluate(Ptn, c.Elo0, c.Elo1, c.Alpha, c.Beta);
        var (elo, err) = Sprt.Estimate(Ptn);
        double fraction = _planned > 0 ? (double)_pairs / _planned : 0;
        long runTotal = _planned - _resumed;
        double runFraction = runTotal > 0 ? (double)(_pairs - _resumed) / runTotal : 0;   // elapsed time covers this run only
        Both($"[{Progress.Clock(_clock.Elapsed)}] {_pairs:N0} of {_planned:N0} pairs ({100 * fraction:F1}%) | ETA {Progress.Remaining(runFraction, _clock.Elapsed)}");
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
