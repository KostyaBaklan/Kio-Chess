using System.Text.Json;
using System.Text.Json.Serialization;

namespace SprtTool;

// Progress of one test, saved after every scored opening so a crash, a restart or Ctrl+C loses at most the openings in progress.
internal sealed class TestState
{
    public string Settings { get; set; } = "";   // depth, MaxPlies, SPRT limits, adjudication and the openings pool
    public string Builds { get; set; } = "";     // fingerprint of the baseline and candidate files
    public long[] Ptn { get; set; } = new long[5];
    public long Win { get; set; }
    public long Draw { get; set; }
    public long Loss { get; set; }
    public int[] Done { get; set; } = [];        // indexes of the scored openings in the shuffled pool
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
            if (state?.Ptn is not { Length: 5 } || state.Done == null) throw new InvalidDataException();
            return state;
        }
        catch
        {
            unreadable = true;
            return null;
        }
    }
}
