#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class MovementCurvatureOptions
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

        /// <summary>Whether to include sampled slider curves in curvature calculation.</summary>
        public bool IncludeSliders { get; init; } = true;

        /// <summary>Use on-screen stacked positions.</summary>
        public bool UseStackedPositions { get; init; } = true;

        /// <summary>Turn angles at or above this threshold (degrees) are treated as reversals.</summary>
        public double ReversalAngleThresholdDegrees { get; init; } = 165.0;

        /// <summary>Controls how far Bezier control points extend along entry/exit tangents.</summary>
        public double CurvatureScale { get; init; } = 0.35;

        /// <summary>Reference curvature (radians per circle diameter) for normalizing Score to [0, 1].</summary>
        public double ReferenceCurvaturePerDiameter { get; init; } = 0.5;
    }

    public sealed class LocalMovementCurvatureResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Normalized movement curvature score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double MeanCurvaturePerDiameter { get; init; }
        public double PeakCurvaturePerDiameter { get; init; }
        public double JumpCurvature { get; init; }
        public double SliderCurvature { get; init; }
    }

    public sealed class MovementCurvatureResult
    {
        /// <summary>Global normalized movement curvature score, from 0 to 1.</summary>
        public double Score { get; init; }

        /// <summary>Mean trajectory curvature in radians per circle diameter.</summary>
        public double MeanCurvaturePerDiameter { get; init; }

        /// <summary>Mean trajectory curvature in radians per osu!pixel.</summary>
        public double MeanCurvaturePerPixel { get; init; }

        public double PeakCurvaturePerDiameter { get; init; }
        public double JumpCurvature { get; init; }
        public double SliderCurvature { get; init; }
        public int CurvedTransitionCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalMovementCurvatureResult> Windows { get; init; }
            = Array.Empty<LocalMovementCurvatureResult>();
    }

    /// <summary>
    /// Measures how strongly estimated cubic Bezier cursor trajectories bend per unit of distance
    /// (radians per circle diameter), evaluating jumps and slider curves separately.
    /// </summary>
    public static class MovementCurvature
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedDiameterUnits = 100.0;

        private sealed record CurvatureTransition(
            double WeightedKappaSumDiam,
            double ArcLengthDiam,
            double PeakKappaDiam,
            bool IsSlider,
            List<(double Start, double End)> ActiveParts)
        {
            public double ActiveTimeMs => ActiveParts.Sum(p => p.End - p.Start);
        }

        public static IReadOnlyList<LocalMovementCurvatureResult> Local(
            OsuFeatureAccess map,
            MovementCurvatureOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementCurvatureOptions()).Windows;
        }

        public static MovementCurvatureResult Global(
            OsuFeatureAccess map,
            MovementCurvatureOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementCurvatureOptions(), includeWindows, null);
        }

        internal static MovementCurvatureResult GlobalFromTransitions(
            OsuFeatureAccess map,
            List<CursorTrajectory.SampledTransition> precomputedTransitions)
            => compute(map, new MovementCurvatureOptions(), includeWindows: false, precomputedTransitions);

        public static double GlobalScore(
            OsuFeatureAccess map,
            MovementCurvatureOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static MovementCurvatureResult compute(
            OsuFeatureAccess map,
            MovementCurvatureOptions options,
            bool includeWindows = true,
            List<CursorTrajectory.SampledTransition>? precomputedTransitions = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new MovementCurvatureResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new MovementCurvatureResult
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

            var sampled = precomputedTransitions ?? CursorTrajectory.BuildTransitions(
                CursorTrajectory.BuildNodes(gameplay, options.IncludeSliders, options.UseStackedPositions),
                map.Beatmap.Radius,
                mergedBreaks,
                options.SamplesPerTransition,
                options.ReversalAngleThresholdDegrees,
                options.CurvatureScale);

            double pxToDiameters = map.Beatmap.NormalisingFactor / NormalisedDiameterUnits;
            var transitions = evaluateCurvatures(sampled, pxToDiameters);

            if (transitions.Count == 0)
            {
                return new MovementCurvatureResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = includeWindows
                ? buildWindows(transitions, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalMovementCurvatureResult>)Array.Empty<LocalMovementCurvatureResult>();

            double totalArcDiam = transitions.Sum(t => t.ArcLengthDiam);
            double meanKappaDiam = totalArcDiam > Epsilon
                ? transitions.Sum(t => t.WeightedKappaSumDiam) / totalArcDiam
                : 0.0;
            double meanKappaPx = meanKappaDiam * pxToDiameters;
            double peakKappaDiam = transitions.Max(t => t.PeakKappaDiam);

            double jumpArc = transitions.Where(t => !t.IsSlider).Sum(t => t.ArcLengthDiam);
            double jumpKappa = jumpArc > Epsilon
                ? transitions.Where(t => !t.IsSlider).Sum(t => t.WeightedKappaSumDiam) / jumpArc
                : 0.0;

            double sliderArc = transitions.Where(t => t.IsSlider).Sum(t => t.ArcLengthDiam);
            double sliderKappa = sliderArc > Epsilon
                ? transitions.Where(t => t.IsSlider).Sum(t => t.WeightedKappaSumDiam) / sliderArc
                : 0.0;

            double globalScore = normalizeCurvature(meanKappaDiam, options.ReferenceCurvaturePerDiameter);

            return new MovementCurvatureResult
            {
                Score = clean(globalScore),
                MeanCurvaturePerDiameter = clean(meanKappaDiam),
                MeanCurvaturePerPixel = clean(meanKappaPx),
                PeakCurvaturePerDiameter = clean(peakKappaDiam),
                JumpCurvature = clean(jumpKappa),
                SliderCurvature = clean(sliderKappa),
                CurvedTransitionCount = transitions.Count(t => t.WeightedKappaSumDiam > Epsilon),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<CurvatureTransition> evaluateCurvatures(
            List<CursorTrajectory.SampledTransition> sampled,
            double pxToDiameters)
        {
            var list = new List<CurvatureTransition>(sampled.Count);

            foreach (var tr in sampled)
            {
                if (tr.Steps.Count < 2)
                {
                    double lenDiam = tr.Steps.Sum(s => s.Length) * pxToDiameters;
                    list.Add(new CurvatureTransition(0.0, lenDiam, 0.0, tr.IsSlider, tr.ActiveParts));
                    continue;
                }

                double weightedKappaSum = 0.0;
                double arcSum = 0.0;
                double peakKappa = 0.0;

                for (int i = 1; i < tr.Steps.Count; i++)
                {
                    Vector2 s0 = tr.Steps[i - 1];
                    Vector2 s1 = tr.Steps[i];
                    double l0 = s0.Length * pxToDiameters;
                    double l1 = s1.Length * pxToDiameters;
                    double ds = 0.5 * (l0 + l1);
                    if (ds <= 1e-6)
                        continue;

                    double dot = Math.Clamp(Vector2.Dot(s0.Normalized(), s1.Normalized()), -1.0, 1.0);
                    double dTheta = Math.Acos(dot); // radians
                    double kappa = dTheta / ds;

                    // Clamp extreme curvature spikes from near-zero Bézier steps.
                    kappa = Math.Min(kappa, 25.0);

                    weightedKappaSum += kappa * ds;
                    arcSum += ds;
                    if (kappa > peakKappa)
                        peakKappa = kappa;
                }

                list.Add(new CurvatureTransition(weightedKappaSum, arcSum, peakKappa, tr.IsSlider, tr.ActiveParts));
            }

            return list;
        }

        private static List<LocalMovementCurvatureResult> buildWindows(
            List<CurvatureTransition> transitions,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            MovementCurvatureOptions options)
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
                return new List<LocalMovementCurvatureResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalMovementCurvatureResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                double totalKappaArc = 0.0;
                double totalArc = 0.0;
                double jumpKappaArc = 0.0;
                double jumpArc = 0.0;
                double sliderKappaArc = 0.0;
                double sliderArc = 0.0;
                double peakKappa = 0.0;

                foreach (var tr in transitions)
                {
                    double trActive = tr.ActiveTimeMs;
                    if (trActive <= Epsilon)
                        continue;

                    double overlapMs = 0.0;
                    foreach (var part in tr.ActiveParts)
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

                    double frac = overlapMs / trActive;
                    totalKappaArc += tr.WeightedKappaSumDiam * frac;
                    totalArc += tr.ArcLengthDiam * frac;
                    if (tr.PeakKappaDiam > peakKappa)
                        peakKappa = tr.PeakKappaDiam;

                    if (tr.IsSlider)
                    {
                        sliderKappaArc += tr.WeightedKappaSumDiam * frac;
                        sliderArc += tr.ArcLengthDiam * frac;
                    }
                    else
                    {
                        jumpKappaArc += tr.WeightedKappaSumDiam * frac;
                        jumpArc += tr.ArcLengthDiam * frac;
                    }
                }

                double meanKappa = totalArc > Epsilon ? totalKappaArc / totalArc : 0.0;
                double jumpKappa = jumpArc > Epsilon ? jumpKappaArc / jumpArc : 0.0;
                double sliderKappa = sliderArc > Epsilon ? sliderKappaArc / sliderArc : 0.0;

                results.Add(new LocalMovementCurvatureResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(normalizeCurvature(meanKappa, options.ReferenceCurvaturePerDiameter)),
                    MeanCurvaturePerDiameter = clean(meanKappa),
                    PeakCurvaturePerDiameter = clean(peakKappa),
                    JumpCurvature = clean(jumpKappa),
                    SliderCurvature = clean(sliderKappa)
                });
            }

            return results;
        }

        private static double normalizeCurvature(double kappaDiam, double reference)
            => kappaDiam > Epsilon ? Math.Clamp(kappaDiam / (kappaDiam + reference), 0.0, 1.0) : 0.0;

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(MovementCurvatureOptions options)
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
            if (!double.IsFinite(options.ReferenceCurvaturePerDiameter) || options.ReferenceCurvaturePerDiameter <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferenceCurvaturePerDiameter));
        }
    }
}
