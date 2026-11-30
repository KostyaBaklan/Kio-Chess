using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;
using TuningCommon.Models;

namespace TuningCommon.Configuration
{
    public class TexelConfiguration
    {
        public int ProgressIntervalSeconds { get; set; }
        public PathsConfiguration Paths { get; set; } = new();
        public DatasetConfiguration Dataset { get; set; } = new();
        public OptimizerConfiguration Optimizer { get; set; } = new();
        public TuningConfiguration Tuning { get; set; } = new();
        public BoundsConfiguration Bounds { get; set; } = new();

        [JsonIgnore] public string PgnPath => Paths.PgnPath;
        [JsonIgnore] public string OutputDirectory => Paths.OutputDirectory;
        [JsonIgnore]
        public string DatasetFile
        {
            get
            {
                var directory = Path.GetDirectoryName(Paths.DatasetFile);
                var fileName = $"dataset_{MinEloBlitz}_{MinEloRapid}_{MinEloClassical}_{DatasetFingerprint}.bin";
                return string.IsNullOrEmpty(directory) ? fileName : Path.Combine(directory, fileName);
            }
        }
        // Bump when extraction logic changes the dataset content for the same settings.
        private const int ExtractionVersion = 2;

        // Every setting that changes which positions are extracted; a reused dataset file must match it.
        [JsonIgnore]
        public string DatasetFingerprint
        {
            get
            {
                var d = Dataset;
                var text = string.Join("|", ExtractionVersion, MinElo, MinEloBlitz, MinEloRapid, MinEloClassical, d.MinEstimatedGameSeconds,
                    d.MaxGames, d.MaxPositions, d.SkipOpeningPlies, SkipOpeningPliesMax, d.MaxPliesPerGame, d.SampleEveryNthPosition, SampleJitter,
                    d.ExcludeInCheck, d.ExcludeCaptures, d.ExcludeNextMoveCheck, d.ExcludeNoisyNextMove, d.MaxAbsStaticScore,
                    d.RequireNormalTermination, d.QuietMargin, d.QuietMargin >= 0 ? d.QuietProbeDepth : 0);
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4);
            }
        }

        [JsonIgnore] public string TunedConfigurationFile => Paths.TunedConfigurationFile;
        [JsonIgnore] public string TunedStaticTablesFile => Paths.TunedStaticTablesFile;

        [JsonIgnore] public bool DeletePgnAfterExtraction => Dataset.DeletePgnAfterExtraction;
        [JsonIgnore] public bool ReuseDataset => Dataset.ReuseDataset;
        [JsonIgnore] public int MinElo => Dataset.MinElo;
        [JsonIgnore] public int MinEloBlitz => Dataset.MinEloBlitz > 0 ? Dataset.MinEloBlitz : Dataset.MinElo;
        [JsonIgnore] public int MinEloRapid => Dataset.MinEloRapid > 0 ? Dataset.MinEloRapid : Dataset.MinElo;
        [JsonIgnore] public int MinEloClassical => Dataset.MinEloClassical > 0 ? Dataset.MinEloClassical : Dataset.MinElo;
        [JsonIgnore] public int MinEstimatedGameSeconds => Dataset.MinEstimatedGameSeconds;
        [JsonIgnore] public int MaxGames => Dataset.MaxGames;
        [JsonIgnore] public int MaxPositions => Dataset.MaxPositions;
        [JsonIgnore] public int SkipOpeningPlies => Dataset.SkipOpeningPlies;
        [JsonIgnore] public int SkipOpeningPliesMax => Math.Max(Dataset.SkipOpeningPlies, Dataset.SkipOpeningPliesMax);
        [JsonIgnore] public int MaxPliesPerGame => Dataset.MaxPliesPerGame;
        [JsonIgnore] public int SampleEveryNthPosition => Dataset.SampleEveryNthPosition;
        [JsonIgnore] public bool ExcludeInCheck => Dataset.ExcludeInCheck;
        [JsonIgnore] public bool ExcludeCaptures => Dataset.ExcludeCaptures;
        [JsonIgnore] public int MaxAbsStaticScore => Dataset.MaxAbsStaticScore;
        [JsonIgnore] public int ValidationEvery => Dataset.ValidationEvery; 
        
