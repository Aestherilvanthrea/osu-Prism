#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class SliderMovementIntensityOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Reference lazy tracking speed (circle diameters per real second) for Score normalization.</summary>
        public double ReferenceLazySpeedDiametersPerSec { get; init; } = 4.0;
    }

    public sealed class LocalSliderMovementIntensityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Normalized slider movement intensity score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanLazySpeedDiametersPerSec { get; init; }
        public double MeanGeometricSpeedDiametersPerSec { get; init; }
        public double LazyToGeometricRatio { get; init; }
        public int SliderCount { get; init; }
    }

    public sealed class SliderMovementIntensityResult
    {
        /// <summary>Global slider movement intensity score, from 0 to 1.</summary>
        public double Score { get; init; }

        /// <summary>Estimated lazy cursor travel rate in circle diameters per real second.</summary>
        public double MeanLazySpeedDiametersPerSec { get; init; }

        /// <summary>Estimated lazy cursor travel rate in osu!pixels per real second.</summary>
        public double MeanLazySpeedPixelsPerSec { get; init; }

        /// <summary>Total geometric path travel rate in circle diameters per real second (kept separate).</summary>
        public double MeanGeometricSpeedDiametersPerSec { get; init; }

        /// <summary>Total estimated lazy travel distance across all sliders (diameters).</summary>
        public double TotalLazyTravelDiameters { get; init; }

        /// <summary>Total geometric path distance across all sliders (diameters, kept separate).</summary>
        public double TotalGeometricPathDiameters { get; init; }

        /// <summary>Ratio of required lazy cursor movement to total geometric path travel.</summary>
        public double LazyToGeometricRatio { get; init; }

        public int SliderCount { get; init; }
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalSliderMovementIntensityResult> Windows { get; init; }
            = Array.Empty<LocalSliderMovementIntensityResult>();
    }

    /// <summary>
    /// Measures estimated lazy cursor movement required during sliders relative to available
    /// slider tracking time, keeping lazy travel and total geometric path length separate.
    /// </summary>
    public static class SliderMovementIntensity
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedRadius = 50.0;

        private sealed record SliderIntensitySample(
            double StartTimeMs,
            double LazyTravelDiameters,
            double LazyTravelPixels,
            double GeometricTravelDiameters,
            double TrackingSeconds,
            double LazySpeedDiametersPerSec,
            double IntensityScore);

        public static IReadOnlyList<LocalSliderMovementIntensityResult> Local(
            OsuFeatureAccess map,
            SliderMovementIntensityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderMovementIntensityOptions()).Windows;
        }

        public static SliderMovementIntensityResult Global(
            OsuFeatureAccess map,
            SliderMovementIntensityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderMovementIntensityOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            SliderMovementIntensityOptions? options = null)
            => Global(map, options).Score;

        private static SliderMovementIntensityResult compute(
            OsuFeatureAccess map,
            SliderMovementIntensityOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count == 0)
                return new SliderMovementIntensityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new SliderMovementIntensityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd
                };
            }

            var mergedBreaks = LocalDifficultyFinder.MergeBreaks(
                map.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
            var activeMapIntervals = LocalDifficultyFinder.SubtractBreaks(
                mapStart, mapEnd, mergedBreaks);

            double totalSpanMs = mapEnd - mapStart;
            double totalActiveMs = activeMapIntervals.Sum(i => i.End - i.Start);
            double breakMs = Math.Max(0.0, totalSpanMs - totalActiveMs);

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            var samples = extractSamples(map.Sliders, mergedBreaks, clockRate, options);

            if (samples.Count == 0)
            {
                return new SliderMovementIntensityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            double totalLazyDiam = samples.Sum(s => s.LazyTravelDiameters);
            double totalLazyPx = samples.Sum(s => s.LazyTravelPixels);
            double totalGeomDiam = samples.Sum(s => s.GeometricTravelDiameters);
            double totalTrackingSec = samples.Sum(s => s.TrackingSeconds);

            double meanLazyDiamPerSec = totalTrackingSec > Epsilon ? totalLazyDiam / totalTrackingSec : 0.0;
            double meanLazyPxPerSec = totalTrackingSec > Epsilon ? totalLazyPx / totalTrackingSec : 0.0;
            double meanGeomDiamPerSec = totalTrackingSec > Epsilon ? totalGeomDiam / totalTrackingSec : 0.0;
            double lazyToGeom = totalGeomDiam > Epsilon ? Math.Clamp(totalLazyDiam / totalGeomDiam, 0.0, 1.0) : 0.0;

            double score = totalTrackingSec > Epsilon
                ? samples.Sum(s => s.IntensityScore * s.TrackingSeconds) / totalTrackingSec
                : samples.Average(s => s.IntensityScore);

            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new SliderMovementIntensityResult
            {
                Score = clean(score),
                MeanLazySpeedDiametersPerSec = clean(meanLazyDiamPerSec),
                MeanLazySpeedPixelsPerSec = clean(meanLazyPxPerSec),
                MeanGeometricSpeedDiametersPerSec = clean(meanGeomDiamPerSec),
                TotalLazyTravelDiameters = clean(totalLazyDiam),
                TotalGeometricPathDiameters = clean(totalGeomDiam),
                LazyToGeometricRatio = clean(lazyToGeom),
                SliderCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<SliderIntensitySample> extractSamples(
            IReadOnlyList<HitObjectFeatures> sliders,
            IReadOnlyList<(double Start, double End)> breaks,
            double clockRate,
            SliderMovementIntensityOptions options)
        {
            var samples = new List<SliderIntensitySample>(sliders.Count);

            foreach (var obj in sliders.OrderBy(s => s.StartTime))
            {
                if (obj.SliderData is not { } slider)
                    continue;

                double activeMs = LocalDifficultyFinder.SubtractBreaks(obj.StartTime, obj.EndTime, breaks)
                    .Sum(p => p.End - p.Start);
                if (activeMs <= Epsilon)
                    continue;

                double trackingSec = Math.Max(0.01, activeMs / (1000.0 * clockRate));

                // TravelDistance / LazyTravelDistance are in normalised radius=50 units (100 units = 1 diameter).
                double lazyNormUnits = slider.TravelDistance ?? slider.LazyTravelDistance ?? 0.0;
                if (!double.IsFinite(lazyNormUnits) || lazyNormUnits < 0.0)
                    lazyNormUnits = 0.0;

                double lazyDiam = lazyNormUnits / (NormalisedRadius * 2.0);
                double lazyPx = lazyNormUnits * obj.Radius / NormalisedRadius;
                double geomDiam = Math.Max(0.0, slider.TotalTravelDistanceNormalised);

                double lazySpeed = lazyDiam / trackingSec;
                double intensityScore = lazySpeed > Epsilon
                    ? Math.Clamp(lazySpeed / (lazySpeed + options.ReferenceLazySpeedDiametersPerSec), 0.0, 1.0)
                    : 0.0;

                samples.Add(new SliderIntensitySample(
                    obj.StartTime,
                    lazyDiam,
                    lazyPx,
                    geomDiam,
                    trackingSec,
                    lazySpeed,
                    intensityScore));
            }

            return samples;
        }

        private static List<LocalSliderMovementIntensityResult> buildWindows(
            List<SliderIntensitySample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            SliderMovementIntensityOptions options)
        {
            var rawWindows = new List<(double Start, double End, double ActiveMs)>();
            double step = options.StepMs == 0.0
                ? options.WindowMs
                : Math.Min(options.StepMs, options.WindowMs);

            double start = mapStart;
            while (start <= mapEnd)
            {
                double end = Math.Min(mapEnd, start + options.WindowMs);
                double activeMs = LocalDifficultyFinder.SubtractBreaks(start, end, breaks)
                    .Sum(p => p.End - p.Start);

                if (activeMs > Epsilon)
                    rawWindows.Add((start, end, activeMs));

                if (end >= mapEnd)
                    break;

                start += step;
            }

            if (rawWindows.Count == 0)
                return new List<LocalSliderMovementIntensityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalSliderMovementIntensityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var local = samples
                    .Where(s => s.StartTimeMs >= window.Start &&
                                (s.StartTimeMs < window.End || (isLast && s.StartTimeMs <= window.End)))
                    .ToList();

                if (local.Count == 0)
                {
                    results.Add(new LocalSliderMovementIntensityResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                double lazyDiam = local.Sum(s => s.LazyTravelDiameters);
                double geomDiam = local.Sum(s => s.GeometricTravelDiameters);
                double trackSec = local.Sum(s => s.TrackingSeconds);

                double score = trackSec > Epsilon
                    ? local.Sum(s => s.IntensityScore * s.TrackingSeconds) / trackSec
                    : local.Average(s => s.IntensityScore);

                results.Add(new LocalSliderMovementIntensityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    MeanLazySpeedDiametersPerSec = clean(trackSec > Epsilon ? lazyDiam / trackSec : 0.0),
                    MeanGeometricSpeedDiametersPerSec = clean(trackSec > Epsilon ? geomDiam / trackSec : 0.0),
                    LazyToGeometricRatio = clean(geomDiam > Epsilon ? Math.Clamp(lazyDiam / geomDiam, 0.0, 1.0) : 0.0),
                    SliderCount = local.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(SliderMovementIntensityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.ReferenceLazySpeedDiametersPerSec) || options.ReferenceLazySpeedDiametersPerSec <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferenceLazySpeedDiametersPerSec));
        }
    }
}
