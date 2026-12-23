#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;
using osuTK;

namespace OsuFinder.App
{
    public sealed class RhythmMovementCouplingOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Tolerance in beats for classifying an interval into a standard rhythmic snap.</summary>
        public double SnapToleranceBeats { get; init; } = 0.04;
    }

    public sealed class LocalRhythmMovementCouplingResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Combined rhythm-movement coupling score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        public double DistanceCoupling { get; init; }
        public double AngleCoupling { get; init; }
        public double ObjectTypeCoupling { get; init; }
        public int TransitionCount { get; init; }
    }

    public sealed class RhythmMovementCouplingResult
    {
        /// <summary>Global rhythm-movement coupling score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double DistanceCoupling { get; init; }
        public double AngleCoupling { get; init; }
        public double ObjectTypeCoupling { get; init; }

        /// <summary>Signed Pearson correlation between log-beat interval and log-distance, in [-1, 1].</summary>
        public double TimingDistanceCorrelation { get; init; }

        public int TransitionCount { get; init; }
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalRhythmMovementCouplingResult> Windows { get; init; }
            = Array.Empty<LocalRhythmMovementCouplingResult>();
    }

    /// <summary>
    /// Measures how strongly rhythmic timing patterns are associated with physical movement
    /// characteristics (distance, turn angle, and object type).
    /// </summary>
    public static class RhythmMovementCoupling
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedDiameterUnits = 100.0;

        private enum SnapBucket
        {
            Eighth = 0,
            Sixth = 1,
            Quarter = 2,
            Third = 3,
            Half = 4,
            WholeOrLong = 5,
            OffGrid = 6
        }

        private sealed record CouplingSample(
            double StartTimeMs,
            double EndTimeMs,
            SnapBucket Bucket,
            double Beats,
            double DistanceDiameters,
            double TurnAngleDegrees,
            bool DestinationIsSlider);

        private static readonly (double Beats, SnapBucket Bucket)[] standard_snaps =
        {
            (0.125, SnapBucket.Eighth),
            (1.0 / 6.0, SnapBucket.Sixth),
            (0.25, SnapBucket.Quarter),
            (1.0 / 3.0, SnapBucket.Third),
            (0.5, SnapBucket.Half),
            (2.0 / 3.0, SnapBucket.Third),
            (0.75, SnapBucket.Quarter),
            (1.0, SnapBucket.WholeOrLong),
            (1.5, SnapBucket.Half),
            (2.0, SnapBucket.WholeOrLong),
            (3.0, SnapBucket.WholeOrLong),
            (4.0, SnapBucket.WholeOrLong)
        };

        public static IReadOnlyList<LocalRhythmMovementCouplingResult> Local(
            OsuFeatureAccess map,
            RhythmMovementCouplingOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmMovementCouplingOptions()).Windows;
        }

        public static RhythmMovementCouplingResult Global(
            OsuFeatureAccess map,
            RhythmMovementCouplingOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new RhythmMovementCouplingOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            RhythmMovementCouplingOptions? options = null)
            => Global(map, options).Score;

        private static RhythmMovementCouplingResult compute(
            OsuFeatureAccess map,
            RhythmMovementCouplingOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 3)
                return new RhythmMovementCouplingResult();

            double mapStart = gameplay[0].StartTime;
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new RhythmMovementCouplingResult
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

            var samples = buildSamples(map.Beatmap, gameplay, mergedBreaks, options.SnapToleranceBeats);
            if (samples.Count < 2)
            {
                return new RhythmMovementCouplingResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var (score, distCoupling, angleCoupling, objCoupling, corr) = evaluateCoupling(samples);
            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            return new RhythmMovementCouplingResult
            {
                Score = clean(score),
                DistanceCoupling = clean(distCoupling),
                AngleCoupling = clean(angleCoupling),
                ObjectTypeCoupling = clean(objCoupling),
                TimingDistanceCorrelation = double.IsFinite(corr) ? corr : 0.0,
                TransitionCount = samples.Count,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<CouplingSample> buildSamples(
            OsuBeatmapFeatures beatmap,
            List<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            double snapToleranceBeats)
        {
            var samples = new List<CouplingSample>(Math.Max(0, gameplay.Count - 1));
            double pxToDiameters = beatmap.NormalisingFactor / NormalisedDiameterUnits;
            Vector2? prevVector = null;

            for (int i = 1; i < gameplay.Count; i++)
            {
                var prev = gameplay[i - 1];
                var curr = gameplay[i];

                double start = prev.StartTime;
                double end = curr.StartTime;
                if (end <= start + Epsilon)
                {
                    prevVector = null;
                    continue;
                }

                if (crossesBreak(start, end, breaks))
                {
                    prevVector = null;
                    continue;
                }

                double beats = RhythmVariation.CalculateBeatCount(beatmap, start, end);
                if (!double.IsFinite(beats) || beats <= Epsilon)
                {
                    prevVector = null;
                    continue;
                }

                double distPx = prev.ExitDistanceTo(curr, stacked: true);
                if (!double.IsFinite(distPx) || distPx < 0.0)
                    distPx = 0.0;

                Vector2 vec = curr.StackedPosition - prev.StackedEndPosition;
                double angleDeg = 0.0;
                if (prevVector.HasValue && prevVector.Value.LengthSquared > 1e-6f && vec.LengthSquared > 1e-6f)
                    angleDeg = CursorTrajectory.AngleDegrees(prevVector.Value.Normalized(), vec.Normalized());

                if (vec.LengthSquared > 1e-6f)
                    prevVector = vec;

                SnapBucket bucket = classifySnap(beats, snapToleranceBeats);

                samples.Add(new CouplingSample(
                    start,
                    end,
                    bucket,
                    beats,
                    distPx * pxToDiameters,
                    angleDeg,
                    curr.IsSlider));
            }

            return samples;
        }

        private static SnapBucket classifySnap(double beats, double tolerance)
        {
            double bestDiff = double.MaxValue;
            SnapBucket best = SnapBucket.OffGrid;

            foreach (var snap in standard_snaps)
            {
                double diff = Math.Abs(beats - snap.Beats);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = snap.Bucket;
                }
            }

            if (beats > 4.0)
            {
                double intDiff = Math.Abs(beats - Math.Round(beats));
                if (intDiff < bestDiff)
                {
                    bestDiff = intDiff;
                    best = SnapBucket.WholeOrLong;
                }
            }

            return bestDiff <= tolerance ? best : SnapBucket.OffGrid;
        }

        private static (double Score, double DistCoupling, double AngleCoupling, double ObjCoupling, double Corr)
            evaluateCoupling(IReadOnlyList<CouplingSample> samples)
        {
            if (samples.Count < 3)
                return (0.0, 0.0, 0.0, 0.0, 0.0);

            double etaDist = etaSquared(samples, s => s.DistanceDiameters);
            double corr = pearsonLogCorrelation(samples);
            double distCoupling = Math.Clamp(0.65 * etaDist + 0.35 * Math.Abs(corr), 0.0, 1.0);

            double angleCoupling = Math.Clamp(etaSquared(samples, s => s.TurnAngleDegrees), 0.0, 1.0);
            double objCoupling = Math.Clamp(cramersVObjectType(samples), 0.0, 1.0);

            double score = 0.45 * distCoupling + 0.30 * angleCoupling + 0.25 * objCoupling;
            return (Math.Clamp(score, 0.0, 1.0), distCoupling, angleCoupling, objCoupling, corr);
        }

        private static double etaSquared(
            IReadOnlyList<CouplingSample> samples,
            Func<CouplingSample, double> selector)
        {
            int n = samples.Count;
            if (n < 3)
                return 0.0;

            double grandMean = 0.0;
            for (int i = 0; i < n; i++)
                grandMean += selector(samples[i]);
            grandMean /= n;

            double ssTotal = 0.0;
            var groupSum = new double[7];
            var groupCount = new int[7];

            for (int i = 0; i < n; i++)
            {
                double v = selector(samples[i]);
                double d = v - grandMean;
                ssTotal += d * d;

                int g = (int)samples[i].Bucket;
                groupSum[g] += v;
                groupCount[g]++;
            }

            if (ssTotal <= Epsilon)
                return 0.0;

            double ssBetween = 0.0;
            int activeGroups = 0;
            for (int g = 0; g < 7; g++)
            {
                if (groupCount[g] == 0)
                    continue;

                activeGroups++;
                double gMean = groupSum[g] / groupCount[g];
                double diff = gMean - grandMean;
                ssBetween += groupCount[g] * diff * diff;
            }

            if (activeGroups <= 1)
                return 0.0;

            return Math.Clamp(ssBetween / ssTotal, 0.0, 1.0);
        }

        private static double pearsonLogCorrelation(IReadOnlyList<CouplingSample> samples)
        {
            int n = samples.Count;
            if (n < 3)
                return 0.0;

            double meanX = 0.0;
            double meanY = 0.0;
            var xs = new double[n];
            var ys = new double[n];

            for (int i = 0; i < n; i++)
            {
                xs[i] = Math.Log(1.0 + samples[i].Beats);
                ys[i] = Math.Log(1.0 + samples[i].DistanceDiameters);
                meanX += xs[i];
                meanY += ys[i];
            }

            meanX /= n;
            meanY /= n;

            double cov = 0.0;
            double varX = 0.0;
            double varY = 0.0;

            for (int i = 0; i < n; i++)
            {
                double dx = xs[i] - meanX;
                double dy = ys[i] - meanY;
                cov += dx * dy;
                varX += dx * dx;
                varY += dy * dy;
            }

            double denom = Math.Sqrt(varX * varY);
            return denom > Epsilon ? Math.Clamp(cov / denom, -1.0, 1.0) : 0.0;
        }

        private static double cramersVObjectType(IReadOnlyList<CouplingSample> samples)
        {
            int n = samples.Count;
            if (n < 3)
                return 0.0;

            var circles = new int[7];
            var sliders = new int[7];
            int totalCircles = 0;
            int totalSliders = 0;

            for (int i = 0; i < n; i++)
            {
                int g = (int)samples[i].Bucket;
                if (samples[i].DestinationIsSlider)
                {
                    sliders[g]++;
                    totalSliders++;
                }
                else
                {
                    circles[g]++;
                    totalCircles++;
                }
            }

            if (totalCircles == 0 || totalSliders == 0)
                return 0.0;

            double chi2 = 0.0;
            int activeGroups = 0;

            for (int g = 0; g < 7; g++)
            {
                int rowTotal = circles[g] + sliders[g];
                if (rowTotal == 0)
                    continue;

                activeGroups++;
                double expC = (double)rowTotal * totalCircles / n;
                double expS = (double)rowTotal * totalSliders / n;

                if (expC > Epsilon)
                    chi2 += Math.Pow(circles[g] - expC, 2) / expC;
                if (expS > Epsilon)
                    chi2 += Math.Pow(sliders[g] - expS, 2) / expS;
            }

            if (activeGroups <= 1)
                return 0.0;

            // min(rows - 1, cols - 1) = 1 since cols = 2 (Circle vs Slider).
            return Math.Clamp(Math.Sqrt(chi2 / n), 0.0, 1.0);
        }

        private static List<LocalRhythmMovementCouplingResult> buildWindows(
            List<CouplingSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            RhythmMovementCouplingOptions options)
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
                return new List<LocalRhythmMovementCouplingResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalRhythmMovementCouplingResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                bool isLast = window.End >= mapEnd - Epsilon;

                var localSamples = samples
                    .Where(s => s.StartTimeMs >= window.Start &&
                                (s.StartTimeMs < window.End || (isLast && s.StartTimeMs <= window.End)))
                    .ToList();

                var (score, distC, angleC, objC, _) = evaluateCoupling(localSamples);

                results.Add(new LocalRhythmMovementCouplingResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(score),
                    DistanceCoupling = clean(distC),
                    AngleCoupling = clean(angleC),
                    ObjectTypeCoupling = clean(objC),
                    TransitionCount = localSamples.Count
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

        private static void validateOptions(RhythmMovementCouplingOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.SnapToleranceBeats) || options.SnapToleranceBeats <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.SnapToleranceBeats));
        }
    }
}
