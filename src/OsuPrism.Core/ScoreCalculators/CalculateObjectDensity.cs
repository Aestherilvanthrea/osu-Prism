
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    /// <summary>
    /// Configuration options for local and global difficulty-weighted object density calculation.
    /// </summary>
    public sealed class ObjectDensityOptions
    {
        /// <summary>Width of each analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs (non-overlapping windows).
        /// Values smaller than WindowMs enable overlapping windows.
        /// Values greater than WindowMs are capped at WindowMs to prevent gaps.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Reference object density (objects per second) for logarithmic density scaling.</summary>
        public double DensityReference { get; init; } = 4.0;

        /// <summary>Reference local difficulty (osu! star-rating scale) for logarithmic difficulty weighting.</summary>
        public double DifficultyReference { get; init; } = 2.5;

        /// <summary>Weight controlling how strongly logarithmic difficulty scales the density score.</summary>
        public double DifficultyWeight { get; init; } = 1.0;
    }

    /// <summary>
    /// Object density and difficulty metrics for a single active beatmap window.
    /// </summary>
    public sealed class LocalObjectDensityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double WindowDurationMs => EndTimeMs - StartTimeMs;

        /// <summary>Gameplay objects whose start time falls inside this window's active intervals.</summary>
        public int ObjectCount { get; init; }

        /// <summary>Active gameplay duration inside this window in beatmap milliseconds (breaks excluded).</summary>
        public double ActiveDurationMs { get; init; }

        /// <summary>Overlap-aware duration weight used for global aggregation.</summary>
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Active gameplay duration inside this window in real seconds, adjusted by clock rate.</summary>
        public double ActiveDurationSeconds { get; init; }

        /// <summary>Raw object density in gameplay objects per real second.</summary>
        public double RawDensity { get; init; }

        /// <summary>Local difficulty of this window from LocalDifficultyFinder.</summary>
        public double LocalDifficulty { get; init; }

        public double AimDifficulty { get; init; }
        public double SpeedDifficulty { get; init; }
        public double ReadingDifficulty { get; init; }
        public double? FlashlightDifficulty { get; init; }

        /// <summary>Logarithmic density component: ln(1 + RawDensity / DensityReference).</summary>
        public double DensityScore { get; init; }

        /// <summary>Logarithmic difficulty multiplier.</summary>
        public double DifficultyMultiplier { get; init; }

        /// <summary>Difficulty-weighted local score.</summary>
        public double LocalScore { get; init; }
    }

    /// <summary>
    /// Global difficulty-weighted object density summary for an entire beatmap.
    /// </summary>
    public sealed class ObjectDensityResult
    {
        public double Score { get; init; }
        public double RawDensity { get; init; }
        public double WeightedRawDensity { get; init; }
        public double AverageLocalDifficulty { get; init; }
        public double GlobalStarRating { get; init; }

        public int ObjectCount { get; init; }
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double TotalDurationMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }
        public double ActiveDurationSeconds { get; init; }

        public IReadOnlyList<LocalObjectDensityResult> Windows { get; init; }
            = Array.Empty<LocalObjectDensityResult>();
    }

    /// <summary>
    /// Computes local and global difficulty-weighted object density for osu!standard beatmaps.
    /// </summary>
    public static class ObjectDensity
    {
        public static List<LocalObjectDensityResult> Local(
            OsuFeatureAccess map,
            ObjectDensityOptions? options = null,
            IEnumerable<Mod>? mods = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            var finder = new LocalDifficultyFinder(map, mods);
            return Local(map, finder, options);
        }

        public static List<LocalObjectDensityResult> Local(
            OsuFeatureAccess map,
            LocalDifficultyFinder difficultyFinder,
            ObjectDensityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            ArgumentNullException.ThrowIfNull(difficultyFinder);

            return computeWindows(
                map,
                difficultyFinder,
                options ?? new ObjectDensityOptions()).Windows;
        }

        public static ObjectDensityResult Global(
            OsuFeatureAccess map,
            ObjectDensityOptions? options = null,
            IEnumerable<Mod>? mods = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            var finder = new LocalDifficultyFinder(map, mods);
            return Global(map, finder, options);
        }

        public static ObjectDensityResult Global(
            OsuFeatureAccess map,
            LocalDifficultyFinder difficultyFinder,
            ObjectDensityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            ArgumentNullException.ThrowIfNull(difficultyFinder);

            var computed = computeWindows(
                map,
                difficultyFinder,
                options ?? new ObjectDensityOptions());

            var windows = computed.Windows;

            double clockRate = Math.Max(1e-6, difficultyFinder.Breakdown.ClockRate);

            double totalActiveSeconds =
                computed.ActiveDurationMs / (1000.0 * clockRate);

            double rawGlobalDensity = totalActiveSeconds > 1e-9
                ? map.Gameplay.Count / totalActiveSeconds
                : 0.0;

            if (windows.Count == 0)
            {
                return new ObjectDensityResult
                {
                    Score = 0.0,
                    RawDensity = sanitizeNonNegative(rawGlobalDensity),
                    WeightedRawDensity = 0.0,
                    AverageLocalDifficulty = 0.0,
                    GlobalStarRating = sanitizeNonNegative(difficultyFinder.GlobalDifficulty),
                    ObjectCount = map.Gameplay.Count,
                    StartTimeMs = computed.MapStartMs,
                    EndTimeMs = computed.MapEndMs,
                    TotalDurationMs = Math.Max(0.0, computed.MapEndMs - computed.MapStartMs),
                    ActiveDurationMs = computed.ActiveDurationMs,
                    BreakDurationMs = computed.BreakDurationMs,
                    ActiveDurationSeconds = totalActiveSeconds,
                    Windows = windows
                };
            }

            double weightSum = 0.0;
            double scoreWeightedSum = 0.0;
            double rawWeightedSum = 0.0;
            double diffWeightedSum = 0.0;

            foreach (var window in windows)
            {
                double weight = window.EffectiveDurationWeightMs;

                if (weight <= 0.0)
                    continue;

                weightSum += weight;
                scoreWeightedSum += window.LocalScore * weight;
                rawWeightedSum += window.RawDensity * weight;
                diffWeightedSum += window.LocalDifficulty * weight;
            }

            double globalScore = weightSum > 1e-9
                ? scoreWeightedSum / weightSum
                : 0.0;

            double weightedRaw = weightSum > 1e-9
                ? rawWeightedSum / weightSum
                : 0.0;

            double avgDiff = weightSum > 1e-9
                ? diffWeightedSum / weightSum
                : 0.0;

            return new ObjectDensityResult
            {
                Score = sanitizeNonNegative(globalScore),
                RawDensity = sanitizeNonNegative(rawGlobalDensity),
                WeightedRawDensity = sanitizeNonNegative(weightedRaw),
                AverageLocalDifficulty = sanitizeNonNegative(avgDiff),
                GlobalStarRating = sanitizeNonNegative(difficultyFinder.GlobalDifficulty),
                ObjectCount = map.Gameplay.Count,
                StartTimeMs = computed.MapStartMs,
                EndTimeMs = computed.MapEndMs,
                TotalDurationMs = Math.Max(0.0, computed.MapEndMs - computed.MapStartMs),
                ActiveDurationMs = computed.ActiveDurationMs,
                BreakDurationMs = computed.BreakDurationMs,
                ActiveDurationSeconds = totalActiveSeconds,
                Windows = windows
            };
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            ObjectDensityOptions? options = null,
            IEnumerable<Mod>? mods = null)
            => Global(map, options, mods).Score;

        private sealed record ComputedWindows(
            List<LocalObjectDensityResult> Windows,
            double MapStartMs,
            double MapEndMs,
            double ActiveDurationMs,
            double BreakDurationMs
        );

        private static ComputedWindows computeWindows(
            OsuFeatureAccess map,
            LocalDifficultyFinder difficultyFinder,
            ObjectDensityOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay;

            if (gameplay.Count == 0)
            {
                return new ComputedWindows(
                    new List<LocalObjectDensityResult>(),
                    0.0, 0.0, 0.0, 0.0);
            }

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new ComputedWindows(
                    new List<LocalObjectDensityResult>(),
                    mapStart, mapEnd, 0.0, 0.0);
            }

            var mergedBreaks = LocalDifficultyFinder.MergeBreaks(
                map.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));

            var mapActiveIntervals = LocalDifficultyFinder.SubtractBreaks(
                mapStart, mapEnd, mergedBreaks);

            double totalSpanMs = mapEnd - mapStart;

            double totalActiveMs = mapActiveIntervals.Sum(
                interval => interval.End - interval.Start);

            double breakMs = Math.Max(0.0, totalSpanMs - totalActiveMs);

            if (totalActiveMs <= 1e-9)
            {
                return new ComputedWindows(
                    new List<LocalObjectDensityResult>(),
                    mapStart, mapEnd, 0.0, breakMs);
            }

            // map.Gameplay is the project's existing gameplay-object collection.
            // Each entry is counted once, based on its start time.
            double[] gameplayStartTimes = gameplay
                .Select(o => o.StartTime)
                .OrderBy(t => t)
                .ToArray();

            var rawWindows = new List<(
                double Start,
                double End,
                double ActiveMs,
                int ObjectCount
            )>();

            double effectiveStepMs = options.StepMs == 0.0
                ? options.WindowMs
                : Math.Min(options.StepMs, options.WindowMs);

            double winStart = mapStart;

            while (winStart < mapEnd - 1e-9)
            {
                double winEnd = Math.Min(mapEnd, winStart + options.WindowMs);

                var activeInWindow = LocalDifficultyFinder.SubtractBreaks(
                    winStart, winEnd, mergedBreaks);

                double activeMs = 0.0;

                foreach (var interval in activeInWindow)
                    activeMs += interval.End - interval.Start;

                if (activeMs > 1e-9)
                {
                    int objectCount = countGameplayObjects(
                        gameplayStartTimes,
                        activeInWindow);

                    rawWindows.Add((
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
                return new ComputedWindows(
                    new List<LocalObjectDensityResult>(),
                    mapStart, mapEnd, totalActiveMs, breakMs);
            }

            double[] effectiveWeights = computeEffectiveWeights(
                rawWindows,
                mapActiveIntervals);

            double clockRate = Math.Max(
                1e-6,
                difficultyFinder.Breakdown.ClockRate);

            var results = new List<LocalObjectDensityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];

                double activeSeconds =
                    window.ActiveMs / (1000.0 * clockRate);

                double rawDensity = activeSeconds > 1e-9
                    ? window.ObjectCount / activeSeconds
                    : 0.0;

                var diffResult = difficultyFinder.EvaluateWindow(
                    window.Start,
                    window.End);

                double densityScore = Math.Log(
                    1.0 + rawDensity / options.DensityReference);

                double difficultyMultiplier = 1.0
                    + options.DifficultyWeight
                    * Math.Log(
                        1.0 + diffResult.Difficulty / options.DifficultyReference);

                double localScore = densityScore * difficultyMultiplier;

                results.Add(new LocalObjectDensityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ObjectCount = window.ObjectCount,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = effectiveWeights[i],
                    ActiveDurationSeconds = activeSeconds,
                    RawDensity = sanitizeNonNegative(rawDensity),
                    LocalDifficulty = sanitizeNonNegative(diffResult.Difficulty),
                    AimDifficulty = sanitizeNonNegative(diffResult.AimDifficulty),
                    SpeedDifficulty = sanitizeNonNegative(diffResult.SpeedDifficulty),
                    ReadingDifficulty = sanitizeNonNegative(diffResult.ReadingDifficulty),
                    FlashlightDifficulty = diffResult.FlashlightDifficulty.HasValue
                        ? sanitizeNonNegative(diffResult.FlashlightDifficulty.Value)
                        : null,
                    DensityScore = sanitizeNonNegative(densityScore),
                    DifficultyMultiplier = sanitizeMultiplier(difficultyMultiplier),
                    LocalScore = sanitizeNonNegative(localScore)
                });
            }

            return new ComputedWindows(
                results,
                mapStart,
                mapEnd,
                totalActiveMs,
                breakMs);
        }

        private static double[] computeEffectiveWeights(
            List<(double Start, double End, double ActiveMs, int ObjectCount)> windows,
            List<(double Start, double End)> mapActiveIntervals)
        {
            var weights = new double[windows.Count];

            // Non-overlapping windows can use their active duration directly.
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

            // Partition the active timeline at every window and active-interval boundary.
            // Each segment contributes a total weight equal to its duration,
            // divided equally between the windows covering it.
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

        /// <summary>
        /// Counts object start times in half-open active intervals [start, end).
        /// This ensures an object on a shared boundary is counted only once.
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

        private static void validateOptions(ObjectDensityOptions options)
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

            if (!double.IsFinite(options.DensityReference) ||
                options.DensityReference <= 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "DensityReference must be positive and finite.");
            }

            if (!double.IsFinite(options.DifficultyReference) ||
                options.DifficultyReference <= 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "DifficultyReference must be positive and finite.");
            }

            if (!double.IsFinite(options.DifficultyWeight) ||
                options.DifficultyWeight < 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    "DifficultyWeight must be non-negative and finite.");
            }
        }

        private static double sanitizeNonNegative(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static double sanitizeMultiplier(double value)
            => double.IsFinite(value) && value >= 1.0 ? value : 1.0;
    }
}
