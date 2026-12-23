#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    /// <summary>
    /// Shared chronological gameplay pattern representation used by Pattern Diversity,
    /// Pattern Repetition, Pattern Evolution, and Pattern Transition Complexity.
    /// </summary>
    internal static class GameplayPatternExtractor
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedDiameterUnits = 100.0;

        internal sealed record GameplayPattern(
            double StartTimeMs,
            double EndTimeMs,
            string PatternId,
            double[] Features)
        {
            public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        }

        internal static List<GameplayPattern> Extract(
            OsuBeatmapFeatures beatmap,
            IReadOnlyList<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            int patternLength = 4,
            int patternStep = 2)
        {
            var patterns = new List<GameplayPattern>();
            if (gameplay.Count < patternLength)
                return patterns;

            double pxToDiameters = beatmap.NormalisingFactor / NormalisedDiameterUnits;
            double clockRate = Math.Max(1e-6, beatmap.ClockRate);

            for (int i = 0; i <= gameplay.Count - patternLength; i += patternStep)
            {
                double start = gameplay[i].StartTime;
                double end = gameplay[i + patternLength - 1].EndTime;
                double spanEndStart = gameplay[i + patternLength - 1].StartTime;

                if (spanEndStart <= start + Epsilon || crossesBreak(start, end, breaks))
                    continue;

                double sumDistDiam = 0.0;
                double sumTurnDeg = 0.0;
                int turnCount = 0;
                double sumBeats = 0.0;
                double sumBeatVar = 0.0;
                double sumSpeedDiamPerSec = 0.0;
                int intervalCount = 0;
                int sliderCount = gameplay[i].IsSlider ? 1 : 0;

                Vector2? prevVec = null;
                double prevBeats = 0.0;

                for (int j = 1; j < patternLength; j++)
                {
                    var prev = gameplay[i + j - 1];
                    var curr = gameplay[i + j];
                    if (curr.IsSlider)
                        sliderCount++;

                    double distDiam = prev.ExitDistanceTo(curr, stacked: true) * pxToDiameters;
                    if (!double.IsFinite(distDiam) || distDiam < 0.0)
                        distDiam = 0.0;
                    sumDistDiam += distDiam;

                    Vector2 vec = curr.StackedPosition - prev.StackedEndPosition;
                    if (prevVec.HasValue && prevVec.Value.LengthSquared > 1e-6f && vec.LengthSquared > 1e-6f)
                    {
                        sumTurnDeg += CursorTrajectory.AngleDegrees(prevVec.Value.Normalized(), vec.Normalized());
                        turnCount++;
                    }
                    if (vec.LengthSquared > 1e-6f)
                        prevVec = vec;

                    double dtMs = curr.StartTime - prev.StartTime;
                    if (dtMs > Epsilon)
                    {
                        double beats = RhythmVariation.CalculateBeatCount(beatmap, prev.StartTime, curr.StartTime);
                        if (double.IsFinite(beats) && beats > Epsilon)
                        {
                            sumBeats += beats;
                            if (intervalCount > 0)
                            {
                                double maxB = Math.Max(prevBeats, beats);
                                if (maxB > Epsilon)
                                    sumBeatVar += Math.Abs(beats - prevBeats) / maxB;
                            }
                            prevBeats = beats;
                            intervalCount++;
                        }

                        double realSec = Math.Max(0.015, dtMs / (1000.0 * clockRate));
                        sumSpeedDiamPerSec += distDiam / realSec;
                    }
                }

                int steps = patternLength - 1;
                double meanDistDiam = sumDistDiam / steps;
                double meanTurnDeg = turnCount > 0 ? sumTurnDeg / turnCount : 0.0;
                double chordDiam = (gameplay[i + patternLength - 1].StackedPosition - gameplay[i].StackedPosition).Length * pxToDiameters;
                double linearity = sumDistDiam > Epsilon ? Math.Clamp(chordDiam / sumDistDiam, 0.0, 1.0) : 1.0;
                double meanBeats = intervalCount > 0 ? sumBeats / intervalCount : 0.5;
                double meanBeatVar = intervalCount > 1 ? sumBeatVar / (intervalCount - 1) : 0.0;
                double meanSpeed = sumSpeedDiamPerSec / steps;
                double sliderShare = (double)sliderCount / patternLength;

                // Normalized 7D feature vector (all components roughly in [0, 1]).
                double[] features =
                {
                    Math.Clamp(meanDistDiam / (meanDistDiam + 3.0), 0.0, 1.0),
                    Math.Clamp(meanTurnDeg / 180.0, 0.0, 1.0),
                    linearity,
                    Math.Clamp(Math.Log(1.0 + meanBeats) / 2.0, 0.0, 1.0),
                    Math.Clamp(meanBeatVar, 0.0, 1.0),
                    Math.Clamp(meanSpeed / (meanSpeed + 12.0), 0.0, 1.0),
                    sliderShare
                };

                // Quantized identity key for grouping distinguishable pattern types.
                int distBin = (int)Math.Round(meanDistDiam / 1.0);
                int angleBin = (int)Math.Round(meanTurnDeg / 35.0);
                int linBin = (int)Math.Round(linearity / 0.25);
                int beatBin = (int)Math.Round(meanBeats * 4.0);
                int sliderBin = (int)Math.Round(sliderShare * 2.0);
                string patternId = $"{distBin}:{angleBin}:{linBin}:{beatBin}:{sliderBin}";

                patterns.Add(new GameplayPattern(start, end, patternId, features));
            }

            return patterns;
        }

        internal static double FeatureDistance(double[] a, double[] b)
        {
            double sumSq = 0.0;
            for (int i = 0; i < a.Length; i++)
            {
                double d = a[i] - b[i];
                sumSq += d * d;
            }
            return Math.Sqrt(sumSq / a.Length);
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
    }
}
