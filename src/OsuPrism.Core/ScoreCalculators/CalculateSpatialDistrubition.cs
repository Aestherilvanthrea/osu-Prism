// Spatial Distribution score: 0 = all objects in one spot, 1 = as spread out as a uniform fill of the reference area.
// No grid, no clamping: objects outside the reference area simply increase the spread (score is capped at 1).

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public static class SpatialDistribution
    {
        // Area the score is measured against. Change these two numbers to use a bigger playfield.
        public static double ReferenceWidth = 512;
        public static double ReferenceHeight = 384;

        /// <summary>
        /// MAIN SCORE. Splits the map into sections, scores each section on its own, then averages.
        /// A map that stays in the top half and later in the bottom half scores LOW, because every section is concentrated.
        /// </summary>
        public static double Global(OsuFeatureAccess map, int window = 24, int step = 12)
        {
            var sections = Local(map, window, step);
            return sections.Count > 0 ? sections.Average() : Score(map.Gameplay);   // map shorter than one window
        }

        /// <summary>Old behaviour: all objects pooled into one calculation. Ignores WHEN objects appear.</summary>
        public static double Pooled(OsuFeatureAccess map) => Score(map.Gameplay);

        /// <summary>One score per window of N objects (step M).</summary>
        public static List<double> Local(OsuFeatureAccess map, int window = 24, int step = 12)
        {
            var scores = new List<double>();
            for (int i = 0; i + window <= map.Gameplay.Count; i += step)
                scores.Add(Score(map.Gameplay.Skip(i).Take(window).ToList()));
            return scores;
        }

        public static double Score(IReadOnlyList<HitObjectFeatures> objects)
        {
            // Weighted points: a circle is one point, a slider spreads its weight along its whole path.
            var points = new List<(Vector2 Pos, double W)>();
            foreach (var o in objects)
            {
                if (o.SliderData is { } s)
                {
                    var path = s.SampleSpan(8, stacked: true);
                    foreach (var p in path) points.Add((p, 1.0 / path.Count));
                }
                else
                    points.Add((o.StackedPosition, 1.0));
            }

            double total = points.Sum(p => p.W);
            double mx = points.Sum(p => p.Pos.X * p.W) / total;
            double my = points.Sum(p => p.Pos.Y * p.W) / total;
            double varX = points.Sum(p => (p.Pos.X - mx) * (p.Pos.X - mx) * p.W) / total;
            double varY = points.Sum(p => (p.Pos.Y - my) * (p.Pos.Y - my) * p.W) / total;

            // A perfectly uniform fill of a width W has variance W^2 / 12. Compare against that.
            double ratioX = varX / (ReferenceWidth * ReferenceWidth / 12);
            double ratioY = varY / (ReferenceHeight * ReferenceHeight / 12);

            return Math.Min(1, Math.Sqrt((ratioX + ratioY) / 2));
        }
    }
}