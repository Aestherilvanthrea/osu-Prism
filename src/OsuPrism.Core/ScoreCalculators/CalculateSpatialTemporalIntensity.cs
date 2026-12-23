#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class SpatialTemporalIntensityOptions
    {
        /// <summary>Width of each local reporting window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive reporting windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Width of each short burst interval in beatmap milliseconds.</summary>
        public double BurstWindowMs { get; init; } = 1000.0;

        /// <summary>Step between successive short burst intervals in beatmap milliseconds.</summary>
        public double BurstStepMs { get; init; } = 250.0;

        /// <summary>Whether to include slider lazy-travel distance alongside jumps.</summary>
        public bool IncludeSliderTravel { get; init; } = true;

        /// <summary>Reference short-interval demand (circle diameters/sec) for normalizing BurstIntensity.</summary>
        public double ReferenceDemandDiametersPerSec { get; init; } = 12.0;
    }

    public sealed class LocalSpatialTemporalIntensityResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Combined spatial-temporal intensity score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        /// <summary>Temporal burstiness (CV / (1 + CV)) of short-interval movement demands, from 0 to 1.</summary>
        public double TemporalConcentration { get; init; }

        /// <summary>Normalized 90th-percentile burst demand in this window, from 0 to 1.</summary>
        public double BurstIntensity { get; init; }

        public double MeanBurstDemand { get; init; }
        public double PeakBurstDemand { get; init; }
    }

    public sealed class SpatialTemporalIntensityResult
    {
        /// <summary>Global spatial-temporal intensity score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double TemporalConcentration { get; init; }
        public double BurstIntensity { get; init; }
        public double MeanBurstDemand { get; init; }
        public double P90BurstDemand { get; init; }
        public double PeakBurstDemand { get; init; }
        public double BurstToMeanRatio { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalSpatialTemporalIntensityResult> Windows { get; init; }
            = Array.Empty<LocalSpatialTemporalIntensityResult>();
    }

    /// <summary>
    /// Measures how concentrated and bursty movement demands are within short time intervals,
    /// combining temporal concentration (variation across short bursts) and peak burst intensity.
    /// </summary>
    public static class SpatialTemporalIntensity
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedDiameterUnits = 100.0; // NormalisingFactor maps raw px to radius=50 (diameter=100)

        private sealed record MovementImpulse(
            double DistanceDiameters,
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

        private sealed record BurstSample(
            double StartTimeMs,
            double EndTimeMs,
            double CenterTimeMs,
            double DemandDiametersPerSec);

        public static IReadOnlyList<LocalSpatialTemporalIntensityResult> Local(
            OsuFeatureAccess map,
            SpatialTemporalIntensityOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SpatialTemporalIntensityOptions()).Windows;
        }

        public static SpatialTemporalIntensityResult Global(
            OsuFeatureAccess map,
            SpatialTemporalIntensityOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new SpatialTemporalIntensityOptions(), includeWindows);
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            SpatialTemporalIntensityOptions? options = null)
            => Global(map, options, includeWindows: false).Score;

        private static SpatialTemporalIntensityResult compute(
            OsuFeatureAccess map,
            SpatialTemporalIntensityOptions options,
            bool includeWindows = true)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 2)
                return new SpatialTemporalIntensityResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new SpatialTemporalIntensityResult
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

            var impulses = buildImpulses(gameplay, map.Beatmap.NormalisingFactor, mergedBreaks, options);
            if (impulses.Count == 0)
            {
                return new SpatialTemporalIntensityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            var bursts = sampleBursts(impulses, mapStart, mapEnd, mergedBreaks, clockRate, options);
            if (bursts.Count == 0)
            {
                return new SpatialTemporalIntensityResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var (globalScore, concentration, burstIntensity, meanDemand, p90Demand, peakDemand) =
                summarizeBursts(bursts, options.ReferenceDemandDiametersPerSec);

            double burstToMean = meanDemand > Epsilon ? peakDemand / meanDemand : 0.0;

            var windows = includeWindows
                ? buildWindows(bursts, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options)
                : (IReadOnlyList<LocalSpatialTemporalIntensityResult>)Array.Empty<LocalSpatialTemporalIntensityResult>();

            return new SpatialTemporalIntensityResult
            {
                Score = clean(globalScore),
                TemporalConcentration = clean(concentration),
                BurstIntensity = clean(burstIntensity),
                MeanBurstDemand = clean(meanDemand),
                P90BurstDemand = clean(p90Demand),
                PeakBurstDemand = clean(peakDemand),
                BurstToMeanRatio = clean(burstToMean),
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<MovementImpulse> buildImpulses(
            List<HitObjectFeatures> gameplay,
            double normalisingFactor,
            IReadOnlyList<(double Start, double End)> breaks,
            SpatialTemporalIntensityOptions options)
        {
            var impulses = new List<MovementImpulse>(gameplay.Count * 2);
            double pxToDiameters = normalisingFactor / NormalisedDiameterUnits;

            for (int i = 0; i < gameplay.Count; i++)
            {
                if (i > 0)
                {
                    var prev = gameplay[i - 1];
                    var curr = gameplay[i];
                    double gapStart = prev.EndTime;
                    double gapEnd = curr.StartTime;

                    if (gapEnd > gapStart + Epsilon)
                    {
                        double distPx = prev.ExitDistanceTo(curr, stacked: true);
                        var activeParts = LocalDifficultyFinder.SubtractBreaks(gapStart, gapEnd, breaks).ToList();
                        if (double.IsFinite(distPx) && distPx > 0.0 && activeParts.Count > 0)
                            impulses.Add(new MovementImpulse(distPx * pxToDiameters, activeParts));
                    }
                }

                if (options.IncludeSliderTravel)
                {
                    var obj = gameplay[i];
                    if (obj.IsSlider && obj.SliderData?.TravelDistance is double travel &&
                        double.IsFinite(travel) && travel > 0.0 && obj.EndTime > obj.StartTime + Epsilon)
                    {
                        var activeParts = LocalDifficultyFinder.SubtractBreaks(obj.StartTime, obj.EndTime, breaks).ToList();
                        if (activeParts.Count > 0)
                        {
                            // TravelDistance is already in radius=50 units; divide by 2 for diameter=100 units.
                            impulses.Add(new MovementImpulse(travel * 0.5, activeParts));
                        }
                    }
                }
            }

            return impulses;
        }

        private static List<BurstSample> sampleBursts(
            List<MovementImpulse> impulses,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            double clockRate,
            SpatialTemporalIntensityOptions options)
        {
            impulses.Sort((a, b) => a.MinStart.CompareTo(b.MinStart));
            double maxImpulseSpan = 0.0;
            for (int i = 0; i < impulses.Count; i++)
            {
                double span = impulses[i].MaxEnd - impulses[i].MinStart;
                if (span > maxImpulseSpan)
                    maxImpulseSpan = span;
            }

            var bursts = new List<BurstSample>();
            double burstWindowTrackMs = options.BurstWindowMs * clockRate;
            double step = Math.Min(options.BurstStepMs, options.BurstWindowMs) * clockRate;
            int firstIdx = 0;

            for (double ws = mapStart; ws <= mapEnd; ws += step)
            {
                double we = Math.Min(mapEnd, ws + burstWindowTrackMs);
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(ws, we, breaks);
                double activeMs = 0.0;
                for (int k = 0; k < activeWindow.Count; k++)
                    activeMs += activeWindow[k].End - activeWindow[k].Start;

                while (firstIdx < impulses.Count && impulses[firstIdx].MinStart + maxImpulseSpan <= ws)
                    firstIdx++;

                if (activeMs > Epsilon)
                {
                    double workDiameters = 0.0;
                    for (int idx = firstIdx; idx < impulses.Count; idx++)
                    {
                        var imp = impulses[idx];
                        if (imp.MinStart >= we)
                            break;
                        if (imp.MaxEnd <= ws)
                            continue;

                        double impActive = imp.ActiveTimeMs;
                        if (impActive <= Epsilon)
                            continue;

                        double overlapMs = 0.0;
                        for (int p = 0; p < imp.ActiveParts.Count; p++)
                        {
                            var part = imp.ActiveParts[p];
                            for (int w = 0; w < activeWindow.Count; w++)
                            {
                                var wPart = activeWindow[w];
                                double o = Math.Min(part.End, wPart.End) - Math.Max(part.Start, wPart.Start);
                                if (o > 0.0)
                                    overlapMs += o;
                            }
                        }

                        if (overlapMs > 0.0)
                            workDiameters += imp.DistanceDiameters * (overlapMs / impActive);
                    }

                    double demand = workDiameters / (activeMs / (1000.0 * clockRate));
                    bursts.Add(new BurstSample(ws, we, (ws + we) * 0.5, demand));
                }

                if (we >= mapEnd)
                    break;
            }

            return bursts;
        }

        private static (double Score, double Concentration, double BurstIntensity, double Mean, double P90, double Peak)
            summarizeBursts(List<BurstSample> bursts, double referenceDemand)
        {
            if (bursts.Count == 0)
                return (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

            double mean = bursts.Average(b => b.DemandDiametersPerSec);
            double variance = bursts.Average(b =>
            {
                double d = b.DemandDiametersPerSec - mean;
                return d * d;
            });
            double stdDev = Math.Sqrt(variance);
            double cv = mean > Epsilon ? stdDev / mean : 0.0;
            double concentration = Math.Clamp(cv / (1.0 + cv), 0.0, 1.0);

            var sorted = bursts.Select(b => b.DemandDiametersPerSec).OrderBy(v => v).ToArray();
            int p90Index = Math.Min(sorted.Length - 1, (int)Math.Floor(0.9 * (sorted.Length - 1)));
            double p90 = sorted[p90Index];
            double peak = sorted[^1];

            double burstIntensity = Math.Clamp(p90 / (p90 + referenceDemand), 0.0, 1.0);
            double score = 0.5 * concentration + 0.5 * burstIntensity;

            return (score, concentration, burstIntensity, mean, p90, peak);
        }

        private static List<LocalSpatialTemporalIntensityResult> buildWindows(
            List<BurstSample> bursts,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            SpatialTemporalIntensityOptions options)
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
                return new List<LocalSpatialTemporalIntensityResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalSpatialTemporalIntensityResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var localBursts = bursts
                    .Where(b => b.CenterTimeMs >= window.Start &&
                                (b.CenterTimeMs < window.End || (window.End >= mapEnd - Epsilon && b.CenterTimeMs <= window.End)))
                    .ToList();

                var (score, conc, intensity, mean, _, peak) =
                    summarizeBursts(localBursts, options.ReferenceDemandDiametersPerSec);

                results.Add(new LocalSpatialTemporalIntensityResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    TemporalConcentration = clean(conc),
                    BurstIntensity = clean(intensity),
                    MeanBurstDemand = clean(mean),
                    PeakBurstDemand = clean(peak)
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(SpatialTemporalIntensityOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.BurstWindowMs) || options.BurstWindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.BurstWindowMs));
            if (!double.IsFinite(options.BurstStepMs) || options.BurstStepMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.BurstStepMs));
            if (!double.IsFinite(options.ReferenceDemandDiametersPerSec) || options.ReferenceDemandDiametersPerSec <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.ReferenceDemandDiametersPerSec));
        }
    }
}
