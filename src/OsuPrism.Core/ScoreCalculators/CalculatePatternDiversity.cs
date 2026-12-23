#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class PatternDiversityOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Number of consecutive gameplay objects per pattern unit.</summary>
        public int PatternLength { get; init; } = 4;

        /// <summary>Step in objects between successive pattern units.</summary>
        public int PatternStep { get; init; } = 2;
    }

    public sealed class LocalPatternDiversityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Pattern diversity score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double PatternEntropy { get; init; }
        public double FeatureDispersion { get; init; }
        public int UniquePatternCount { get; init; }
        public int PatternCount { get; init; }
    }

    public sealed class PatternDiversityResult
    {
        /// <summary>Global pattern diversity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double PatternEntropy { get; init; }
        public double FeatureDispersion { get; init; }
        public double UniquePatternRatio { get; init; }
        public int UniquePatternCount { get; init; }
        public int PatternCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalPatternDiversityResult> Windows { get; init; }
            = Array.Empty<LocalPatternDiversityResult>();
    }

    /// <summary>
    /// Measures the variety of distinct gameplay patterns within a beatmap across
    /// spatial arrangements, movement characteristics, rhythms, and slider usage.
    /// </summary>
    public static class PatternDiversity
    {
        private const double Epsilon = 1e-9;

        public static IReadOnlyList<LocalPatternDiversityResult> Local(
            OsuFeatureAccess map,
            PatternDiversityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternDiversityOptions()).Windows;
        }

        public static PatternDiversityResult Global(
            OsuFeatureAccess map,
            PatternDiversityOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternDiversityOptions(), includeWindows, null);
        }

        internal static PatternDiversityResult GlobalFromPatterns(
            OsuFeatureAccess map,
            List<GameplayPatternExtractor.GameplayPattern> precomputedPatterns)
            => compute(map, new PatternDiversityOptions(), includeWindows: false, precomputedPatterns);

        public static double GlobalScore(
            OsuFeatureAccess map,
            PatternDiversityOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static PatternDiversityResult compute(
            OsuFeatureAccess map,
            PatternDiversityOptions options,
            bool includeWindows = true,
            List<GameplayPatternExtractor.GameplayPattern>? precomputedPatterns = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.PatternLength)
                return new PatternDiversityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new PatternDiversityResult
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

            var patterns = precomputedPatterns ?? GameplayPatternExtractor.Extract(
                map.Beatmap, gameplay, mergedBreaks, options.PatternLength, options.PatternStep);

            if (patterns.Count == 0)
            {
                return new PatternDiversityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var (score, entropy, dispersion, uniqueRatio, uniqueCount) = summarizePatterns(patterns);
            var windows = includeWindows
                ? buildWindows(patterns, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalPatternDiversityResult>)Array.Empty<LocalPatternDiversityResult>();

            return new PatternDiversityResult
            {
                Score = clean(score),
                PatternEntropy = clean(entropy),
                FeatureDispersion = clean(dispersion),
                UniquePatternRatio = clean(uniqueRatio),
                UniquePatternCount = uniqueCount,
                PatternCount = patterns.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static (double Score, double Entropy, double Dispersion, double UniqueRatio, int UniqueCount)
            summarizePatterns(IReadOnlyList<GameplayPatternExtractor.GameplayPattern> patterns)
        {
            int n = patterns.Count;
            if (n == 0)
                return (0.0, 0.0, 0.0, 0.0, 0);

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var p in patterns)
            {
                counts.TryGetValue(p.PatternId, out int c);
                counts[p.PatternId] = c + 1;
            }

            int uniqueCount = counts.Count;
            double uniqueRatio = (double)uniqueCount / n;

            double entropy = 0.0;
            if (n > 1)
            {
                foreach (int c in counts.Values)
                {
                    double prob = (double)c / n;
                    entropy -= prob * Math.Log(prob);
                }
                entropy = Math.Clamp(entropy / Math.Log(n), 0.0, 1.0);
            }

            // Feature dispersion: RMS distance from centroid, normalized by typical max spread (~0.5).
            int dims = patterns[0].Features.Length;
            var mean = new double[dims];
            foreach (var p in patterns)
            {
                for (int d = 0; d < dims; d++)
                    mean[d] += p.Features[d];
            }
            for (int d = 0; d < dims; d++)
                mean[d] /= n;

            double sumDistSq = 0.0;
            foreach (var p in patterns)
            {
                double dist = GameplayPatternExtractor.FeatureDistance(p.Features, mean);
                sumDistSq += dist * dist;
            }
            double rmsDispersion = Math.Sqrt(sumDistSq / n);
            double normDispersion = Math.Clamp(rmsDispersion / 0.35, 0.0, 1.0);

            double score = Math.Clamp(0.50 * entropy + 0.30 * normDispersion + 0.20 * uniqueRatio, 0.0, 1.0);
            return (score, entropy, normDispersion, uniqueRatio, uniqueCount);
        }

        private static List<LocalPatternDiversityResult> buildWindows(
            List<GameplayPatternExtractor.GameplayPattern> patterns,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            PatternDiversityOptions options)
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
                return new List<LocalPatternDiversityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalPatternDiversityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var localPatterns = patterns
                    .Where(p => p.CenterTimeMs >= window.Start &&
                                (p.CenterTimeMs < window.End || (isLast && p.CenterTimeMs <= window.End)))
                    .ToList();

                var (score, entropy, dispersion, _, uniqueCount) = summarizePatterns(localPatterns);

                results.Add(new LocalPatternDiversityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    PatternEntropy = clean(entropy),
                    FeatureDispersion = clean(dispersion),
                    UniquePatternCount = uniqueCount,
                    PatternCount = localPatterns.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(PatternDiversityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.PatternLength < 2)
                throw new ArgumentOutOfRangeException(nameof(options.PatternLength));
            if (options.PatternStep < 1)
                throw new ArgumentOutOfRangeException(nameof(options.PatternStep));
        }
    }
}
