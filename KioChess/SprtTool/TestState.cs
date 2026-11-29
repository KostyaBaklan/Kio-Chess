using System.Text.Json;
using System.Text.Json.Serialization;

namespace SprtTool;

// Progress of one test, saved after every finished game so a crash, a restart or Ctrl+C loses only the games in progress.
internal sealed class TestState
{
    public string Settings { get; set; } = "";   // depth, MaxPlies, SPRT limits, adjudication and the openings pool
    public string Builds { get; set; } = "";     // fingerprint of the baseline and candidate files
    public int[] Games { get; set; } = [];       // finished games: game / 2 is the opening in the shuffled pool, even = candidate White
    public double[] Scores { get; set; } = [];   // candidate score of each finished game (1, 0.5 or 0), same order as Games
    public string Final { get; set; } = nameof(SprtState.Continue);
    public double TotalSeconds { get; set; }     // play time of all runs so far

    [JsonIgnore]
    public SprtState FinalState => Enum.TryParse(Final, out SprtState s) ? s : SprtState.Continue;

    public static TestState Load(string file, out bool unreadable)
    {
        unreadable = false;
        if (!File.Exists(file)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<TestState>(File.ReadAllText(file));
            if (state?.Games == null || state.Scores == null || state.Games.Length != state.Scores.Length) throw new InvalidDataException();
            return state;
        }
        catch
        {
            unreadable = true;
            return null;
        }
    }
}
