#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class SliderPathScaleOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Reference single-span path length in circle diameters for normalization.</summary>
        public double ReferenceDiameters { get; init; } = 2.5;

        /// <summary>Reference single-span path length as a fraction of playfield diagonal (640 px).</summary>
        public double ReferencePlayfieldRatio { get; init; } = 0.25;
    }

    public sealed class LocalSliderPathScaleResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Typical slider path scale score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanPathDiameters { get; init; }
        public double MedianPathDiameters { get; init; }
        public double MeanPlayfieldRatio { get; init; }
        public int SliderCount { get; init; }
    }

    public sealed class SliderPathScaleResult
    {
        /// <summary>Global typical slider path scale score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanPathDiameters { get; init; }
        public double MedianPathDiameters { get; init; }
        public double P90PathDiameters { get; init; }
        public double MeanPlayfieldRatio { get; init; }
        public double MeanPathPixels { get; init; }
        public int SliderCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalSliderPathScaleResult> Windows { get; init; }
            = Array.Empty<LocalSliderPathScaleResult>();
    }

    /// <summary>
    /// Measures the typical geometric length of slider paths relative to playfield dimensions
    /// and circle size, independent of slider velocity, repeats, or traversal difficulty.
    /// </summary>
    public static class SliderPathScale
    {
        private const double Epsilon = 1e-9;

        // Diagonal of the standard 512x384 osu! playfield: sqrt(512^2 + 384^2) = 640 px.
        private static readonly double playfield_diagonal = Math.Sqrt(
            OsuConstants.PlayfieldSize.X * OsuConstants.PlayfieldSize.X +
            OsuConstants.PlayfieldSize.Y * OsuConstants.PlayfieldSize.Y);

        private sealed record SliderScaleSample(
            double StartTimeMs,
            double EndTimeMs,
            double PathPixels,
            double PathDiameters,
            double PlayfieldRatio,
            double CombinedScale);

        public static IReadOnlyList<LocalSliderPathScaleResult> Local(
            OsuFeatureAccess map,
            SliderPathScaleOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderPathScaleOptions()).Windows;
        }

        public static SliderPathScaleResult Global(
            OsuFeatureAccess map,
            SliderPathScaleOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SliderPathScaleOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            SliderPathScaleOptions? options = null)
            => Global(map, options).Score;

        private static SliderPathScaleResult compute(
            OsuFeatureAccess map,
            SliderPathScaleOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count == 0)
                return new SliderPathScaleResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new SliderPathScaleResult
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
                return new SliderPathScaleResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var (score, meanDiam, medianDiam, p90Diam, meanPlayfield, meanPx) = summarizeSamples(samples);
            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new SliderPathScaleResult
            {
                Score = clean(score),
                MeanPathDiameters = clean(meanDiam),
                MedianPathDiameters = clean(medianDiam),
                P90PathDiameters = clean(p90Diam),
                MeanPlayfieldRatio = clean(meanPlayfield),
                MeanPathPixels = clean(meanPx),
                SliderCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<SliderScaleSample> extractSamples(
            IReadOnlyList<HitObjectFeatures> sliders,
            SliderPathScaleOptions options)
        {
            var samples = new List<SliderScaleSample>(sliders.Count);

            foreach (var obj in sliders.OrderBy(s => s.StartTime))
            {
                if (obj.SliderData is not { } slider)
                    continue;

                double px = slider.PathDistance;
                double diam = slider.PathDistanceNormalised;
                if (!double.IsFinite(px) || !double.IsFinite(diam) || px < 0.0 || diam < 0.0)
                    continue;

                double playfieldRatio = px / playfield_diagonal;
                double diamNorm = diam / (diam + options.ReferenceDiameters);
                double playfieldNorm = playfieldRatio / (playfieldRatio + options.ReferencePlayfieldRatio);
                double combined = Math.Clamp(0.55 * diamNorm + 0.45 * playfieldNorm, 0.0, 1.0);

                samples.Add(new SliderScaleSample(
                    obj.StartTime,
                    obj.EndTime,
                    px,
                    diam,
                    playfieldRatio,
                    combined));
            }

            return samples;
        }

        private static (double Score, double MeanDiam, double MedianDiam, double P90Diam, double MeanPlayfield, double MeanPx)
            summarizeSamples(IReadOnlyList<SliderScaleSample> samples)
        {
            if (samples.Count == 0)
                return (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

            var sortedScores = samples.Select(s => s.CombinedScale).OrderBy(v => v).ToArray();
            var sortedDiam = samples.Select(s => s.PathDiameters).OrderBy(v => v).ToArray();

            double meanScore = sortedScores.Average();
            double medianScore = medianOfSorted(sortedScores);
            double score = Math.Clamp(0.50 * meanScore + 0.50 * medianScore, 0.0, 1.0);

            double meanDiam = sortedDiam.Average();
            double medianDiam = medianOfSorted(sortedDiam);
            int p90Idx = Math.Min(sortedDiam.Length - 1, (int)Math.Floor(0.9 * (sortedDiam.Length - 1)));
            double p90Diam = sortedDiam[p90Idx];

            double meanPlayfield = samples.Average(s => s.PlayfieldRatio);
            double meanPx = samples.Average(s => s.PathPixels);

            return (score, meanDiam, medianDiam, p90Diam, meanPlayfield, meanPx);
        }

        private static double medianOfSorted(double[] sorted)
        {
            if (sorted.Length == 0)
                return 0.0;

            return sorted.Length % 2 == 1
                ? sorted[sorted.Length / 2]
                : 0.5 * (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]);
        }

        private static List<LocalSliderPathScaleResult> buildWindows(
            List<SliderScaleSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            SliderPathScaleOptions options)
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
                return new List<LocalSliderPathScaleResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalSliderPathScaleResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var local = samples
                    .Where(s => s.StartTimeMs >= window.Start &&
                                (s.StartTimeMs < window.End || (isLast && s.StartTimeMs <= window.End)))
                    .ToList();

                var (score, meanDiam, medianDiam, _, meanPlayfield, _) = summarizeSamples(local);

                results.Add(new LocalSliderPathScaleResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    MeanPathDiameters = clean(meanDiam),
                    MedianPathDiameters = clean(medianDiam),
                    MeanPlayfieldRatio = clean(meanPlayfield),
                    SliderCount = local.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(SliderPathScaleOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.ReferenceDiameters) || options.ReferenceDiameters <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferenceDiameters));
            if (!double.IsFinite(options.ReferencePlayfieldRatio) || options.ReferencePlayfieldRatio <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferencePlayfieldRatio));
        }
    }
}
