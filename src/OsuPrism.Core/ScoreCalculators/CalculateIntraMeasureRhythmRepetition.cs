#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class IntraMeasureRhythmRepetitionOptions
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

        /// <summary>Minimum number of gameplay objects in a measure for it to be evaluated.</summary>
        public int MinObjectsPerMeasure { get; init; } = 2;
    }

    public sealed class LocalIntraMeasureRhythmRepetitionResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Average pairwise beat-matching score within measures in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public int MeasureCount { get; init; }
        public double AverageUniqueBeatsPerMeasure { get; init; }
    }

    public sealed class IntraMeasureRhythmRepetitionResult
    {
        /// <summary>Global within-measure beat repetition score, from 0 to 1.</summary>
        public double Score { get; init; }

        public int MeasureCount { get; init; }
        public double AverageUniqueBeatsPerMeasure { get; init; }

        /// <summary>Share of measures where every beat has the exact same rhythm.</summary>
        public double UniformMeasureShare { get; init; }

        /// <summary>Share of measures where no two beats share the same rhythm.</summary>
        public double VariedMeasureShare { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalIntraMeasureRhythmRepetitionResult> Windows { get; init; }
            = Array.Empty<LocalIntraMeasureRhythmRepetitionResult>();
    }

    /// <summary>
    /// Compares individual beats within each musical measure (e.g., beats 1, 2, 3, 4 in 4/4,
    /// or beats 1..6 in 6/4) to measure how repetitive the rhythm is inside each bar.
    /// </summary>
    public static class IntraMeasureRhythmRepetition
    {
        private const double Epsilon = 1e-9;

        private sealed record MeasureBeatScore(
            double StartTimeMs,
            double EndTimeMs,
            double PairwiseMatchScore,
            int UniqueBeatPatterns);

        public static IReadOnlyList<LocalIntraMeasureRhythmRepetitionResult> Local(
            OsuFeatureAccess map,
            IntraMeasureRhythmRepetitionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new IntraMeasureRhythmRepetitionOptions()).Windows;
        }

        public static IntraMeasureRhythmRepetitionResult Global(
            OsuFeatureAccess map,
            IntraMeasureRhythmRepetitionOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new IntraMeasureRhythmRepetitionOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            IntraMeasureRhythmRepetitionOptions? options = null)
            => Global(map, options).Score;

        private static IntraMeasureRhythmRepetitionResult compute(
            OsuFeatureAccess map,
            IntraMeasureRhythmRepetitionOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < options.MinObjectsPerMeasure)
                return new IntraMeasureRhythmRepetitionResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new IntraMeasureRhythmRepetitionResult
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

            var measures = evaluateMeasures(map.Beatmap, gameplay, mergedBreaks, mapEnd, options);
            if (measures.Count == 0)
            {
                return new IntraMeasureRhythmRepetitionResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            double globalScore = measures.Average(m => m.PairwiseMatchScore);
            double avgUnique = measures.Average(m => m.UniqueBeatPatterns);
            double uniformShare = measures.Count(m => m.PairwiseMatchScore >= 1.0 - 1e-6) / (double)measures.Count;
            double variedShare = measures.Count(m => m.PairwiseMatchScore <= 1e-6) / (double)measures.Count;

            var windows = buildWindows(
                measures, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new IntraMeasureRhythmRepetitionResult
            {
                Score = clean(globalScore),
                MeasureCount = measures.Count,
                AverageUniqueBeatsPerMeasure = clean(avgUnique),
                UniformMeasureShare = clean(uniformShare),
                VariedMeasureShare = clean(variedShare),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<MeasureBeatScore> evaluateMeasures(
            OsuBeatmapFeatures beatmap,
            List<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            double mapEnd,
            IntraMeasureRhythmRepetitionOptions options)
        {
            var timingPoints = beatmap.TimingPoints
                .Where(tp => double.IsFinite(tp.BeatLength) && tp.BeatLength > 0.0)
                .OrderBy(tp => tp.Time)
                .ToList();

            if (timingPoints.Count == 0)
                return new List<MeasureBeatScore>();

            var results = new List<MeasureBeatScore>();
            int objCursor = 0;

            for (int tpIdx = 0; tpIdx < timingPoints.Count; tpIdx++)
            {
                var tp = timingPoints[tpIdx];
                int beatsPerMeasure = Math.Max(1, tp.TimeSignatureNumerator);
                double beatLen = tp.BeatLength;
                double measureLen = beatsPerMeasure * beatLen;
                if (measureLen <= Epsilon || beatsPerMeasure < 2)
                    continue;

                double sectionEnd = tpIdx + 1 < timingPoints.Count
                    ? Math.Min(mapEnd, timingPoints[tpIdx + 1].Time)
                    : mapEnd;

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

                    while (objCursor < gameplay.Count && gameplay[objCursor].StartTime < barStart - 2.0)
                        objCursor++;

                    var beatSlots = new List<int>[beatsPerMeasure];
                    for (int b = 0; b < beatsPerMeasure; b++)
                        beatSlots[b] = new List<int>();

                    int k = objCursor;
                    int objectsInMeasure = 0;
                    int totalSlotsInMeasure = beatsPerMeasure * options.QuantizationGridDivisor;
                    while (k < gameplay.Count && gameplay[k].StartTime < barEnd - 2.0)
                    {
                        double offsetBeats = (gameplay[k].StartTime - barStart) / beatLen;
                        int totalSlot = Math.Clamp(
                            (int)Math.Round(offsetBeats * options.QuantizationGridDivisor),
                            0,
                            totalSlotsInMeasure - 1);
                        int beatIdx = totalSlot / options.QuantizationGridDivisor;
                        int subSlot = totalSlot % options.QuantizationGridDivisor;

                        var list = beatSlots[beatIdx];
                        if (list.Count == 0 || list[^1] != subSlot)
                            list.Add(subSlot);

                        objectsInMeasure++;
                        k++;
                    }

                    objCursor = k;

                    if (objectsInMeasure >= options.MinObjectsPerMeasure &&
                        !crossesBreak(barStart, barEnd, breaks))
                    {
                        var beatKeys = new string[beatsPerMeasure];
                        for (int b = 0; b < beatsPerMeasure; b++)
                            beatKeys[b] = beatSlots[b].Count > 0 ? string.Join(',', beatSlots[b]) : "-";

                        int matchingPairs = 0;
                        int totalPairs = beatsPerMeasure * (beatsPerMeasure - 1) / 2;
                        for (int i = 0; i < beatsPerMeasure; i++)
                        {
                            for (int j = i + 1; j < beatsPerMeasure; j++)
                            {
                                if (string.Equals(beatKeys[i], beatKeys[j], StringComparison.Ordinal))
                                    matchingPairs++;
                            }
                        }

                        double pairScore = totalPairs > 0 ? (double)matchingPairs / totalPairs : 0.0;
                        int uniqueBeats = beatKeys.Distinct(StringComparer.Ordinal).Count();

                        results.Add(new MeasureBeatScore(barStart, barEnd, pairScore, uniqueBeats));
                    }

                    barStart += measureLen;
                }
            }

            return results;
        }

        private static List<LocalIntraMeasureRhythmRepetitionResult> buildWindows(
            List<MeasureBeatScore> measures,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            IntraMeasureRhythmRepetitionOptions options)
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
                return new List<LocalIntraMeasureRhythmRepetitionResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalIntraMeasureRhythmRepetitionResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var localMeasures = measures
                    .Where(m => m.EndTimeMs > window.Start && m.StartTimeMs < window.End)
                    .ToList();

                results.Add(new LocalIntraMeasureRhythmRepetitionResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = localMeasures.Count > 0 ? clean(localMeasures.Average(m => m.PairwiseMatchScore)) : 0.0,
                    MeasureCount = localMeasures.Count,
                    AverageUniqueBeatsPerMeasure = localMeasures.Count > 0 ? clean(localMeasures.Average(m => m.UniqueBeatPatterns)) : 0.0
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

        private static void validateOptions(IntraMeasureRhythmRepetitionOptions options)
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
