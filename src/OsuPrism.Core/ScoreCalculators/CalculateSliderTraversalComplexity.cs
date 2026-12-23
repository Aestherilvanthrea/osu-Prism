#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class SliderTraversalComplexityOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Number of points sampled per slider span (repeats are included automatically).</summary>
        public int SamplesPerSpan { get; init; } = 12;

        /// <summary>Minimum turn angle in degrees counted as a directional reversal during traversal.</summary>
        public double ReversalAngleDegrees { get; init; } = 120.0;
    }

    public sealed class LocalSliderTraversalComplexityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Average slider traversal complexity in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanRepeatCount { get; init; }
        public double RepeatSliderShare { get; init; }
        public double MeanTraversalTurnDegrees { get; init; }
        public int SliderCount { get; init; }
    }

    public sealed class SliderTraversalComplexityResult
    {
        /// <summary>Global slider traversal complexity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanTurnTraversal { get; init; }
        public double MeanRepeatComplexity { get; init; }
        public double MeanNestedComplexity { get; init; }
        public double MeanRepeatCount { get; init; }
        public double RepeatSliderShare { get; init; }
        public double MeanNestedCount { get; init; }
        public double MeanTraversalTurnDegrees { get; init; }
        public int SliderCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalSliderTraversalComplexityResult> Windows { get; init; }
            = Array.Empty<LocalSliderTraversalComplexityResult>();
    }

    /// <summary>
    /// Measures the complexity of following sliders across all spans, including repeat
    /// mechanics, alternating span direction changes, reversals, and nested tracking objects.
    /// </summary>
    public static class SliderTraversalComplexity
    {
        private const double Epsilon = 1e-9;
        private const double RadToDeg = 180.0 / Math.PI;

        private sealed record SliderTraversalSample(
            double StartTimeMs,
            double Score,
            double TurnTraversal,
            double RepeatComplexity,
            double NestedComplexity,
            int RepeatCount,
            int NestedCount,
            double TotalTurnDegrees);

        public static IReadOnlyList<LocalSliderTraversalComplexityResult> Local(
            OsuFeatureAccess map,
            SliderTraversalComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderTraversalComplexityOptions()).Windows;
        }

        public static SliderTraversalComplexityResult Global(
            OsuFeatureAccess map,
            SliderTraversalComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderTraversalComplexityOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            SliderTraversalComplexityOptions? options = null)
            => Global(map, options).Score;

        private static SliderTraversalComplexityResult compute(
            OsuFeatureAccess map,
            SliderTraversalComplexityOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count == 0)
                return new SliderTraversalComplexityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new SliderTraversalComplexityResult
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

            var samples = extractSamples(map.Sliders, options);
            if (samples.Count == 0)
            {
                return new SliderTraversalComplexityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            double score = samples.Average(s => s.Score);
            double meanTurn = samples.Average(s => s.TurnTraversal);
            double meanRepeatComp = samples.Average(s => s.RepeatComplexity);
            double meanNestedComp = samples.Average(s => s.NestedComplexity);
            double meanRepeatCount = samples.Average(s => s.RepeatCount);
            double repeatShare = samples.Count(s => s.RepeatCount > 0) / (double)samples.Count;
            double meanNestedCount = samples.Average(s => s.NestedCount);
            double meanTurnDeg = samples.Average(s => s.TotalTurnDegrees);

            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new SliderTraversalComplexityResult
            {
                Score = clean(score),
                MeanTurnTraversal = clean(meanTurn),
                MeanRepeatComplexity = clean(meanRepeatComp),
                MeanNestedComplexity = clean(meanNestedComp),
                MeanRepeatCount = clean(meanRepeatCount),
                RepeatSliderShare = clean(repeatShare),
                MeanNestedCount = clean(meanNestedCount),
                MeanTraversalTurnDegrees = clean(meanTurnDeg),
                SliderCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<SliderTraversalSample> extractSamples(
            IReadOnlyList<HitObjectFeatures> sliders,
            SliderTraversalComplexityOptions options)
        {
            var samples = new List<SliderTraversalSample>(sliders.Count);
            double reversalRadThreshold = options.ReversalAngleDegrees / RadToDeg;

            foreach (var obj in sliders.OrderBy(s => s.StartTime))
            {
                if (obj.SliderData is not { } slider)
                    continue;

                int totalSamples = Math.Max(4, slider.SpanCount * options.SamplesPerSpan);
                var pts = slider.SampleSpan(totalSamples, stacked: true);

                double totalTurnRad = 0.0;
                int reversals = 0;
                Vector2? prevDir = null;

                for (int i = 1; i < pts.Count; i++)
                {
                    Vector2 seg = pts[i] - pts[i - 1];
                    if (seg.LengthSquared <= 1e-6f)
                        continue;

                    Vector2 dir = seg.Normalized();
                    if (prevDir.HasValue)
                    {
                        double dot = Math.Clamp(Vector2.Dot(prevDir.Value, dir), -1.0, 1.0);
                        double angleRad = Math.Acos(dot);
                        totalTurnRad += angleRad;
                        if (angleRad >= reversalRadThreshold)
                            reversals++;
                    }
                    prevDir = dir;
                }

                // Ensure explicit repeat turnarounds are counted even if a slider has zero-length/sharp ends.
                int effectiveReversals = Math.Max(reversals, slider.RepeatCount);

                double turnTraversal = totalTurnRad / (totalTurnRad + (2.0 * Math.PI));
                double repeatComplexity = slider.RepeatCount / (slider.RepeatCount + 2.0);
                int nestedCount = slider.TickCount + slider.RepeatCount;
                double nestedComplexity = nestedCount / (nestedCount + 4.0);
                double reversalComplexity = effectiveReversals / (effectiveReversals + 2.0);

                double score = Math.Clamp(
                    0.35 * turnTraversal + 0.30 * repeatComplexity + 0.20 * nestedComplexity + 0.15 * reversalComplexity,
                    0.0,
                    1.0);

                samples.Add(new SliderTraversalSample(
                    obj.StartTime,
                    score,
                    turnTraversal,
                    repeatComplexity,
                    nestedComplexity,
                    slider.RepeatCount,
                    nestedCount,
                    totalTurnRad * RadToDeg));
            }

            return samples;
        }

        private static List<LocalSliderTraversalComplexityResult> buildWindows(
            List<SliderTraversalSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            SliderTraversalComplexityOptions options)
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
                return new List<LocalSliderTraversalComplexityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalSliderTraversalComplexityResult>(rawWindows.Count);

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
                    results.Add(new LocalSliderTraversalComplexityResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                results.Add(new LocalSliderTraversalComplexityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(local.Average(s => s.Score)),
                    MeanRepeatCount = clean(local.Average(s => s.RepeatCount)),
                    RepeatSliderShare = clean(local.Count(s => s.RepeatCount > 0) / (double)local.Count),
                    MeanTraversalTurnDegrees = clean(local.Average(s => s.TotalTurnDegrees)),
                    SliderCount = local.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(SliderTraversalComplexityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.SamplesPerSpan < 2)
                throw new ArgumentOutOfRangeException(nameof(options.SamplesPerSpan));
            if (!double.IsFinite(options.ReversalAngleDegrees) || options.ReversalAngleDegrees <= 0.0 || options.ReversalAngleDegrees > 180.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReversalAngleDegrees));
        }
    }
}
