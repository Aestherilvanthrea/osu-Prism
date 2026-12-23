#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class SliderShapeComplexityOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Number of points sampled along a single slider span.</summary>
        public int SamplesPerSlider { get; init; } = 24;
    }

    public sealed class LocalSliderShapeComplexityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Average single-span slider shape complexity in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanTurnComplexity { get; init; }
        public double MeanTortuosity { get; init; }
        public double SelfIntersectionRate { get; init; }
        public int SliderCount { get; init; }
    }

    public sealed class SliderShapeComplexityResult
    {
        /// <summary>Global single-span slider shape complexity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanTurnComplexity { get; init; }
        public double MeanTortuosity { get; init; }
        public double MeanIrregularity { get; init; }
        public double SelfIntersectionRate { get; init; }
        public int TotalSelfIntersections { get; init; }
        public double MeanTotalTurnDegrees { get; init; }
        public int SliderCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalSliderShapeComplexityResult> Windows { get; init; }
            = Array.Empty<LocalSliderShapeComplexityResult>();
    }

    /// <summary>
    /// Measures the geometric complexity of single-span slider shapes (turning angles,
    /// non-linearity/tortuosity, curvature irregularity, and self-intersections),
    /// independent of repeat count or traversal speed.
    /// </summary>
    public static class SliderShapeComplexity
    {
        private const double Epsilon = 1e-9;
        private const double RadToDeg = 180.0 / Math.PI;

        private sealed record SliderShapeSample(
            double StartTimeMs,
            double Score,
            double TurnComplexity,
            double Tortuosity,
            double Irregularity,
            double TotalTurnDegrees,
            int SelfIntersections);

        public static IReadOnlyList<LocalSliderShapeComplexityResult> Local(
            OsuFeatureAccess map,
            SliderShapeComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderShapeComplexityOptions()).Windows;
        }

        public static SliderShapeComplexityResult Global(
            OsuFeatureAccess map,
            SliderShapeComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderShapeComplexityOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            SliderShapeComplexityOptions? options = null)
            => Global(map, options).Score;

        private static SliderShapeComplexityResult compute(
            OsuFeatureAccess map,
            SliderShapeComplexityOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count == 0)
                return new SliderShapeComplexityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new SliderShapeComplexityResult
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

            var samples = extractSamples(map.Sliders, options.SamplesPerSlider);
            if (samples.Count == 0)
            {
                return new SliderShapeComplexityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            double score = samples.Average(s => s.Score);
            double meanTurn = samples.Average(s => s.TurnComplexity);
            double meanTort = samples.Average(s => s.Tortuosity);
            double meanIrr = samples.Average(s => s.Irregularity);
            double meanTurnDeg = samples.Average(s => s.TotalTurnDegrees);
            int totalIntersections = samples.Sum(s => s.SelfIntersections);
            double selfIntRate = samples.Count(s => s.SelfIntersections > 0) / (double)samples.Count;

            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new SliderShapeComplexityResult
            {
                Score = clean(score),
                MeanTurnComplexity = clean(meanTurn),
                MeanTortuosity = clean(meanTort),
                MeanIrregularity = clean(meanIrr),
                SelfIntersectionRate = clean(selfIntRate),
                TotalSelfIntersections = totalIntersections,
                MeanTotalTurnDegrees = clean(meanTurnDeg),
                SliderCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<SliderShapeSample> extractSamples(
            IReadOnlyList<HitObjectFeatures> sliders,
            int sampleCount)
        {
            var samples = new List<SliderShapeSample>(sliders.Count);

            foreach (var obj in sliders.OrderBy(s => s.StartTime))
            {
                if (obj.SliderData is not { } slider)
                    continue;

                var pts = new Vector2[sampleCount];
                for (int i = 0; i < sampleCount; i++)
                {
                    double t = (double)i / (sampleCount - 1);
                    pts[i] = slider.PositionAt(t);
                }

                // 1. Turning angles & irregularity along the single span.
                var turnAngles = new List<double>(sampleCount - 2);
                double totalTurnRad = 0.0;
                Vector2? prevDir = null;

                for (int i = 1; i < sampleCount; i++)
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
                        turnAngles.Add(angleRad);
                    }
                    prevDir = dir;
                }

                double turnComplexity = totalTurnRad / (totalTurnRad + Math.PI);

                double irregularity = 0.0;
                if (turnAngles.Count >= 2)
                {
                    double meanAngle = turnAngles.Average();
                    if (meanAngle > 1e-4)
                    {
                        double variance = turnAngles.Average(a =>
                        {
                            double d = a - meanAngle;
                            return d * d;
                        });
                        double cv = Math.Sqrt(variance) / meanAngle;
                        irregularity = Math.Clamp(cv / (1.0 + cv), 0.0, 1.0);
                    }
                }

                // 2. Non-linearity / tortuosity (1 - chord / path length).
                double pathLen = slider.PathDistance;
                double chordLen = slider.SingleSpanChordLength;
                double tortuosity = pathLen > Epsilon
                    ? Math.Clamp(1.0 - chordLen / pathLen, 0.0, 1.0)
                    : 0.0;

                // 3. Self-intersections between non-adjacent segments.
                int intersections = countSelfIntersections(pts);
                double selfIntScore = intersections > 0
                    ? Math.Clamp((double)intersections / (intersections + 1.0), 0.0, 1.0)
                    : 0.0;

                double score = Math.Clamp(
                    0.35 * turnComplexity + 0.25 * tortuosity + 0.20 * irregularity + 0.20 * selfIntScore,
                    0.0,
                    1.0);

                samples.Add(new SliderShapeSample(
                    obj.StartTime,
                    score,
                    turnComplexity,
                    tortuosity,
                    irregularity,
                    totalTurnRad * RadToDeg,
                    intersections));
            }

            return samples;
        }

        private static int countSelfIntersections(Vector2[] pts)
        {
            int count = 0;
            int segCount = pts.Length - 1;

            for (int i = 0; i < segCount; i++)
            {
                Vector2 a = pts[i];
                Vector2 b = pts[i + 1];

                // Skip adjacent segments (j = i + 1) because they share an endpoint.
                for (int j = i + 2; j < segCount; j++)
                {
                    Vector2 c = pts[j];
                    Vector2 d = pts[j + 1];

                    if (segmentsProperlyIntersect(a, b, c, d))
                        count++;
                }
            }

            return count;
        }

        private static bool segmentsProperlyIntersect(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        {
            float o1 = cross2D(b - a, c - a);
            float o2 = cross2D(b - a, d - a);
            float o3 = cross2D(d - c, a - c);
            float o4 = cross2D(d - c, b - c);

            return ((o1 > 1e-4f && o2 < -1e-4f) || (o1 < -1e-4f && o2 > 1e-4f)) &&
                   ((o3 > 1e-4f && o4 < -1e-4f) || (o3 < -1e-4f && o4 > 1e-4f));
        }

        private static float cross2D(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

        private static List<LocalSliderShapeComplexityResult> buildWindows(
            List<SliderShapeSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            SliderShapeComplexityOptions options)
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
                return new List<LocalSliderShapeComplexityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalSliderShapeComplexityResult>(rawWindows.Count);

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
                    results.Add(new LocalSliderShapeComplexityResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                results.Add(new LocalSliderShapeComplexityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(local.Average(s => s.Score)),
                    MeanTurnComplexity = clean(local.Average(s => s.TurnComplexity)),
                    MeanTortuosity = clean(local.Average(s => s.Tortuosity)),
                    SelfIntersectionRate = clean(local.Count(s => s.SelfIntersections > 0) / (double)local.Count),
                    SliderCount = local.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(SliderShapeComplexityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.SamplesPerSlider < 4)
                throw new ArgumentOutOfRangeException(nameof(options.SamplesPerSlider));
        }
    }
}
