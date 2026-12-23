#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class DirectionalChangeOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Number of samples along each cubic Bezier transition.</summary>
        public int SamplesPerTransition { get; init; } = 16;

        /// <summary>Whether to include sampled slider curves in the trajectory.</summary>
        public bool IncludeSliders { get; init; } = true;

        /// <summary>Use on-screen stacked positions.</summary>
        public bool UseStackedPositions { get; init; } = true;

        /// <summary>Turn angles at or above this threshold (degrees) are treated as reversals.</summary>
        public double ReversalAngleThresholdDegrees { get; init; } = 165.0;

        /// <summary>Controls how far Bezier control points extend along entry/exit tangents.</summary>
        public double CurvatureScale { get; init; } = 0.35;
    }

    public sealed class LocalDirectionalChangeResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Normalized directional change score for this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double AverageTurnAngleDegrees { get; init; }
        public double TotalTurnAngleDegrees { get; init; }
        public double TurnRateDegreesPerSecond { get; init; }
        public int TransitionCount { get; init; }
        public int ReversalCount { get; init; }
    }

    public sealed class DirectionalChangeResult
    {
        /// <summary>Global normalized directional change score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double AverageTurnAngleDegrees { get; init; }
        public double TotalTurnAngleDegrees { get; init; }
        public double TurnRateDegreesPerSecond { get; init; }
        public int TransitionCount { get; init; }
        public int ReversalCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalDirectionalChangeResult> Windows { get; init; }
            = Array.Empty<LocalDirectionalChangeResult>();
    }

    /// <summary>
    /// Measures cursor directional change along smooth cubic Bezier trajectories
    /// constrained by object radius and reversal behavior.
    /// </summary>
    public static class DirectionalChange
    {
        private const double Epsilon = 1e-9;

        public static IReadOnlyList<LocalDirectionalChangeResult> Local(
            OsuFeatureAccess map,
            DirectionalChangeOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new DirectionalChangeOptions()).Windows;
        }

        public static DirectionalChangeResult Global(
            OsuFeatureAccess map,
            DirectionalChangeOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new DirectionalChangeOptions(), null);
        }

        internal static DirectionalChangeResult GlobalFromTransitions(
            OsuFeatureAccess map,
            List<CursorTrajectory.SampledTransition> precomputedTransitions)
            => compute(map, new DirectionalChangeOptions(), precomputedTransitions);

        public static double GlobalScore(
            OsuFeatureAccess map,
            DirectionalChangeOptions? options = null)
            => Global(map, options).Score;

        private static DirectionalChangeResult compute(
            OsuFeatureAccess map,
            DirectionalChangeOptions options,
            List<CursorTrajectory.SampledTransition>? precomputedTransitions = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new DirectionalChangeResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new DirectionalChangeResult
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

            var transitions = precomputedTransitions ?? CursorTrajectory.BuildTransitions(
                CursorTrajectory.BuildNodes(gameplay, options.IncludeSliders, options.UseStackedPositions),
                map.Beatmap.Radius,
                mergedBreaks,
                options.SamplesPerTransition,
                options.ReversalAngleThresholdDegrees,
                options.CurvatureScale);

            if (transitions.Count == 0)
            {
                return new DirectionalChangeResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = buildWindows(
                transitions, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            double totalTurnDegrees = transitions.Sum(t => t.TotalTurnDegrees);
            double avgTurnDegrees = totalTurnDegrees / transitions.Count;
            int reversalCount = transitions.Count(t => t.IsReversal);

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            double activeSeconds = totalActiveMs / (1000.0 * clockRate);
            double turnRate = activeSeconds > Epsilon ? totalTurnDegrees / activeSeconds : 0.0;

            double globalScore;
            if (windows.Count > 0)
            {
                double weightSum = windows.Sum(w => w.EffectiveDurationWeightMs);
                globalScore = weightSum > Epsilon
                    ? windows.Sum(w => w.Score * w.EffectiveDurationWeightMs) / weightSum
                    : windows.Average(w => w.Score);
            }
            else
            {
                globalScore = Math.Clamp(avgTurnDegrees / 180.0, 0.0, 1.0);
            }

            return new DirectionalChangeResult
            {
                Score = clean(globalScore),
                AverageTurnAngleDegrees = clean(avgTurnDegrees),
                TotalTurnAngleDegrees = clean(totalTurnDegrees),
                TurnRateDegreesPerSecond = clean(turnRate),
                TransitionCount = transitions.Count,
                ReversalCount = reversalCount,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<LocalDirectionalChangeResult> buildWindows(
            List<CursorTrajectory.SampledTransition> transitions,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            DirectionalChangeOptions options)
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
                return new List<LocalDirectionalChangeResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalDirectionalChangeResult>(rawWindows.Count);

            transitions.Sort((a, b) => a.MinStart.CompareTo(b.MinStart));
            double maxSpan = 0.0;
            for (int k = 0; k < transitions.Count; k++)
            {
                double sp = transitions[k].MaxEnd - transitions[k].MinStart;
                if (sp > maxSpan) maxSpan = sp;
            }
            int firstIdx = 0;

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                while (firstIdx < transitions.Count && transitions[firstIdx].MinStart + maxSpan <= window.Start)
                    firstIdx++;

                double weightedTurnSum = 0.0;
                double fractionSum = 0.0;
                int reversalCount = 0;

                for (int idx = firstIdx; idx < transitions.Count; idx++)
                {
                    var tr = transitions[idx];
                    if (tr.MinStart >= window.End)
                        break;
                    if (tr.MaxEnd <= window.Start)
                        continue;

                    double trActive = tr.ActiveTimeMs;
                    if (trActive <= Epsilon)
                        continue;

                    double overlapMs = 0.0;
                    for (int p = 0; p < tr.ActiveParts.Count; p++)
                    {
                        var part = tr.ActiveParts[p];
                        for (int w = 0; w < activeWindow.Count; w++)
                        {
                            var wPart = activeWindow[w];
                            double o = Math.Min(part.End, wPart.End) - Math.Max(part.Start, wPart.Start);
                            if (o > 0.0)
                                overlapMs += o;
                        }
                    }

                    if (overlapMs <= 0.0)
                        continue;

                    double frac = overlapMs / trActive;
                    weightedTurnSum += tr.TotalTurnDegrees * frac;
                    fractionSum += frac;
                    if (tr.IsReversal && frac >= 0.5)
                        reversalCount++;
                }

                double avgTurn = fractionSum > Epsilon ? weightedTurnSum / fractionSum : 0.0;
                double activeSec = window.ActiveMs / 1000.0;
                double turnRate = activeSec > Epsilon ? weightedTurnSum / activeSec : 0.0;

                results.Add(new LocalDirectionalChangeResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(Math.Clamp(avgTurn / 180.0, 0.0, 1.0)),
                    AverageTurnAngleDegrees = clean(avgTurn),
                    TotalTurnAngleDegrees = clean(weightedTurnSum),
                    TurnRateDegreesPerSecond = clean(turnRate),
                    TransitionCount = (int)Math.Round(fractionSum),
                    ReversalCount = reversalCount
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(DirectionalChangeOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.SamplesPerTransition < 2)
                throw new ArgumentOutOfRangeException(nameof(options.SamplesPerTransition));
            if (!double.IsFinite(options.ReversalAngleThresholdDegrees) || options.ReversalAngleThresholdDegrees <= 0.0 || options.ReversalAngleThresholdDegrees > 180.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReversalAngleThresholdDegrees));
            if (!double.IsFinite(options.CurvatureScale) || options.CurvatureScale < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.CurvatureScale));
        }
    }
}
