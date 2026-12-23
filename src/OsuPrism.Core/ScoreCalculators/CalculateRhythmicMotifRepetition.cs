#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class RhythmicMotifRepetitionOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Subdivision grid divisor per beat (12 captures 1/1, 1/2, 1/3, 1/4, 1/6, 1/12).</summary>
        public int QuantizationGridDivisor { get; init; } = 12;

        /// <summary>Minimum number of gameplay objects in a measure for it to count as a rhythmic motif.</summary>
        public int MinObjectsPerMeasure { get; init; } = 2;
    }

    public sealed class LocalRhythmicMotifRepetitionResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Share of measure motifs in this window that recur across the beatmap, from 0 to 1.</summary>
        public double Score { get; init; }

        /// <summary>Share of measure motifs in this window that recur within the window itself, from 0 to 1.</summary>
        public double LocalRecurrenceShare { get; init; }

        public int MotifCount { get; init; }
        public int UniqueMotifCount { get; init; }
    }

    public sealed class RhythmicMotifRepetitionResult
    {
        /// <summary>Global rhythmic motif repetition score (recurring measure share), from 0 to 1.</summary>
        public double Score { get; init; }

        public int MotifCount { get; init; }
        public int RecurringMotifCount { get; init; }
        public int UniqueMotifCount { get; init; }
        public double DominantMotifShare { get; init; }
        public double MeanMotifRepetitions { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalRhythmicMotifRepetitionResult> Windows { get; init; }
            = Array.Empty<LocalRhythmicMotifRepetitionResult>();
    }

    /// <summary>
    /// Measures how frequently full-measure rhythmic motifs (length = time signature numerator in beats,
    /// e.g. 4 beats for 4/4, 6 beats for 6/4) recur throughout the beatmap.
    /// </summary>
    public static class RhythmicMotifRepetition
    {
        private const double Epsilon = 1e-9;

        private sealed record MeasureMotif(
            double StartTimeMs,
            double EndTimeMs,
            string Key);

        public static IReadOnlyList<LocalRhythmicMotifRepetitionResult> Local(
            OsuFeatureAccess map,
            RhythmicMotifRepetitionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmicMotifRepetitionOptions()).Windows;
        }

        public static RhythmicMotifRepetitionResult Global(
            OsuFeatureAccess map,
            RhythmicMotifRepetitionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmicMotifRepetitionOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            RhythmicMotifRepetitionOptions? options = null)
            => Global(map, options).Score;

        private static RhythmicMotifRepetitionResult compute(
            OsuFeatureAccess map,
            RhythmicMotifRepetitionOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.MinObjectsPerMeasure)
                return new RhythmicMotifRepetitionResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new RhythmicMotifRepetitionResult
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

            var motifs = extractMeasureMotifs(map.Beatmap, gameplay, mergedBreaks, mapEnd, options);
            if (motifs.Count == 0)
            {
                return new RhythmicMotifRepetitionResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var globalCounts = countMotifs(motifs);
            int recurringCount = motifs.Count(m => globalCounts[m.Key] >= 2);
            int maxGroup = globalCounts.Values.Max();

            double globalScore = (double)recurringCount / motifs.Count;
            double dominantShare = (double)maxGroup / motifs.Count;
            double meanRepetitions = (double)motifs.Count / globalCounts.Count;

            var windows = buildWindows(
                motifs, globalCounts, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new RhythmicMotifRepetitionResult
            {
                Score = clean(globalScore),
                MotifCount = motifs.Count,
                RecurringMotifCount = recurringCount,
                UniqueMotifCount = globalCounts.Count,
                DominantMotifShare = clean(dominantShare),
                MeanMotifRepetitions = clean(meanRepetitions),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<MeasureMotif> extractMeasureMotifs(
            OsuBeatmapFeatures beatmap,
            List<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            double mapEnd,
            RhythmicMotifRepetitionOptions options)
        {
            var timingPoints = beatmap.TimingPoints
                .Where(tp => double.IsFinite(tp.BeatLength) && tp.BeatLength > 0.0)
                .OrderBy(tp => tp.Time)
                .ToList();

            if (timingPoints.Count == 0)
                return new List<MeasureMotif>();

            var motifs = new List<MeasureMotif>();
            int objCursor = 0;

            for (int tpIdx = 0; tpIdx < timingPoints.Count; tpIdx++)
            {
                var tp = timingPoints[tpIdx];
                int beatsPerMeasure = Math.Max(1, tp.TimeSignatureNumerator);
                double beatLen = tp.BeatLength;
                double measureLen = beatsPerMeasure * beatLen;
                if (measureLen <= Epsilon)
                    continue;

                double sectionEnd = tpIdx + 1 < timingPoints.Count
                    ? Math.Min(mapEnd, timingPoints[tpIdx + 1].Time)
                    : mapEnd;

                // Jump ahead if the first gameplay object in this section starts many bars after tp.Time.
                while (objCursor < gameplay.Count && gameplay[objCursor].StartTime < tp.Time - 2.0)
                    objCursor++;

                if (objCursor >= gameplay.Count)
                    break;

                double barStart = tp.Time;
                if (gameplay[objCursor].StartTime > barStart + measureLen)
                {
                    double barsToSkip = Math.Floor((gameplay[objCursor].StartTime - barStart) / measureLen);
                    barStart += barsToSkip * measureLen;
                }

                while (barStart + measureLen <= sectionEnd + 2.0 && objCursor < gameplay.Count)
                {
                    double barEnd = barStart + measureLen;

                    // Advance past objects before this bar (with 2ms tolerance for snap rounding).
                    while (objCursor < gameplay.Count && gameplay[objCursor].StartTime < barStart - 2.0)
                        objCursor++;

                    int k = objCursor;
                    var quantizedSlots = new List<int>();
                    while (k < gameplay.Count && gameplay[k].StartTime < barEnd - 2.0)
                    {
                        double offsetBeats = (gameplay[k].StartTime - barStart) / beatLen;
                        int slot = Math.Clamp(
                            (int)Math.Round(offsetBeats * options.QuantizationGridDivisor),
                            0,
                            beatsPerMeasure * options.QuantizationGridDivisor - 1);

                        if (quantizedSlots.Count == 0 || quantizedSlots[^1] != slot)
                            quantizedSlots.Add(slot);

                        k++;
                    }

                    objCursor = k;

                    if (quantizedSlots.Count >= options.MinObjectsPerMeasure &&
                        !crossesBreak(barStart, barEnd, breaks))
                    {
                        string key = $"{beatsPerMeasure}|{string.Join(',', quantizedSlots)}";
                        motifs.Add(new MeasureMotif(barStart, barEnd, key));
                    }

                    barStart += measureLen;
                }
            }

            return motifs;
        }

        private static Dictionary<string, int> countMotifs(IReadOnlyList<MeasureMotif> motifs)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var m in motifs)
            {
                counts.TryGetValue(m.Key, out int c);
                counts[m.Key] = c + 1;
            }
            return counts;
        }

        private static List<LocalRhythmicMotifRepetitionResult> buildWindows(
            List<MeasureMotif> motifs,
            Dictionary<string, int> globalCounts,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            RhythmicMotifRepetitionOptions options)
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
                return new List<LocalRhythmicMotifRepetitionResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalRhythmicMotifRepetitionResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];

                var localMotifs = motifs
                    .Where(m => m.EndTimeMs > window.Start && m.StartTimeMs < window.End)
                    .ToList();

                if (localMotifs.Count == 0)
                {
                    results.Add(new LocalRhythmicMotifRepetitionResult
                    {
                        StartTimeMs = window.Start,
                        EndTimeMs = window.End,
                        ActiveDurationMs = window.ActiveMs,
                        EffectiveDurationWeightMs = weights[i]
                    });
                    continue;
                }

                var localCounts = countMotifs(localMotifs);
                int globalRecurring = localMotifs.Count(m => globalCounts[m.Key] >= 2);
                int localRecurring = localMotifs.Count(m => localCounts[m.Key] >= 2);

                results.Add(new LocalRhythmicMotifRepetitionResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean((double)globalRecurring / localMotifs.Count),
                    LocalRecurrenceShare = clean((double)localRecurring / localMotifs.Count),
                    MotifCount = localMotifs.Count,
                    UniqueMotifCount = localCounts.Count
                });
            }

            return results;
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

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(RhythmicMotifRepetitionOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (options.QuantizationGridDivisor < 1)
                throw new ArgumentOutOfRangeException(nameof(options.QuantizationGridDivisor));
            if (options.MinObjectsPerMeasure < 1)
                throw new ArgumentOutOfRangeException(nameof(options.MinObjectsPerMeasure));
        }
    }
}
