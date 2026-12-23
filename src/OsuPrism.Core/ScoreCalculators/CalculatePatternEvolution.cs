#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class PatternEvolutionOptions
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

        /// <summary>Number of chronological macro sections (e.g. 4 = quarters) for global evolution.</summary>
        public int SectionCount { get; init; } = 4;

        /// <summary>Feature-centroid distance scale corresponding to 1.0 drift.</summary>
        public double DriftScale { get; init; } = 0.25;
    }

    public sealed class LocalPatternEvolutionResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Local pattern evolution score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double BaselineDrift { get; init; }
        public double LocalNoveltyShare { get; init; }
        public int PatternCount { get; init; }
    }

    public sealed class PatternEvolutionResult
    {
        /// <summary>Global pattern evolution score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double FeatureDrift { get; init; }
        public double IdentityTurnover { get; init; }
        public double NetProgression { get; init; }
        public double LateNoveltyShare { get; init; }
        public int PatternCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalPatternEvolutionResult> Windows { get; init; }
            = Array.Empty<LocalPatternEvolutionResult>();
    }

    /// <summary>
    /// Measures how gameplay pattern identities and characteristics evolve over time across
    /// macro sections of a beatmap, using the shared GameplayPatternExtractor representation.
    /// </summary>
    public static class PatternEvolution
    {
        private const double Epsilon = 1e-9;

        public static IReadOnlyList<LocalPatternEvolutionResult> Local(
            OsuFeatureAccess map,
            PatternEvolutionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternEvolutionOptions()).Windows;
        }

        public static PatternEvolutionResult Global(
            OsuFeatureAccess map,
            PatternEvolutionOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternEvolutionOptions(), includeWindows, null);
        }

        internal static PatternEvolutionResult GlobalFromPatterns(
            OsuFeatureAccess map,
            List<GameplayPatternExtractor.GameplayPattern> precomputedPatterns)
            => compute(map, new PatternEvolutionOptions(), includeWindows: false, precomputedPatterns);

        public static double GlobalScore(
            OsuFeatureAccess map,
            PatternEvolutionOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static PatternEvolutionResult compute(
            OsuFeatureAccess map,
            PatternEvolutionOptions options,
            bool includeWindows = true,
            List<GameplayPatternExtractor.GameplayPattern>? precomputedPatterns = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.PatternLength)
                return new PatternEvolutionResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new PatternEvolutionResult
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

            if (patterns.Count < options.SectionCount)
            {
                return new PatternEvolutionResult
                {
                    PatternCount = patterns.Count,
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var sections = splitIntoSections(patterns, options.SectionCount);
            var centroids = sections.Select(computeCentroid).ToList();
            var idSets = sections.Select(s => s.Select(p => p.PatternId).ToHashSet(StringComparer.Ordinal)).ToList();

            double stepDriftSum = 0.0;
            double jaccardDistSum = 0.0;
            for (int s = 1; s < sections.Count; s++)
            {
                double dist = GameplayPatternExtractor.FeatureDistance(centroids[s - 1], centroids[s]);
                stepDriftSum += Math.Clamp(dist / options.DriftScale, 0.0, 1.0);
                jaccardDistSum += jaccardDistance(idSets[s - 1], idSets[s]);
            }

            int transitions = sections.Count - 1;
            double stepDrift = stepDriftSum / transitions;
            double netDist = GameplayPatternExtractor.FeatureDistance(centroids[0], centroids[^1]);
            double netProgression = Math.Clamp(netDist / options.DriftScale, 0.0, 1.0);
            double featureDrift = Math.Clamp(0.60 * stepDrift + 0.40 * netProgression, 0.0, 1.0);

            int half = patterns.Count / 2;
            var firstHalfIds = patterns.Take(half).Select(p => p.PatternId).ToHashSet(StringComparer.Ordinal);
            var secondHalf = patterns.Skip(half).ToList();
            double lateNovelty = secondHalf.Count > 0
                ? secondHalf.Count(p => !firstHalfIds.Contains(p.PatternId)) / (double)secondHalf.Count
                : 0.0;

            double meanJaccard = jaccardDistSum / transitions;
            double identityTurnover = Math.Clamp(0.60 * meanJaccard + 0.40 * lateNovelty, 0.0, 1.0);

            double score = Math.Clamp(0.50 * featureDrift + 0.50 * identityTurnover, 0.0, 1.0);

            var windows = includeWindows
                ? buildWindows(patterns, centroids[0], mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalPatternEvolutionResult>)Array.Empty<LocalPatternEvolutionResult>();

            return new PatternEvolutionResult
            {
                Score = clean(score),
                FeatureDrift = clean(featureDrift),
                IdentityTurnover = clean(identityTurnover),
                NetProgression = clean(netProgression),
                LateNoveltyShare = clean(lateNovelty),
                PatternCount = patterns.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<List<GameplayPatternExtractor.GameplayPattern>> splitIntoSections(
            List<GameplayPatternExtractor.GameplayPattern> patterns,
            int sectionCount)
        {
            var sections = new List<List<GameplayPatternExtractor.GameplayPattern>>(sectionCount);
            int n = patterns.Count;

            for (int s = 0; s < sectionCount; s++)
            {
                int startIdx = (int)Math.Floor((double)s * n / sectionCount);
                int endIdx = (int)Math.Floor((double)(s + 1) * n / sectionCount);
                if (endIdx <= startIdx)
                    endIdx = Math.Min(n, startIdx + 1);

                sections.Add(patterns.GetRange(startIdx, endIdx - startIdx));
            }

            return sections;
        }

        private static double[] computeCentroid(List<GameplayPatternExtractor.GameplayPattern> patterns)
        {
            int dims = patterns[0].Features.Length;
            var mean = new double[dims];
            foreach (var p in patterns)
            {
                for (int d = 0; d < dims; d++)
                    mean[d] += p.Features[d];
            }
            for (int d = 0; d < dims; d++)
                mean[d] /= patterns.Count;
            return mean;
        }

        private static double jaccardDistance(HashSet<string> a, HashSet<string> b)
        {
            if (a.Count == 0 && b.Count == 0)
                return 0.0;

            int intersection = 0;
            foreach (string id in a)
            {
                if (b.Contains(id))
                    intersection++;
            }

            int union = a.Count + b.Count - intersection;
            return union > 0 ? 1.0 - (double)intersection / union : 0.0;
        }

        private static List<LocalPatternEvolutionResult> buildWindows(
            List<GameplayPatternExtractor.GameplayPattern> patterns,
            double[] openingCentroid,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            PatternEvolutionOptions options)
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
                return new List<LocalPatternEvolutionResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalPatternEvolutionResult>(rawWindows.Count);
            var seenSoFar = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var local = patterns
                    .Where(p => p.CenterTimeMs >= window.Start &&
                                (p.CenterTimeMs < window.End || (isLast && p.CenterTimeMs <= window.End)))
                    .ToList();

                if (local.Count == 0)
                {
                    results.Add(new LocalPatternEvolutionResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                double[] localCentroid = computeCentroid(local);
                double baselineDrift = Math.Clamp(
                    GameplayPatternExtractor.FeatureDistance(openingCentroid, localCentroid) / options.DriftScale,
                    0.0,
                    1.0);

                int novelCount = 0;
                foreach (var p in local)
                {
                    if (!seenSoFar.Contains(p.PatternId))
                        novelCount++;
                }
                foreach (var p in local)
                    seenSoFar.Add(p.PatternId);

                double novelty = (double)novelCount / local.Count;
                double score = Math.Clamp(0.50 * baselineDrift + 0.50 * novelty, 0.0, 1.0);

                results.Add(new LocalPatternEvolutionResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    BaselineDrift = clean(baselineDrift),
                    LocalNoveltyShare = clean(novelty),
                    PatternCount = local.Count
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(PatternEvolutionOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.PatternLength < 2)
                throw new ArgumentOutOfRangeException(nameof(options.PatternLength));
            if (options.PatternStep < 1)
                throw new ArgumentOutOfRangeException(nameof(options.PatternStep));
            if (options.SectionCount < 2)
                throw new ArgumentOutOfRangeException(nameof(options.SectionCount));
            if (!double.IsFinite(options.DriftScale) || options.DriftScale <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.DriftScale));
        }
    }
}
