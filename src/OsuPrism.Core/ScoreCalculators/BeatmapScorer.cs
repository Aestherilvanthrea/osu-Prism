#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Features;
using osu.Game.Utils;

namespace OsuFinder.App
{
    /// <summary>
    /// Aggregated beatmap metadata and implemented score results for a single .osu file.
    /// </summary>
    public sealed class BeatmapScoreResult
    {
        public string FilePath { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public int BeatmapId { get; init; }
        public int BeatmapSetId { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Artist { get; init; } = string.Empty;
        public string Creator { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;

        public double CircleSize { get; init; }
        public double ApproachRate { get; init; }
        public double OverallDifficulty { get; init; }
        public double DrainRate { get; init; }

        // Modded & rate-adjusted effective stats
        public int ModsBitmask { get; init; }
        public double ClockRate { get; init; } = 1.0;
        public double EffectiveApproachRate { get; init; }
        public double EffectiveOverallDifficulty { get; init; }
        public double BpmMain { get; init; }
        public double BpmMin { get; init; }
        public double BpmMax { get; init; }

        public int CircleCount { get; init; }
        public int SliderCount { get; init; }
        public int SpinnerCount { get; init; }
        public int TotalObjectCount { get; init; }
        public double TotalLengthMs { get; init; }
        public double EffectiveTotalLengthMs { get; init; }
        public double EffectiveDrainLengthMs { get; init; }

        // Global osu! difficulty values & inline {Base, HD, FL, HDFL} + sub-evaluator breakdown
        public double StarRating { get; init; }
        public double AimDifficulty { get; init; }
        public double SpeedDifficulty { get; init; }
        public double ReadingDifficulty { get; init; }
        public double? FlashlightDifficulty { get; init; }
        public ModdedDifficultySummary DifficultyDetails { get; init; } = new();

        // Implemented OsuFinder score calculators
        public ObjectDensityResult ObjectDensity { get; init; } = new();
        public DensityVariationResult DensityVariation { get; init; } = new();
        public RhythmVariationResult RhythmVariation { get; init; } = new();
        public SliderFrequencyResult SliderFrequency { get; init; } = new();
        public double SpatialDistributionGlobal { get; init; }
        public double SpatialDistributionPooled { get; init; }
        public double SpatialClusteringGlobal { get; init; }
        public double SpatialClusteringPooled { get; init; }
        public SpatialClusteringResult? SpatialClusteringAnalysis { get; init; }
        public MovementSpeedResult MovementSpeed { get; init; } = new();
        public DirectionalChangeResult DirectionalChange { get; init; } = new();
        public RelativeGeometryResult RelativeGeometry { get; init; } = new();
        public MovementDirectionResult MovementDirection { get; init; } = new();
        public DirectionReversalResult DirectionReversal { get; init; } = new();
        public MovementAccelerationResult MovementAcceleration { get; init; } = new();
        public SpatialTemporalIntensityResult SpatialTemporalIntensity { get; init; } = new();
        public MovementCurvatureResult MovementCurvature { get; init; } = new();
        public MovementPathEfficiencyResult MovementPathEfficiency { get; init; } = new();
        public RhythmRateResult RhythmRate { get; init; } = new();
        public RhythmIrregularityResult RhythmIrregularity { get; init; } = new();
        public RhythmicMotifRepetitionResult RhythmicMotifRepetition { get; init; } = new();
        public IntraMeasureRhythmRepetitionResult IntraMeasureRhythmRepetition { get; init; } = new();
        public RhythmMovementCouplingResult RhythmMovementCoupling { get; init; } = new();
        public PatternDiversityResult PatternDiversity { get; init; } = new();
        public PatternRepetitionResult PatternRepetition { get; init; } = new();
        public PatternEvolutionResult PatternEvolution { get; init; } = new();
        public PatternTransitionComplexityResult PatternTransitionComplexity { get; init; } = new();
        public SliderPathScaleResult SliderPathScale { get; init; } = new();
        public SliderShapeComplexityResult SliderShapeComplexity { get; init; } = new();
        public SliderTraversalComplexityResult SliderTraversalComplexity { get; init; } = new();
        public SliderMovementIntensityResult SliderMovementIntensity { get; init; } = new();
        public SliderTransitionComplexityResult SliderTransitionComplexity { get; init; } = new();

        /// <summary>
        /// Projects this result into a flat JSON-serializable summary object.
        /// </summary>
        public object ToSummary()
        {
            int clusteredCount = SpatialClusteringAnalysis?.Clustered.Count(c => c) ?? 0;
            int noiseCount = (SpatialClusteringAnalysis?.ObjectCount ?? 0) - clusteredCount;

            return new
            {
                FilePath,
                FileName,
                BeatmapId,
                BeatmapSetId,
                Artist,
                Title,
                Creator,
                Version,
                CircleSize,
                ApproachRate,
                OverallDifficulty,
                DrainRate,
                ModsBitmask,
                ClockRate,
                EffectiveApproachRate,
                EffectiveOverallDifficulty,
                BpmMain,
                BpmMin,
                BpmMax,
                CircleCount,
                SliderCount,
                SpinnerCount,
                TotalObjectCount,
                TotalLengthMs,
                EffectiveTotalLengthMs,
                EffectiveDrainLengthMs,
                StarRating,
                StarsBase = DifficultyDetails.StarsBase,
                StarsHd = DifficultyDetails.StarsHd,
                StarsFl = DifficultyDetails.StarsFl,
                StarsHdFl = DifficultyDetails.StarsHdFl,
                AimDifficulty,
                AimNoSlidersDifficulty = DifficultyDetails.AimNoSlidersRating,
                SliderAimDelta = DifficultyDetails.SliderAimDelta,
                SpeedDifficulty,
                ReadingDifficulty,
                ReadingHdDifficulty = DifficultyDetails.ReadingHdRating,
                FlashlightDifficulty,
                FlashlightBaseDifficulty = DifficultyDetails.FlashlightBaseRating,
                FlashlightHdDifficulty = DifficultyDetails.FlashlightHdRating,
                SnapAimP95 = DifficultyDetails.SnapAimP95,
                FlowAimP95 = DifficultyDetails.FlowAimP95,
                AgilityP95 = DifficultyDetails.AgilityP95,
                FlowShare = DifficultyDetails.FlowShare,
                RawSpeedP95 = DifficultyDetails.RawSpeedP95,
                RhythmComplexityP95 = DifficultyDetails.RhythmComplexityP95,
                AimSpikeRatio = DifficultyDetails.AimSpikeRatio,
                SpeedSpikeRatio = DifficultyDetails.SpeedSpikeRatio,
                MeanVisibleObjects = DifficultyDetails.MeanVisibleObjects,
                MaxVisibleObjects = DifficultyDetails.MaxVisibleObjects,
                ObjectDensityScore = ObjectDensity.Score,
                ObjectDensityRaw = ObjectDensity.RawDensity,
                ObjectDensityWeightedRaw = ObjectDensity.WeightedRawDensity,
                ObjectDensityAvgLocalDifficulty = ObjectDensity.AverageLocalDifficulty,
                DensityVariationScore = DensityVariation.Score,
                DensityVariationAvgLocalDensity = DensityVariation.AverageLocalDensity,
                DensityVariationStdDev = DensityVariation.DensityStandardDeviation,
                DensityVariationCV = DensityVariation.CoefficientOfVariation,
                RhythmVariationScore = RhythmVariation.Score,
                RhythmVariationComparisons = RhythmVariation.ComparisonCount,
                SliderFrequencyPercent = SliderFrequency.GlobalFrequency,
                SpatialDistributionGlobal,
                SpatialDistributionPooled,
                SpatialClusteringGlobal,
                SpatialClusteringPooled,
                SpatialClusteringClusterCount = SpatialClusteringAnalysis?.ClusterCount ?? 0,
                SpatialClusteringClusteredCount = clusteredCount,
                SpatialClusteringNoiseCount = noiseCount,
                MovementSpeed = MovementSpeed.Speed,
                MovementJumpSpeed = MovementSpeed.JumpSpeed,
                MovementSliderSpeed = MovementSpeed.SliderSpeed,
                DirectionalChangeScore = DirectionalChange.Score,
                DirectionalChangeAvgAngle = DirectionalChange.AverageTurnAngleDegrees,
                DirectionalChangeTurnRate = DirectionalChange.TurnRateDegreesPerSecond,
                DirectionalChangeReversals = DirectionalChange.ReversalCount,
                RelativeGeometryScore = RelativeGeometry.Score,
                RelativeGeometryUniqueConfigs = RelativeGeometry.UniqueConfigurationCount,
                RelativeGeometryDominantShare = RelativeGeometry.DominantConfigurationShare,
                RelativeGeometryMeanLinearity = RelativeGeometry.MeanLinearity,
                MovementDirectionScore = MovementDirection.Score,
                MovementDirectionConcentration = MovementDirection.CircularConcentration,
                MovementDirectionDominantAngle = MovementDirection.DominantAngleDegrees,
                MovementDirectionDominantBinShare = MovementDirection.DominantBinShare,
                DirectionReversalScore = DirectionReversal.Score,
                DirectionReversalCount = DirectionReversal.ReversalCount,
                DirectionReversalShare = DirectionReversal.ReversalShare,
                DirectionReversalPerSecond = DirectionReversal.ReversalsPerSecond,
                MovementAccelerationScore = MovementAcceleration.Score,
                MovementAccelerationAvg = MovementAcceleration.AverageAcceleration,
                MovementAccelerationSpeedDelta = MovementAcceleration.AverageSpeedDelta,
                SpatialTemporalIntensityScore = SpatialTemporalIntensity.Score,
                SpatialTemporalConcentration = SpatialTemporalIntensity.TemporalConcentration,
                SpatialTemporalBurstIntensity = SpatialTemporalIntensity.BurstIntensity,
                SpatialTemporalPeakDemand = SpatialTemporalIntensity.PeakBurstDemand,
                MovementCurvatureScore = MovementCurvature.Score,
                MovementCurvatureMeanDiam = MovementCurvature.MeanCurvaturePerDiameter,
                MovementCurvatureJump = MovementCurvature.JumpCurvature,
                MovementCurvatureSlider = MovementCurvature.SliderCurvature,
                MovementPathEfficiencyScore = MovementPathEfficiency.Score,
                MovementPathEfficiencyJump = MovementPathEfficiency.JumpEfficiency,
                MovementPathEfficiencySlider = MovementPathEfficiency.SliderEfficiency,
                MovementPathDetourRatio = MovementPathEfficiency.DetourRatio,
                RhythmRateScore = RhythmRate.Score,
                RhythmRateEventsPerSecond = RhythmRate.EventsPerSecond,
                RhythmRateMedian = RhythmRate.MedianEventsPerSecond,
                RhythmRateP90 = RhythmRate.P90EventsPerSecond,
                RhythmIrregularityScore = RhythmIrregularity.Score,
                RhythmIrregularityOffGridShare = RhythmIrregularity.OffGridShare,
                RhythmIrregularityComplexShare = RhythmIrregularity.ComplexSnapShare,
                RhythmIrregularityEntropy = RhythmIrregularity.IntervalEntropy,
                RhythmicMotifRepetitionScore = RhythmicMotifRepetition.Score,
                RhythmicMotifUniqueCount = RhythmicMotifRepetition.UniqueMotifCount,
                RhythmicMotifDominantShare = RhythmicMotifRepetition.DominantMotifShare,
                RhythmicMotifMeanReps = RhythmicMotifRepetition.MeanMotifRepetitions,
                IntraMeasureRhythmScore = IntraMeasureRhythmRepetition.Score,
                IntraMeasureAvgUniqueBeats = IntraMeasureRhythmRepetition.AverageUniqueBeatsPerMeasure,
                IntraMeasureUniformShare = IntraMeasureRhythmRepetition.UniformMeasureShare,
                RhythmMovementCouplingScore = RhythmMovementCoupling.Score,
                RhythmMovementDistanceCoupling = RhythmMovementCoupling.DistanceCoupling,
                RhythmMovementAngleCoupling = RhythmMovementCoupling.AngleCoupling,
                RhythmMovementObjectCoupling = RhythmMovementCoupling.ObjectTypeCoupling,
                RhythmMovementCorrelation = RhythmMovementCoupling.TimingDistanceCorrelation,
                PatternDiversityScore = PatternDiversity.Score,
                PatternDiversityEntropy = PatternDiversity.PatternEntropy,
                PatternDiversityDispersion = PatternDiversity.FeatureDispersion,
                PatternDiversityUniqueCount = PatternDiversity.UniquePatternCount,
                PatternDiversityTotalCount = PatternDiversity.PatternCount,
                PatternRepetitionScore = PatternRepetition.Score,
                PatternRepetitionRecurrence = PatternRepetition.RecurrenceShare,
                PatternRepetitionStrong = PatternRepetition.StrongRepetitionShare,
                PatternRepetitionPriorSim = PatternRepetition.MeanPriorSimilarity,
                PatternEvolutionScore = PatternEvolution.Score,
                PatternEvolutionDrift = PatternEvolution.FeatureDrift,
                PatternEvolutionTurnover = PatternEvolution.IdentityTurnover,
                PatternEvolutionNovelty = PatternEvolution.LateNoveltyShare,
                PatternTransitionScore = PatternTransitionComplexity.Score,
                PatternTransitionSpatial = PatternTransitionComplexity.SpatialTransitionJump,
                PatternTransitionRhythmic = PatternTransitionComplexity.RhythmicTransitionJump,
                PatternTransitionAbruptShare = PatternTransitionComplexity.AbruptTransitionShare,
                SliderPathScaleScore = SliderPathScale.Score,
                SliderPathMeanDiameters = SliderPathScale.MeanPathDiameters,
                SliderPathMedianDiameters = SliderPathScale.MedianPathDiameters,
                SliderPathMeanPixels = SliderPathScale.MeanPathPixels,
                SliderPathPlayfieldRatio = SliderPathScale.MeanPlayfieldRatio,
                SliderShapeComplexityScore = SliderShapeComplexity.Score,
                SliderShapeTurnDegrees = SliderShapeComplexity.MeanTotalTurnDegrees,
                SliderShapeTortuosity = SliderShapeComplexity.MeanTortuosity,
                SliderShapeSelfIntersections = SliderShapeComplexity.TotalSelfIntersections,
                SliderTraversalComplexityScore = SliderTraversalComplexity.Score,
                SliderTraversalRepeatShare = SliderTraversalComplexity.RepeatSliderShare,
                SliderTraversalMeanRepeats = SliderTraversalComplexity.MeanRepeatCount,
                SliderTraversalMeanNested = SliderTraversalComplexity.MeanNestedCount,
                SliderMovementIntensityScore = SliderMovementIntensity.Score,
                SliderMovementLazySpeedDiam = SliderMovementIntensity.MeanLazySpeedDiametersPerSec,
                SliderMovementGeomSpeedDiam = SliderMovementIntensity.MeanGeometricSpeedDiametersPerSec,
                SliderMovementLazyToGeom = SliderMovementIntensity.LazyToGeometricRatio,
                SliderTransitionComplexityScore = SliderTransitionComplexity.Score,
                SliderTransitionEntryAngle = SliderTransitionComplexity.MeanEntryAngleDegrees,
                SliderTransitionExitAngle = SliderTransitionComplexity.MeanExitAngleDegrees
            };
        }
    }

    /// <summary>
    /// Connects <see cref="BeatmapLoader"/>, <see cref="OsuFeatureAccess"/>, and all implemented score calculators.
    /// </summary>
    public static class BeatmapScorer
    {
        /// <summary>
        /// Loads a .osu file, extracts osu!standard features, and computes all currently implemented scores.
        /// </summary>
        public static BeatmapScoreResult ScoreFile(string osuFilePath, IEnumerable<Mod>? mods = null)
        {
            if (string.IsNullOrWhiteSpace(osuFilePath))
                throw new ArgumentException("Beatmap file path cannot be empty.", nameof(osuFilePath));

            if (!File.Exists(osuFilePath))
                throw new FileNotFoundException($"Beatmap file not found: {osuFilePath}", osuFilePath);

            Mod[] modArray = mods?.ToArray() ?? Array.Empty<Mod>();
            IBeatmap playable = BeatmapLoader.Load(osuFilePath, modArray);
            return ScorePlayable(playable, modArray, osuFilePath);
        }

        public static BeatmapScoreResult ScoreFile(string osuFilePath, int modsBitmask)
        {
            Mod[] modArray = ModdedDifficultyExtractor.CreateModsFromBitmask(modsBitmask);
            return ScoreFile(osuFilePath, modArray);
        }

        public static BeatmapScoreResult ScorePlayable(
            IBeatmap playable,
            IReadOnlyList<Mod>? mods = null,
            string? osuFilePath = null)
        {
            ArgumentNullException.ThrowIfNull(playable);

            Mod[] modArray = mods?.ToArray() ?? Array.Empty<Mod>();
            double clockRate = ModUtils.CalculateRateWithMods(modArray);
            int modsMask = ModdedDifficultyExtractor.ToCanonicalBitmask(modArray);

            var map = OsuFeatureAccess.FromBeatmap(playable, clockRate);
            var diffDetails = ModdedDifficultyExtractor.Extract(map, modArray);
            var difficultyFinder = new LocalDifficultyFinder(diffDetails.Breakdown);

            var objectDensity = ObjectDensity.Global(map, difficultyFinder);
            var densityVariation = DensityVariation.Global(map);
            var rhythmVariation = RhythmVariation.Calculate(map);
            var sliderFrequency = SliderFrequency.Calculate(map);
            double spatialGlobal = SpatialDistribution.Global(map);
            double spatialPooled = SpatialDistribution.Pooled(map);
            var spatialClusteringAnalysis = SpatialClustering.Analyze(map);
            double spatialClusteringGlobal = computeWindowedClusterScore(
                spatialClusteringAnalysis.Clustered, window: 24, step: 12, fallback: spatialClusteringAnalysis.Score);

            var mergedBreaks = LocalDifficultyFinder.MergeBreaks(
                map.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
            var orderedGameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            var sharedTransitions = CursorTrajectory.BuildTransitions(
                CursorTrajectory.BuildNodes(orderedGameplay, includeSliders: true, useStackedPositions: true),
                map.Beatmap.Radius,
                mergedBreaks,
                samplesPerTransition: 16,
                reversalAngleThresholdDegrees: 165.0,
                curvatureScale: 0.35);

            var movementSpeed = MovementSpeed.Global(map, includeWindows: false);
            var directionalChange = OsuFinder.App.DirectionalChange.GlobalFromTransitions(map, sharedTransitions);
            var relativeGeometry = OsuFinder.App.RelativeGeometry.Global(map);
            var movementDirection = OsuFinder.App.MovementDirection.GlobalFromTransitions(map, sharedTransitions);
            var directionReversal = OsuFinder.App.DirectionReversal.Global(map);
            var movementAcceleration = OsuFinder.App.MovementAcceleration.Global(map);
            var spatialTemporalIntensity = OsuFinder.App.SpatialTemporalIntensity.Global(map, includeWindows: false);
            var movementCurvature = OsuFinder.App.MovementCurvature.GlobalFromTransitions(map, sharedTransitions);
            var movementPathEfficiency = OsuFinder.App.MovementPathEfficiency.GlobalFromTransitions(map, sharedTransitions);
            var rhythmRate = OsuFinder.App.RhythmRate.Global(map);
            var rhythmIrregularity = OsuFinder.App.RhythmIrregularity.Global(map);
            var rhythmicMotifRepetition = OsuFinder.App.RhythmicMotifRepetition.Global(map);
            var intraMeasureRhythm = OsuFinder.App.IntraMeasureRhythmRepetition.Global(map);
            var rhythmMovementCoupling = OsuFinder.App.RhythmMovementCoupling.Global(map);

            var sharedPatterns = GameplayPatternExtractor.Extract(
                map.Beatmap, map.Gameplay, mergedBreaks, patternLength: 4, patternStep: 2);
            var patternDiversity = OsuFinder.App.PatternDiversity.GlobalFromPatterns(map, sharedPatterns);
            var patternRepetition = OsuFinder.App.PatternRepetition.GlobalFromPatterns(map, sharedPatterns);
            var patternEvolution = OsuFinder.App.PatternEvolution.GlobalFromPatterns(map, sharedPatterns);
            var patternTransition = OsuFinder.App.PatternTransitionComplexity.Global(map, includeWindows: false);
            var sliderPathScale = OsuFinder.App.SliderPathScale.Global(map);
            var sliderShapeComplexity = OsuFinder.App.SliderShapeComplexity.Global(map);
            var sliderTraversalComplexity = OsuFinder.App.SliderTraversalComplexity.Global(map);
            var sliderMovementIntensity = OsuFinder.App.SliderMovementIntensity.Global(map);
            var sliderTransitionComplexity = OsuFinder.App.SliderTransitionComplexity.Global(map);

            var info = playable.BeatmapInfo;
            var metadata = playable.Metadata;
            var attrs = difficultyFinder.GlobalAttributes;

            int setId = info.BeatmapSet?.OnlineID ?? 0;
            if (setId <= 0 && !string.IsNullOrWhiteSpace(osuFilePath) && File.Exists(osuFilePath))
                setId = TryReadBeatmapSetIdFromHeader(osuFilePath);

            return new BeatmapScoreResult
            {
                FilePath = string.IsNullOrWhiteSpace(osuFilePath) ? string.Empty : Path.GetFullPath(osuFilePath),
                FileName = string.IsNullOrWhiteSpace(osuFilePath) ? string.Empty : Path.GetFileName(osuFilePath),
                BeatmapId = info.OnlineID,
                BeatmapSetId = Math.Max(0, setId),
                Title = metadata.Title ?? string.Empty,
                Artist = metadata.Artist ?? string.Empty,
                Creator = metadata.Author?.Username ?? string.Empty,
                Version = info.DifficultyName ?? string.Empty,
                CircleSize = map.Beatmap.CircleSize,
                ApproachRate = map.Beatmap.ApproachRate,
                OverallDifficulty = map.Beatmap.OverallDifficulty,
                DrainRate = map.Beatmap.DrainRate,
                ModsBitmask = modsMask,
                ClockRate = clockRate,
                EffectiveApproachRate = map.Beatmap.EffectiveApproachRate,
                EffectiveOverallDifficulty = map.Beatmap.EffectiveOverallDifficulty,
                BpmMain = map.Beatmap.BpmMain,
                BpmMin = map.Beatmap.BpmMin,
                BpmMax = map.Beatmap.BpmMax,
                CircleCount = map.Beatmap.CircleCount,
                SliderCount = map.Beatmap.SliderCount,
                SpinnerCount = map.Beatmap.SpinnerCount,
                TotalObjectCount = map.Beatmap.ObjectCount,
                TotalLengthMs = map.Beatmap.TotalLength,
                EffectiveTotalLengthMs = map.Beatmap.EffectiveTotalLength,
                EffectiveDrainLengthMs = map.Beatmap.EffectiveDrainLength,
                StarRating = attrs.StarRating,
                AimDifficulty = attrs.AimDifficulty,
                SpeedDifficulty = attrs.SpeedDifficulty,
                ReadingDifficulty = attrs.ReadingDifficulty,
                FlashlightDifficulty = attrs.FlashlightDifficulty > 0 ? attrs.FlashlightDifficulty : null,
                DifficultyDetails = diffDetails,
                ObjectDensity = objectDensity,
                DensityVariation = densityVariation,
                RhythmVariation = rhythmVariation,
                SliderFrequency = sliderFrequency,
                SpatialDistributionGlobal = spatialGlobal,
                SpatialDistributionPooled = spatialPooled,
                SpatialClusteringGlobal = spatialClusteringGlobal,
                SpatialClusteringPooled = spatialClusteringAnalysis.Score,
                SpatialClusteringAnalysis = spatialClusteringAnalysis,
                MovementSpeed = movementSpeed,
                DirectionalChange = directionalChange,
                RelativeGeometry = relativeGeometry,
                MovementDirection = movementDirection,
                DirectionReversal = directionReversal,
                MovementAcceleration = movementAcceleration,
                SpatialTemporalIntensity = spatialTemporalIntensity,
                MovementCurvature = movementCurvature,
                MovementPathEfficiency = movementPathEfficiency,
                RhythmRate = rhythmRate,
                RhythmIrregularity = rhythmIrregularity,
                RhythmicMotifRepetition = rhythmicMotifRepetition,
                IntraMeasureRhythmRepetition = intraMeasureRhythm,
                RhythmMovementCoupling = rhythmMovementCoupling,
                PatternDiversity = patternDiversity,
                PatternRepetition = patternRepetition,
                PatternEvolution = patternEvolution,
                PatternTransitionComplexity = patternTransition,
                SliderPathScale = sliderPathScale,
                SliderShapeComplexity = sliderShapeComplexity,
                SliderTraversalComplexity = sliderTraversalComplexity,
                SliderMovementIntensity = sliderMovementIntensity,
                SliderTransitionComplexity = sliderTransitionComplexity
            };
        }

        /// <summary>
        /// Locates the <c>Difficulty/data/beatmaps</c> folder by searching upward from the current or base directory.
        /// </summary>
        public static string? FindDataBeatmapsDirectory()
        {
            string[] roots =
            {
                Environment.CurrentDirectory,
                AppContext.BaseDirectory
            };

            string[] relativeCandidates =
            {
                Path.Combine("osu", "osu.Game.Rulesets.Osu", "data", "beatmaps"),
                Path.Combine("osu.Game.Rulesets.Osu", "data", "beatmaps"),
                Path.Combine("osu", "osu.Game.Rulesets.Osu", "Difficulty", "data", "beatmaps"),
                Path.Combine("osu.Game.Rulesets.Osu", "Difficulty", "data", "beatmaps"),
                Path.Combine("Difficulty", "data", "beatmaps"),
                Path.Combine("data", "beatmaps")
            };

            foreach (string start in roots)
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    foreach (string rel in relativeCandidates)
                    {
                        string candidate = Path.Combine(dir.FullName, rel);
                        if (Directory.Exists(candidate))
                            return candidate;
                    }

                    dir = dir.Parent;
                }
            }

            return null;
        }

        /// <summary>
        /// Resolves a beatmap path from either an explicit file path, a beatmap ID / filename inside
        /// <c>Difficulty/data/beatmaps</c>, or the first .osu file in that directory if <paramref name="beatmapArg"/> is null.
        /// </summary>
        public static string ResolveBeatmapPath(string? beatmapArg = null)
        {
            if (!string.IsNullOrWhiteSpace(beatmapArg) && File.Exists(beatmapArg))
                return Path.GetFullPath(beatmapArg);

            string? dataDir = FindDataBeatmapsDirectory();
            if (dataDir == null)
                throw new DirectoryNotFoundException("Could not locate osu.Game.Rulesets.Osu/Difficulty/data/beatmaps.");

            if (string.IsNullOrWhiteSpace(beatmapArg))
            {
                string? first = Directory.EnumerateFiles(dataDir, "*.osu").FirstOrDefault();
                if (first == null)
                    throw new FileNotFoundException($"No .osu files found in {dataDir}.");

                return first;
            }

            string fileName = beatmapArg.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)
                ? beatmapArg
                : $"{beatmapArg}.osu";

            string inDataDir = Path.Combine(dataDir, fileName);
            if (File.Exists(inDataDir))
                return inDataDir;

            throw new FileNotFoundException($"Beatmap '{beatmapArg}' was not found as a path or inside {dataDir}.");
        }

        public static int TryReadBeatmapSetIdFromHeader(string osuFilePath)
        {
            try
            {
                using var sr = new StreamReader(osuFilePath);
                for (int lineIdx = 0; lineIdx < 80; lineIdx++)
                {
                    string? line = sr.ReadLine();
                    if (line == null)
                        break;
                    if (line.StartsWith("[HitObjects]", StringComparison.Ordinal))
                        break;
                    if (line.StartsWith("BeatmapSetID", StringComparison.OrdinalIgnoreCase))
                    {
                        int colon = line.IndexOf(':');
                        if (colon >= 0 && int.TryParse(line.AsSpan(colon + 1).Trim(), out int parsed) && parsed > 0)
                            return parsed;
                    }
                }
            }
            catch
            {
                // Ignore header read failures
            }

            return 0;
        }

        private static double computeWindowedClusterScore(IReadOnlyList<bool> flags, int window, int step, double fallback)
        {
            double sum = 0.0;
            int count = 0;
            for (int i = 0; i + window <= flags.Count; i += step)
            {
                int hits = 0;
                for (int k = i; k < i + window; k++)
                    if (flags[k]) hits++;
                sum += (double)hits / window;
                count++;
            }

            return count > 0 ? sum / count : fallback;
        }
    }
}
