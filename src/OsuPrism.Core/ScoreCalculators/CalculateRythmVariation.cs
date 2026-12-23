
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    /// <summary>
    /// Configuration for local and global rhythm variation.
    /// </summary>
    public sealed class RhythmVariationOptions
    {
        /// <summary>Width of each local analysis window in milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows.
        /// Zero defaults to WindowMs.
        /// Values smaller than WindowMs enable overlapping windows.
        /// Values greater than WindowMs are capped to prevent gaps.
        /// </summary>
        public double StepMs { get; init; } = 0.0;
    }

    /// <summary>
    /// One comparison between two consecutive rhythm intervals.
    /// </summary>
    public sealed class RhythmVariationSample
    {
        public double PreviousObjectTimeMs { get; init; }
        public double MiddleObjectTimeMs { get; init; }
        public double NextObjectTimeMs { get; init; }

        public double PreviousIntervalBeats { get; init; }
        public double NextIntervalBeats { get; init; }

        /// <summary>Normalized difference between the two intervals, from 0 to 1.</summary>
        public double Variation { get; init; }
    }

    /// <summary>
    /// Rhythm variation result for one local time window.
    /// </summary>
    public sealed class LocalRhythmVariationResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }

        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;

        public int ComparisonCount { get; init; }

        public double AveragePreviousIntervalBeats { get; init; }
        public double AverageNextIntervalBeats { get; init; }

        /// <summary>Average normalized rhythm variation, from 0 to 1.</summary>
        public double Score { get; init; }
    }

    /// <summary>
    /// Global rhythm variation result.
    /// </summary>
    public sealed class RhythmVariationResult
    {
        public double Score { get; init; }

        public int GameplayObjectCount { get; init; }
        public int ValidIntervalCount { get; init; }
        public int IgnoredBreakIntervalCount { get; init; }
        public int IgnoredZeroLengthIntervalCount { get; init; }

        public int ComparisonCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }

        public IReadOnlyList<RhythmVariationSample> Samples { get; init; }
            = Array.Empty<RhythmVariationSample>();

        public IReadOnlyList<LocalRhythmVariationResult> Windows { get; init; }
            = Array.Empty<LocalRhythmVariationResult>();
    }

    /// <summary>
    /// Calculates rhythm variation using consecutive gameplay-object intervals.
    /// BPM changes are handled by converting time intervals into beat intervals.
    /// Spinners are excluded through map.Gameplay.
    /// </summary>
    public static class RhythmVariation
    {
        private sealed record RhythmInterval(
            double StartTime,
            double EndTime,
            double DurationBeats,
            bool IsValid,
            bool CrossesBreak
        );

        public static RhythmVariationResult Calculate(
            OsuFeatureAccess map,
            RhythmVariationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            options ??= new RhythmVariationOptions();

            validateOptions(options);

            var gameplay = map.Gameplay
                .OrderBy(o => o.StartTime)
                .ToList();

            if (gameplay.Count == 0)
                return new RhythmVariationResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            var mergedBreaks = LocalDifficultyFinder.MergeBreaks(
                map.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));

            var intervals = new List<RhythmInterval>(
                Math.Max(0, gameplay.Count - 1));

            int validIntervalCount = 0;
            int ignoredBreakCount = 0;
            int ignoredZeroLengthCount = 0;

            // Calculate every consecutive object interval.
            for (int i = 1; i < gameplay.Count; i++)
            {
                double start = gameplay[i - 1].StartTime;
                double end = gameplay[i].StartTime;

                if (end <= start + 1e-9)
                {
                    intervals.Add(new RhythmInterval(
                        start, end, 0.0, false, false));

                    ignoredZeroLengthCount++;
                    continue;
                }

                bool crossesBreak = intervalCrossesBreak(
                    start, end, mergedBreaks);

                if (crossesBreak)
                {
                    intervals.Add(new RhythmInterval(
                        start, end, 0.0, false, true));

                    ignoredBreakCount++;
                    continue;
                }

                double beats = CalculateBeatCount(
                    map.Beatmap, start, end);

                if (!double.IsFinite(beats) || beats <= 0.0)
                {
                    intervals.Add(new RhythmInterval(
                        start, end, 0.0, false, false));

                    continue;
                }

                intervals.Add(new RhythmInterval(
                    start, end, beats, true, false));

                validIntervalCount++;
            }

            // Compare each interval with the following interval.
            var samples = new List<RhythmVariationSample>();

            for (int i = 1; i < intervals.Count; i++)
            {
                var previous = intervals[i - 1];
                var next = intervals[i];

                // Both intervals must be valid.
                if (!previous.IsValid || !next.IsValid)
                    continue;

                double variation = calculateVariation(
                    previous.DurationBeats,
                    next.DurationBeats);

                samples.Add(new RhythmVariationSample
                {
                    PreviousObjectTimeMs = previous.StartTime,
                    MiddleObjectTimeMs = previous.EndTime,
                    NextObjectTimeMs = next.EndTime,

                    PreviousIntervalBeats = previous.DurationBeats,
                    NextIntervalBeats = next.DurationBeats,

                    Variation = variation
                });
            }

            double globalScore = samples.Count > 0
                ? samples.Average(s => s.Variation)
                : 0.0;

            var windows = calculateLocalWindows(
                map,
                samples,
                mapStart,
                mapEnd,
                mergedBreaks,
                options);

            return new RhythmVariationResult
            {
                Score = sanitize(globalScore),

                GameplayObjectCount = gameplay.Count,
                ValidIntervalCount = validIntervalCount,
                IgnoredBreakIntervalCount = ignoredBreakCount,
                IgnoredZeroLengthIntervalCount = ignoredZeroLengthCount,

                ComparisonCount = samples.Count,

                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,

                Samples = samples,
                Windows = windows
            };
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            RhythmVariationOptions? options = null)
            => Calculate(map, options).Score;

        public static List<LocalRhythmVariationResult> Local(
            OsuFeatureAccess map,
            RhythmVariationOptions? options = null)
            => Calculate(map, options).Windows.ToList();

        /// <summary>
        /// Converts an elapsed time interval into beats.
        /// Each timing point change inside the interval is handled separately.
        /// </summary>
        internal static double CalculateBeatCount(
            OsuBeatmapFeatures beatmap,
            double startTime,
            double endTime)
        {
            if (endTime <= startTime)
                return 0.0;

            double currentTime = startTime;
            double currentBeatLength = beatmap.BeatLengthAt(startTime);

            if (!double.IsFinite(currentBeatLength) ||
                currentBeatLength <= 0.0)
            {
                return 0.0;
            }

            double totalBeats = 0.0;

            foreach (var timingPoint in beatmap.TimingPoints
                         .OrderBy(t => t.Time))
            {
                // Ignore timing points before or at the interval start.
                if (timingPoint.Time <= startTime + 1e-9)
                    continue;

                if (timingPoint.Time >= endTime - 1e-9)
                    break;

                // Finish the segment using the previous BPM.
                totalBeats +=
                    (timingPoint.Time - currentTime) / currentBeatLength;

                currentTime = timingPoint.Time;
                currentBeatLength = timingPoint.BeatLength;

                if (!double.IsFinite(currentBeatLength) ||
                    currentBeatLength <= 0.0)
                {
                    return 0.0;
                }
            }

            // Finish the remaining segment.
            totalBeats +=
                (endTime - currentTime) / currentBeatLength;

            return totalBeats;
        }

        /// <summary>
        /// Checks whether an interval overlaps any break.
        /// Intervals touching a break boundary without entering it are allowed.
        /// </summary>
        private static bool intervalCrossesBreak(
            double start,
            double end,
            IReadOnlyList<(double Start, double End)> breaks)
        {
            foreach (var b in breaks)
            {
                if (b.Start >= end)
                    break;

                if (b.Start < end && b.End > start)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Normalized difference between two beat intervals.
        /// Equal intervals produce 0; increasingly different intervals approach 1.
        /// </summary>
        private static double calculateVariation(double a, double b)
        {
            double largest = Math.Max(a, b);

            if (largest <= 0.0)
                return 0.0;

            return Math.Abs(a - b) / largest;
        }

        private static List<LocalRhythmVariationResult> calculateLocalWindows(
            OsuFeatureAccess map,
            List<RhythmVariationSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> mergedBreaks,
            RhythmVariationOptions options)
        {
            var results = new List<LocalRhythmVariationResult>();

            if (mapEnd <= mapStart)
                return results;

            double effectiveStepMs = options.StepMs == 0.0
                ? options.WindowMs
                : Math.Min(options.StepMs, options.WindowMs);

            double windowStart = mapStart;

            while (windowStart < mapEnd - 1e-9)
            {
                double windowEnd = Math.Min(
                    mapEnd,
                    windowStart + options.WindowMs);

                var activeIntervals = LocalDifficultyFinder.SubtractBreaks(
                    windowStart,
                    windowEnd,
                    mergedBreaks);

                var windowSamples = samples
                    .Where(s => isInsideActiveIntervals(
                        s.MiddleObjectTimeMs,
                        activeIntervals))
                    .ToList();

                double averagePrevious = windowSamples.Count > 0
                    ? windowSamples.Average(s => s.PreviousIntervalBeats)
                    : 0.0;

                double averageNext = windowSamples.Count > 0
                    ? windowSamples.Average(s => s.NextIntervalBeats)
                    : 0.0;

                double score = windowSamples.Count > 0
                    ? windowSamples.Average(s => s.Variation)
                    : 0.0;

                results.Add(new LocalRhythmVariationResult
                {
                    StartTimeMs = windowStart,
                    EndTimeMs = windowEnd,

                    ComparisonCount = windowSamples.Count,

                    AveragePreviousIntervalBeats = sanitize(averagePrevious),
                    AverageNextIntervalBeats = sanitize(averageNext),

                    Score = sanitize(score)
                });

                if (windowEnd >= mapEnd - 1e-9)
                    break;

                windowStart += effectiveStepMs;
            }

            return results;
        }

        private static bool isInsideActiveIntervals(
            double time,
            IReadOnlyList<(double Start, double End)> intervals)
        {
            foreach (var interval in intervals)
            {
                if (time >= interval.Start && time < interval.End)
                    return true;
            }

            return false;
        }

        private static void validateOptions(RhythmVariationOptions options)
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
