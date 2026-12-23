#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class RhythmRateOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Reference event rate (events per real second) for normalizing Score to [0, 1].</summary>
        public double ReferenceRateEventsPerSec { get; init; } = 5.0;

        /// <summary>Minimum interval duration (ms) used for instantaneous rate calculation.</summary>
        public double MinIntervalMs { get; init; } = 15.0;
    }

    public sealed class LocalRhythmRateResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Normalized rhythm rate score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double EventsPerSecond { get; init; }
        public double MedianEventsPerSecond { get; init; }
        public double PeakEventsPerSecond { get; init; }
        public int EventCount { get; init; }
    }

    public sealed class RhythmRateResult
    {
        /// <summary>Global normalized rhythm rate score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double EventsPerSecond { get; init; }
        public double MedianEventsPerSecond { get; init; }
        public double P90EventsPerSecond { get; init; }
        public double PeakEventsPerSecond { get; init; }
        public int EventCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalRhythmRateResult> Windows { get; init; }
            = Array.Empty<LocalRhythmRateResult>();
    }

    /// <summary>
    /// Measures the temporal rate of gameplay events (events per active second and
    /// instantaneous timestamp-derived rates), independent of difficulty weighting or BPM-only estimates.
    /// </summary>
    public static class RhythmRate
    {
        private const double Epsilon = 1e-9;

        private readonly record struct InstantRateSample(double MidTimeMs, double RateEventsPerSec);

        public static IReadOnlyList<LocalRhythmRateResult> Local(
            OsuFeatureAccess map,
            RhythmRateOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmRateOptions()).Windows;
        }

        public static RhythmRateResult Global(
            OsuFeatureAccess map,
            RhythmRateOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmRateOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            RhythmRateOptions? options = null)
            => Global(map, options).Score;

        private static RhythmRateResult compute(
            OsuFeatureAccess map,
            RhythmRateOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count == 0)
                return new RhythmRateResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new RhythmRateResult
                {
                    EventCount = gameplay.Count,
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

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            double activeSeconds = totalActiveMs / (1000.0 * clockRate);
            double globalEventsPerSec = activeSeconds > Epsilon ? gameplay.Count / activeSeconds : 0.0;

            var instantRates = buildInstantRates(gameplay, mergedBreaks, clockRate, options.MinIntervalMs);
            var (medianRate, p90Rate, peakRate) = summarizeRates(instantRates.Select(r => r.RateEventsPerSec).ToArray());

            var windows = buildWindows(
                gameplay, instantRates, mapStart, mapEnd, mergedBreaks, activeMapIntervals, clockRate, options);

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
                globalScore = normalizeRate(globalEventsPerSec, options.ReferenceRateEventsPerSec);
            }

            return new RhythmRateResult
            {
                Score = clean(globalScore),
                EventsPerSecond = clean(globalEventsPerSec),
                MedianEventsPerSecond = clean(medianRate),
                P90EventsPerSecond = clean(p90Rate),
                PeakEventsPerSecond = clean(peakRate),
                EventCount = gameplay.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<InstantRateSample> buildInstantRates(
            List<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            double clockRate,
            double minIntervalMs)
        {
            var samples = new List<InstantRateSample>(Math.Max(0, gameplay.Count - 1));

            for (int i = 1; i < gameplay.Count; i++)
            {
                double start = gameplay[i - 1].StartTime;
                double end = gameplay[i].StartTime;
                if (end <= start + Epsilon)
                    continue;

                if (crossesBreak(start, end, breaks))
                    continue;

                double realDtSec = Math.Max(minIntervalMs, end - start) / (1000.0 * clockRate);
                samples.Add(new InstantRateSample((start + end) * 0.5, 1.0 / realDtSec));
            }

            return samples;
        }

        private static List<LocalRhythmRateResult> buildWindows(
            List<HitObjectFeatures> gameplay,
            List<InstantRateSample> instantRates,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            double clockRate,
            RhythmRateOptions options)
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
                return new List<LocalRhythmRateResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalRhythmRateResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                int count = gameplay.Count(o =>
                    o.StartTime >= window.Start &&
                    (o.StartTime < window.End || (isLast && o.StartTime <= window.End)));

                double activeSec = window.ActiveMs / (1000.0 * clockRate);
                double eventsPerSec = activeSec > Epsilon ? count / activeSec : 0.0;

                double[] localInstRates = instantRates
                    .Where(r => r.MidTimeMs >= window.Start &&
                                (r.MidTimeMs < window.End || (isLast && r.MidTimeMs <= window.End)))
                    .Select(r => r.RateEventsPerSec)
                    .ToArray();

                var (median, _, peak) = summarizeRates(localInstRates);

                results.Add(new LocalRhythmRateResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(normalizeRate(eventsPerSec, options.ReferenceRateEventsPerSec)),
                    EventsPerSecond = clean(eventsPerSec),
                    MedianEventsPerSecond = clean(median),
                    PeakEventsPerSecond = clean(peak),
                    EventCount = count
                });
            }

            return results;
        }

        private static (double Median, double P90, double Peak) summarizeRates(double[] rates)
        {
            if (rates.Length == 0)
                return (0.0, 0.0, 0.0);

            Array.Sort(rates);
            double median = rates.Length % 2 == 1
                ? rates[rates.Length / 2]
                : 0.5 * (rates[rates.Length / 2 - 1] + rates[rates.Length / 2]);

            int p90Idx = Math.Min(rates.Length - 1, (int)Math.Floor(0.9 * (rates.Length - 1)));
            return (median, rates[p90Idx], rates[^1]);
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

        private static double normalizeRate(double rate, double reference)
            => rate > Epsilon ? Math.Clamp(rate / (rate + reference), 0.0, 1.0) : 0.0;

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(RhythmRateOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.ReferenceRateEventsPerSec) || options.ReferenceRateEventsPerSec <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferenceRateEventsPerSec));
            if (!double.IsFinite(options.MinIntervalMs) || options.MinIntervalMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.MinIntervalMs));
        }
    }
}
