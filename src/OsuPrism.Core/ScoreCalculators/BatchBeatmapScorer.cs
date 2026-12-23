#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Features;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Utils;

namespace OsuFinder.App
{
    /// <summary>
    /// Fixed 512-byte packed binary feature record for one (BeatmapId, MechModsMask) variant
    /// (2 x int32 + 126 x float32 = 512 bytes). Zero string formatting overhead during 70k-map extraction;
    /// directly memory-mappable in C# and zero-copy readable via numpy.fromfile -> PyArrow / DuckDB Parquet.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct VariantFeatureRecord
    {
        public int BeatmapId;
        public int MechModsMask;

        // 1-10: Modded difficulty settings & timing
        public float ClockRate;
        public float CircleSize;
        public float EffectiveApproachRate;
        public float EffectiveOverallDifficulty;
        public float DrainRate;
        public float BpmMain;
        public float BpmMin;
        public float BpmMax;
        public float EffectiveTotalLengthSec;
        public float EffectiveDrainLengthSec;

        // 11-27: osu! star ratings ({Base, HD, FL, HDFL}) & skill ratings
        public float StarsBase;
        public float StarsHd;
        public float StarsFl;
        public float StarsHdFl;
        public float AimRating;
        public float AimNoSlidersRating;
        public float SliderFactor;
        public float SpeedRating;
        public float ReadingBaseRating;
        public float ReadingHdRating;
        public float FlashlightBaseRating;
        public float FlashlightHdRating;
        public float AimDifficultStrainCount;
        public float AimDifficultSliderCount;
        public float SpeedDifficultStrainCount;
        public float SpeedNoteCount;
        public float ReadingDifficultNoteCount;

        // 28-42: Sub-evaluators, spike pacing, and visible object overlap
        public float SnapAimMean;
        public float SnapAimP95;
        public float FlowAimMean;
        public float FlowAimP95;
        public float AgilityMean;
        public float AgilityP95;
        public float FlowShare;
        public float RawSpeedMean;
        public float RawSpeedP95;
        public float RhythmComplexityMean;
        public float RhythmComplexityP95;
        public float AimSpikeRatio;
        public float SpeedSpikeRatio;
        public float MeanVisibleObjects;
        public float MaxVisibleObjects;

        // 43-126: All 28+ custom C# gameplay calculators & supporting sub-metrics
        public float ObjectDensityScore;
        public float ObjectDensityRaw;
        public float DensityVariationScore;
        public float DensityVariationCV;
        public float RhythmVariationScore;
        public float SliderFrequencyPercent;
        public float SpatialDistributionGlobal;
        public float SpatialDistributionPooled;
        public float SpatialClusteringGlobal;
        public float SpatialClusteringPooled;
        public float SpatialClusterRatio;
        public float MovementSpeedTotal;
        public float MovementJumpSpeed;
        public float MovementSliderSpeed;
        public float DirectionalChangeScore;
        public float DirectionalChangeAvgAngle;
        public float DirectionalChangeTurnRate;
        public float RelativeGeometryScore;
        public float RelativeGeometryDominantShare;
        public float RelativeGeometryMeanLinearity;
        public float MovementDirectionScore;
        public float MovementDirectionConcentration;
        public float DirectionReversalScore;
        public float DirectionReversalShare;
        public float DirectionReversalsPerSec;
        public float MovementAccelerationScore;
        public float MovementAccelerationAvg;
        public float MovementAccelerationSpeedDelta;
        public float SpatialTemporalIntensityScore;
        public float SpatialTemporalConcentration;
        public float SpatialTemporalBurstIntensity;
        public float SpatialTemporalPeakDemand;
        public float SpatialTemporalBurstToMean;
        public float MovementCurvatureScore;
        public float MovementCurvatureJump;
        public float MovementCurvatureSlider;
        public float MovementPathEfficiencyScore;
        public float MovementPathEfficiencyJump;
        public float MovementPathEfficiencySlider;
        public float MovementPathDetourRatio;
        public float RhythmRateScore;
        public float RhythmRateEventsPerSec;
        public float RhythmRateMedian;
        public float RhythmRateP90;
        public float RhythmIrregularityScore;
        public float RhythmIrregularityOffGridShare;
        public float RhythmIrregularityComplexShare;
        public float RhythmIrregularityEntropy;
        public float RhythmicMotifRepetitionScore;
        public float RhythmicMotifDominantShare;
        public float IntraMeasureRhythmScore;
        public float IntraMeasureUniformShare;
        public float RhythmMovementCouplingScore;
        public float RhythmMovementDistanceCoupling;
        public float RhythmMovementAngleCoupling;
        public float RhythmMovementObjectCoupling;
        public float PatternDiversityScore;
        public float PatternDiversityEntropy;
        public float PatternDiversityDispersion;
        public float PatternRepetitionScore;
        public float PatternRepetitionRecurrence;
        public float PatternRepetitionStrong;
        public float PatternEvolutionScore;
        public float PatternEvolutionDrift;
        public float PatternEvolutionTurnover;
        public float PatternTransitionScore;
        public float PatternTransitionSpatial;
        public float PatternTransitionRhythmic;
        public float PatternTransitionAbruptShare;
        public float SliderPathScaleScore;
        public float SliderPathMeanDiameters;
        public float SliderPathPlayfieldRatio;
        public float SliderShapeComplexityScore;
        public float SliderShapeTurnDegrees;
        public float SliderShapeTortuosity;
        public float SliderTraversalComplexityScore;
        public float SliderTraversalRepeatShare;
        public float SliderTraversalMeanNested;
        public float SliderMovementIntensityScore;
        public float SliderMovementLazySpeedDiam;
        public float SliderMovementLazyToGeom;
        public float SliderTransitionComplexityScore;
        public float SliderTransitionEntryAngle;
        public float SliderTransitionExitAngle;
    }

