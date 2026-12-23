#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class MovementAccelerationOptions
    {
        /// <summary>Width of each local analysis window in beatmap milliseconds.</summary>
        public double WindowMs { get; init; } = 4000.0;

        /// <summary>
        /// Step between successive windows in beatmap milliseconds.
        /// Zero defaults to WindowMs. Values smaller than WindowMs enable overlapping windows.
        /// </summary>
        public double StepMs { get; init; } = 0.0;

        /// <summary>Whether to include slider lazy-travel movement events alongside jumps.</summary>
        public bool IncludeSliderTravel { get; init; } = true;

        /// <summary>Minimum active event duration (ms) to avoid extreme spikes from near-zero gaps.</summary>
        public double MinEventDurationMs { get; init; } = 15.0;
    }

    public sealed class LocalMovementAccelerationResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double ActiveDurationMs { get; init; }
        public double EffectiveDurationWeightMs { get; init; }

        /// <summary>Normalized speed-change score in this window, from 0 to 1.</summary>
        public double Score { get; init; }

        /// <summary>Mean absolute acceleration magnitude in px/s^2.</summary>
        public double AverageAcceleration { get; init; }

        /// <summary>Mean absolute speed difference |v_i - v_{i-1}| in px/s.</summary>
        public double AverageSpeedDelta { get; init; }

        public int ComparisonCount { get; init; }
        public int AccelerationCount { get; init; }
        public int DecelerationCount { get; init; }
    }

    public sealed class MovementAccelerationResult
    {
        /// <summary>Global normalized movement acceleration score, from 0 to 1.</summary>
        public double Score { get; init; }

        public double AverageAcceleration { get; init; }
        public double AverageSpeedDelta { get; init; }
        public int ComparisonCount { get; init; }
        public int AccelerationCount { get; init; }
        public int DecelerationCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double ActiveDurationMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalMovementAccelerationResult> Windows { get; init; }
            = Array.Empty<LocalMovementAccelerationResult>();
    }

    /// <summary>
    /// Measures how estimated cursor movement speed changes between consecutive movement events
    /// (jumps and slider lazy travel), capturing acceleration, deceleration, and speed fluctuations.
    /// </summary>
    public static class MovementAcceleration
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedRadius = 50.0;

        private sealed record SpeedEvent(
            double StartTimeMs,
            double EndTimeMs,
            double SpeedPxPerSec);

        private sealed record AccelerationSample(
            double NormalizedChange,
            double AccelerationPxPerSecSq,
            double SpeedDeltaPxPerSec,
            bool IsAcceleration,
            bool IsDeceleration,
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

        public static IReadOnlyList<LocalMovementAccelerationResult> Local(
            OsuFeatureAccess map,
            MovementAccelerationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementAccelerationOptions()).Windows;
        }

        public static MovementAccelerationResult Global(
            OsuFeatureAccess map,
            MovementAccelerationOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementAccelerationOptions());
        }

        public static double GlobalScore(
            OsuFeatureAccess map,
            MovementAccelerationOptions? options = null)
            => Global(map, options).Score;

        private static MovementAccelerationResult compute(
            OsuFeatureAccess map,
            MovementAccelerationOptions options)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();
            if (gameplay.Count < 3)
                return new MovementAccelerationResult();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
            {
                return new MovementAccelerationResult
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
            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);

            var speedEvents = buildSpeedEvents(gameplay, mergedBreaks, clockRate, options);
            var samples = buildAccelerationSamples(speedEvents, mergedBreaks, clockRate);

            if (samples.Count == 0)
            {
                return new MovementAccelerationResult
                {
                    StartTimeMs = mapStart,
                    EndTimeMs = mapEnd,
                    ActiveDurationMs = totalActiveMs,
                    BreakDurationMs = breakMs
                };
            }

            var windows = buildWindows(
                samples, mapStart, mapEnd, mergedBreaks, activeMapIntervals, options);

            double avgAccel = samples.Average(s => s.AccelerationPxPerSecSq);
            double avgDelta = samples.Average(s => s.SpeedDeltaPxPerSec);
            int accelCount = samples.Count(s => s.IsAcceleration);
            int decelCount = samples.Count(s => s.IsDeceleration);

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
                globalScore = samples.Average(s => s.NormalizedChange);
            }

            return new MovementAccelerationResult
            {
                Score = clean(globalScore),
                AverageAcceleration = clean(avgAccel),
                AverageSpeedDelta = clean(avgDelta),
                ComparisonCount = samples.Count,
                AccelerationCount = accelCount,
                DecelerationCount = decelCount,
                StartTimeMs = mapStart,
                EndTimeMs = mapEnd,
                ActiveDurationMs = totalActiveMs,
                BreakDurationMs = breakMs,
                Windows = windows
            };
        }

        private static List<SpeedEvent> buildSpeedEvents(
            List<HitObjectFeatures> gameplay,
            IReadOnlyList<(double Start, double End)> breaks,
            double clockRate,
            MovementAccelerationOptions options)
        {
            var events = new List<SpeedEvent>(gameplay.Count * 2);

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
                        double distance = prev.ExitDistanceTo(curr, stacked: true);
                        double activeMs = LocalDifficultyFinder.SubtractBreaks(gapStart, gapEnd, breaks)
                            .Sum(p => p.End - p.Start);
                        double realActiveMs = activeMs / clockRate;

                        if (double.IsFinite(distance) && distance >= 0.0 && realActiveMs >= options.MinEventDurationMs)
                        {
                            double speed = distance / (realActiveMs / 1000.0);
                            events.Add(new SpeedEvent(gapStart, gapEnd, speed));
                        }
                    }
                }

                if (options.IncludeSliderTravel)
                {
                    var obj = gameplay[i];
                    if (obj.IsSlider && obj.SliderData?.TravelDistance is double travel &&
                        double.IsFinite(travel) && travel > 0.0 && obj.EndTime > obj.StartTime + Epsilon)
                    {
                        double activeMs = LocalDifficultyFinder.SubtractBreaks(obj.StartTime, obj.EndTime, breaks)
                            .Sum(p => p.End - p.Start);
                        double realActiveMs = activeMs / clockRate;

                        if (realActiveMs >= options.MinEventDurationMs)
                        {
                            double distancePixels = travel * obj.Radius / NormalisedRadius;
                            double speed = distancePixels / (realActiveMs / 1000.0);
                            events.Add(new SpeedEvent(obj.StartTime, obj.EndTime, speed));
                        }
                    }
                }
            }

            return events;
        }

        private static List<AccelerationSample> buildAccelerationSamples(
            List<SpeedEvent> events,
            IReadOnlyList<(double Start, double End)> breaks,
            double clockRate)
        {
            var samples = new List<AccelerationSample>(Math.Max(0, events.Count - 1));

            for (int i = 1; i < events.Count; i++)
            {
                var prev = events[i - 1];
                var curr = events[i];

                double start = prev.StartTimeMs;
                double end = curr.EndTimeMs;
                if (end <= start + Epsilon)
                    continue;

                var activeParts = LocalDifficultyFinder.SubtractBreaks(start, end, breaks).ToList();
                double activeMs = activeParts.Sum(p => p.End - p.Start);

                // Ignore pairs separated by a break.
                if (activeMs < (end - start) - 1e-3)
                    continue;

                double prevMid = (prev.StartTimeMs + prev.EndTimeMs) * 0.5;
                double currMid = (curr.StartTimeMs + curr.EndTimeMs) * 0.5;
                double dtSec = Math.Max(0.015, (currMid - prevMid) / (1000.0 * clockRate));

                double delta = curr.SpeedPxPerSec - prev.SpeedPxPerSec;
                double absDelta = Math.Abs(delta);
                double maxSpeed = Math.Max(prev.SpeedPxPerSec, curr.SpeedPxPerSec);

                double normalized = maxSpeed > Epsilon ? Math.Clamp(absDelta / maxSpeed, 0.0, 1.0) : 0.0;
                double accel = absDelta / dtSec;

                samples.Add(new AccelerationSample(
                    normalized,
                    accel,
                    absDelta,
                    delta > 1.0,
                    delta < -1.0,
                    activeParts));
            }

            return samples;
        }

        private static List<LocalMovementAccelerationResult> buildWindows(
            List<AccelerationSample> samples,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            MovementAccelerationOptions options)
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
                return new List<LocalMovementAccelerationResult>();

            double[] weights = CursorTrajectory.CalculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalMovementAccelerationResult>(rawWindows.Count);

            samples.Sort((a, b) => a.MinStart.CompareTo(b.MinStart));
            double maxSpan = 0.0;
            for (int k = 0; k < samples.Count; k++)
            {
                double sp = samples[k].MaxEnd - samples[k].MinStart;
                if (sp > maxSpan) maxSpan = sp;
            }
            int firstIdx = 0;

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(window.Start, window.End, breaks);

                while (firstIdx < samples.Count && samples[firstIdx].MinStart + maxSpan <= window.Start)
                    firstIdx++;

                double normSum = 0.0;
                double accelSum = 0.0;
                double deltaSum = 0.0;
                double fracSum = 0.0;
                double accelCount = 0.0;
                double decelCount = 0.0;

                for (int idx = firstIdx; idx < samples.Count; idx++)
                {
                    var s = samples[idx];
                    if (s.MinStart >= window.End)
                        break;
                    if (s.MaxEnd <= window.Start)
                        continue;

                    double sActive = s.ActiveTimeMs;
                    if (sActive <= Epsilon)
                        continue;

                    double overlapMs = 0.0;
                    for (int p = 0; p < s.ActiveParts.Count; p++)
                    {
                        var part = s.ActiveParts[p];
                        for (int w = 0; w < activeWindow.Count; w++)
                        {
                            var wPart = activeWindow[w];
                            double o = Math.Min(part.End, wPart.End) - Math.Max(part.Start, wPart.Start);
                            if (o > 0.0)
                                overlapMs += o;
                        }
                    }

                    if (overlapMs <= 0.0)
                        continue;

                    double frac = overlapMs / sActive;
                    normSum += s.NormalizedChange * frac;
                    accelSum += s.AccelerationPxPerSecSq * frac;
                    deltaSum += s.SpeedDeltaPxPerSec * frac;
                    fracSum += frac;

                    if (s.IsAcceleration) accelCount += frac;
                    if (s.IsDeceleration) decelCount += frac;
                }

                results.Add(new LocalMovementAccelerationResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    ActiveDurationMs = window.ActiveMs,
                    EffectiveDurationWeightMs = weights[i],
                    Score = clean(fracSum > Epsilon ? normSum / fracSum : 0.0),
                    AverageAcceleration = clean(fracSum > Epsilon ? accelSum / fracSum : 0.0),
                    AverageSpeedDelta = clean(fracSum > Epsilon ? deltaSum / fracSum : 0.0),
                    ComparisonCount = (int)Math.Round(fracSum),
                    AccelerationCount = (int)Math.Round(accelCount),
                    DecelerationCount = (int)Math.Round(decelCount)
                });
            }

            return results;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static void validateOptions(MovementAccelerationOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.WindowMs));
            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.StepMs));
            if (!double.IsFinite(options.MinEventDurationMs) || options.MinEventDurationMs <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(options.MinEventDurationMs));
        }
    }
}
