#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class MovementDirectionOptions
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

        /// <summary>Number of angular histogram bins over [0, 360) degrees.</summary>
        public int DirectionBins { get; init; } = 16;

        /// <summary>Whether to include sampled slider curves in the trajectory.</summary>
        public bool IncludeSliders { get; init; } = true;

        /// <summary>Use on-screen stacked positions.</summary>
        public bool UseStackedPositions { get; init; } = true;

        /// <summary>Turn angles at or above this threshold (degrees) are treated as reversals.</summary>
        public double ReversalAngleThresholdDegrees { get; init; } = 165.0;

        /// <summary>Controls how far Bezier control points extend along entry/exit tangents.</summary>
        public double CurvatureScale { get; init; } = 0.35;
    }

    public sealed class LocalMovementDirectionResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>
        /// Normalized directional entropy (0 = single direction, 1 = uniformly distributed across all directions).
        /// </summary>
        public double Score { get; init; }

        /// <summary>Mean resultant vector length R in [0, 1] (higher = stronger net directional bias).</summary>
        public double CircularConcentration { get; init; }

        /// <summary>Resultant mean direction angle in degrees [0, 360).</summary>
        public double DominantAngleDegrees { get; init; }

        /// <summary>Share of movement distance in the single most common direction bin.</summary>
        public double DominantBinShare { get; init; }

        public double SampledDistance { get; init; }
    }

    public sealed class MovementDirectionResult
    {
        /// <summary>
        /// Global normalized directional entropy (0 = single direction, 1 = evenly distributed across all directions).
        /// </summary>
        public double Score { get; init; }

        public double CircularConcentration { get; init; }
        public double DominantAngleDegrees { get; init; }
        public double DominantBinShare { get; init; }
        public double TotalSampledDistance { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalMovementDirectionResult> Windows { get; init; }
            = Array.Empty<LocalMovementDirectionResult>();
    }

    /// <summary>
    /// Measures the angular distribution of cursor movement along smooth cubic Bezier trajectories.
    /// </summary>
    public static class MovementDirection
    {
        private const double Epsilon = 1e-9;
        private const double TwoPi = Math.PI * 2.0;
        private const double RadToDeg = 180.0 / Math.PI;

        public static IReadOnlyList<LocalMovementDirectionResult> Local(
            OsuFeatureAccess map,
            MovementDirectionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementDirectionOptions()).Windows;
        }

        public static MovementDirectionResult Global(
            OsuFeatureAccess map,
            MovementDirectionOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementDirectionOptions(), includeWindows, null);
        }

        internal static MovementDirectionResult GlobalFromTransitions(
            OsuFeatureAccess map,
            List<CursorTrajectory.SampledTransition> precomputedTransitions)
            => compute(map, new MovementDirectionOptions(), includeWindows: false, precomputedTransitions);

        public static double GlobalScore(
            OsuFeatureAccess map,
            MovementDirectionOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static MovementDirectionResult compute(
            OsuFeatureAccess map,
            MovementDirectionOptions options,
            bool includeWindows = true,
            List<CursorTrajectory.SampledTransition>? precomputedTransitions = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new MovementDirectionResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new MovementDirectionResult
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
                return new MovementDirectionResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var globalBins = new double[options.DirectionBins];
            double globalCos = 0.0;
            double globalSin = 0.0;
            double globalDist = 0.0;

            foreach (var tr in transitions)
            {
                accumulateSteps(tr.Steps, 1.0, options.DirectionBins, globalBins, ref globalCos, ref globalSin, ref globalDist);
            }

            var (score, concentration, dominantAngle, dominantShare) = summarizeDistribution(
                globalBins, globalCos, globalSin, globalDist, options.DirectionBins);

            var windows = includeWindows
                ? buildWindows(transitions, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalMovementDirectionResult>)Array.Empty<LocalMovementDirectionResult>();

            return new MovementDirectionResult
            {
                Score = clean(score),
                CircularConcentration = clean(concentration),
                DominantAngleDegrees = clean(dominantAngle),
                DominantBinShare = clean(dominantShare),
                TotalSampledDistance = clean(globalDist),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<LocalMovementDirectionResult> buildWindows(
            List<CursorTrajectory.SampledTransition> transitions,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            MovementDirectionOptions options)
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
                return new List<LocalMovementDirectionResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalMovementDirectionResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                var bins = new double[options.DirectionBins];
                double sumCos = 0.0;
                double sumSin = 0.0;
                double totalDist = 0.0;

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
                    accumulateSteps(tr.Steps, frac, options.DirectionBins, bins, ref sumCos, ref sumSin, ref totalDist);
                }

                var (score, concentration, dominantAngle, dominantShare) = summarizeDistribution(
                    bins, sumCos, sumSin, totalDist, options.DirectionBins);

                results.Add(new LocalMovementDirectionResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    CircularConcentration = clean(concentration),
                    DominantAngleDegrees = clean(dominantAngle),
                    DominantBinShare = clean(dominantShare),
                    SampledDistance = clean(totalDist)
                });
            }

            return results;
        }

        private static void accumulateSteps(
            List<Vector2> steps,
            double weightScale,
            int binCount,
            double[] bins,
            ref double sumCos,
            ref double sumSin,
            ref double totalDist)
        {
            foreach (var step in steps)
            {
                double len = step.Length;
                if (len <= 1e-6)
                    continue;

                double w = len * weightScale;
                double angle = Math.Atan2(step.Y, step.X);
                if (angle < 0.0)
                    angle += TwoPi;

                int bin = (int)Math.Floor(angle / TwoPi * binCount) % binCount;
                bins[bin] += w;
                sumCos += (step.X / len) * w;
                sumSin += (step.Y / len) * w;
                totalDist += w;
            }
        }

        private static (double Score, double Concentration, double DominantAngleDeg, double DominantBinShare)
            summarizeDistribution(
                double[] bins,
                double sumCos,
                double sumSin,
                double totalDist,
                int binCount)
        {
            if (totalDist <= Epsilon)
                return (0.0, 0.0, 0.0, 0.0);

            double entropy = 0.0;
            double maxBin = 0.0;

            for (int b = 0; b < binCount; b++)
            {
                if (bins[b] <= Epsilon)
                    continue;

                double p = bins[b] / totalDist;
                entropy -= p * Math.Log(p);
                if (bins[b] > maxBin)
                    maxBin = bins[b];
            }

            double maxEntropy = Math.Log(binCount);
            double normalizedEntropy = maxEntropy > Epsilon
                ? Math.Clamp(entropy / maxEntropy, 0.0, 1.0)
                : 0.0;

            double concentration = Math.Clamp(Math.Sqrt(sumCos * sumCos + sumSin * sumSin) / totalDist, 0.0, 1.0);
            double dominantAngle = Math.Atan2(sumSin, sumCos) * RadToDeg;
            if (dominantAngle < 0.0)
                dominantAngle += 360.0;

            double dominantShare = Math.Clamp(maxBin / totalDist, 0.0, 1.0);

            return (normalizedEntropy, concentration, dominantAngle, dominantShare);
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(MovementDirectionOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.SamplesPerTransition < 2)
                throw new ArgumentOutOfRangeException(nameof(options.SamplesPerTransition));
            if (options.DirectionBins < 4)
                throw new ArgumentOutOfRangeException(nameof(options.DirectionBins));
            if (!double.IsFinite(options.ReversalAngleThresholdDegrees) || options.ReversalAngleThresholdDegrees <= 0.0 || options.ReversalAngleThresholdDegrees > 180.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReversalAngleThresholdDegrees));
            if (!double.IsFinite(options.CurvatureScale) || options.CurvatureScale < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.CurvatureScale));
        }
    }
}