        [JsonIgnore] public bool RequireNormalTermination => Dataset.RequireNormalTermination;
        [JsonIgnore] public bool ExcludeNoisyNextMove => Dataset.ExcludeNoisyNextMove;
        [JsonIgnore] public int SampleJitter => Math.Max(0, Dataset.SampleJitter);
        [JsonIgnore] public bool ExcludeNextMoveCheck => Dataset.ExcludeNextMoveCheck;
        [JsonIgnore] public int QuietMargin => Dataset.QuietMargin;
        [JsonIgnore] public int QuietProbeDepth => Dataset.QuietProbeDepth;

        [JsonIgnore] public int WorkerCount => Optimizer.WorkerCount;
        [JsonIgnore] public double SigmoidScale => Optimizer.SigmoidScale;
        [JsonIgnore] public int KFitIterations => Optimizer.KFitIterations;
        [JsonIgnore] public double KMin => Optimizer.KMin;
        [JsonIgnore] public double KMax => Optimizer.KMax;
        [JsonIgnore] public int MaxEpochsPerStep => Optimizer.MaxEpochsPerStep;
        [JsonIgnore] public double MinEpochImprovement => Optimizer.MinEpochImprovement;

        public double MinEpochImprovementFor(int stepIndex)
        {
            var values = Optimizer.MinEpochImprovements;
            return values != null && stepIndex >= 0 && stepIndex < values.Length ? values[stepIndex] : Optimizer.MinEpochImprovement;
        }
        [JsonIgnore] public int[] StepSizes => Optimizer.StepSizes;
        [JsonIgnore] public bool RefitK => Optimizer.RefitK;
        [JsonIgnore] public bool StopOnValidationIncrease => Optimizer.StopOnValidationIncrease;
        [JsonIgnore] public double ValidationTolerance => Optimizer.ValidationTolerance;

        [JsonIgnore]
        public bool UseIncrementalLinear
        {
            get => Tuning.UseIncrementalLinear;
            set => Tuning.UseIncrementalLinear = value;
        }
        [JsonIgnore] public bool DeleteDatasetOnSuccess => Tuning.DeleteDatasetOnSuccess;
        [JsonIgnore] public bool TuneScalars => Tuning.TuneScalars;
        [JsonIgnore] public bool TunePieceValues => Tuning.TunePieceValues;
        [JsonIgnore] public bool TunePst => Tuning.TunePst;
        [JsonIgnore] public bool TuneKingSafety => Tuning.TuneKingSafety;
        [JsonIgnore] public bool RecentreTables => Tuning.RecentreTables;
        [JsonIgnore] public bool TunePassedPawns => Tuning.TunePassedPawns;

        [JsonIgnore] public int KingSafetyMaxValue => Bounds.KingSafetyMaxValue;
        [JsonIgnore] public int PassedPawnMaxValue => Bounds.PassedPawnMaxValue;
        [JsonIgnore] public int ScalarMinValue => Bounds.ScalarMinValue;
        [JsonIgnore] public int ScalarMaxValue => Bounds.ScalarMaxValue;
        [JsonIgnore] public ValueRange PstRange => Bounds.PstRange;

