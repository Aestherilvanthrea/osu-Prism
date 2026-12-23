#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class MovementPathEfficiencyOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Number of samples along each cubic Bezier jump transition.</summary>
        public int SamplesPerTransition { get; init; } = 16;

        /// <summary>Whether to include slider geometry and repeats in path efficiency.</summary>
        public bool IncludeSliders { get; init; } = true;

        /// <summary>Use on-screen stacked positions.</summary>
        public bool UseStackedPositions { get; init; } = true;

        /// <summary>Turn angles at or above this threshold (degrees) are treated as reversals.</summary>
        public double ReversalAngleThresholdDegrees { get; init; } = 165.0;

        /// <summary>Controls how far Bezier control points extend along entry/exit tangents.</summary>
        public double CurvatureScale { get; init; } = 0.35;
    }

    public sealed class LocalMovementPathEfficiencyResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Directness ratio (DirectDistance / TravelDistance) in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double JumpEfficiency { get; init; }
        public double SliderEfficiency { get; init; }
        public double DirectDistance { get; init; }
        public double TravelDistance { get; init; }
        public double ExtraTravelDistance { get; init; }
    }

    public sealed class MovementPathEfficiencyResult
    {
        /// <summary>Global path efficiency (TotalDirectDistance / TotalTravelDistance), from 0 to 1.</summary>
        public double Score { get; init; }

        public double JumpEfficiency { get; init; }
        public double SliderEfficiency { get; init; }
        public double TotalDirectDistance { get; init; }
        public double TotalTravelDistance { get; init; }
        public double TotalExtraTravelDistance { get; init; }
        public double DetourRatio { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalMovementPathEfficiencyResult> Windows { get; init; }
            = Array.Empty<LocalMovementPathEfficiencyResult>();
    }

    /// <summary>
    /// Measures the relationship between direct geometric distance and estimated curved cursor travel
    /// distance across jumps and sliders (1.0 = perfectly direct, lower = more curved or indirect).
    /// </summary>
    public static class MovementPathEfficiency
    {
        private const double Epsilon = 1e-9;

        private sealed record PathSegment(
            double DirectDistance,
            double TravelDistance,
            bool IsSlider,
            List<(double Start, double End)> ActiveParts)
        {
            public double ActiveTimeMs => ActiveParts.Sum(p => p.End - p.Start);
        }

        public static IReadOnlyList<LocalMovementPathEfficiencyResult> Local(
            OsuFeatureAccess map,
            MovementPathEfficiencyOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementPathEfficiencyOptions()).Windows;
        }

        public static MovementPathEfficiencyResult Global(
            OsuFeatureAccess map,
            MovementPathEfficiencyOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementPathEfficiencyOptions(), includeWindows, null);
        }

        internal static MovementPathEfficiencyResult GlobalFromTransitions(
            OsuFeatureAccess map,
            List<CursorTrajectory.SampledTransition> precomputedTransitions)
            => compute(map, new MovementPathEfficiencyOptions(), includeWindows: false, precomputedTransitions);

        public static double GlobalScore(
            OsuFeatureAccess map,
            MovementPathEfficiencyOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static MovementPathEfficiencyResult compute(
            OsuFeatureAccess map,
            MovementPathEfficiencyOptions options,
            bool includeWindows = true,
            List<CursorTrajectory.SampledTransition>? precomputedTransitions = null)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new MovementPathEfficiencyResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new MovementPathEfficiencyResult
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

            var segments = buildPathSegments(gameplay, map.Beatmap.Radius, mergedBreaks, options, precomputedTransitions);
            if (segments.Count == 0)
            {
                return new MovementPathEfficiencyResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = includeWindows
                ? buildWindows(segments, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalMovementPathEfficiencyResult>)Array.Empty<LocalMovementPathEfficiencyResult>();

            double totalDirect = segments.Sum(s => s.DirectDistance);
            double totalTravel = segments.Sum(s => s.TravelDistance);
            double extraTravel = Math.Max(0.0, totalTravel - totalDirect);
            double score = ratio(totalDirect, totalTravel);
            double detour = totalDirect > Epsilon ? totalTravel / totalDirect : 1.0;

            double jumpDirect = segments.Where(s => !s.IsSlider).Sum(s => s.DirectDistance);
            double jumpTravel = segments.Where(s => !s.IsSlider).Sum(s => s.TravelDistance);
            double sliderDirect = segments.Where(s => s.IsSlider).Sum(s => s.DirectDistance);
            double sliderTravel = segments.Where(s => s.IsSlider).Sum(s => s.TravelDistance);

            return new MovementPathEfficiencyResult
            {
                Score = clean(score),
                JumpEfficiency = clean(ratio(jumpDirect, jumpTravel)),
                SliderEfficiency = clean(ratio(sliderDirect, sliderTravel)),
                TotalDirectDistance = clean(totalDirect),
                TotalTravelDistance = clean(totalTravel),
                TotalExtraTravelDistance = clean(extraTravel),
                DetourRatio = clean(detour),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<PathSegment> buildPathSegments(
            List<HitObjectFeatures> gameplay,
            double objectRadius,
            IReadOnlyList<(double Start, double End)> breaks,
            MovementPathEfficiencyOptions options,
            List<CursorTrajectory.SampledTransition>? precomputedTransitions = null)
        {
            var segments = new List<PathSegment>(gameplay.Count * 2);

            // 1. Curved jump trajectories from CursorTrajectory (excluding internal slider sub-segments).
            var transitions = precomputedTransitions ?? CursorTrajectory.BuildTransitions(
                CursorTrajectory.BuildNodes(gameplay, options.IncludeSliders, options.UseStackedPositions),
                objectRadius,
                breaks,
                options.SamplesPerTransition,
                options.ReversalAngleThresholdDegrees,
                options.CurvatureScale);

            foreach (var tr in transitions)
            {
                if (tr.IsSlider || tr.Steps.Count == 0)
                    continue;

                Vector2 net = Vector2.Zero;
                double travel = 0.0;
                foreach (var step in tr.Steps)
                {
                    net += step;
                    travel += step.Length;
                }

                double direct = net.Length;
                if (travel > Epsilon)
                    segments.Add(new PathSegment(direct, travel, false, tr.ActiveParts));
            }

            // 2. Slider geometry & repeats: net displacement (head -> final end) vs full path travel.
            if (options.IncludeSliders)
            {
                foreach (var obj in gameplay)
                {
                    if (!obj.IsSlider || obj.SliderData is not { } slider)
                        continue;

                    var activeParts = LocalDifficultyFinder.SubtractBreaks(obj.StartTime, obj.EndTime, breaks).ToList();
                    if (activeParts.Count == 0)
                        continue;

                    double travel = slider.TotalTravelDistance;
                    if (!double.IsFinite(travel) || travel <= Epsilon)
                        continue;

                    Vector2 head = options.UseStackedPositions ? obj.StackedPosition : obj.Position;
                    Vector2 end = options.UseStackedPositions ? obj.StackedEndPosition : obj.EndPosition;
                    double direct = Math.Min(travel, (end - head).Length);

                    segments.Add(new PathSegment(direct, travel, true, activeParts));
                }
            }

            return segments;
        }

        private static List<LocalMovementPathEfficiencyResult> buildWindows(
            List<PathSegment> segments,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            MovementPathEfficiencyOptions options)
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
                return new List<LocalMovementPathEfficiencyResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalMovementPathEfficiencyResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                double directSum = 0.0;
                double travelSum = 0.0;
                double jumpDirect = 0.0;
                double jumpTravel = 0.0;
                double sliderDirect = 0.0;
                double sliderTravel = 0.0;

                foreach (var seg in segments)
                {
                    double segActive = seg.ActiveTimeMs;
                    if (segActive <= Epsilon)
                        continue;

                    double overlapMs = 0.0;
                    foreach (var part in seg.ActiveParts)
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

                    double frac = overlapMs / segActive;
                    double d = seg.DirectDistance * frac;
                    double t = seg.TravelDistance * frac;

                    directSum += d;
                    travelSum += t;

                    if (seg.IsSlider)
                    {
                        sliderDirect += d;
                        sliderTravel += t;
                    }
                    else
                    {
                        jumpDirect += d;
                        jumpTravel += t;
                    }
                }

                results.Add(new LocalMovementPathEfficiencyResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(ratio(directSum, travelSum)),
                    JumpEfficiency = clean(ratio(jumpDirect, jumpTravel)),
                    SliderEfficiency = clean(ratio(sliderDirect, sliderTravel)),
                    DirectDistance = clean(directSum),
                    TravelDistance = clean(travelSum),
                    ExtraTravelDistance = clean(Math.Max(0.0, travelSum - directSum))
                });
            }

            return results;
        }

        private static double ratio(double direct, double travel)
            => travel > Epsilon ? Math.Clamp(direct / travel, 0.0, 1.0) : 0.0;

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(MovementPathEfficiencyOptions options)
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
