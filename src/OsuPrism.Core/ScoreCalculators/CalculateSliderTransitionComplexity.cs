#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class SliderTransitionComplexityOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Reference entry/exit jump speed (circle diameters/sec) for normalization.</summary>
        public double ReferenceTransitionSpeedDiametersPerSec { get; init; } = 8.0;
    }

    public sealed class LocalSliderTransitionComplexityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Average slider transition complexity in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanEntryAngleDegrees { get; init; }
        public double MeanExitAngleDegrees { get; init; }
        public int SliderCount { get; init; }
    }

    public sealed class SliderTransitionComplexityResult
    {
        /// <summary>Global slider transition complexity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanEntryAngleDegrees { get; init; }
        public double MeanExitAngleDegrees { get; init; }
        public double MeanEntryDistanceDiameters { get; init; }
        public double MeanExitDistanceDiameters { get; init; }
        public int SliderCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalSliderTransitionComplexityResult> Windows { get; init; }
            = Array.Empty<LocalSliderTransitionComplexityResult>();
    }

    /// <summary>
    /// Measures the movement complexity of entering and leaving sliders (entry angle into slider head,
    /// exit angle from final slider direction, and surrounding jump speeds).
    /// </summary>
    public static class SliderTransitionComplexity
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedDiameterUnits = 100.0;

        private sealed record SliderTransitionSample(
            double StartTimeMs,
            double Score,
            double EntryAngleDegrees,
            double ExitAngleDegrees,
            double EntryDistanceDiameters,
            double ExitDistanceDiameters);

        public static IReadOnlyList<LocalSliderTransitionComplexityResult> Local(
            OsuFeatureAccess map,
            SliderTransitionComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderTransitionComplexityOptions()).Windows;
        }

        public static SliderTransitionComplexityResult Global(
            OsuFeatureAccess map,
            SliderTransitionComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderTransitionComplexityOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            SliderTransitionComplexityOptions? options = null)
            => Global(map, options).Score;

        private static SliderTransitionComplexityResult compute(
            OsuFeatureAccess map,
            SliderTransitionComplexityOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new SliderTransitionComplexityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new SliderTransitionComplexityResult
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

            var samples = extractSamples(
                gameplay,
                map.Beatmap.NormalisingFactor / NormalisedDiameterUnits,
                Math.Max(1e-6, map.Beatmap.ClockRate),
                mergedBreaks,
                options);

            if (samples.Count == 0)
            {
                return new SliderTransitionComplexityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new SliderTransitionComplexityResult
            {
                Score = clean(samples.Average(s => s.Score)),
                MeanEntryAngleDegrees = clean(samples.Average(s => s.EntryAngleDegrees)),
                MeanExitAngleDegrees = clean(samples.Average(s => s.ExitAngleDegrees)),
                MeanEntryDistanceDiameters = clean(samples.Average(s => s.EntryDistanceDiameters)),
                MeanExitDistanceDiameters = clean(samples.Average(s => s.ExitDistanceDiameters)),
                SliderCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<SliderTransitionSample> extractSamples(
            List<HitObjectFeatures> gameplay,
            double pxToDiameters,
            double clockRate,
            IReadOnlyList<(double Start, double End)> breaks,
            SliderTransitionComplexityOptions options)
        {
            var samples = new List<SliderTransitionSample>();

            for (int i = 0; i < gameplay.Count; i++)
            {
                var curr = gameplay[i];
                if (!curr.IsSlider || curr.SliderData is not { } slider)
                    continue;

                Vector2 entryTangent = slider.TangentAt(0.0);
                // Parity-aware final slider movement direction (even spans reverse back to head).
                Vector2 exitTangent = slider.SpanCount % 2 == 1
                    ? slider.TangentAt(1.0)
                    : -slider.TangentAt(0.0);

                double entryAngle = 0.0;
                double entryDistDiam = 0.0;
                double entrySpeed = 0.0;
                bool hasEntry = false;

                if (i > 0)
                {
                    var prev = gameplay[i - 1];
                    if (curr.StartTime > prev.EndTime + Epsilon && !crossesBreak(prev.EndTime, curr.StartTime, breaks))
                    {
                        Vector2 vIn = curr.StackedPosition - prev.StackedEndPosition;
                        if (vIn.LengthSquared > 1e-6f && entryTangent.LengthSquared > 1e-6f)
                            entryAngle = CursorTrajectory.AngleDegrees(vIn.Normalized(), entryTangent.Normalized());

                        entryDistDiam = Math.Max(0.0, prev.ExitDistanceTo(curr, stacked: true) * pxToDiameters);
                        double realSec = Math.Max(0.015, (curr.StartTime - prev.EndTime) / (1000.0 * clockRate));
                        entrySpeed = entryDistDiam / realSec;
                        hasEntry = true;
                    }
                }

                double exitAngle = 0.0;
                double exitDistDiam = 0.0;
                double exitSpeed = 0.0;
                bool hasExit = false;

                if (i + 1 < gameplay.Count)
                {
                    var next = gameplay[i + 1];
                    if (next.StartTime > curr.EndTime + Epsilon && !crossesBreak(curr.EndTime, next.StartTime, breaks))
                    {
                        Vector2 vOut = next.StackedPosition - curr.StackedEndPosition;
                        if (vOut.LengthSquared > 1e-6f && exitTangent.LengthSquared > 1e-6f)
                            exitAngle = CursorTrajectory.AngleDegrees(exitTangent.Normalized(), vOut.Normalized());

                        exitDistDiam = Math.Max(0.0, curr.ExitDistanceTo(next, stacked: true) * pxToDiameters);
                        double realSec = Math.Max(0.015, (next.StartTime - curr.EndTime) / (1000.0 * clockRate));
                        exitSpeed = exitDistDiam / realSec;
                        hasExit = true;
                    }
                }

                if (!hasEntry && !hasExit)
                    continue;

                double entryAngleNorm = entryAngle / 180.0;
                double exitAngleNorm = exitAngle / 180.0;
                double avgSpeed = (hasEntry && hasExit)
                    ? 0.5 * (entrySpeed + exitSpeed)
                    : (hasEntry ? entrySpeed : exitSpeed);
                double speedNorm = avgSpeed / (avgSpeed + options.ReferenceTransitionSpeedDiametersPerSec);

                double score = Math.Clamp(
                    0.35 * entryAngleNorm + 0.35 * exitAngleNorm + 0.30 * speedNorm,
                    0.0,
                    1.0);

                samples.Add(new SliderTransitionSample(
                    curr.StartTime,
                    score,
                    entryAngle,
                    exitAngle,
                    entryDistDiam,
                    exitDistDiam));
            }

            return samples;
        }

        private static List<LocalSliderTransitionComplexityResult> buildWindows(
            List<SliderTransitionSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            SliderTransitionComplexityOptions options)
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
                return new List<LocalSliderTransitionComplexityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalSliderTransitionComplexityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var local = samples
                    .Where(s => s.StartTimeMs >= window.Start &&
                                (s.StartTimeMs < window.End || (isLast && s.StartTimeMs <= window.End)))
                    .ToList();

                results.Add(new LocalSliderTransitionComplexityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = local.Count > 0 ? clean(local.Average(s => s.Score)) : 0.0,
                    MeanEntryAngleDegrees = local.Count > 0 ? clean(local.Average(s => s.EntryAngleDegrees)) : 0.0,
                    MeanExitAngleDegrees = local.Count > 0 ? clean(local.Average(s => s.ExitAngleDegrees)) : 0.0,
                    SliderCount = local.Count
                });
            }

            return results;
        }

        private static bool crossesBreak(
            double start,
            double end,
            IReadOnlyList<(double Start, double End)> breaks)
        {
            foreach (var b in breaks)
            {
                if (start < b.End && end > b.Start)
                    return true;
            }
            return false;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(SliderTransitionComplexityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.ReferenceTransitionSpeedDiametersPerSec) || options.ReferenceTransitionSpeedDiametersPerSec <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferenceTransitionSpeedDiametersPerSec));
        }
    }
}