    public sealed class BeatmapBaseMetadata
    {
        public int BeatmapId { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Creator { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public int CircleCount { get; init; }
        public int SliderCount { get; init; }
        public int SpinnerCount { get; init; }
        public int TotalObjectCount { get; init; }
        public float BaseCs { get; init; }
        public float BaseAr { get; init; }
        public float BaseOd { get; init; }
        public float BaseHp { get; init; }
        public float BaseBpm { get; init; }
        public float BaseLengthSec { get; init; }
        public float BaseDrainSec { get; init; }
    }

    public sealed class BatchExtractionSummary
    {
        public int TotalFiles { get; init; }
        public int SucceededMaps { get; init; }
        public int SkippedEmptyMaps { get; init; }
        public int FailedMaps { get; init; }
        public long VariantsWritten { get; init; }
        public double ElapsedSeconds { get; init; }
        public double MapsPerSecond => ElapsedSeconds > 0 ? SucceededMaps / ElapsedSeconds : 0.0;
        public double VariantsPerSecond => ElapsedSeconds > 0 ? VariantsWritten / ElapsedSeconds : 0.0;
        public string VariantsBinPath { get; init; } = string.Empty;
        public string MetadataTsvPath { get; init; } = string.Empty;
        public string SchemaJsonPath { get; init; } = string.Empty;
        public string ErrorsLogPath { get; init; } = string.Empty;
    }

    /// <summary>
    /// High-throughput parallel 9-variant beatmap feature extractor.
    /// Decodes each .osu file ONCE, evaluates rate-invariant geometry/rhythm-ratio/slider-shape calculators
    /// only 3 times ({None, EZ, HR} with HR strictly last because OsuModHardRock mutates SliderPath in-place),
    /// and projects across {None (1.0x), DT (1.5x), HT (0.75x)} + inline {Base, HD, FL, HDFL} star ratings,
    /// covering all 36 valid gameplay mod combinations.
    /// </summary>
    public static class BatchBeatmapScorer
    {
        // Order matters: None (0) -> EZ (2) -> HR (16) LAST so HR SliderPath reflection never mutates None or EZ.
        public static readonly int[] SizeModMasks = { 0, 2, 16 };
        public static readonly int[] RateModMasks = { 0, 64, 256 };
        public static readonly int[] AllNineMechanicalMasks = { 0, 64, 256, 2, 66, 258, 16, 80, 272 };

        public static int ResolveBeatmapId(IBeatmap playable, string osuFilePath)
        {
            // Prefer numeric <beatmap_id>.osu filename when present because ~33 legacy .osu files have stale
            // copy-pasted BeatmapID headers inside the file text while online scores key by the true filename ID.
            string stem = Path.GetFileNameWithoutExtension(osuFilePath);
            if (int.TryParse(stem, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
                return parsed;

            int onlineId = playable.BeatmapInfo.OnlineID;
            if (onlineId > 0)
                return onlineId;

            // Deterministic positive hash fallback for custom dropped .osu files without numeric IDs.
            return Math.Abs(stem.GetHashCode()) | 1;
        }

        /// <summary>
        /// Scores a single .osu file across all 9 mechanical variants ({None, EZ, HR} x {None, DT, HT})
        /// from a single decoded Beatmap instance. Returns false if the beatmap has fewer than 2 gameplay objects.
        /// </summary>
        public static bool TryScoreNineVariants(
            string osuFilePath,
            out BeatmapBaseMetadata metadata,
            out VariantFeatureRecord[] variants)
        {
            var decoded = BeatmapLoader.DecodeFromFile(osuFilePath);
            if (decoded.HitObjects.Count < 2)
            {
                metadata = new BeatmapBaseMetadata();
                variants = Array.Empty<VariantFeatureRecord>();
                return false;
            }

            variants = new VariantFeatureRecord[9];
            BeatmapBaseMetadata? baseMeta = null;
            int outIdx = 0;

            for (int s = 0; s < SizeModMasks.Length; s++)
            {
                int sizeMask = SizeModMasks[s];
                Mod[] sizeMods = sizeMask switch
                {
                    2 => new Mod[] { new OsuModEasy() },
                    16 => new Mod[] { new OsuModHardRock() },
                    _ => Array.Empty<Mod>()
                };

                IBeatmap playable = BeatmapLoader.ConvertToPlayable(decoded, sizeMods);
                var map1x = OsuFeatureAccess.FromBeatmap(playable, clockRate: 1.0);

                if (map1x.Gameplay.Count < 2)
                {
                    metadata = new BeatmapBaseMetadata();
                    variants = Array.Empty<VariantFeatureRecord>();
                    return false;
                }

                int beatmapId = ResolveBeatmapId(playable, osuFilePath);

                if (s == 0)
                {
                    var info = playable.BeatmapInfo;
                    var meta = playable.Metadata;
                    baseMeta = new BeatmapBaseMetadata
                    {
                        BeatmapId = beatmapId,
                        FileName = Path.GetFileName(osuFilePath),
                        Artist = sanitizeTsv(meta.Artist),
                        Title = sanitizeTsv(meta.Title),
                        Creator = sanitizeTsv(meta.Author?.Username),
                        Version = sanitizeTsv(info.DifficultyName),
                        CircleCount = map1x.Beatmap.CircleCount,
                        SliderCount = map1x.Beatmap.SliderCount,
                        SpinnerCount = map1x.Beatmap.SpinnerCount,
                        TotalObjectCount = map1x.Beatmap.ObjectCount,
                        BaseCs = cleanF(map1x.Beatmap.CircleSize),
                        BaseAr = cleanF(map1x.Beatmap.ApproachRate),
                        BaseOd = cleanF(map1x.Beatmap.OverallDifficulty),
                        BaseHp = cleanF(map1x.Beatmap.DrainRate),
                        BaseBpm = cleanF(map1x.Beatmap.BpmMain),
                        BaseLengthSec = cleanF(map1x.Beatmap.EffectiveTotalLength / 1000.0),
                        BaseDrainSec = cleanF(map1x.Beatmap.EffectiveDrainLength / 1000.0)
                    };
                }

                // --- Compute all 20 rate-invariant calculators ONCE for this CS/flip geometry ---
                var densityVariation1x = DensityVariation.Global(map1x);
                var rhythmVariation = RhythmVariation.Calculate(map1x);
                var sliderFrequency = SliderFrequency.Calculate(map1x);
                double spatialGlobal = SpatialDistribution.Global(map1x);
                double spatialPooled = SpatialDistribution.Pooled(map1x);
                var spatialClusterAnalysis = SpatialClustering.Analyze(map1x);
                double spatialClusterGlobal = computeWindowedClusterScore(spatialClusterAnalysis.Clustered, window: 24, step: 12, fallback: spatialClusterAnalysis.Score);
                int clusteredCount = spatialClusterAnalysis.Clustered.Count(c => c);
                double clusterRatio = spatialClusterAnalysis.ObjectCount > 0
                    ? (double)clusteredCount / spatialClusterAnalysis.ObjectCount
                    : 0.0;

                var mergedBreaks = LocalDifficultyFinder.MergeBreaks(
                    map1x.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
                var orderedGameplay = map1x.Gameplay.OrderBy(o => o.StartTime).ToList();
                var sharedTransitions = CursorTrajectory.BuildTransitions(
                    CursorTrajectory.BuildNodes(orderedGameplay, includeSliders: true, useStackedPositions: true),
                    map1x.Beatmap.Radius,
                    mergedBreaks,
                    samplesPerTransition: 16,
                    reversalAngleThresholdDegrees: 165.0,
                    curvatureScale: 0.35);

                var moveSpeed1x = MovementSpeed.Global(map1x, includeWindows: false);
                var dirChange1x = DirectionalChange.GlobalFromTransitions(map1x, sharedTransitions);
                var relGeometry = RelativeGeometry.Global(map1x);
                var moveDirection = MovementDirection.GlobalFromTransitions(map1x, sharedTransitions);
                var dirReversal1x = DirectionReversal.Global(map1x);
                var moveCurvature = MovementCurvature.GlobalFromTransitions(map1x, sharedTransitions);
                var pathEfficiency = MovementPathEfficiency.GlobalFromTransitions(map1x, sharedTransitions);

                var rhythmIrregularity = RhythmIrregularity.Global(map1x);
                var rhythmicMotif = RhythmicMotifRepetition.Global(map1x);
                var intraMeasureRhythm = IntraMeasureRhythmRepetition.Global(map1x);
                var rhythmMoveCoupling = RhythmMovementCoupling.Global(map1x);

                var sliderPathScale = SliderPathScale.Global(map1x);
                var sliderShape = SliderShapeComplexity.Global(map1x);
                var sliderTraversal = SliderTraversalComplexity.Global(map1x);

                // --- Project across the 3 rate presets: None (1.0x), DT (1.5x), HT (0.75x) ---
                for (int r = 0; r < RateModMasks.Length; r++)
                {
                    int rateMask = RateModMasks[r];
                    int mechMask = sizeMask | rateMask;
                    Mod[] mechMods = ModdedDifficultyExtractor.CreateModsFromBitmask(mechMask);
                    double clockRate = ModUtils.CalculateRateWithMods(mechMods);

                    OsuFeatureAccess mapRate = r == 0
                        ? map1x
                        : OsuFeatureAccess.FromBeatmap(playable, clockRate);

                    var diff = ModdedDifficultyExtractor.Extract(mapRate, mechMods);
                    var diffFinder = new LocalDifficultyFinder(diff.Breakdown);

                    var objDensity = ObjectDensity.Global(mapRate, diffFinder);
                    var moveAccel = MovementAcceleration.Global(mapRate);
                    var sti = SpatialTemporalIntensity.Global(mapRate, includeWindows: false);
                    var rhythmRate = RhythmRate.Global(mapRate);
                    var sliderIntensity = SliderMovementIntensity.Global(mapRate);
                    var sliderTransition = r == 0
                        ? SliderTransitionComplexity.Global(map1x)
                        : SliderTransitionComplexity.Global(mapRate);

                    var sharedPatterns = GameplayPatternExtractor.Extract(
                        mapRate.Beatmap, mapRate.Gameplay, mergedBreaks, patternLength: 4, patternStep: 2);
                    var patDiversity = PatternDiversity.GlobalFromPatterns(mapRate, sharedPatterns);
                    var patRepetition = PatternRepetition.GlobalFromPatterns(mapRate, sharedPatterns);
                    var patEvolution = PatternEvolution.GlobalFromPatterns(mapRate, sharedPatterns);
                    var patTransition = PatternTransitionComplexity.Global(mapRate, includeWindows: false);

                    variants[outIdx++] = new VariantFeatureRecord
                    {
                        BeatmapId = beatmapId,
                        MechModsMask = mechMask,

                        ClockRate = cleanF(clockRate),
                        CircleSize = cleanF(mapRate.Beatmap.CircleSize),
                        EffectiveApproachRate = cleanF(mapRate.Beatmap.EffectiveApproachRate),
                        EffectiveOverallDifficulty = cleanF(mapRate.Beatmap.EffectiveOverallDifficulty),
                        DrainRate = cleanF(mapRate.Beatmap.DrainRate),
                        BpmMain = cleanF(mapRate.Beatmap.BpmMain),
                        BpmMin = cleanF(mapRate.Beatmap.BpmMin),
                        BpmMax = cleanF(mapRate.Beatmap.BpmMax),
                        EffectiveTotalLengthSec = cleanF(mapRate.Beatmap.EffectiveTotalLength / 1000.0),
                        EffectiveDrainLengthSec = cleanF(mapRate.Beatmap.EffectiveDrainLength / 1000.0),

                        StarsBase = cleanF(diff.StarsBase),
                        StarsHd = cleanF(diff.StarsHd),
                        StarsFl = cleanF(diff.StarsFl),
                        StarsHdFl = cleanF(diff.StarsHdFl),
                        AimRating = cleanF(diff.AimRating),
                        AimNoSlidersRating = cleanF(diff.AimNoSlidersRating),
                        SliderFactor = cleanF(diff.SliderFactor),
                        SpeedRating = cleanF(diff.SpeedRating),
                        ReadingBaseRating = cleanF(diff.ReadingBaseRating),
                        ReadingHdRating = cleanF(diff.ReadingHdRating),
                        FlashlightBaseRating = cleanF(diff.FlashlightBaseRating),
                        FlashlightHdRating = cleanF(diff.FlashlightHdRating),
                        AimDifficultStrainCount = cleanF(diff.AimDifficultStrainCount),
                        AimDifficultSliderCount = cleanF(diff.AimDifficultSliderCount),
                        SpeedDifficultStrainCount = cleanF(diff.SpeedDifficultStrainCount),
                        SpeedNoteCount = cleanF(diff.SpeedNoteCount),
                        ReadingDifficultNoteCount = cleanF(diff.ReadingDifficultNoteCount),

                        SnapAimMean = cleanF(diff.SnapAimMean),
                        SnapAimP95 = cleanF(diff.SnapAimP95),
                        FlowAimMean = cleanF(diff.FlowAimMean),
                        FlowAimP95 = cleanF(diff.FlowAimP95),
                        AgilityMean = cleanF(diff.AgilityMean),
                        AgilityP95 = cleanF(diff.AgilityP95),
                        FlowShare = cleanF(diff.FlowShare),
                        RawSpeedMean = cleanF(diff.RawSpeedMean),
                        RawSpeedP95 = cleanF(diff.RawSpeedP95),
                        RhythmComplexityMean = cleanF(diff.RhythmComplexityMean),
                        RhythmComplexityP95 = cleanF(diff.RhythmComplexityP95),
                        AimSpikeRatio = cleanF(diff.AimSpikeRatio),
                        SpeedSpikeRatio = cleanF(diff.SpeedSpikeRatio),
                        MeanVisibleObjects = cleanF(diff.MeanVisibleObjects),
                        MaxVisibleObjects = diff.MaxVisibleObjects,

                        ObjectDensityScore = cleanF(objDensity.Score),
                        ObjectDensityRaw = cleanF(objDensity.RawDensity),
                        DensityVariationScore = cleanF(densityVariation1x.Score),
                        DensityVariationCV = cleanF(densityVariation1x.CoefficientOfVariation),
                        RhythmVariationScore = cleanF(rhythmVariation.Score),
                        SliderFrequencyPercent = cleanF(sliderFrequency.GlobalFrequency),
                        SpatialDistributionGlobal = cleanF(spatialGlobal),
                        SpatialDistributionPooled = cleanF(spatialPooled),
                        SpatialClusteringGlobal = cleanF(spatialClusterGlobal),
                        SpatialClusteringPooled = cleanF(spatialClusterAnalysis.Score),
                        SpatialClusterRatio = cleanF(clusterRatio),

                        MovementSpeedTotal = cleanF(moveSpeed1x.Speed * clockRate),
                        MovementJumpSpeed = cleanF(moveSpeed1x.JumpSpeed * clockRate),
                        MovementSliderSpeed = cleanF(moveSpeed1x.SliderSpeed * clockRate),
                        DirectionalChangeScore = cleanF(dirChange1x.Score),
                        DirectionalChangeAvgAngle = cleanF(dirChange1x.AverageTurnAngleDegrees),
                        DirectionalChangeTurnRate = cleanF(dirChange1x.TurnRateDegreesPerSecond * clockRate),
                        RelativeGeometryScore = cleanF(relGeometry.Score),
                        RelativeGeometryDominantShare = cleanF(relGeometry.DominantConfigurationShare),
                        RelativeGeometryMeanLinearity = cleanF(relGeometry.MeanLinearity),
                        MovementDirectionScore = cleanF(moveDirection.Score),
                        MovementDirectionConcentration = cleanF(moveDirection.CircularConcentration),
                        DirectionReversalScore = cleanF(dirReversal1x.Score),
                        DirectionReversalShare = cleanF(dirReversal1x.ReversalShare),
                        DirectionReversalsPerSec = cleanF(dirReversal1x.ReversalsPerSecond * clockRate),
                        MovementAccelerationScore = cleanF(moveAccel.Score),
                        MovementAccelerationAvg = cleanF(moveAccel.AverageAcceleration),
                        MovementAccelerationSpeedDelta = cleanF(moveAccel.AverageSpeedDelta),
                        SpatialTemporalIntensityScore = cleanF(sti.Score),
                        SpatialTemporalConcentration = cleanF(sti.TemporalConcentration),
                        SpatialTemporalBurstIntensity = cleanF(sti.BurstIntensity),
                        SpatialTemporalPeakDemand = cleanF(sti.PeakBurstDemand),
                        SpatialTemporalBurstToMean = cleanF(sti.BurstToMeanRatio),
                        MovementCurvatureScore = cleanF(moveCurvature.Score),
                        MovementCurvatureJump = cleanF(moveCurvature.JumpCurvature),
                        MovementCurvatureSlider = cleanF(moveCurvature.SliderCurvature),
                        MovementPathEfficiencyScore = cleanF(pathEfficiency.Score),
                        MovementPathEfficiencyJump = cleanF(pathEfficiency.JumpEfficiency),
                        MovementPathEfficiencySlider = cleanF(pathEfficiency.SliderEfficiency),
                        MovementPathDetourRatio = cleanF(pathEfficiency.DetourRatio),

                        RhythmRateScore = cleanF(rhythmRate.Score),
                        RhythmRateEventsPerSec = cleanF(rhythmRate.EventsPerSecond),
                        RhythmRateMedian = cleanF(rhythmRate.MedianEventsPerSecond),
                        RhythmRateP90 = cleanF(rhythmRate.P90EventsPerSecond),
                        RhythmIrregularityScore = cleanF(rhythmIrregularity.Score),
                        RhythmIrregularityOffGridShare = cleanF(rhythmIrregularity.OffGridShare),
                        RhythmIrregularityComplexShare = cleanF(rhythmIrregularity.ComplexSnapShare),
                        RhythmIrregularityEntropy = cleanF(rhythmIrregularity.IntervalEntropy),
                        RhythmicMotifRepetitionScore = cleanF(rhythmicMotif.Score),
                        RhythmicMotifDominantShare = cleanF(rhythmicMotif.DominantMotifShare),
                        IntraMeasureRhythmScore = cleanF(intraMeasureRhythm.Score),
                        IntraMeasureUniformShare = cleanF(intraMeasureRhythm.UniformMeasureShare),
                        RhythmMovementCouplingScore = cleanF(rhythmMoveCoupling.Score),
                        RhythmMovementDistanceCoupling = cleanF(rhythmMoveCoupling.DistanceCoupling),
                        RhythmMovementAngleCoupling = cleanF(rhythmMoveCoupling.AngleCoupling),
                        RhythmMovementObjectCoupling = cleanF(rhythmMoveCoupling.ObjectTypeCoupling),

                        PatternDiversityScore = cleanF(patDiversity.Score),
                        PatternDiversityEntropy = cleanF(patDiversity.PatternEntropy),
                        PatternDiversityDispersion = cleanF(patDiversity.FeatureDispersion),
                        PatternRepetitionScore = cleanF(patRepetition.Score),
                        PatternRepetitionRecurrence = cleanF(patRepetition.RecurrenceShare),
                        PatternRepetitionStrong = cleanF(patRepetition.StrongRepetitionShare),
                        PatternEvolutionScore = cleanF(patEvolution.Score),
                        PatternEvolutionDrift = cleanF(patEvolution.FeatureDrift),
                        PatternEvolutionTurnover = cleanF(patEvolution.IdentityTurnover),
                        PatternTransitionScore = cleanF(patTransition.Score),
                        PatternTransitionSpatial = cleanF(patTransition.SpatialTransitionJump),
                        PatternTransitionRhythmic = cleanF(patTransition.RhythmicTransitionJump),
                        PatternTransitionAbruptShare = cleanF(patTransition.AbruptTransitionShare),

                        SliderPathScaleScore = cleanF(sliderPathScale.Score),
                        SliderPathMeanDiameters = cleanF(sliderPathScale.MeanPathDiameters),
                        SliderPathPlayfieldRatio = cleanF(sliderPathScale.MeanPlayfieldRatio),
                        SliderShapeComplexityScore = cleanF(sliderShape.Score),
                        SliderShapeTurnDegrees = cleanF(sliderShape.MeanTotalTurnDegrees),
                        SliderShapeTortuosity = cleanF(sliderShape.MeanTortuosity),
                        SliderTraversalComplexityScore = cleanF(sliderTraversal.Score),
                        SliderTraversalRepeatShare = cleanF(sliderTraversal.RepeatSliderShare),
                        SliderTraversalMeanNested = cleanF(sliderTraversal.MeanNestedCount),
                        SliderMovementIntensityScore = cleanF(sliderIntensity.Score),
                        SliderMovementLazySpeedDiam = cleanF(sliderIntensity.MeanLazySpeedDiametersPerSec),
                        SliderMovementLazyToGeom = cleanF(sliderIntensity.LazyToGeometricRatio),
                        SliderTransitionComplexityScore = cleanF(sliderTransition.Score),
                        SliderTransitionEntryAngle = cleanF(sliderTransition.MeanEntryAngleDegrees),
                        SliderTransitionExitAngle = cleanF(sliderTransition.MeanExitAngleDegrees)
                    };
                }
            }

            metadata = baseMeta!;
            return true;
        }

        /// <summary>
        /// Projects a single standalone <see cref="BeatmapScoreResult"/> into a <see cref="VariantFeatureRecord"/>
        /// (used both for live .osu file drops on the website and for bit-level equivalence verification tests).
        /// </summary>
        public static VariantFeatureRecord FromSingleResult(BeatmapScoreResult r)
        {
            var d = r.DifficultyDetails;
            int clustered = r.SpatialClusteringAnalysis?.Clustered.Count(c => c) ?? 0;
            int objCount = r.SpatialClusteringAnalysis?.ObjectCount ?? 0;
            double clusterRatio = objCount > 0 ? (double)clustered / objCount : 0.0;
            int resolvedId = r.BeatmapId > 0
                ? r.BeatmapId
                : (int.TryParse(Path.GetFileNameWithoutExtension(r.FileName), out int parsed) && parsed > 0 ? parsed : 1);

            return new VariantFeatureRecord
            {
                BeatmapId = resolvedId,
                MechModsMask = r.ModsBitmask & ~(8 | 1024),

                ClockRate = cleanF(r.ClockRate),
                CircleSize = cleanF(r.CircleSize),
                EffectiveApproachRate = cleanF(r.EffectiveApproachRate),
                EffectiveOverallDifficulty = cleanF(r.EffectiveOverallDifficulty),
                DrainRate = cleanF(r.DrainRate),
                BpmMain = cleanF(r.BpmMain),
                BpmMin = cleanF(r.BpmMin),
                BpmMax = cleanF(r.BpmMax),
                EffectiveTotalLengthSec = cleanF(r.EffectiveTotalLengthMs / 1000.0),
                EffectiveDrainLengthSec = cleanF(r.EffectiveDrainLengthMs / 1000.0),

                StarsBase = cleanF(d.StarsBase),
                StarsHd = cleanF(d.StarsHd),
                StarsFl = cleanF(d.StarsFl),
                StarsHdFl = cleanF(d.StarsHdFl),
                AimRating = cleanF(d.AimRating),
                AimNoSlidersRating = cleanF(d.AimNoSlidersRating),
                SliderFactor = cleanF(d.SliderFactor),
                SpeedRating = cleanF(d.SpeedRating),
                ReadingBaseRating = cleanF(d.ReadingBaseRating),
                ReadingHdRating = cleanF(d.ReadingHdRating),
                FlashlightBaseRating = cleanF(d.FlashlightBaseRating),
                FlashlightHdRating = cleanF(d.FlashlightHdRating),
                AimDifficultStrainCount = cleanF(d.AimDifficultStrainCount),
                AimDifficultSliderCount = cleanF(d.AimDifficultSliderCount),
                SpeedDifficultStrainCount = cleanF(d.SpeedDifficultStrainCount),
                SpeedNoteCount = cleanF(d.SpeedNoteCount),
                ReadingDifficultNoteCount = cleanF(d.ReadingDifficultNoteCount),

                SnapAimMean = cleanF(d.SnapAimMean),
                SnapAimP95 = cleanF(d.SnapAimP95),
                FlowAimMean = cleanF(d.FlowAimMean),
                FlowAimP95 = cleanF(d.FlowAimP95),
                AgilityMean = cleanF(d.AgilityMean),
                AgilityP95 = cleanF(d.AgilityP95),
                FlowShare = cleanF(d.FlowShare),
                RawSpeedMean = cleanF(d.RawSpeedMean),
                RawSpeedP95 = cleanF(d.RawSpeedP95),
                RhythmComplexityMean = cleanF(d.RhythmComplexityMean),
                RhythmComplexityP95 = cleanF(d.RhythmComplexityP95),
                AimSpikeRatio = cleanF(d.AimSpikeRatio),
                SpeedSpikeRatio = cleanF(d.SpeedSpikeRatio),
                MeanVisibleObjects = cleanF(d.MeanVisibleObjects),
                MaxVisibleObjects = d.MaxVisibleObjects,

                ObjectDensityScore = cleanF(r.ObjectDensity.Score),
                ObjectDensityRaw = cleanF(r.ObjectDensity.RawDensity),
                DensityVariationScore = cleanF(r.DensityVariation.Score),
                DensityVariationCV = cleanF(r.DensityVariation.CoefficientOfVariation),
                RhythmVariationScore = cleanF(r.RhythmVariation.Score),
                SliderFrequencyPercent = cleanF(r.SliderFrequency.GlobalFrequency),
                SpatialDistributionGlobal = cleanF(r.SpatialDistributionGlobal),
                SpatialDistributionPooled = cleanF(r.SpatialDistributionPooled),
                SpatialClusteringGlobal = cleanF(r.SpatialClusteringGlobal),
                SpatialClusteringPooled = cleanF(r.SpatialClusteringPooled),
                SpatialClusterRatio = cleanF(clusterRatio),

                MovementSpeedTotal = cleanF(r.MovementSpeed.Speed),
                MovementJumpSpeed = cleanF(r.MovementSpeed.JumpSpeed),
                MovementSliderSpeed = cleanF(r.MovementSpeed.SliderSpeed),
                DirectionalChangeScore = cleanF(r.DirectionalChange.Score),
                DirectionalChangeAvgAngle = cleanF(r.DirectionalChange.AverageTurnAngleDegrees),
                DirectionalChangeTurnRate = cleanF(r.DirectionalChange.TurnRateDegreesPerSecond),
                RelativeGeometryScore = cleanF(r.RelativeGeometry.Score),
                RelativeGeometryDominantShare = cleanF(r.RelativeGeometry.DominantConfigurationShare),
                RelativeGeometryMeanLinearity = cleanF(r.RelativeGeometry.MeanLinearity),
                MovementDirectionScore = cleanF(r.MovementDirection.Score),
                MovementDirectionConcentration = cleanF(r.MovementDirection.CircularConcentration),
                DirectionReversalScore = cleanF(r.DirectionReversal.Score),
                DirectionReversalShare = cleanF(r.DirectionReversal.ReversalShare),
                DirectionReversalsPerSec = cleanF(r.DirectionReversal.ReversalsPerSecond),
                MovementAccelerationScore = cleanF(r.MovementAcceleration.Score),
                MovementAccelerationAvg = cleanF(r.MovementAcceleration.AverageAcceleration),
                MovementAccelerationSpeedDelta = cleanF(r.MovementAcceleration.AverageSpeedDelta),
                SpatialTemporalIntensityScore = cleanF(r.SpatialTemporalIntensity.Score),
                SpatialTemporalConcentration = cleanF(r.SpatialTemporalIntensity.TemporalConcentration),
                SpatialTemporalBurstIntensity = cleanF(r.SpatialTemporalIntensity.BurstIntensity),
                SpatialTemporalPeakDemand = cleanF(r.SpatialTemporalIntensity.PeakBurstDemand),
                SpatialTemporalBurstToMean = cleanF(r.SpatialTemporalIntensity.BurstToMeanRatio),
                MovementCurvatureScore = cleanF(r.MovementCurvature.Score),
                MovementCurvatureJump = cleanF(r.MovementCurvature.JumpCurvature),
                MovementCurvatureSlider = cleanF(r.MovementCurvature.SliderCurvature),
                MovementPathEfficiencyScore = cleanF(r.MovementPathEfficiency.Score),
                MovementPathEfficiencyJump = cleanF(r.MovementPathEfficiency.JumpEfficiency),
                MovementPathEfficiencySlider = cleanF(r.MovementPathEfficiency.SliderEfficiency),
                MovementPathDetourRatio = cleanF(r.MovementPathEfficiency.DetourRatio),

                RhythmRateScore = cleanF(r.RhythmRate.Score),
                RhythmRateEventsPerSec = cleanF(r.RhythmRate.EventsPerSecond),
                RhythmRateMedian = cleanF(r.RhythmRate.MedianEventsPerSecond),
                RhythmRateP90 = cleanF(r.RhythmRate.P90EventsPerSecond),
                RhythmIrregularityScore = cleanF(r.RhythmIrregularity.Score),
                RhythmIrregularityOffGridShare = cleanF(r.RhythmIrregularity.OffGridShare),
                RhythmIrregularityComplexShare = cleanF(r.RhythmIrregularity.ComplexSnapShare),
                RhythmIrregularityEntropy = cleanF(r.RhythmIrregularity.IntervalEntropy),
                RhythmicMotifRepetitionScore = cleanF(r.RhythmicMotifRepetition.Score),
                RhythmicMotifDominantShare = cleanF(r.RhythmicMotifRepetition.DominantMotifShare),
                IntraMeasureRhythmScore = cleanF(r.IntraMeasureRhythmRepetition.Score),
                IntraMeasureUniformShare = cleanF(r.IntraMeasureRhythmRepetition.UniformMeasureShare),
                RhythmMovementCouplingScore = cleanF(r.RhythmMovementCoupling.Score),
                RhythmMovementDistanceCoupling = cleanF(r.RhythmMovementCoupling.DistanceCoupling),
                RhythmMovementAngleCoupling = cleanF(r.RhythmMovementCoupling.AngleCoupling),
                RhythmMovementObjectCoupling = cleanF(r.RhythmMovementCoupling.ObjectTypeCoupling),

                PatternDiversityScore = cleanF(r.PatternDiversity.Score),
                PatternDiversityEntropy = cleanF(r.PatternDiversity.PatternEntropy),
                PatternDiversityDispersion = cleanF(r.PatternDiversity.FeatureDispersion),
                PatternRepetitionScore = cleanF(r.PatternRepetition.Score),
                PatternRepetitionRecurrence = cleanF(r.PatternRepetition.RecurrenceShare),
                PatternRepetitionStrong = cleanF(r.PatternRepetition.StrongRepetitionShare),
                PatternEvolutionScore = cleanF(r.PatternEvolution.Score),
                PatternEvolutionDrift = cleanF(r.PatternEvolution.FeatureDrift),
                PatternEvolutionTurnover = cleanF(r.PatternEvolution.IdentityTurnover),
                PatternTransitionScore = cleanF(r.PatternTransitionComplexity.Score),
                PatternTransitionSpatial = cleanF(r.PatternTransitionComplexity.SpatialTransitionJump),
                PatternTransitionRhythmic = cleanF(r.PatternTransitionComplexity.RhythmicTransitionJump),
                PatternTransitionAbruptShare = cleanF(r.PatternTransitionComplexity.AbruptTransitionShare),

                SliderPathScaleScore = cleanF(r.SliderPathScale.Score),
                SliderPathMeanDiameters = cleanF(r.SliderPathScale.MeanPathDiameters),
                SliderPathPlayfieldRatio = cleanF(r.SliderPathScale.MeanPlayfieldRatio),
                SliderShapeComplexityScore = cleanF(r.SliderShapeComplexity.Score),
                SliderShapeTurnDegrees = cleanF(r.SliderShapeComplexity.MeanTotalTurnDegrees),
                SliderShapeTortuosity = cleanF(r.SliderShapeComplexity.MeanTortuosity),
                SliderTraversalComplexityScore = cleanF(r.SliderTraversalComplexity.Score),
                SliderTraversalRepeatShare = cleanF(r.SliderTraversalComplexity.RepeatSliderShare),
                SliderTraversalMeanNested = cleanF(r.SliderTraversalComplexity.MeanNestedCount),
                SliderMovementIntensityScore = cleanF(r.SliderMovementIntensity.Score),
                SliderMovementLazySpeedDiam = cleanF(r.SliderMovementIntensity.MeanLazySpeedDiametersPerSec),
                SliderMovementLazyToGeom = cleanF(r.SliderMovementIntensity.LazyToGeometricRatio),
                SliderTransitionComplexityScore = cleanF(r.SliderTransitionComplexity.Score),
                SliderTransitionEntryAngle = cleanF(r.SliderTransitionComplexity.MeanEntryAngleDegrees),
                SliderTransitionExitAngle = cleanF(r.SliderTransitionComplexity.MeanExitAngleDegrees)
            };
        }

        /// <summary>
        /// Runs multi-core batch extraction over a beatmap directory, writing synchronized
        /// <c>beatmap_variants.bin</c> (packed 512-byte structs), <c>beatmaps_meta.tsv</c>,
        /// and <c>variants_schema.json</c>.
        /// </summary>
        public static BatchExtractionSummary RunBatch(
            string beatmapsDirectory,
            string outputDirectory,
            int? maxBeatmaps = null,
            int? maxDegreeOfParallelism = null,
            int progressInterval = 500,
            Action<string>? logger = null)
        {
            if (!Directory.Exists(beatmapsDirectory))
                throw new DirectoryNotFoundException($"Beatmaps directory not found: {beatmapsDirectory}");

            Directory.CreateDirectory(outputDirectory);

            var allFiles = Directory.EnumerateFiles(beatmapsDirectory, "*.osu")
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (maxBeatmaps.HasValue && maxBeatmaps.Value > 0 && maxBeatmaps.Value < allFiles.Count)
            {
                // Deterministic stride sampling when maxBeatmaps < allFiles.Count so samples span the full ID range!
                var sampled = new List<string>(maxBeatmaps.Value);
                double stride = (double)allFiles.Count / maxBeatmaps.Value;
                for (int i = 0; i < maxBeatmaps.Value; i++)
                    sampled.Add(allFiles[Math.Min(allFiles.Count - 1, (int)(i * stride))]);
                allFiles = sampled;
            }

            int totalFiles = allFiles.Count;
            int threads = maxDegreeOfParallelism is > 0
                ? maxDegreeOfParallelism.Value
                : Environment.ProcessorCount;

            string binPath = Path.Combine(outputDirectory, "beatmap_variants.bin");
            string metaPath = Path.Combine(outputDirectory, "beatmaps_meta.tsv");
            string schemaPath = Path.Combine(outputDirectory, "variants_schema.json");
            string errorsPath = Path.Combine(outputDirectory, "batch_errors.log");

            int recordSize = Marshal.SizeOf<VariantFeatureRecord>();
            logger?.Invoke($"Starting 9-variant batch extraction: {totalFiles:N0} .osu files | {threads} threads | struct size = {recordSize} bytes");

            var sw = Stopwatch.StartNew();
            object writeLock = new object();

            int processed = 0;
            int succeeded = 0;
            int skippedEmpty = 0;
            int failed = 0;
            long variantsWritten = 0;

            using (var binStream = new FileStream(binPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 1024 * 1024))
            using (var metaWriter = new StreamWriter(metaPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 256 * 1024))
            using (var errWriter = new StreamWriter(errorsPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                metaWriter.WriteLine("beatmap_id\tfile_name\tartist\ttitle\tcreator\tversion\tcircle_count\tslider_count\tspinner_count\ttotal_objects\tbase_cs\tbase_ar\tbase_od\tbase_hp\tbase_bpm\tbase_length_s\tbase_drain_s");

                var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = threads };

                // Partition into fine-grained chunks of 4 maps for balanced 16-core work-stealing even when marathon maps appear.
                var partitioner = Partitioner.Create(0, totalFiles, rangeSize: 4);

                Parallel.ForEach(partitioner, parallelOptions, range =>
                {
                    var localVariants = new List<VariantFeatureRecord>((range.Item2 - range.Item1) * 9);
                    var localMetaLines = new StringBuilder(4096);
                    var localErrors = new List<string>();
                    int localSucceeded = 0;
                    int localSkipped = 0;
                    int localFailed = 0;

                    for (int idx = range.Item1; idx < range.Item2; idx++)
                    {
                        string file = allFiles[idx];
                        try
                        {
                            if (TryScoreNineVariants(file, out var meta, out var recs))
                            {
                                localVariants.AddRange(recs);
                                localMetaLines.Append(meta.BeatmapId.ToString(CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.FileName).Append('\t')
                                    .Append(meta.Artist).Append('\t')
                                    .Append(meta.Title).Append('\t')
                                    .Append(meta.Creator).Append('\t')
                                    .Append(meta.Version).Append('\t')
                                    .Append(meta.CircleCount.ToString(CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.SliderCount.ToString(CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.SpinnerCount.ToString(CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.TotalObjectCount.ToString(CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseCs.ToString("G7", CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseAr.ToString("G7", CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseOd.ToString("G7", CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseHp.ToString("G7", CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseBpm.ToString("G7", CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseLengthSec.ToString("G7", CultureInfo.InvariantCulture)).Append('\t')
                                    .Append(meta.BaseDrainSec.ToString("G7", CultureInfo.InvariantCulture)).Append('\n');
                                localSucceeded++;
                            }
                            else
                            {
                                localSkipped++;
                            }
                        }
                        catch (Exception ex)
                        {
                            localFailed++;
                            localErrors.Add($"{Path.GetFileName(file)}\t{ex.GetType().Name}: {ex.Message}");
                        }
                    }

                    int newProcessed;
                    lock (writeLock)
                    {
                        if (localVariants.Count > 0)
                        {
                            var span = CollectionsMarshal.AsSpan(localVariants);
                            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(span);
                            binStream.Write(bytes);
                            variantsWritten += localVariants.Count;
                        }

                        if (localMetaLines.Length > 0)
                            metaWriter.Write(localMetaLines.ToString());

                        if (localErrors.Count > 0)
                        {
                            foreach (string err in localErrors)
                                errWriter.WriteLine(err);
                            errWriter.Flush();
                        }

                        succeeded += localSucceeded;
                        skippedEmpty += localSkipped;
                        failed += localFailed;
                        processed += (range.Item2 - range.Item1);
                        newProcessed = processed;
                    }

                    if (logger != null && progressInterval > 0 &&
                        (newProcessed == totalFiles || (newProcessed / progressInterval) > ((newProcessed - (range.Item2 - range.Item1)) / progressInterval)))
                    {
                        double elapsed = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                        double rate = newProcessed / elapsed;
                        double etaSec = rate > 0 ? (totalFiles - newProcessed) / rate : 0.0;
                        logger($"  [{newProcessed,6:N0}/{totalFiles:N0}] ({newProcessed * 100.0 / totalFiles:0.0}%) | {rate:0.0} maps/s ({rate * 9:0.0} variants/s) | elapsed {elapsed:0.0}s | ETA {TimeSpan.FromSeconds(etaSec):mm\\:ss}");
                    }
                });
            }

            sw.Stop();
            writeSchemaJson(schemaPath, variantsWritten, succeeded, skippedEmpty, failed, sw.Elapsed.TotalSeconds);

            return new BatchExtractionSummary
            {
                TotalFiles = totalFiles,
                SucceededMaps = succeeded,
                SkippedEmptyMaps = skippedEmpty,
                FailedMaps = failed,
                VariantsWritten = variantsWritten,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                VariantsBinPath = binPath,
                MetadataTsvPath = metaPath,
                SchemaJsonPath = schemaPath,
                ErrorsLogPath = errorsPath
            };
        }

        private static readonly JsonSerializerOptions cachedJsonOptions = new() { WriteIndented = true };

        /// <summary>
        /// Profiles per-calculator CPU milliseconds across a stride-sampled subset of beatmaps (single-threaded)
        /// to pinpoint hotspots accurately.
        /// </summary>
        public static Dictionary<string, double> ProfileSample(string beatmapsDirectory, int sampleCount = 25)
        {
            var allFiles = Directory.EnumerateFiles(beatmapsDirectory, "*.osu")
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sampled = new List<string>(sampleCount);
            double stride = Math.Max(1.0, (double)allFiles.Count / sampleCount);
            for (int i = 0; i < Math.Min(sampleCount, allFiles.Count); i++)
                sampled.Add(allFiles[Math.Min(allFiles.Count - 1, (int)(i * stride))]);

            var totals = new Dictionary<string, double>();
            void add(string key, long startTicks)
            {
                double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                totals.TryGetValue(key, out double cur);
                totals[key] = cur + ms;
            }

            foreach (string file in sampled)
            {
                long t = Stopwatch.GetTimestamp();
                var decoded = BeatmapLoader.DecodeFromFile(file);
                add("01_DecodeFromFile", t);
                if (decoded.HitObjects.Count < 2) continue;

                for (int s = 0; s < SizeModMasks.Length; s++)
                {
                    int sizeMask = SizeModMasks[s];
                    Mod[] sizeMods = sizeMask switch
                    {
                        2 => new Mod[] { new OsuModEasy() },
                        16 => new Mod[] { new OsuModHardRock() },
                        _ => Array.Empty<Mod>()
                    };

                    t = Stopwatch.GetTimestamp();
                    var playable = BeatmapLoader.ConvertToPlayable(decoded, sizeMods);
                    add("02_ConvertToPlayable", t);

                    t = Stopwatch.GetTimestamp();
                    var map1x = OsuFeatureAccess.FromBeatmap(playable, 1.0);
                    add("03_FromBeatmap_1x", t);
                    if (map1x.Gameplay.Count < 2) break;

                    t = Stopwatch.GetTimestamp(); DensityVariation.Global(map1x); add("04_DensityVariation", t);
                    t = Stopwatch.GetTimestamp(); RhythmVariation.Calculate(map1x); add("05_RhythmVariation", t);
                    t = Stopwatch.GetTimestamp(); SliderFrequency.Calculate(map1x); add("06_SliderFrequency", t);
                    t = Stopwatch.GetTimestamp(); SpatialDistribution.Global(map1x); SpatialDistribution.Pooled(map1x); add("07_SpatialDistribution", t);
                    t = Stopwatch.GetTimestamp(); SpatialClustering.Analyze(map1x); add("08_SpatialClustering", t);
                    t = Stopwatch.GetTimestamp(); MovementSpeed.Global(map1x, includeWindows: false); add("09_MovementSpeed", t);
                    t = Stopwatch.GetTimestamp(); DirectionalChange.Global(map1x); add("10_DirectionalChange", t);
                    t = Stopwatch.GetTimestamp(); RelativeGeometry.Global(map1x); add("11_RelativeGeometry", t);
                    t = Stopwatch.GetTimestamp(); MovementDirection.Global(map1x, includeWindows: false); add("12_MovementDirection", t);
                    t = Stopwatch.GetTimestamp(); DirectionReversal.Global(map1x); add("13_DirectionReversal", t);
                    t = Stopwatch.GetTimestamp(); MovementCurvature.Global(map1x, includeWindows: false); add("14_MovementCurvature", t);
                    t = Stopwatch.GetTimestamp(); MovementPathEfficiency.Global(map1x, includeWindows: false); add("15_MovementPathEfficiency", t);
                    t = Stopwatch.GetTimestamp(); RhythmIrregularity.Global(map1x); add("16_RhythmIrregularity", t);
                    t = Stopwatch.GetTimestamp(); RhythmicMotifRepetition.Global(map1x); add("17_RhythmicMotif", t);
                    t = Stopwatch.GetTimestamp(); IntraMeasureRhythmRepetition.Global(map1x); add("18_IntraMeasureRhythm", t);
                    t = Stopwatch.GetTimestamp(); RhythmMovementCoupling.Global(map1x); add("19_RhythmMoveCoupling", t);
                    t = Stopwatch.GetTimestamp(); SliderPathScale.Global(map1x); add("20_SliderPathScale", t);
                    t = Stopwatch.GetTimestamp(); SliderShapeComplexity.Global(map1x); add("21_SliderShape", t);
                    t = Stopwatch.GetTimestamp(); SliderTraversalComplexity.Global(map1x); add("22_SliderTraversal", t);

                    for (int r = 0; r < RateModMasks.Length; r++)
                    {
                        int mechMask = sizeMask | RateModMasks[r];
                        Mod[] mechMods = ModdedDifficultyExtractor.CreateModsFromBitmask(mechMask);
                        double clockRate = ModUtils.CalculateRateWithMods(mechMods);

                        t = Stopwatch.GetTimestamp();
                        var mapRate = r == 0 ? map1x : OsuFeatureAccess.FromBeatmap(playable, clockRate);
                        add("23_FromBeatmap_Rate", t);

                        t = Stopwatch.GetTimestamp();
                        var diff = ModdedDifficultyExtractor.Extract(mapRate, mechMods);
                        var finder = new LocalDifficultyFinder(diff.Breakdown);
                        add("24_ModdedDifficultyExtractor", t);

                        t = Stopwatch.GetTimestamp(); ObjectDensity.Global(mapRate, finder); add("25_ObjectDensity", t);
                        t = Stopwatch.GetTimestamp(); MovementAcceleration.Global(mapRate); add("26_MovementAcceleration", t);
                        t = Stopwatch.GetTimestamp(); SpatialTemporalIntensity.Global(mapRate, includeWindows: false); add("27_SpatialTemporalInt", t);
                        t = Stopwatch.GetTimestamp(); RhythmRate.Global(mapRate); add("28_RhythmRate", t);
                        t = Stopwatch.GetTimestamp(); SliderMovementIntensity.Global(mapRate); add("29_SliderMoveIntensity", t);
                        t = Stopwatch.GetTimestamp(); SliderTransitionComplexity.Global(mapRate); add("30_SliderTransition", t);
                        t = Stopwatch.GetTimestamp(); PatternDiversity.Global(mapRate); add("31_PatternDiversity", t);
                        t = Stopwatch.GetTimestamp(); PatternRepetition.Global(mapRate); add("32_PatternRepetition", t);
                        t = Stopwatch.GetTimestamp(); PatternEvolution.Global(mapRate); add("33_PatternEvolution", t);
                        t = Stopwatch.GetTimestamp(); PatternTransitionComplexity.Global(mapRate); add("34_PatternTransition", t);
                    }
                }
            }

            return totals;
        }

        private static double computeWindowedClusterScore(IReadOnlyList<bool> flags, int window, int step, double fallback)
        {
            if (flags.Count < window)
                return fallback;

            double sum = 0.0;
            int winCount = 0;
            for (int i = 0; i + window <= flags.Count; i += step)
            {
                int hits = 0;
                for (int k = i; k < i + window; k++)
                    if (flags[k]) hits++;
                sum += (double)hits / window;
                winCount++;
            }

            return winCount > 0 ? sum / winCount : fallback;
        }

        private static void writeSchemaJson(
            string schemaPath,
            long variantsWritten,
            int succeededMaps,
            int skippedEmpty,
            int failedMaps,
            double elapsedSeconds)
        {
            var fields = typeof(VariantFeatureRecord)
                .GetFields()
                .Select(f => new
                {
                    name = f.Name,
                    type = f.FieldType == typeof(int) ? "int32" : "float32",
                    offset = (int)Marshal.OffsetOf<VariantFeatureRecord>(f.Name)
                })
                .ToArray();

            var doc = new
            {
                record_size_bytes = Marshal.SizeOf<VariantFeatureRecord>(),
                variants_count = variantsWritten,
                succeeded_maps = succeededMaps,
                skipped_empty_maps = skippedEmpty,
                failed_maps = failedMaps,
                elapsed_seconds = elapsedSeconds,
                mechanical_mod_masks = AllNineMechanicalMasks,
                fields
            };

            File.WriteAllText(schemaPath, JsonSerializer.Serialize(doc, cachedJsonOptions));
        }

        private static float cleanF(double v)
            => double.IsFinite(v) ? (float)v : 0f;

        private static string sanitizeTsv(string? s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;

            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }
}
