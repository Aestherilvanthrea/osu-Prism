#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class PatternRepetitionOptions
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

        /// <summary>Feature distance scale at which prior-pattern similarity reaches 0.</summary>
        public double SimilarityScale { get; init; } = 0.25;
    }

    public sealed class LocalPatternRepetitionResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Pattern repetition score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double RecurrenceShare { get; init; }
        public double MeanPriorSimilarity { get; init; }
        public int PatternCount { get; init; }
    }

    public sealed class PatternRepetitionResult
    {
        /// <summary>Global pattern repetition score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double RecurrenceShare { get; init; }
        public double StrongRepetitionShare { get; init; }
        public double MeanPriorSimilarity { get; init; }
        public double DominantPatternShare { get; init; }
        public double MeanRepetitionsPerType { get; init; }
        public int RecurringPatternCount { get; init; }
        public int PatternCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalPatternRepetitionResult> Windows { get; init; }
            = Array.Empty<LocalPatternRepetitionResult>();
    }

    /// <summary>
    /// Measures how frequently and strongly previously encountered gameplay patterns recur
    /// across a beatmap using the shared GameplayPatternExtractor representation.
    /// </summary>
    public static class PatternRepetition
    {
        private const double Epsilon = 1e-9;

        private sealed record EvaluatedPattern(
            double StartTimeMs,
            double EndTimeMs,
            double CenterTimeMs,
            bool SeenBefore,
            bool IsStrongRepeat,
            double PriorSimilarity);

        public static IReadOnlyList<LocalPatternRepetitionResult> Local(
            OsuFeatureAccess map,
            PatternRepetitionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternRepetitionOptions()).Windows;
        }

        public static PatternRepetitionResult Global(
            OsuFeatureAccess map,
            PatternRepetitionOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternRepetitionOptions(), includeWindows, null);
        }

        internal static PatternRepetitionResult GlobalFromPatterns(
            OsuFeatureAccess map,
            List<GameplayPatternExtractor.GameplayPattern> precomputedPatterns)
            => compute(map, new PatternRepetitionOptions(), includeWindows: false, precomputedPatterns);

        public static double GlobalScore(
            OsuFeatureAccess map,
            PatternRepetitionOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static PatternRepetitionResult compute(
            OsuFeatureAccess map,
            PatternRepetitionOptions options,
            bool includeWindows = true,
            List<GameplayPatternExtractor.GameplayPattern>? precomputedPatterns = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.PatternLength)
                return new PatternRepetitionResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new PatternRepetitionResult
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

            if (patterns.Count < 2)
            {
                return new PatternRepetitionResult
                {
                    PatternCount = patterns.Count,
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var p in patterns)
            {
                counts.TryGetValue(p.PatternId, out int c);
                counts[p.PatternId] = c + 1;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var evaluated = new List<EvaluatedPattern>(patterns.Count);

            for (int i = 0; i < patterns.Count; i++)
            {
                var curr = patterns[i];
                bool seenBefore = !seen.Add(curr.PatternId);
                bool isStrong = counts[curr.PatternId] >= 3;

                double minDist = double.MaxValue;
                bool hasPrior = false;
                for (int j = 0; j < i; j++)
                {
                    // Skip overlapping neighbor patterns so overlap doesn't artificially inflate similarity.
                    if (patterns[j].EndTimeMs > curr.StartTimeMs)
                        continue;

                    hasPrior = true;
                    double dist = GameplayPatternExtractor.FeatureDistance(curr.Features, patterns[j].Features);
                    if (dist < minDist)
                        minDist = dist;
                }

                double priorSim = hasPrior
                    ? Math.Clamp(1.0 - minDist / options.SimilarityScale, 0.0, 1.0)
                    : 0.0;

                evaluated.Add(new EvaluatedPattern(
                    curr.StartTimeMs,
                    curr.EndTimeMs,
                    curr.CenterTimeMs,
                    seenBefore,
                    isStrong,
                    priorSim));
            }

            int recurringCount = evaluated.Count(e => e.SeenBefore);
            double recurrenceShare = (double)recurringCount / evaluated.Count;
            double strongShare = evaluated.Count(e => e.IsStrongRepeat) / (double)evaluated.Count;
            double meanPriorSim = evaluated.Average(e => e.PriorSimilarity);
            double dominantShare = (double)counts.Values.Max() / evaluated.Count;
            double meanReps = (double)evaluated.Count / counts.Count;

            double score = Math.Clamp(
                0.45 * recurrenceShare + 0.40 * meanPriorSim + 0.15 * strongShare,
                0.0,
                1.0);

            var windows = includeWindows
                ? buildWindows(evaluated, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalPatternRepetitionResult>)Array.Empty<LocalPatternRepetitionResult>();

            return new PatternRepetitionResult
            {
                Score = clean(score),
                RecurrenceShare = clean(recurrenceShare),
                StrongRepetitionShare = clean(strongShare),
                MeanPriorSimilarity = clean(meanPriorSim),
                DominantPatternShare = clean(dominantShare),
                MeanRepetitionsPerType = clean(meanReps),
                RecurringPatternCount = recurringCount,
                PatternCount = evaluated.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<LocalPatternRepetitionResult> buildWindows(
            List<EvaluatedPattern> evaluated,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            PatternRepetitionOptions options)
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
                return new List<LocalPatternRepetitionResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalPatternRepetitionResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var local = evaluated
                    .Where(e => e.CenterTimeMs >= window.Start &&
                                (e.CenterTimeMs < window.End || (isLast && e.CenterTimeMs <= window.End)))
                    .ToList();

                if (local.Count == 0)
                {
                    results.Add(new LocalPatternRepetitionResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                double recShare = local.Count(e => e.SeenBefore) / (double)local.Count;
                double strongShare = local.Count(e => e.IsStrongRepeat) / (double)local.Count;
                double meanSim = local.Average(e => e.PriorSimilarity);
                double score = Math.Clamp(0.45 * recShare + 0.40 * meanSim + 0.15 * strongShare, 0.0, 1.0);

                results.Add(new LocalPatternRepetitionResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    RecurrenceShare = clean(recShare),
                    MeanPriorSimilarity = clean(meanSim),
                    PatternCount = local.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(PatternRepetitionOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.PatternLength < 2)
                throw new ArgumentOutOfRangeException(nameof(options.PatternLength));
            if (options.PatternStep < 1)
                throw new ArgumentOutOfRangeException(nameof(options.PatternStep));
            if (!double.IsFinite(options.SimilarityScale) || options.SimilarityScale <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.SimilarityScale));
        }
    }
}
