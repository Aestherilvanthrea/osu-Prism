#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class DirectionReversalOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Minimum turn angle in degrees to count as a directional reversal.</summary>
        public double MinReversalAngleDegrees { get; init; } = 60.0;

        /// <summary>Turn angle in degrees at which reversal strength reaches 1.0.</summary>
        public double FullReversalAngleDegrees { get; init; } = 170.0;

        /// <summary>Convex exponent (> 1) so larger angles increase the reversal score much more strongly.</summary>
        public double StrengthExponent { get; init; } = 2.0;

        /// <summary>Whether to include sampled slider curves when computing movement vectors.</summary>
        public bool IncludeSliders { get; init; } = true;

        /// <summary>Use on-screen stacked positions.</summary>
        public bool UseStackedPositions { get; init; } = true;
    }

    public sealed class LocalDirectionReversalResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Mean reversal strength across transitions in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public int ReversalCount { get; init; }
        public int TransitionCount { get; init; }
        public double ReversalShare { get; init; }
        public double ReversalsPerSecond { get; init; }
        public double AverageReversalAngleDegrees { get; init; }
    }

    public sealed class DirectionReversalResult
    {
        /// <summary>Global reversal score (0..1), overlap-weighted across active windows.</summary>
        public double Score { get; init; }

        public int ReversalCount { get; init; }
        public int TransitionCount { get; init; }
        public double ReversalShare { get; init; }
        public double ReversalsPerSecond { get; init; }
        public double AverageReversalAngleDegrees { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalDirectionReversalResult> Windows { get; init; }
            = Array.Empty<LocalDirectionReversalResult>();
    }

    /// <summary>
    /// Measures the frequency and strength of substantial directional reversals (typically 135-180 deg)
    /// while ignoring minor directional adjustments.
    /// </summary>
    public static class DirectionReversal
    {
        private const double Epsilon = 1e-9;

        private sealed record ReversalEvent(
            double TurnAngleDegrees,
            double Strength,
            bool IsReversal,
            List<(double Start, double End)> ActiveParts)
        {
            public double ActiveTimeMs { get; } = sumParts(ActiveParts);
            public double MinStart { get; } = ActiveParts.Count > 0 ? ActiveParts[0].Start : 0.0;
            public double MaxEnd { get; } = ActiveParts.Count > 0 ? ActiveParts[^1].End : 0.0;

            private static double sumParts(List<(double Start, double End)> parts)
            {
                double s = 0.0;
                for (int i = 0; i < parts.Count; i++)
                    s += parts[i].End - parts[i].Start;
                return s;
            }
        }

        public static IReadOnlyList<LocalDirectionReversalResult> Local(
            OsuFeatureAccess map,
            DirectionReversalOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new DirectionReversalOptions()).Windows;
        }

        public static DirectionReversalResult Global(
            OsuFeatureAccess map,
            DirectionReversalOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new DirectionReversalOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            DirectionReversalOptions? options = null)
            => Global(map, options).Score;

        private static DirectionReversalResult compute(
            OsuFeatureAccess map,
            DirectionReversalOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 3)
                return new DirectionReversalResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new DirectionReversalResult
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

            var nodes = buildReversalNodes(gameplay, options.IncludeSliders, options.UseStackedPositions);
            var events = buildReversalEvents(nodes, mergedBreaks, options);

            if (events.Count == 0)
            {
                return new DirectionReversalResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = buildWindows(
                events, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            int reversalCount = events.Count(e => e.IsReversal);
            double reversalShare = (double)reversalCount / events.Count;
            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            double activeSeconds = totalActiveMs / (1000.0 * clockRate);
            double reversalsPerSec = activeSeconds > Epsilon ? reversalCount / activeSeconds : 0.0;
            double avgReversalAngle = reversalCount > 0
                ? events.Where(e => e.IsReversal).Average(e => e.TurnAngleDegrees)
                : 0.0;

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
                globalScore = events.Average(e => e.Strength);
            }

            return new DirectionReversalResult
            {
                Score = clean(globalScore),
                ReversalCount = reversalCount,
                TransitionCount = events.Count,
                ReversalShare = clean(reversalShare),
                ReversalsPerSecond = clean(reversalsPerSec),
                AverageReversalAngleDegrees = clean(avgReversalAngle),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<CursorTrajectory.TrajectoryNode> buildReversalNodes(
            List<HitObjectFeatures> gameplay,
            bool includeSliders,
            bool useStackedPositions)
        {
            var nodes = new List<CursorTrajectory.TrajectoryNode>(gameplay.Count * 2);

            foreach (var obj in gameplay)
            {
                Vector2 head = useStackedPositions ? obj.StackedPosition : obj.Position;

                if (includeSliders && obj.SliderData is { } slider)
                {
                    nodes.Add(new CursorTrajectory.TrajectoryNode(head, obj.StartTime));

                    Vector2 stackOffset = useStackedPositions
                        ? obj.StackedPosition - obj.Position
                        : Vector2.Zero;
                    Vector2 singleSpanEnd = slider.SingleSpanEndPosition + stackOffset;

                    int spans = Math.Max(1, slider.SpanCount);
                    double spanDuration = slider.SpanDuration > 0
                        ? slider.SpanDuration
                        : Math.Max(0.0, obj.EndTime - obj.StartTime) / spans;

                    for (int s = 1; s <= spans; s++)
                    {
                        Vector2 pt = (s % 2 == 1) ? singleSpanEnd : head;
                        nodes.Add(new CursorTrajectory.TrajectoryNode(pt, obj.StartTime + spanDuration * s));
                    }
                    continue;
                }

                nodes.Add(new CursorTrajectory.TrajectoryNode(head, obj.StartTime));
            }

            return nodes;
        }

        private static List<ReversalEvent> buildReversalEvents(
            List<CursorTrajectory.TrajectoryNode> nodes,
            IReadOnlyList<(double Start, double End)> breaks,
            DirectionReversalOptions options)
        {
            var events = new List<ReversalEvent>(Math.Max(0, nodes.Count - 2));
            double spanDeg = Math.Max(1e-3, options.FullReversalAngleDegrees - options.MinReversalAngleDegrees);

            for (int i = 1; i < nodes.Count - 1; i++)
            {
                var prev = nodes[i - 1];
                var curr = nodes[i];
                var next = nodes[i + 1];

                double start = prev.TimeMs;
                double end = next.TimeMs;
                if (end <= start + Epsilon)
                    continue;

                var activeParts = LocalDifficultyFinder.SubtractBreaks(start, end, breaks).ToList();
                double activeMs = activeParts.Sum(p => p.End - p.Start);
                if (activeMs < (end - start) - 1e-3)
                    continue;

                Vector2 vIn = curr.Position - prev.Position;
                Vector2 vOut = next.Position - curr.Position;
                if (vIn.LengthSquared <= 1e-6f || vOut.LengthSquared <= 1e-6f)
                    continue;

                double angleDeg = CursorTrajectory.AngleDegrees(vIn.Normalized(), vOut.Normalized());
                bool isReversal = angleDeg >= options.MinReversalAngleDegrees;
                double t = isReversal
                    ? Math.Clamp((angleDeg - options.MinReversalAngleDegrees) / spanDeg, 0.0, 1.0)
                    : 0.0;
                double strength = isReversal
                    ? Math.Pow(t, options.StrengthExponent)
                    : 0.0;

                events.Add(new ReversalEvent(angleDeg, strength, isReversal, activeParts));
            }

            return events;
        }

        private static List<LocalDirectionReversalResult> buildWindows(
            List<ReversalEvent> events,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            DirectionReversalOptions options)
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
                return new List<LocalDirectionReversalResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalDirectionReversalResult>(rawWindows.Count);

            events.Sort((a, b) => a.MinStart.CompareTo(b.MinStart));
            double maxSpan = 0.0;
            for (int k = 0; k < events.Count; k++)
            {
                double sp = events[k].MaxEnd - events[k].MinStart;
                if (sp > maxSpan) maxSpan = sp;
            }
            int firstIdx = 0;

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                while (firstIdx < events.Count && events[firstIdx].MinStart + maxSpan <= window.Start)
                    firstIdx++;

                double strengthSum = 0.0;
                double fractionSum = 0.0;
                double reversalFracSum = 0.0;
                double reversalAngleSum = 0.0;

                for (int idx = firstIdx; idx < events.Count; idx++)
                {
                    var ev = events[idx];
                    if (ev.MinStart >= window.End)
                        break;
                    if (ev.MaxEnd <= window.Start)
                        continue;

                    double evActive = ev.ActiveTimeMs;
                    if (evActive <= Epsilon)
                        continue;

                    double overlapMs = 0.0;
                    for (int p = 0; p < ev.ActiveParts.Count; p++)
                    {
                        var part = ev.ActiveParts[p];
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

                    double frac = overlapMs / evActive;
                    strengthSum += ev.Strength * frac;
                    fractionSum += frac;

                    if (ev.IsReversal)
                    {
                        reversalFracSum += frac;
                        reversalAngleSum += ev.TurnAngleDegrees * frac;
                    }
                }

                double score = fractionSum > Epsilon ? strengthSum / fractionSum : 0.0;
                int transitionCount = (int)Math.Round(fractionSum);
                int reversalCount = (int)Math.Round(reversalFracSum);
                double reversalShare = fractionSum > Epsilon ? reversalFracSum / fractionSum : 0.0;
                double activeSec = window.ActiveMs / 1000.0;
                double reversalsPerSec = activeSec > Epsilon ? reversalFracSum / activeSec : 0.0;
                double avgAngle = reversalFracSum > Epsilon ? reversalAngleSum / reversalFracSum : 0.0;

                results.Add(new LocalDirectionReversalResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    ReversalCount = reversalCount,
                    TransitionCount = transitionCount,
                    ReversalShare = clean(reversalShare),
                    ReversalsPerSecond = clean(reversalsPerSec),
                    AverageReversalAngleDegrees = clean(avgAngle)
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(DirectionReversalOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.MinReversalAngleDegrees) || options.MinReversalAngleDegrees <= 0.0 || options.MinReversalAngleDegrees >= 180.0)
                throw new ArgumentOutOfRangeException(nameof(options.MinReversalAngleDegrees));
            if (!double.IsFinite(options.FullReversalAngleDegrees) || options.FullReversalAngleDegrees <= options.MinReversalAngleDegrees || options.FullReversalAngleDegrees > 180.0)
                throw new ArgumentOutOfRangeException(nameof(options.FullReversalAngleDegrees));
            if (!double.IsFinite(options.StrengthExponent) || options.StrengthExponent <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StrengthExponent));
        }
    }
}
