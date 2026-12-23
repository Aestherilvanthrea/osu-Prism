
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    /// <summary>
    /// Configuration for local and global density variation.
    /// </summary>
    public sealed class DensityVariationOptions
    {
        /// <summary>Width of each analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs.
        /// Values smaller than WindowMs enable overlapping windows.
        /// Values greater than WindowMs are capped to prevent gaps.
        /// </summary>
        public double StepMs { get; init; } = 0.0;
    }

    /// <summary>
    /// Density variation result for one local window.
    /// </summary>
    public sealed class LocalDensityVariationResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }

        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double WindowDurationMs => EndTimeMs - StartTimeMs;

        public int ObjectCount { get; init; }

        /// <summary>Active duration in beatmap milliseconds, excluding breaks.</summary>
        public double ActiveDurationMs { get; init; }

        /// <summary>Active duration in real seconds, adjusted by clock rate.</summary>
        public double ActiveDurationSeconds { get; init; }

        /// <summary>Objects per real second in this window.</summary>
        public double RawDensity { get; init; }

        /// <summary>Absolute difference between local and average density.</summary>
        public double DensityDifference { get; init; }

        /// <summary>
        /// Normalized local deviation from average density, from 0 to 1.
        /// </summary>
        public double Variation { get; init; }

        /// <summary>Overlap-aware duration weight used for global aggregation.</summary>
        public double EffectiveDurationWeightMs { get; init; }
    }

    /// <summary>
    /// Global density variation summary for an entire beatmap.
    /// </summary>
    public sealed class DensityVariationResult
    {
        /// <summary>Global density variation score, from 0 to 1.</summary>
        public double Score { get; init; }

        /// <summary>Objects per real second across the entire active map.</summary>
        public double RawDensity { get; init; }

        /// <summary>Duration-weighted average of local window densities.</summary>
        public double AverageLocalDensity { get; init; }

        /// <summary>Duration-weighted standard deviation of local densities.</summary>
        public double DensityStandardDeviation { get; init; }

        /// <summary>Standard deviation divided by average local density.</summary>
        public double CoefficientOfVariation { get; init; }

        public int ObjectCount { get; init; }
        public int WindowCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }

        public double TotalDurationMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }
        public double ActiveDurationSeconds { get; init; }

        public IReadOnlyList<LocalDensityVariationResult> Windows { get; init; }
            = Array.Empty<LocalDensityVariationResult>();
    }

    /// <summary>
    /// Calculates local and global object density variation for osu!standard beatmaps.
    /// Spinners are excluded through map.Gameplay.
    /// </summary>
    public static class DensityVariation
    {
        public static IReadOnlyList<LocalDensityVariationResult> Local(
            OsuFeatureAccess map,
            DensityVariationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            return compute(map, options ?? new DensityVariationOptions()).Windows;
        }

        public static DensityVariationResult Global(
            OsuFeatureAccess map,
            DensityVariationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            return compute(map, options ?? new DensityVariationOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            DensityVariationOptions? options = null)
            => Global(map, options).Score;

        private sealed record ComputedWindow(
            double Start,
            double End,
            double ActiveMs,
            int ObjectCount
        );

        private static DensityVariationResult compute(
            OsuFeatureAccess map,
            DensityVariationOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay;

            if (gameplay.Count == 0)
                return new DensityVariationResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new DensityVariationResult
                {
                    ObjectCount = gameplay.Count,
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd
                };
            }

            var mergedBreaks = LocalDifficultyFinder.MergeBreaks(
                map.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));

            var mapActiveIntervals = LocalDifficultyFinder.SubtractBreaks(
                mapStart, mapEnd, mergedBreaks);

            double totalSpanMs = mapEnd - mapStart;

            double totalActiveMs = mapActiveIntervals.Sum(
                interval => interval.End - interval.Start);

            double breakMs = Math.Max(0.0, totalSpanMs - totalActiveMs);

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);

            double totalActiveSeconds =
                totalActiveMs / (1000.0 * clockRate);

            double rawGlobalDensity = totalActiveSeconds > 1e-9
                ? gameplay.Count / totalActiveSeconds
                : 0.0;

            if (totalActiveMs <= 1e-9)
            {
                return new DensityVariationResult
                {
                    RawDensity = sanitize(rawGlobalDensity),
                    ObjectCount = gameplay.Count,
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    TotalDurationMs = totalSpanMs,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs,
                    ActiveDurationSeconds = totalActiveSeconds
                };
            }

            // Store sorted object start times for efficient window counting.
            double[] gameplayStartTimes = gameplay
                .Select(o => o.StartTime)
                .OrderBy(t => t)
                .ToArray();

            var rawWindows = new List<ComputedWindow>();

            double effectiveStepMs = options.StepMs == 0.0
                ? options.WindowMs
                : Math.Min(options.StepMs, options.WindowMs);

            double winStart = mapStart;

            while (winStart < mapEnd - 1e-9)
            {
                double winEnd = Math.Min(
                    mapEnd,
                    winStart + options.WindowMs);

                var activeInWindow = LocalDifficultyFinder.SubtractBreaks(
                    winStart, winEnd, mergedBreaks);

                double activeMs = activeInWindow.Sum(
                    interval => interval.End - interval.Start);

                if (activeMs > 1e-9)
                {
                    int objectCount = countGameplayObjects(
                        gameplayStartTimes,
                        activeInWindow);

                    rawWindows.Add(new ComputedWindow(
                        winStart,
                        winEnd,
                        activeMs,
                        objectCount));
                }

                if (winEnd >= mapEnd - 1e-9)
                    break;

                winStart += effectiveStepMs;
            }

            if (rawWindows.Count == 0)
            {
                return new DensityVariationResult
                {
                    RawDensity = sanitize(rawGlobalDensity),
                    ObjectCount = gameplay.Count,
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    TotalDurationMs = totalSpanMs,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs,
                    ActiveDurationSeconds = totalActiveSeconds
                };
            }

            // Prevent overlapping windows from receiving extra global weight.
            double[] effectiveWeights = computeEffectiveWeights(
                rawWindows,
                mapActiveIntervals);

            var localDensities = new double[rawWindows.Count];

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];

                double activeSeconds =
                    window.ActiveMs / (1000.0 * clockRate);

                localDensities[i] = activeSeconds > 1e-9
                    ? window.ObjectCount / activeSeconds
                    : 0.0;
            }

            // Calculate duration-weighted average local density.
            double weightSum = 0.0;
            double weightedDensitySum = 0.0;

            for (int i = 0; i < rawWindows.Count; i++)
            {
                double weight = effectiveWeights[i];

                if (weight <= 0.0)
                    continue;

                weightSum += weight;
                weightedDensitySum += localDensities[i] * weight;
            }

            double averageDensity = weightSum > 1e-9
                ? weightedDensitySum / weightSum
                : 0.0;

            // Calculate duration-weighted variance.
            double weightedSquaredDifferenceSum = 0.0;

            for (int i = 0; i < rawWindows.Count; i++)
            {
                double weight = effectiveWeights[i];

                if (weight <= 0.0)
                    continue;

                double difference = localDensities[i] - averageDensity;

                weightedSquaredDifferenceSum +=
                    difference * difference * weight;
            }

            double variance = weightSum > 1e-9
                ? weightedSquaredDifferenceSum / weightSum
                : 0.0;

            double standardDeviation = Math.Sqrt(
                Math.Max(0.0, variance));

            double coefficientOfVariation = averageDensity > 1e-9
                ? standardDeviation / averageDensity
                : 0.0;

            // Convert the unbounded coefficient of variation to [0, 1).
            double globalScore = coefficientOfVariation /
                                 (1.0 + coefficientOfVariation);

            // Build local results using the same global average.
            var results = new List<LocalDensityVariationResult>(
                rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];

                double activeSeconds =
                    window.ActiveMs / (1000.0 * clockRate);

                double localDensity = localDensities[i];

                double difference = Math.Abs(
                    localDensity - averageDensity);

                // Symmetric normalized difference, bounded from 0 to 1.
                double localVariation =
                    localDensity + averageDensity > 1e-9
                        ? difference / (localDensity + averageDensity)
                        : 0.0;

                results.Add(new LocalDensityVariationResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,

                    ObjectCount = window.ObjectCount,

                    ActiveDurationMs = window.ActiveMs,
                    ActiveDurationSeconds = activeSeconds,

                    RawDensity = sanitize(localDensity),

                    DensityDifference = sanitize(difference),
                    Variation = sanitize(localVariation),

                    EffectiveDurationWeightMs = effectiveWeights[i]
                });
            }

            return new DensityVariationResult
            {
                Score = sanitize(globalScore),

                RawDensity = sanitize(rawGlobalDensity),
                AverageLocalDensity = sanitize(averageDensity),
                DensityStandardDeviation = sanitize(standardDeviation),
                CoefficientOfVariation = sanitize(coefficientOfVariation),

                ObjectCount = gameplay.Count,
                WindowCount = results.Count,

                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,

                TotalDurationMs = totalSpanMs,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                ActiveDurationSeconds = totalActiveSeconds,

                Windows = results
            };
        }

        /// <summary>
        /// Counts object start times in half-open active intervals [start, end).
        /// </summary>
        private static int countGameplayObjects(
            double[] sortedStartTimes,
            List<(double Start, double End)> activeIntervals)
        {
            int count = 0;

            for (int i = 0; i < activeIntervals.Count; i++)
            {
                var (start, end) = activeIntervals[i];

                int lo = LocalDifficultyFinder.lowerBound(
                    sortedStartTimes, start);

                int hi = LocalDifficultyFinder.lowerBound(
                    sortedStartTimes, end);

                if (hi > lo)
                    count += hi - lo;
            }

            return count;
        }

        /// <summary>
        /// Calculates overlap-aware duration weights.
        /// Every active timeline segment contributes its duration exactly once,
        /// divided equally between the windows covering that segment.
        /// </summary>
        private static double[] computeEffectiveWeights(
            List<ComputedWindow> windows,
            List<(double Start, double End)> mapActiveIntervals)
        {
            var weights = new double[windows.Count];

            bool nonOverlapping = true;

            for (int i = 1; i < windows.Count; i++)
            {
                if (windows[i].Start < windows[i - 1].End - 1e-9)
                {
                    nonOverlapping = false;
                    break;
                }
            }

            if (nonOverlapping)
            {
                for (int i = 0; i < windows.Count; i++)
                    weights[i] = windows[i].ActiveMs;

                return weights;
            }

            var boundaries = new List<double>(
                windows.Count * 2 + mapActiveIntervals.Count * 2);

            foreach (var window in windows)
            {
                boundaries.Add(window.Start);
                boundaries.Add(window.End);
            }

            foreach (var interval in mapActiveIntervals)
            {
                boundaries.Add(interval.Start);
                boundaries.Add(interval.End);
            }

            boundaries.Sort();

            var unique = new List<double>(boundaries.Count);

            for (int i = 0; i < boundaries.Count; i++)
            {
                if (unique.Count == 0 ||
                    boundaries[i] - unique[^1] > 1e-9)
                {
                    unique.Add(boundaries[i]);
                }
            }

            for (int i = 0; i < unique.Count - 1; i++)
            {
                double segStart = unique[i];
                double segEnd = unique[i + 1];
                double segLen = segEnd - segStart;

                if (segLen <= 1e-9)
                    continue;

                double midpoint = (segStart + segEnd) * 0.5;

                if (!isInsideAnyInterval(midpoint, mapActiveIntervals))
                    continue;

                int coveringCount = 0;

                for (int w = 0; w < windows.Count; w++)
                {
                    if (windows[w].Start <= midpoint &&
                        midpoint < windows[w].End)
                    {
                        coveringCount++;
                    }
                }

                if (coveringCount == 0)
                    continue;

                double share = segLen / coveringCount;

                for (int w = 0; w < windows.Count; w++)
                {
                    if (windows[w].Start <= midpoint &&
                        midpoint < windows[w].End)
                    {
                        weights[w] += share;
                    }
                }
            }

            return weights;
        }

        private static bool isInsideAnyInterval(
            double time,
            List<(double Start, double End)> intervals)
        {
            for (int i = 0; i < intervals.Count; i++)
            {
                if (time >= intervals[i].Start &&
                    time < intervals[i].End)
                {
                    return true;
                }
            }

            return false;
        }

        private static void validateOptions(DensityVariationOptions options)
        {
            if (!double.IsFinite(options.WindowMs) ||
                options.WindowMs <= 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "WindowMs must be positive and finite.");
            }

            if (!double.IsFinite(options.StepMs) ||
                options.StepMs < 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "StepMs must be non-negative and finite.");
            }
        }

        private static double sanitize(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;
    }
}
