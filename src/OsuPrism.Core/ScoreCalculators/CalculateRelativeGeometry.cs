#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class RelativeGeometryOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Number of consecutive gameplay objects per geometric configuration (minimum 3).</summary>
        public int SequenceLength { get; init; } = 3;

        /// <summary>Use on-screen stacked positions.</summary>
        public bool UseStackedPositions { get; init; } = true;

        /// <summary>
        /// When false, normalized step distances (in circle diameters) are compared alongside angles.
        /// When true, only step length ratios and angles are compared.
        /// </summary>
        public bool ScaleInvariant { get; init; } = false;

        /// <summary>Angular quantization bin width in degrees for grouping similar shapes.</summary>
        public double AngleToleranceDegrees { get; init; } = 20.0;

        /// <summary>Distance quantization bin width in circle diameters (or ratio units when ScaleInvariant).</summary>
        public double DistanceToleranceDiameters { get; init; } = 0.75;
    }

    public sealed class LocalRelativeGeometryResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Share of sequences in this window belonging to a recurring configuration, from 0 to 1.</summary>
        public double Score { get; init; }

        public int SequenceCount { get; init; }
        public int RecurringSequenceCount { get; init; }
        public int UniqueConfigurationCount { get; init; }
        public double MeanLinearity { get; init; }
    }

    public sealed class RelativeGeometryResult
    {
        /// <summary>Global recurring geometric configuration score, from 0 to 1.</summary>
        public double Score { get; init; }

        public int SequenceCount { get; init; }
        public int RecurringSequenceCount { get; init; }
        public int UniqueConfigurationCount { get; init; }
        public double DominantConfigurationShare { get; init; }
        public double MeanLinearity { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalRelativeGeometryResult> Windows { get; init; }
            = Array.Empty<LocalRelativeGeometryResult>();
    }

    /// <summary>
    /// Analyzes rotation- and translation-invariant geometric configurations formed by
    /// consecutive gameplay objects and measures how strongly configurations recur.
    /// </summary>
    public static class RelativeGeometry
    {
        private const double Epsilon = 1e-9;
        private const double RadToDeg = 180.0 / Math.PI;

        private sealed record GeometrySequence(
            double StartTimeMs,
            double EndTimeMs,
            string SignatureKey,
            double Linearity);

        public static IReadOnlyList<LocalRelativeGeometryResult> Local(
            OsuFeatureAccess map,
            RelativeGeometryOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RelativeGeometryOptions()).Windows;
        }

        public static RelativeGeometryResult Global(
            OsuFeatureAccess map,
            RelativeGeometryOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RelativeGeometryOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            RelativeGeometryOptions? options = null)
            => Global(map, options).Score;

        private static RelativeGeometryResult compute(
            OsuFeatureAccess map,
            RelativeGeometryOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.SequenceLength)
                return new RelativeGeometryResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new RelativeGeometryResult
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

            var sequences = extractSequences(gameplay, map.Beatmap.NormalisingFactor, mergedBreaks, options);
            if (sequences.Count == 0)
            {
                return new RelativeGeometryResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var globalCounts = countSignatures(sequences);
            int recurringCount = sequences.Count(s => globalCounts[s.SignatureKey] >= 2);
            int maxGroupSize = globalCounts.Values.Max();

            double globalScore = (double)recurringCount / sequences.Count;
            double dominantShare = (double)maxGroupSize / sequences.Count;
            double meanLinearity = sequences.Average(s => s.Linearity);

            var windows = buildWindows(
                sequences, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new RelativeGeometryResult
            {
                Score = clean(globalScore),
                SequenceCount = sequences.Count,
                RecurringSequenceCount = recurringCount,
                UniqueConfigurationCount = globalCounts.Count,
                DominantConfigurationShare = clean(dominantShare),
                MeanLinearity = clean(meanLinearity),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<GeometrySequence> extractSequences(
            List<HitObjectFeatures> gameplay,
            double normalisingFactor,
            IReadOnlyList<(double Start, double End)> breaks,
            RelativeGeometryOptions options)
        {
            int k = options.SequenceLength;
            var sequences = new List<GeometrySequence>(Math.Max(0, gameplay.Count - k + 1));

            // NormalisingFactor maps raw osu!pixels to radius=50 units; divide by 100 for circle diameters.
            double diameterFactor = normalisingFactor / 100.0;

            for (int i = 0; i <= gameplay.Count - k; i++)
            {
                double start = gameplay[i].StartTime;
                double end = gameplay[i + k - 1].StartTime;

                if (end <= start + Epsilon)
                    continue;

                if (crossesBreak(start, end, breaks))
                    continue;

                var positions = new Vector2[k];
                for (int j = 0; j < k; j++)
                {
                    positions[j] = options.UseStackedPositions
                        ? gameplay[i + j].StackedPosition
                        : gameplay[i + j].Position;
                }

                var vectors = new Vector2[k - 1];
                var lengths = new double[k - 1];
                double totalPathLength = 0.0;

                for (int j = 0; j < k - 1; j++)
                {
                    vectors[j] = positions[j + 1] - positions[j];
                    lengths[j] = vectors[j].Length;
                    totalPathLength += lengths[j];
                }

                double chord = (positions[k - 1] - positions[0]).Length;
                double linearity = totalPathLength > Epsilon
                    ? Math.Clamp(chord / totalPathLength, 0.0, 1.0)
                    : 1.0;

                string signature = buildSignatureKey(vectors, lengths, diameterFactor, options);
                sequences.Add(new GeometrySequence(start, end, signature, linearity));
            }

            return sequences;
        }

        private static string buildSignatureKey(
            Vector2[] vectors,
            double[] lengths,
            double diameterFactor,
            RelativeGeometryOptions options)
        {
            var parts = new List<int>(vectors.Length * 2);
            double firstLen = Math.Max(1e-3, lengths[0]);

            // Quantize distances (in circle diameters) or scale-invariant ratios.
            for (int i = 0; i < lengths.Length; i++)
            {
                double metric = options.ScaleInvariant
                    ? (i == 0 ? 1.0 : Math.Log2(Math.Max(0.125, lengths[i] / firstLen)) + 4.0)
                    : lengths[i] * diameterFactor;

                int bin = (int)Math.Round(metric / options.DistanceToleranceDiameters);
                parts.Add(bin);
            }

            // Quantize signed relative turn angles between consecutive vectors.
            for (int i = 0; i < vectors.Length - 1; i++)
            {
                double angleDeg = signedAngleDegrees(vectors[i], vectors[i + 1]);
                int angleBin = (int)Math.Round(angleDeg / options.AngleToleranceDegrees);
                // Wrap -180/+180 into the same bin.
                int halfBins = (int)Math.Round(180.0 / options.AngleToleranceDegrees);
                if (angleBin == -halfBins)
                    angleBin = halfBins;

                parts.Add(angleBin);
            }

            return string.Join(':', parts);
        }

        private static double signedAngleDegrees(Vector2 a, Vector2 b)
        {
            if (a.LengthSquared <= 1e-6f || b.LengthSquared <= 1e-6f)
                return 0.0;

            double cross = a.X * b.Y - a.Y * b.X;
            double dot = a.X * b.X + a.Y * b.Y;
            return Math.Atan2(cross, dot) * RadToDeg;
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

        private static Dictionary<string, int> countSignatures(IReadOnlyList<GeometrySequence> sequences)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var seq in sequences)
            {
                counts.TryGetValue(seq.SignatureKey, out int c);
                counts[seq.SignatureKey] = c + 1;
            }
            return counts;
        }

        private static List<LocalRelativeGeometryResult> buildWindows(
            List<GeometrySequence> sequences,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            RelativeGeometryOptions options)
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
                return new List<LocalRelativeGeometryResult>();

            double[] weights = calculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalRelativeGeometryResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var localSeqs = sequences
                    .Where(s => s.StartTimeMs >= window.Start &&
                                (s.StartTimeMs < window.End || (window.End >= mapEnd - Epsilon && s.StartTimeMs <= window.End)))
                    .ToList();

                if (localSeqs.Count == 0)
                {
                    results.Add(new LocalRelativeGeometryResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                var localCounts = countSignatures(localSeqs);
                int recurring = localSeqs.Count(s => localCounts[s.SignatureKey] >= 2);

                results.Add(new LocalRelativeGeometryResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean((double)recurring / localSeqs.Count),
                    SequenceCount = localSeqs.Count,
                    RecurringSequenceCount = recurring,
                    UniqueConfigurationCount = localCounts.Count,
                    MeanLinearity = clean(localSeqs.Average(s => s.Linearity))
                });
            }

            return results;
        }

        private static double[] calculateEffectiveWeights(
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

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(RelativeGeometryOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.SequenceLength < 3)
                throw new ArgumentOutOfRangeException(nameof(options.SequenceLength));
            if (!double.IsFinite(options.AngleToleranceDegrees) || options.AngleToleranceDegrees <= 0.0 || options.AngleToleranceDegrees > 180.0)
                throw new ArgumentOutOfRangeException(nameof(options.AngleToleranceDegrees));
            if (!double.IsFinite(options.DistanceToleranceDiameters) || options.DistanceToleranceDiameters <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.DistanceToleranceDiameters));
        }
    }
}