        public void Validate()
        {
            var errors = new List<string>();
            void Require(bool ok, string message) { if (!ok) errors.Add(message); }

            Require(ProgressIntervalSeconds > 0, "ProgressIntervalSeconds must be > 0");
            Require(!string.IsNullOrWhiteSpace(Paths?.PgnPath), "Paths.PgnPath is empty");
            Require(!string.IsNullOrWhiteSpace(Paths?.OutputDirectory), "Paths.OutputDirectory is empty");
            Require(!string.IsNullOrWhiteSpace(Paths?.DatasetFile), "Paths.DatasetFile is empty");

            var d = Dataset;
            Require(d != null, "Dataset section is missing");
            if (d != null)
            {
                Require(d.MaxGames > 0, "Dataset.MaxGames must be > 0");
                Require(d.MaxPositions > 0 && d.MaxPositions <= int.MaxValue / 12, $"Dataset.MaxPositions must be in 1..{int.MaxValue / 12}");
                Require(d.SkipOpeningPlies >= 0, "Dataset.SkipOpeningPlies must be >= 0");
                Require(d.SkipOpeningPliesMax == 0 || d.SkipOpeningPliesMax >= d.SkipOpeningPlies, "Dataset.SkipOpeningPliesMax must be >= SkipOpeningPlies");
                Require(d.MaxPliesPerGame > 0, "Dataset.MaxPliesPerGame must be > 0");
                Require(d.SampleEveryNthPosition >= 1, "Dataset.SampleEveryNthPosition must be >= 1");
                Require(d.SampleJitter >= 0, "Dataset.SampleJitter must be >= 0");
                Require(d.MaxAbsStaticScore > 0, "Dataset.MaxAbsStaticScore must be > 0");
                Require(d.ValidationEvery >= 0, "Dataset.ValidationEvery must be >= 0 (0 disables)");
                Require(d.QuietMargin >= -1, "Dataset.QuietMargin must be >= -1 (-1 disables)");
                Require(d.QuietMargin < 0 || d.QuietProbeDepth > 0, "Dataset.QuietProbeDepth must be > 0 when the quiet filter is on");
                Require(d.MinElo > 0 || (d.MinEloBlitz > 0 && d.MinEloRapid > 0 && d.MinEloClassical > 0), "Dataset.MinElo or all per-class Elo limits must be set");
            }

            var o = Optimizer;
            Require(o != null, "Optimizer section is missing");
            if (o != null)
            {
                Require(o.WorkerCount >= 0, "Optimizer.WorkerCount must be >= 0");
                Require(o.SigmoidScale > 0, "Optimizer.SigmoidScale must be > 0");
                Require(o.KFitIterations > 0, "Optimizer.KFitIterations must be > 0");
                Require(o.ValidationTolerance >= 0, "Optimizer.ValidationTolerance must be >= 0");
                Require(o.KMin > 0 && o.KMin < o.KMax, "Optimizer.KMin must be > 0 and < KMax");
                Require(o.MaxEpochsPerStep > 0, "Optimizer.MaxEpochsPerStep must be > 0");
                Require(o.StepSizes != null && o.StepSizes.Length > 0 && o.StepSizes.All(s => s > 0), "Optimizer.StepSizes must be a non-empty list of positive values");
            }

            var b = Bounds;
            Require(b != null, "Bounds section is missing");
            if (b != null)
            {
                Require(b.ScalarMinValue <= b.ScalarMaxValue, "Bounds.ScalarMinValue must be <= ScalarMaxValue");
                Require(b.PstRange != null && b.PstRange.Min <= b.PstRange.Max, "Bounds.PstRange is invalid");
                Require(b.PieceRanges != null, "Bounds.PieceRanges is missing");
                Require(b.ScalarRanges != null && b.ScalarRanges.Values.All(r => r != null && r.Min <= r.Max), "Bounds.ScalarRanges contains an invalid range");
                Require(b.ScalarGroups != null && b.ScalarGroupMap != null && b.KingSafetyGroups != null && b.KingSafetyGroupMap != null && b.FrozenKingSafety != null && b.ScalarOrderRules != null && b.PieceRules != null,
                    "Bounds has a null collection or section");
            }

            if (errors.Count > 0)
                throw new InvalidOperationException("Invalid TexelConfiguration:" + Environment.NewLine + " - " + string.Join(Environment.NewLine + " - ", errors));
        }
    }
}
