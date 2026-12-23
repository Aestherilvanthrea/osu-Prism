#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class RhythmIrregularityOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Tolerance in beats for considering an interval cleanly snapped to a standard subdivision.</summary>
        public double SnapToleranceBeats { get; init; } = 0.04;
    }

    public sealed class LocalRhythmIrregularityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Rhythm irregularity score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double OffGridShare { get; init; }
        public double ComplexSnapShare { get; init; }
        public double IntervalEntropy { get; init; }
        public double MeanSnapErrorBeats { get; init; }
        public int IntervalCount { get; init; }
    }

    public sealed class RhythmIrregularityResult
    {
        /// <summary>Global rhythm irregularity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double OffGridShare { get; init; }
        public double ComplexSnapShare { get; init; }
        public double IntervalEntropy { get; init; }
        public double MeanSnapErrorBeats { get; init; }
        public int IntervalCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalRhythmIrregularityResult> Windows { get; init; }
            = Array.Empty<LocalRhythmIrregularityResult>();
    }

    /// <summary>
    /// Measures how much rhythmic timing deviates from predictable rhythmic structures,
    /// combining beat-grid snap deviations, non-binary subdivisions, and interval unpredictability.
    /// </summary>
    public static class RhythmIrregularity
    {
        private const double Epsilon = 1e-9;

        private enum SnapCategory
        {
            WholeOrLong = 0, // >= 1.0 beat (snapped to 1/2)
            Half = 1,        // 0.5
            Quarter = 2,     // 0.25
            Eighth = 3,      // 0.125
            Third = 4,       // 1/3 or 2/3
            Sixth = 5,       // 1/6
            OffGrid = 6      // irregular / unsnapped
        }

        private sealed record IntervalSample(
            SnapCategory Category,
            bool IsOffGrid,
            bool IsComplexSnap,
            double BinaryGridErrorBeats,
            List<(double Start, double End)> ActiveParts)
        {
            public double ActiveTimeMs => ActiveParts.Sum(p => p.End - p.Start);
        }

        private static readonly (double Beats, SnapCategory Category, bool IsComplex)[] standard_snaps =
        {
            (0.125, SnapCategory.Eighth, false),
            (1.0 / 6.0, SnapCategory.Sixth, true),
            (0.25, SnapCategory.Quarter, false),
            (1.0 / 3.0, SnapCategory.Third, true),
            (0.5, SnapCategory.Half, false),
            (2.0 / 3.0, SnapCategory.Third, true),
            (0.75, SnapCategory.Quarter, false),
            (1.0, SnapCategory.WholeOrLong, false),
            (1.5, SnapCategory.Half, false),
            (2.0, SnapCategory.WholeOrLong, false),
            (3.0, SnapCategory.WholeOrLong, false),
            (4.0, SnapCategory.WholeOrLong, false)
        };

        public static IReadOnlyList<LocalRhythmIrregularityResult> Local(
            OsuFeatureAccess map,
            RhythmIrregularityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmIrregularityOptions()).Windows;
        }

        public static RhythmIrregularityResult Global(
            OsuFeatureAccess map,
            RhythmIrregularityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmIrregularityOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            RhythmIrregularityOptions? options = null)
            => Global(map, options).Score;

        private static RhythmIrregularityResult compute(
            OsuFeatureAccess map,
            RhythmIrregularityOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new RhythmIrregularityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new RhythmIrregularityResult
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

            var samples = buildSamples(map.Beatmap, gameplay, mergedBreaks, options.SnapToleranceBeats);
            if (samples.Count == 0)
            {
                return new RhythmIrregularityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            var (score, offGrid, complex, entropy, meanErr) = summarizeSamples(samples);

            return new RhythmIrregularityResult
            {
                Score = clean(score),
                OffGridShare = clean(offGrid),
                ComplexSnapShare = clean(complex),
                IntervalEntropy = clean(entropy),
                MeanSnapErrorBeats = clean(meanErr),
                IntervalCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<IntervalSample> buildSamples(
            OsuBeatmapFeatures beatmap,
            List<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            double snapToleranceBeats)
        {
            var samples = new List<IntervalSample>(Math.Max(0, gameplay.Count - 1));

            for (int i = 1; i < gameplay.Count; i++)
            {
                double start = gameplay[i - 1].StartTime;
                double end = gameplay[i].StartTime;
                if (end <= start + Epsilon)
                    continue;

                var activeParts = LocalDifficultyFinder.SubtractBreaks(start, end, breaks).ToList();
                double activeMs = activeParts.Sum(p => p.End - p.Start);
                if (activeMs < (end - start) - 1e-3)
                    continue;

                double beats = RhythmVariation.CalculateBeatCount(beatmap, start, end);
                if (!double.IsFinite(beats) || beats <= Epsilon)
                    continue;

                // Distance to nearest 1/4-beat binary grid (capped at 0.125 beats).
                double nearestQuarter = Math.Round(beats * 4.0) / 4.0;
                double binaryGridError = Math.Abs(beats - nearestQuarter);

                // Match against standard musical snaps (binary + ternary).
                double bestDiff = double.MaxValue;
                SnapCategory bestCat = SnapCategory.OffGrid;
                bool bestComplex = true;

                foreach (var snap in standard_snaps)
                {
                    double diff = Math.Abs(beats - snap.Beats);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestCat = snap.Category;
                        bestComplex = snap.IsComplex;
                    }
                }

                // Also allow clean integer multiples >= 4 beats (e.g. 6 or 8 beats).
                if (beats > 4.0)
                {
                    double nearestInt = Math.Round(beats);
                    double intDiff = Math.Abs(beats - nearestInt);
                    if (intDiff < bestDiff)
                    {
                        bestDiff = intDiff;
                        bestCat = SnapCategory.WholeOrLong;
                        bestComplex = false;
                    }
                }

                bool isOffGrid = bestDiff > snapToleranceBeats;
                if (isOffGrid)
                {
                    bestCat = SnapCategory.OffGrid;
                    bestComplex = true;
                }

                samples.Add(new IntervalSample(
                    bestCat,
                    isOffGrid,
                    bestComplex,
                    binaryGridError,
                    activeParts));
            }

            return samples;
        }

        private static (double Score, double OffGridShare, double ComplexShare, double Entropy, double MeanErr)
            summarizeSamples(IReadOnlyList<IntervalSample> samples)
        {
            if (samples.Count == 0)
                return (0.0, 0.0, 0.0, 0.0, 0.0);

            double offGrid = samples.Count(s => s.IsOffGrid) / (double)samples.Count;
            double complex = samples.Count(s => s.IsComplexSnap) / (double)samples.Count;
            double meanErr = samples.Average(s => s.BinaryGridErrorBeats);

            var counts = new double[7];
            foreach (var s in samples)
                counts[(int)s.Category] += 1.0;

            double entropy = normalizedEntropy(counts, samples.Count);
            double normErr = Math.Clamp(meanErr / 0.125, 0.0, 1.0);

            // Combine grid/subdivision irregularity with rhythmic unpredictability.
            double score = 0.35 * offGrid + 0.25 * complex + 0.20 * normErr + 0.20 * entropy;
            return (Math.Clamp(score, 0.0, 1.0), offGrid, complex, entropy, meanErr);
        }

        private static List<LocalRhythmIrregularityResult> buildWindows(
            List<IntervalSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            RhythmIrregularityOptions options)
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
                return new List<LocalRhythmIrregularityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalRhythmIrregularityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                double fracSum = 0.0;
                double offGridSum = 0.0;
                double complexSum = 0.0;
                double errSum = 0.0;
                var catWeights = new double[7];

                foreach (var s in samples)
                {
                    double sActive = s.ActiveTimeMs;
                    if (sActive <= Epsilon)
                        continue;

                    double overlapMs = 0.0;
                    foreach (var part in s.ActiveParts)
                    {
                        foreach (var wPart in activeWindow)
                        {
                            double o = Math.Min(part.End, wPart.End) - Math.Max(part.Start, wPart.Start);
                            if (o > 0.0)
                                overlapMs += o;
                        }
                    }

                    if (overlapMs <= 0.0)
                        continue;

                    double frac = overlapMs / sActive;
                    fracSum += frac;
                    if (s.IsOffGrid) offGridSum += frac;
                    if (s.IsComplexSnap) complexSum += frac;
                    errSum += s.BinaryGridErrorBeats * frac;
                    catWeights[(int)s.Category] += frac;
                }

                double offGrid = fracSum > Epsilon ? offGridSum / fracSum : 0.0;
                double complex = fracSum > Epsilon ? complexSum / fracSum : 0.0;
                double meanErr = fracSum > Epsilon ? errSum / fracSum : 0.0;
                double entropy = normalizedEntropy(catWeights, fracSum);
                double normErr = Math.Clamp(meanErr / 0.125, 0.0, 1.0);
                double score = fracSum > Epsilon
                    ? Math.Clamp(0.35 * offGrid + 0.25 * complex + 0.20 * normErr + 0.20 * entropy, 0.0, 1.0)
                    : 0.0;

                results.Add(new LocalRhythmIrregularityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    OffGridShare = clean(offGrid),
                    ComplexSnapShare = clean(complex),
                    IntervalEntropy = clean(entropy),
                    MeanSnapErrorBeats = clean(meanErr),
                    IntervalCount = (int)Math.Round(fracSum)
                });
            }

            return results;
        }

        private static double normalizedEntropy(double[] counts, double total)
        {
            if (total <= Epsilon)
                return 0.0;

            double entropy = 0.0;
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] <= Epsilon)
                    continue;

                double p = counts[i] / total;
                entropy -= p * Math.Log(p);
            }

            double maxEntropy = Math.Log(counts.Length);
            return maxEntropy > Epsilon ? Math.Clamp(entropy / maxEntropy, 0.0, 1.0) : 0.0;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(RhythmIrregularityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.SnapToleranceBeats) || options.SnapToleranceBeats <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.SnapToleranceBeats));
        }
    }
}
