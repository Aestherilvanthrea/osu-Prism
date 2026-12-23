// Spatial Clustering: how often are objects grouped together (played close in time AND close in space)?
//
// Algorithm: DBSCAN over hit objects, where
//   * two objects can only be neighbours if they are played within MaxNeighborGapBeats of each other
//     (tempo-aware, never across a break),
//   * and their real geometries are within EpsilonMultiplier x circle diameter. A circle is a point; a slider is its
//     exact path (game polyline), restricted to the part of the path played inside the time window, repeats included,
//   * an object is "core" if at least NeighborRatio of the objects played around the same time are also close to it
//     (never fewer than MinNeighbors). This scales with objects per second automatically.
// Score = share of objects that belong to a cluster (0..1). Sliders count as ONE object.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class SpatialClusteringOptions
    {
        /// <summary>Neighbour radius = this x average circle diameter of the two objects.</summary>
        public double EpsilonMultiplier { get; init; } = 1.5;

        /// <summary>Two objects can only be neighbours if played within this many beats of each other.</summary>
        public double MaxNeighborGapBeats { get; init; } = 2.0;

        /// <summary>Share of the objects played around the same time that must also be close, for an object to be a core point.</summary>
        public double NeighborRatio { get; init; } = 0.5;

        /// <summary>Lowest number of close neighbours ever required (1 = one close neighbour is enough on a slow map).</summary>
        public int MinNeighbors { get; init; } = 1;

        /// <summary>Use on-screen (stacked) positions.</summary>
        public bool UseStackedPositions { get; init; } = true;
    }

    public sealed class SpatialClusteringResult
    {
        public double Score { get; }                              // share of objects in a cluster, 0..1
        public int ObjectCount { get; }
        public int ClusterCount { get; }
        public IReadOnlyList<int> ClusterSizes { get; }           // largest first
        public IReadOnlyList<bool> Clustered { get; }             // per object (map.Gameplay order)
        public IReadOnlyList<int> Labels { get; }                 // cluster id (1..), or -1 = noise
        public IReadOnlyList<int> TemporalNeighbours { get; }     // objects played around the same time
        public IReadOnlyList<int> SpatialNeighbours { get; }      // of those, how many are also close

        internal SpatialClusteringResult(int[] labels, int[] temporal, int[] spatial)
        {
            ObjectCount = labels.Length;
            Labels = labels;
            TemporalNeighbours = temporal;
            SpatialNeighbours = spatial;
            Clustered = labels.Select(l => l > 0).ToArray();
            ClusterSizes = labels.Where(l => l > 0).GroupBy(l => l).Select(g => g.Count()).OrderByDescending(c => c).ToArray();
            ClusterCount = ClusterSizes.Count;
            Score = labels.Length > 0 ? (double)labels.Count(l => l > 0) / labels.Length : 0;
        }
    }

    public static class SpatialClustering
    {
        private const int UNVISITED = -2;
        private const int NOISE = -1;

        // ============================================================
        // PUBLIC API  (same shape as the other scores)
        // ============================================================

        /// <summary>Main score: mean over overlapping windows of the per-object "clustered" flag.</summary>
        public static double Global(OsuFeatureAccess map, int window = 24, int step = 12, SpatialClusteringOptions? options = null)
        {
            var local = Local(map, window, step, options);
            return local.Count > 0 ? local.Average() : Pooled(map, options);
        }

        /// <summary>One score per window of N objects (step M).</summary>
        public static List<double> Local(OsuFeatureAccess map, int window = 24, int step = 12, SpatialClusteringOptions? options = null)
        {
            if (window <= 0) throw new ArgumentOutOfRangeException(nameof(window));
            if (step <= 0) throw new ArgumentOutOfRangeException(nameof(step));

            var flags = Analyze(map, options).Clustered;
            var scores = new List<double>();
            for (int i = 0; i + window <= flags.Count; i += step)
            {
                int hits = 0;
                for (int k = i; k < i + window; k++)
                    if (flags[k]) hits++;
                scores.Add((double)hits / window);
            }
            return scores;
        }

        /// <summary>Share of clustered objects over the whole map at once.</summary>
        public static double Pooled(OsuFeatureAccess map, SpatialClusteringOptions? options = null) => Analyze(map, options).Score;

        /// <summary>Full diagnostic result (per-object flags, labels, neighbour counts).</summary>
        public static SpatialClusteringResult Analyze(OsuFeatureAccess map, SpatialClusteringOptions? options = null)
        {
            options ??= new SpatialClusteringOptions();
            validate(options);

            var objects = map.Gameplay;
            int n = objects.Count;
            if (n == 0)
                return new SpatialClusteringResult(Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());

            var clock = new BeatClock(map.Beatmap.TimingPoints);
            var breaks = map.Beatmap.Breaks;

            var items = buildItems(objects, options, clock);

            // ---- 1) find temporally eligible pairs, then test their geometry ----
            var neighbours = new List<int>[n];
            var temporal = new int[n];
            for (int i = 0; i < n; i++) neighbours[i] = new List<int>();

            double maxDuration = items.Max(it => it.End - it.Start);
            double maxGateMs = options.MaxNeighborGapBeats * clock.MaxBeatLength;

            for (int i = 0; i < n; i++)
            {
                for (int j = i - 1; j >= 0; j--)
                {
                    // items are sorted by start time: once even the longest possible object ends before items[i].WinStart, stop
                    if (items[j].Start + maxDuration < items[i].WinStart - 1.0 || items[i].Start - items[j].Start - maxDuration > maxGateMs)
                        break;

                    if (!isEligible(items[j], items[i], clock, breaks, options.MaxNeighborGapBeats))
                        continue;

                    temporal[i]++;
                    temporal[j]++;

                    double eps = options.EpsilonMultiplier * (items[i].Diameter + items[j].Diameter) / 2.0;
                    if (areSpatialNeighbours(items[i], items[j], eps))
                    {
                        neighbours[i].Add(j);
                        neighbours[j].Add(i);
                    }
                }
            }

            // ---- 2) core points: enough of the objects played around the same time are also close ----
            var isCore = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (temporal[i] == 0) continue;
                int needed = Math.Max(options.MinNeighbors, (int)Math.Ceiling(options.NeighborRatio * temporal[i]));
                isCore[i] = neighbours[i].Count >= needed;
            }

            // ---- 3) DBSCAN ----
            var labels = runDbscan(neighbours, isCore);

            return new SpatialClusteringResult(labels, temporal, neighbours.Select(l => l.Count).ToArray());
        }

        // ============================================================
        // ITEMS: time interval + exact geometry per object
        // ============================================================

        private sealed class Item
        {
            public double Start, End;
            public double Diameter;
            public Vector2[] Pts = Array.Empty<Vector2>();   // circle: 1 point. slider: game polyline (one span)
            public double[] Cum = Array.Empty<double>();     // cumulative arc length at each vertex
            public double Length;
            public int Spans = 1;
            public double SpanMs;
            public double WinStart, WinEnd;                  // +- gate window around the object's time
            public float MinX, MinY, MaxX, MaxY;             // bounding box of the whole path
        }

        private static Item[] buildItems(IReadOnlyList<HitObjectFeatures> objects, SpatialClusteringOptions options, BeatClock clock)
        {
            var items = new Item[objects.Count];

            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                var it = new Item
                {
                    Start = o.StartTime,
                    End = o.EndTime,
                    Diameter = Math.Max(0.0001, o.Diameter),
                };

                if (o.SliderData is { } s)
                {
                    it.Pts = s.PathPolyline(options.UseStackedPositions).ToArray();
                    it.Spans = Math.Max(1, s.SpanCount);
                    it.SpanMs = s.SpanDuration;
                }
                else
                {
                    it.Pts = new[] { options.UseStackedPositions ? o.StackedPosition : o.Position };
                }

                it.Cum = new double[it.Pts.Length];
                for (int v = 1; v < it.Pts.Length; v++)
                    it.Cum[v] = it.Cum[v - 1] + (it.Pts[v] - it.Pts[v - 1]).Length;
                it.Length = it.Cum[^1];

                it.MinX = it.Pts.Min(p => p.X);
                it.MaxX = it.Pts.Max(p => p.X);
                it.MinY = it.Pts.Min(p => p.Y);
                it.MaxY = it.Pts.Max(p => p.Y);

                it.WinStart = clock.Before(it.Start, options.MaxNeighborGapBeats);
                it.WinEnd = clock.After(it.End, options.MaxNeighborGapBeats);
                items[i] = it;
            }

            return items;
        }

        // ============================================================
        // TIME: eligibility
        // ============================================================

        /// <summary>earlier starts first (items are sorted by start time).</summary>
        private static bool isEligible(Item earlier, Item later, BeatClock clock, IReadOnlyList<BreakInfo> breaks, double gapBeats)
        {
            double gapStart = earlier.End;
            double gapEnd = later.Start;

            if (gapEnd <= gapStart)
                return true;   // the two objects overlap in time (a slider still running)

            foreach (var b in breaks)
                if (b.EndTime > gapStart && b.StartTime < gapEnd)
                    return false;   // a break is a hard separation

            return clock.BeatsBetween(gapStart, gapEnd) <= gapBeats + 1e-9;
        }

        // ============================================================
        // SPACE: exact geometry, restricted to the time window
        // ============================================================

        private static bool areSpatialNeighbours(Item a, Item b, double eps)
        {
            // cheap reject: bounding boxes of the whole paths are already further apart than eps
            double dx = Math.Max(0, Math.Max(a.MinX, b.MinX) - Math.Min(a.MaxX, b.MaxX));
            double dy = Math.Max(0, Math.Max(a.MinY, b.MinY) - Math.Min(a.MaxY, b.MaxY));
            if (dx * dx + dy * dy > eps * eps)
                return false;

            // only the part of each path that is played near the OTHER object in time
            var portionA = portion(a, b.WinStart, b.WinEnd);
            var portionB = portion(b, a.WinStart, a.WinEnd);

            foreach (var pa in portionA)
                foreach (var pb in portionB)
                    if (minDistance(pa, pb) <= eps)
                        return true;

            return false;
        }

        /// <summary>
        /// The parts of the object's path that are played between t0 and t1. A slider moves at constant speed, so time maps
        /// to arc length directly; odd spans run backwards. Returns one sub-polyline per span that overlaps the window.
        /// </summary>
        private static List<List<Vector2>> portion(Item it, double t0, double t1)
        {
            var result = new List<List<Vector2>>();

            if (it.Pts.Length == 1 || it.Length <= 0 || it.SpanMs <= 0)
            {
                result.Add(new List<Vector2> { it.Pts[0] });
                return result;
            }

            double from = Math.Max(t0, it.Start);
            double to = Math.Min(t1, it.End);
            if (to < from)
                return result;

            for (int k = 0; k < it.Spans; k++)
            {
                double spanStart = it.Start + k * it.SpanMs;
                double spanEnd = spanStart + it.SpanMs;
                double u0 = Math.Max(from, spanStart);
                double u1 = Math.Min(to, spanEnd);
                if (u1 < u0) continue;

                double f0 = (u0 - spanStart) / it.SpanMs;
                double f1 = (u1 - spanStart) / it.SpanMs;
                if (k % 2 == 1)
                    (f0, f1) = (1 - f1, 1 - f0);   // running tail -> head

                result.Add(subPath(it, f0 * it.Length, f1 * it.Length));
            }

            return result;
        }

        private static List<Vector2> subPath(Item it, double s0, double s1)
        {
            var pts = new List<Vector2> { pointAt(it, s0) };
            for (int v = 1; v < it.Pts.Length - 1; v++)
                if (it.Cum[v] > s0 && it.Cum[v] < s1)
                    pts.Add(it.Pts[v]);   // real corners inside the portion are kept exactly
            if (s1 > s0)
                pts.Add(pointAt(it, s1));
            return pts;
        }

        private static Vector2 pointAt(Item it, double s)
        {
            if (s <= 0) return it.Pts[0];
            if (s >= it.Length) return it.Pts[^1];

            int hi = Array.BinarySearch(it.Cum, s);
            if (hi < 0) hi = ~hi;                   // first vertex at or beyond s
            if (hi == 0) return it.Pts[0];

            double segment = it.Cum[hi] - it.Cum[hi - 1];
            if (segment <= 0) return it.Pts[hi];

            float t = (float)((s - it.Cum[hi - 1]) / segment);
            return Vector2.Lerp(it.Pts[hi - 1], it.Pts[hi], t);
        }

        // ---- polyline / polyline distance ----

        private static double minDistance(List<Vector2> a, List<Vector2> b)
        {
            if (a.Count == 1 && b.Count == 1)
                return distance(a[0], b[0]);

            double best = double.PositiveInfinity;

            if (a.Count == 1)
            {
                for (int j = 0; j < b.Count - 1; j++)
                    best = Math.Min(best, pointSegment(a[0], b[j], b[j + 1]));
                return best;
            }

            if (b.Count == 1)
            {
                for (int i = 0; i < a.Count - 1; i++)
                    best = Math.Min(best, pointSegment(b[0], a[i], a[i + 1]));
                return best;
            }

            for (int i = 0; i < a.Count - 1; i++)
            {
                for (int j = 0; j < b.Count - 1; j++)
                {
                    best = Math.Min(best, segmentSegment(a[i], a[i + 1], b[j], b[j + 1]));
                    if (best <= 0) return 0;
                }
            }

            return best;
        }

        private static double distance(Vector2 a, Vector2 b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double pointSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            double abx = b.X - a.X, aby = b.Y - a.Y;
            double lengthSquared = abx * abx + aby * aby;
            if (lengthSquared <= 1e-12)
                return distance(p, a);

            double t = ((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lengthSquared;
            t = Math.Clamp(t, 0, 1);
            double cx = a.X + t * abx, cy = a.Y + t * aby;
            double dx = p.X - cx, dy = p.Y - cy;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double segmentSegment(Vector2 p1, Vector2 p2, Vector2 q1, Vector2 q2)
        {
            if (segmentsCross(p1, p2, q1, q2))
                return 0;

            return Math.Min(
                Math.Min(pointSegment(p1, q1, q2), pointSegment(p2, q1, q2)),
                Math.Min(pointSegment(q1, p1, p2), pointSegment(q2, p1, p2)));
        }

        private static bool segmentsCross(Vector2 p1, Vector2 p2, Vector2 q1, Vector2 q2)
        {
            double d1 = cross(q1, q2, p1), d2 = cross(q1, q2, p2);
            double d3 = cross(p1, p2, q1), d4 = cross(p1, p2, q2);
            return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
        }

        private static double cross(Vector2 a, Vector2 b, Vector2 c)
            => (b.X - a.X) * (double)(c.Y - a.Y) - (b.Y - a.Y) * (double)(c.X - a.X);

        // ============================================================
        // DBSCAN over the object graph
        // ============================================================

        private static int[] runDbscan(IReadOnlyList<List<int>> neighbours, bool[] isCore)
        {
            int n = neighbours.Count;
            var labels = Enumerable.Repeat(UNVISITED, n).ToArray();
            int cluster = 0;

            for (int i = 0; i < n; i++)
            {
                if (labels[i] != UNVISITED) continue;

                if (!isCore[i])
                {
                    labels[i] = NOISE;
                    continue;
                }

                cluster++;
                labels[i] = cluster;
                var stack = new Stack<int>();
                stack.Push(i);

                while (stack.Count > 0)
                {
                    int current = stack.Pop();
                    if (!isCore[current]) continue;   // border objects join the cluster but do not expand it

                    foreach (int next in neighbours[current])
                    {
                        if (labels[next] == UNVISITED || labels[next] == NOISE)
                        {
                            labels[next] = cluster;
                            stack.Push(next);
                        }
                    }
                }
            }

            return labels;
        }

        // ============================================================
        // BEAT CLOCK: converts between time and beats across tempo changes
        // ============================================================

        private sealed class BeatClock
        {
            private readonly TimingPointInfo[] points;
            public double MaxBeatLength { get; }

            public BeatClock(IReadOnlyList<TimingPointInfo> timingPoints)
            {
                points = timingPoints
                         .Where(p => p.BeatLength > 0 && !double.IsNaN(p.BeatLength) && !double.IsInfinity(p.BeatLength))
                         .OrderBy(p => p.Time)
                         .ToArray();

                if (points.Length == 0)
                    points = new[] { new TimingPointInfo(0, 500, 120, 4) };   // fallback: 120 BPM

                MaxBeatLength = points.Max(p => p.BeatLength);
            }

            public double BeatsBetween(double a, double b)
            {
                if (b <= a) return 0;

                double beats = 0;
                double cursor = a;
                int index = indexAt(a);

                while (cursor < b)
                {
                    double segmentEnd = index + 1 < points.Length ? points[index + 1].Time : double.PositiveInfinity;
                    double next = Math.Min(b, segmentEnd);

                    if (next > cursor)
                    {
                        beats += (next - cursor) / points[index].BeatLength;
                        cursor = next;
                    }

                    if (cursor < b) index++;
                }

                return beats;
            }

            /// <summary>Time that lies <paramref name="beats"/> beats after t.</summary>
            public double After(double t, double beats)
            {
                double lo = t, hi = t + beats * MaxBeatLength + 1;
                for (int i = 0; i < 40; i++)
                {
                    double mid = (lo + hi) / 2;
                    if (BeatsBetween(t, mid) < beats) lo = mid; else hi = mid;
                }
                return hi;
            }

            /// <summary>Time that lies <paramref name="beats"/> beats before t.</summary>
            public double Before(double t, double beats)
            {
                double lo = t - beats * MaxBeatLength - 1, hi = t;
                for (int i = 0; i < 40; i++)
                {
                    double mid = (lo + hi) / 2;
                    if (BeatsBetween(mid, t) >= beats) lo = mid; else hi = mid;
                }
                return lo;
            }

            private int indexAt(double time)
            {
                int index = 0;
                while (index + 1 < points.Length && points[index + 1].Time <= time)
                    index++;
                return index;
            }
        }

        // ============================================================

        private static void validate(SpatialClusteringOptions o)
        {
            if (o.EpsilonMultiplier <= 0) throw new ArgumentOutOfRangeException(nameof(o.EpsilonMultiplier));
            if (o.MaxNeighborGapBeats <= 0) throw new ArgumentOutOfRangeException(nameof(o.MaxNeighborGapBeats));
            if (o.NeighborRatio < 0 || o.NeighborRatio > 1) throw new ArgumentOutOfRangeException(nameof(o.NeighborRatio));
            if (o.MinNeighbors < 1) throw new ArgumentOutOfRangeException(nameof(o.MinNeighbors));
        }
    }
}