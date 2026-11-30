namespace TuningCommon.Configuration
{
    public class OptimizerConfiguration
    {
        public int WorkerCount { get; set; }
        public double SigmoidScale { get; set; }
        public int KFitIterations { get; set; }
        public double KMin { get; set; }
        public double KMax { get; set; }
        public int MaxEpochsPerStep { get; set; }
        public double MinEpochImprovement { get; set; } = 0.00002;
        public double[] MinEpochImprovements { get; set; }
        public int[] StepSizes { get; set; }
        public bool RefitK { get; set; } = true;                        // refit K after every step size
        public bool StopOnValidationIncrease { get; set; } = true;      // revert the epoch and move to the next step size when the held-out error rises
        public double ValidationTolerance { get; set; } = 0.00001;      // rises up to this size above the best held-out error are ignored (noise)
    }
}
