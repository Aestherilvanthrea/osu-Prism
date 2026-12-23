#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class PatternTransitionComplexityOptions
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

        /// <summary>Step in objects between neighboring pattern units (4 = non-overlapping).</summary>
        public int PatternStep { get; init; } = 4;

        /// <summary>7D feature distance scale corresponding to 1.0 transition jump.</summary>
        public double TransitionScale { get; init; } = 0.35;

        /// <summary>Normalized transition jump threshold above which a transition is counted as abrupt.</summary>
        public double AbruptThreshold { get; init; } = 0.40;
    }

    public sealed class LocalPatternTransitionComplexityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Pattern transition complexity score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanTransitionJump { get; init; }
        public double PeakTransitionJump { get; init; }
        public int AbruptTransitionCount { get; init; }
        public int TransitionCount { get; init; }
    }

    public sealed class PatternTransitionComplexityResult
    {
        /// <summary>Global pattern transition complexity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanTransitionJump { get; init; }
        public double P90TransitionJump { get; init; }
        public double PeakTransitionJump { get; init; }
        public double SpatialTransitionJump { get; init; }
        public double RhythmicTransitionJump { get; init; }
        public double SpeedSliderTransitionJump { get; init; }
        public double AbruptTransitionShare { get; init; }
        public int TransitionCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalPatternTransitionComplexityResult> Windows { get; init; }
            = Array.Empty<LocalPatternTransitionComplexityResult>();
    }

    /// <summary>
    /// Measures how abruptly neighboring gameplay patterns change in spatial geometry,
    /// rhythmic structure, movement speed, and slider usage.
    /// </summary>
    public static class PatternTransitionComplexity
    {
        private const double Epsilon = 1e-9;

        private sealed record PatternTransitionSample(
            double MidTimeMs,
            double OverallJump,
            double SpatialJump,
            double RhythmicJump,
            double SpeedSliderJump,
            bool IsAbrupt);

        public static IReadOnlyList<LocalPatternTransitionComplexityResult> Local(
            OsuFeatureAccess map,
            PatternTransitionComplexityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternTransitionComplexityOptions()).Windows;
        }

        public static PatternTransitionComplexityResult Global(
            OsuFeatureAccess map,
            PatternTransitionComplexityOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new PatternTransitionComplexityOptions(), includeWindows, null);
        }

        internal static PatternTransitionComplexityResult GlobalFromPatterns(
            OsuFeatureAccess map,
            List<GameplayPatternExtractor.GameplayPattern> precomputedPatterns)
            => compute(map, new PatternTransitionComplexityOptions(), includeWindows: false, precomputedPatterns);

        public static double GlobalScore(
            OsuFeatureAccess map,
            PatternTransitionComplexityOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static PatternTransitionComplexityResult compute(
            OsuFeatureAccess map,
            PatternTransitionComplexityOptions options,
            bool includeWindows = true,
            List<GameplayPatternExtractor.GameplayPattern>? precomputedPatterns = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.PatternLength + options.PatternStep)
                return new PatternTransitionComplexityResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new PatternTransitionComplexityResult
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

            var transitions = buildTransitions(patterns, mergedBreaks, options);
            if (transitions.Count == 0)
            {
                return new PatternTransitionComplexityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var (score, meanJump, p90Jump, peakJump) = summarizeTransitions(transitions);
            double spatialJump = transitions.Average(t => t.SpatialJump);
            double rhythmicJump = transitions.Average(t => t.RhythmicJump);
            double speedSliderJump = transitions.Average(t => t.SpeedSliderJump);
            double abruptShare = transitions.Count(t => t.IsAbrupt) / (double)transitions.Count;

            var windows = includeWindows
                ? buildWindows(transitions, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalPatternTransitionComplexityResult>)Array.Empty<LocalPatternTransitionComplexityResult>();

            return new PatternTransitionComplexityResult
            {
                Score = clean(score),
                MeanTransitionJump = clean(meanJump),
                P90TransitionJump = clean(p90Jump),
                PeakTransitionJump = clean(peakJump),
                SpatialTransitionJump = clean(spatialJump),
                RhythmicTransitionJump = clean(rhythmicJump),
                SpeedSliderTransitionJump = clean(speedSliderJump),
                AbruptTransitionShare = clean(abruptShare),
                TransitionCount = transitions.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<PatternTransitionSample> buildTransitions(
            List<GameplayPatternExtractor.GameplayPattern> patterns,
            IReadOnlyList<(double Start, double End)> breaks,
            PatternTransitionComplexityOptions options)
        {
            var transitions = new List<PatternTransitionSample>(Math.Max(0, patterns.Count - 1));

            for (int i = 1; i < patterns.Count; i++)
            {
                var prev = patterns[i - 1];
                var curr = patterns[i];

                if (crossesBreak(prev.StartTimeMs, curr.EndTimeMs, breaks))
                    continue;

                double overall = Math.Clamp(
                    GameplayPatternExtractor.FeatureDistance(prev.Features, curr.Features) / options.TransitionScale,
                    0.0,
                    1.0);

                // Feature indices in GameplayPatternExtractor:
                // 0: dist, 1: turnAngle, 2: linearity (Spatial)
                // 3: beatInterval, 4: beatVariation (Rhythmic)
                // 5: speed, 6: sliderShare (Speed & Slider)
                double spatial = Math.Clamp(sliceDistance(prev.Features, curr.Features, 0, 3) / options.TransitionScale, 0.0, 1.0);
                double rhythmic = Math.Clamp(sliceDistance(prev.Features, curr.Features, 3, 5) / options.TransitionScale, 0.0, 1.0);
                double speedSlider = Math.Clamp(sliceDistance(prev.Features, curr.Features, 5, 7) / options.TransitionScale, 0.0, 1.0);

                double mid = 0.5 * (prev.EndTimeMs + curr.StartTimeMs);
                transitions.Add(new PatternTransitionSample(
                    mid,
                    overall,
                    spatial,
                    rhythmic,
                    speedSlider,
                    overall >= options.AbruptThreshold));
            }

            return transitions;
        }

        private static double sliceDistance(double[] a, double[] b, int start, int endExclusive)
        {
            double sumSq = 0.0;
            int count = endExclusive - start;
            for (int i = start; i < endExclusive; i++)
            {
                double d = a[i] - b[i];
                sumSq += d * d;
            }
            return count > 0 ? Math.Sqrt(sumSq / count) : 0.0;
        }

        private static (double Score, double Mean, double P90, double Peak) summarizeTransitions(
            IReadOnlyList<PatternTransitionSample> transitions)
        {
            if (transitions.Count == 0)
                return (0.0, 0.0, 0.0, 0.0);

            var sorted = transitions.Select(t => t.OverallJump).OrderBy(v => v).ToArray();
            double mean = sorted.Average();
            int p90Idx = Math.Min(sorted.Length - 1, (int)Math.Floor(0.9 * (sorted.Length - 1)));
            double p90 = sorted[p90Idx];
            double peak = sorted[^1];
            double score = Math.Clamp(0.65 * mean + 0.35 * p90, 0.0, 1.0);

            return (score, mean, p90, peak);
        }

        private static List<LocalPatternTransitionComplexityResult> buildWindows(
            List<PatternTransitionSample> transitions,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            PatternTransitionComplexityOptions options)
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
                return new List<LocalPatternTransitionComplexityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalPatternTransitionComplexityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var local = transitions
                    .Where(t => t.MidTimeMs >= window.Start &&
                                (t.MidTimeMs < window.End || (isLast && t.MidTimeMs <= window.End)))
                    .ToList();

                var (score, mean, _, peak) = summarizeTransitions(local);

                results.Add(new LocalPatternTransitionComplexityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    MeanTransitionJump = clean(mean),
                    PeakTransitionJump = clean(peak),
                    AbruptTransitionCount = local.Count(t => t.IsAbrupt),
                    TransitionCount = local.Count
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

        private static void validateOptions(PatternTransitionComplexityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.PatternLength < 2)
                throw new ArgumentOutOfRangeException(nameof(options.PatternLength));
            if (options.PatternStep < 1)
                throw new ArgumentOutOfRangeException(nameof(options.PatternStep));
            if (!double.IsFinite(options.TransitionScale) || options.TransitionScale <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.TransitionScale));
            if (!double.IsFinite(options.AbruptThreshold) || options.AbruptThreshold <= 0.0 || options.AbruptThreshold > 1.0)
                throw new ArgumentOutOfRangeException(nameof(options.AbruptThreshold));
        }
    }
}
