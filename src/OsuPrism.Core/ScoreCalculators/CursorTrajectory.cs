#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    /// <summary>
    /// Shared smooth cubic Bezier cursor trajectory builder used by curve-based movement calculators.
    /// </summary>
    internal static class CursorTrajectory
    {
        private const double Epsilon = 1e-9;
        private const double RadToDeg = 180.0 / Math.PI;

        internal readonly record struct TrajectoryNode(Vector2 Position, double TimeMs, bool IsSliderSegment = false);

        internal sealed record SampledTransition(
            List<Vector2> Steps,
            double TotalTurnDegrees,
            bool IsReversal,
            List<(double Start, double End)> ActiveParts,
            bool IsSlider = false)
        {
            public double ActiveTimeMs { get; } = sumActive(ActiveParts);
            public double MinStart { get; } = ActiveParts.Count > 0 ? ActiveParts[0].Start : 0.0;
            public double MaxEnd { get; } = ActiveParts.Count > 0 ? ActiveParts[^1].End : 0.0;

            private static double sumActive(List<(double Start, double End)> parts)
            {
                double s = 0.0;
                for (int i = 0; i < parts.Count; i++)
                    s += parts[i].End - parts[i].Start;
                return s;
            }
        }

        internal static List<TrajectoryNode> BuildNodes(
            List<HitObjectFeatures> gameplay,
            bool includeSliders,
            bool useStackedPositions)
        {
            var nodes = new List<TrajectoryNode>(gameplay.Count * 2);

            foreach (var obj in gameplay)
            {
                if (includeSliders && obj.SliderData is { } slider)
                {
                    var points = slider.SampleSpan(8, stacked: useStackedPositions);
                    if (points.Count >= 2)
                    {
                        double duration = Math.Max(0.0, obj.EndTime - obj.StartTime);
                        for (int i = 0; i < points.Count; i++)
                        {
                            double t = (double)i / (points.Count - 1);
                            nodes.Add(new TrajectoryNode(points[i], obj.StartTime + duration * t, i > 0));
                        }
                        continue;
                    }
                }

                Vector2 pos = useStackedPositions ? obj.StackedPosition : obj.Position;
                nodes.Add(new TrajectoryNode(pos, obj.StartTime));
            }

            return nodes;
        }

        internal static List<SampledTransition> BuildTransitions(
            List<TrajectoryNode> nodes,
            double objectRadius,
            IReadOnlyList<(double Start, double End)> breaks,
            int samplesPerTransition,
            double reversalAngleThresholdDegrees,
            double curvatureScale)
        {
            var transitions = new List<SampledTransition>(Math.Max(0, nodes.Count - 1));
            double maxTangentOffset = Math.Max(8.0, objectRadius * 1.5);

            for (int i = 0; i < nodes.Count - 1; i++)
            {
                var p0 = nodes[i];
                var p3 = nodes[i + 1];

                double start = p0.TimeMs;
                double end = p3.TimeMs;

                if (end <= start + Epsilon)
                    continue;

                var activeParts = LocalDifficultyFinder.SubtractBreaks(start, end, breaks).ToList();
                double activeMs = activeParts.Sum(p => p.End - p.Start);
                if (activeMs < (end - start) - 1e-3)
                    continue;

                Vector2 chord = p3.Position - p0.Position;
                float chordLen = chord.Length;
                if (chordLen <= 1e-4f)
                    continue;

                Vector2 chordDir = chord / chordLen;
                Vector2 dirIn = findPrevDirection(nodes, i, chordDir);
                Vector2 dirOut = findNextDirection(nodes, i + 1, chordDir);

                double entryTurnDeg = AngleDegrees(dirIn, chordDir);
                double exitTurnDeg = AngleDegrees(chordDir, dirOut);
                bool isReversal = entryTurnDeg >= reversalAngleThresholdDegrees
                                  || exitTurnDeg >= reversalAngleThresholdDegrees;

                var steps = new List<Vector2>(samplesPerTransition);
                double turnDegrees;

                if (isReversal)
                {
                    steps.Add(chord);
                    turnDegrees = Math.Max(entryTurnDeg, exitTurnDeg);
                }
                else
                {
                    Vector2 tangentStart = normalizeOrDefault(dirIn + chordDir, chordDir);
                    Vector2 tangentEnd = normalizeOrDefault(chordDir + dirOut, chordDir);

                    float handleLen = (float)Math.Min(chordLen * curvatureScale, maxTangentOffset);
                    Vector2 p1 = p0.Position + tangentStart * handleLen;
                    Vector2 p2 = p3.Position - tangentEnd * handleLen;

                    turnDegrees = sampleCubicBezier(
                        p0.Position, p1, p2, p3.Position, samplesPerTransition, steps);
                }

                if (steps.Count > 0)
                    transitions.Add(new SampledTransition(steps, turnDegrees, isReversal, activeParts, p3.IsSliderSegment));
            }

            return transitions;
        }

        internal static double AngleDegrees(Vector2 a, Vector2 b)
        {
            double dot = Math.Clamp(Vector2.Dot(a, b), -1.0, 1.0);
            return Math.Acos(dot) * RadToDeg;
        }

        internal static double[] CalculateEffectiveWeights(
            List<(double Start, double End, double ActiveMs)> windows,
            IReadOnlyList<(double Start, double End)> activeIntervals)
        {
            var weights = new double[windows.Count];
            bool overlapping = false;

            for (int i = 1; i < windows.Count; i++)
            {
                if (windows[i].Start < windows[i - 1].End - Epsilon)
                {
                    overlapping = true;
                    break;
                }
            }

            if (!overlapping)
            {
                for (int i = 0; i < windows.Count; i++)
                    weights[i] = windows[i].ActiveMs;
                return weights;
            }

            var boundaries = new SortedSet<double>();
            foreach (var w in windows)
            {
                boundaries.Add(w.Start);
                boundaries.Add(w.End);
            }
            foreach (var iv in activeIntervals)
            {
                boundaries.Add(iv.Start);
                boundaries.Add(iv.End);
            }

            var sorted = boundaries.ToArray();
            for (int b = 0; b < sorted.Length - 1; b++)
            {
                double segStart = sorted[b];
                double segEnd = sorted[b + 1];
                double segLen = segEnd - segStart;
                if (segLen <= Epsilon)
                    continue;

                double mid = (segStart + segEnd) * 0.5;
                if (!activeIntervals.Any(iv => mid >= iv.Start && mid <= iv.End))
                    continue;

                int covering = 0;
                for (int w = 0; w < windows.Count; w++)
                {
                    if (mid >= windows[w].Start && mid <= windows[w].End)
                        covering++;
                }

                if (covering == 0)
                    continue;

                double share = segLen / covering;
                for (int w = 0; w < windows.Count; w++)
                {
                    if (mid >= windows[w].Start && mid <= windows[w].End)
                        weights[w] += share;
                }
            }

            return weights;
        }

        private static double sampleCubicBezier(
            Vector2 p0,
            Vector2 p1,
            Vector2 p2,
            Vector2 p3,
            int samples,
            List<Vector2> stepsOut)
        {
            Vector2 prevPoint = p0;
            Vector2? prevDir = null;
            double totalTurn = 0.0;

            for (int s = 1; s <= samples; s++)
            {
                float t = (float)s / samples;
                Vector2 pt = evaluateCubicBezier(p0, p1, p2, p3, t);
                Vector2 step = pt - prevPoint;
                prevPoint = pt;

                if (step.LengthSquared <= 1e-8f)
                    continue;

                stepsOut.Add(step);
                Vector2 dir = step.Normalized();
                if (prevDir.HasValue)
                    totalTurn += AngleDegrees(prevDir.Value, dir);

                prevDir = dir;
            }

            return totalTurn;
        }

        private static Vector2 evaluateCubicBezier(
            Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
        {
            float u = 1f - t;
            float tt = t * t;
            float uu = u * u;
            return (uu * u) * p0
                 + (3f * uu * t) * p1
                 + (3f * u * tt) * p2
                 + (tt * t) * p3;
        }

        private static Vector2 findPrevDirection(List<TrajectoryNode> nodes, int index, Vector2 fallback)
        {
            for (int j = index - 1; j >= 0; j--)
            {
                Vector2 v = nodes[index].Position - nodes[j].Position;
                if (v.LengthSquared > 1e-6f)
                    return v.Normalized();
            }
            return fallback;
        }

        private static Vector2 findNextDirection(List<TrajectoryNode> nodes, int index, Vector2 fallback)
        {
            for (int j = index + 1; j < nodes.Count; j++)
            {
                Vector2 v = nodes[j].Position - nodes[index].Position;
                if (v.LengthSquared > 1e-6f)
                    return v.Normalized();
            }
            return fallback;
        }

        private static Vector2 normalizeOrDefault(Vector2 v, Vector2 fallback)
            => v.LengthSquared > 1e-6f ? v.Normalized() : fallback;
    }
}
