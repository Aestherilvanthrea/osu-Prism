#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Osu.Features;

namespace OsuFinder.App
{
    public sealed class MovementSpeedOptions
    {
        public double WindowMs { get; init; } = 4000.0;
        public double StepMs { get; init; } = 0.0;
        public bool IncludeSliderTravel { get; init; } = true;
    }

    public sealed class LocalMovementSpeedResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;

        public double JumpDistance { get; init; }
        public double SliderDistance { get; init; }
        public double TotalDistance => JumpDistance + SliderDistance;

        public double JumpTimeMs { get; init; }
        public double SliderTimeMs { get; init; }
        public double TotalMovementTimeMs => JumpTimeMs + SliderTimeMs;

        public double JumpSpeed { get; init; }
        public double SliderSpeed { get; init; }
        public double Speed { get; init; }

        public double EffectiveDurationWeightMs { get; init; }
    }

    public sealed class MovementSpeedResult
    {
        public double Speed { get; init; }
        public double JumpSpeed { get; init; }
        public double SliderSpeed { get; init; }

        public double JumpDistance { get; init; }
        public double SliderDistance { get; init; }
        public double TotalDistance => JumpDistance + SliderDistance;

        public double JumpTimeMs { get; init; }
        public double SliderTimeMs { get; init; }
        public double TotalMovementTimeMs => JumpTimeMs + SliderTimeMs;

        public int JumpCount { get; init; }
        public int SliderCount { get; init; }

        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double BreakDurationMs { get; init; }

        public IReadOnlyList<LocalMovementSpeedResult> Windows { get; init; }
            = Array.Empty<LocalMovementSpeedResult>();
    }

    /// <summary>
    /// Estimates cursor speed from jumps between gameplay objects and lazy travel along sliders.
    /// Distances are returned in raw osu! playfield pixels; speeds are pixels per second.
    /// </summary>
    public static class MovementSpeed
    {
        private const double Epsilon = 1e-9;
        private const double NormalisedRadius = 50.0;

        private sealed record MovementEvent(
            double Distance,
            bool IsSlider,
            List<(double Start, double End)> ActiveParts)
        {
            public double ActiveTimeMs => ActiveParts.Sum(p => p.End - p.Start);
        }

        private sealed record Computation(
            List<LocalMovementSpeedResult> Windows,
            double JumpDistance,
            double SliderDistance,
            double JumpTimeMs,
            double SliderTimeMs,
            int JumpCount,
            int SliderCount,
            double MapStartMs,
            double MapEndMs,
            double BreakDurationMs);

        public static List<LocalMovementSpeedResult> Local(
            OsuFeatureAccess map,
            MovementSpeedOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(map);
            return compute(map, options ?? new MovementSpeedOptions()).Windows;
        }

        public static MovementSpeedResult Global(
            OsuFeatureAccess map,
            MovementSpeedOptions? options = null,
            bool includeWindows = true)
        {
            ArgumentNullException.ThrowIfNull(map);

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            var result = compute(map, options ?? new MovementSpeedOptions(), includeWindows);

            double jumpSpeed = calculateSpeed(result.JumpDistance, result.JumpTimeMs, clockRate);
            double sliderSpeed = calculateSpeed(result.SliderDistance, result.SliderTimeMs, clockRate);

            return new MovementSpeedResult
            {
                Speed = calculateSpeed(
                    result.JumpDistance + result.SliderDistance,
                    result.JumpTimeMs + result.SliderTimeMs,
                    clockRate),
                JumpSpeed = jumpSpeed,
                SliderSpeed = sliderSpeed,
                JumpDistance = clean(result.JumpDistance),
                SliderDistance = clean(result.SliderDistance),
                JumpTimeMs = clean(result.JumpTimeMs / clockRate),
                SliderTimeMs = clean(result.SliderTimeMs / clockRate),
                JumpCount = result.JumpCount,
                SliderCount = result.SliderCount,
                StartTimeMs = result.MapStartMs,
                EndTimeMs = result.MapEndMs,
                BreakDurationMs = result.BreakDurationMs,
                Windows = result.Windows
            };
        }

        public static double GlobalSpeed(
            OsuFeatureAccess map,
            MovementSpeedOptions? options = null)
            => Global(map, options).Speed;

        private static Computation compute(
            OsuFeatureAccess map,
            MovementSpeedOptions options,
            bool includeWindows = true)
        {
            validateOptions(options);

            var gameplay = map.Gameplay.OrderBy(o => o.StartTime).ToList();

            if (gameplay.Count == 0)
                return empty();

            double mapStart = gameplay.Min(o => o.StartTime);
            double mapEnd = gameplay.Max(o => o.EndTime);

            if (mapEnd <= mapStart)
                return empty(mapStart, mapEnd);

            var breaks = LocalDifficultyFinder.MergeBreaks(
                map.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));

            var activeMapIntervals = LocalDifficultyFinder.SubtractBreaks(
                mapStart, mapEnd, breaks);

            double activeMapMs = activeMapIntervals.Sum(i => i.End - i.Start);
            double breakMs = Math.Max(0.0, mapEnd - mapStart - activeMapMs);

            var events = new List<MovementEvent>();
            int jumpCount = 0;
            int sliderCount = 0;

            // SliderData.TravelDistance is the game's repeat-adjusted lazy travel distance.
            // It is in normalised-radius units (radius 50), so convert it to osu! pixels.
            if (options.IncludeSliderTravel)
            {
                foreach (var obj in gameplay)
                {
                    if (!obj.IsSlider || obj.SliderData?.TravelDistance is not double travel ||
                        !double.IsFinite(travel) || travel <= 0.0)
                        continue;

                    var activeParts = LocalDifficultyFinder.SubtractBreaks(
                        obj.StartTime, obj.EndTime, breaks);

                    if (activeParts.Count == 0)
                        continue;

                    double distancePixels = travel * obj.Radius / NormalisedRadius;

                    events.Add(new MovementEvent(distancePixels, true, activeParts));
                    sliderCount++;
                }
            }

            // A jump starts when the previous object ends and finishes at the next object's head.
            // ExitDistanceTo correctly uses the previous slider's end position.
            for (int i = 1; i < gameplay.Count; i++)
            {
                var previous = gameplay[i - 1];
                var current = gameplay[i];

                double gapStart = previous.EndTime;
                double gapEnd = current.StartTime;

                if (gapEnd <= gapStart)
                    continue;

                double distance = previous.ExitDistanceTo(current, stacked: true);

                if (!double.IsFinite(distance) || distance <= 0.0)
                    continue;

                var activeParts = LocalDifficultyFinder.SubtractBreaks(
                    gapStart, gapEnd, breaks);

                if (activeParts.Count == 0)
                    continue;

                events.Add(new MovementEvent(distance, false, activeParts));
                jumpCount++;
            }

            double jumpDistance = 0.0;
            double sliderDistance = 0.0;
            double jumpTime = 0.0;
            double sliderTime = 0.0;

            // Each event's full distance is distributed over its non-break time.
            // This means a break inside a transition does not make part of the jump disappear.
            foreach (var movementEvent in events)
            {
                double activeTime = movementEvent.ActiveTimeMs;
                if (activeTime <= Epsilon)
                    continue;

                if (movementEvent.IsSlider)
                {
                    sliderDistance += movementEvent.Distance;
                    sliderTime += activeTime;
                }
                else
                {
                    jumpDistance += movementEvent.Distance;
                    jumpTime += activeTime;
                }
            }

            double clockRate = Math.Max(1e-6, map.Beatmap.ClockRate);
            var windows = includeWindows
                ? buildWindows(events, mapStart, mapEnd, breaks, activeMapIntervals, clockRate, options)
                : new List<LocalMovementSpeedResult>();

            return new Computation(
                windows,
                jumpDistance,
                sliderDistance,
                jumpTime,
                sliderTime,
                jumpCount,
                sliderCount,
                mapStart,
                mapEnd,
                breakMs);
        }

        private static List<LocalMovementSpeedResult> buildWindows(
            List<MovementEvent> events,
            double mapStart,
            double mapEnd,
            IReadOnlyList<(double Start, double End)> breaks,
            IReadOnlyList<(double Start, double End)> activeMapIntervals,
            double clockRate,
            MovementSpeedOptions options)
        {
            var rawWindows = new List<(double Start, double End, double ActiveMs)>();

            double step = options.StepMs == 0.0
                ? options.WindowMs
                : Math.Min(options.StepMs, options.WindowMs);

            double start = mapStart;

            while (start < mapEnd - Epsilon)
            {
                double end = Math.Min(mapEnd, start + options.WindowMs);
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(start, end, breaks);
                double activeMs = activeWindow.Sum(i => i.End - i.Start);

                if (activeMs > Epsilon)
                    rawWindows.Add((start, end, activeMs));

                if (end >= mapEnd - Epsilon)
                    break;

                start += step;
            }

            if (rawWindows.Count == 0)
                return new List<LocalMovementSpeedResult>();

            double[] weights = calculateEffectiveWeights(rawWindows, activeMapIntervals);
            var results = new List<LocalMovementSpeedResult>(rawWindows.Count);

            for (int i = 0; i < rawWindows.Count; i++)
            {
                var window = rawWindows[i];
                var activeWindow = LocalDifficultyFinder.SubtractBreaks(
                    window.Start, window.End, breaks);

                double jumpDistance = 0.0;
                double sliderDistance = 0.0;
                double jumpTime = 0.0;
                double sliderTime = 0.0;

                foreach (var movementEvent in events)
                {
                    double eventActiveTime = movementEvent.ActiveTimeMs;
                    if (eventActiveTime <= Epsilon)
                        continue;

                    foreach (var eventPart in movementEvent.ActiveParts)
                    {
                        foreach (var windowPart in activeWindow)
                        {
                            double overlapStart = Math.Max(eventPart.Start, windowPart.Start);
                            double overlapEnd = Math.Min(eventPart.End, windowPart.End);
                            double overlapMs = overlapEnd - overlapStart;

                            if (overlapMs <= Epsilon)
                                continue;

                            double partDistance =
                                movementEvent.Distance * overlapMs / eventActiveTime;

                            if (movementEvent.IsSlider)
                            {
                                sliderDistance += partDistance;
                                sliderTime += overlapMs;
                            }
                            else
                            {
                                jumpDistance += partDistance;
                                jumpTime += overlapMs;
                            }
                        }
                    }
                }

                results.Add(new LocalMovementSpeedResult
                {
                    StartTimeMs = window.Start,
                    EndTimeMs = window.End,
                    JumpDistance = clean(jumpDistance),
                    SliderDistance = clean(sliderDistance),
                    JumpTimeMs = clean(jumpTime / clockRate),
                    SliderTimeMs = clean(sliderTime / clockRate),
                    JumpSpeed = calculateSpeed(jumpDistance, jumpTime, clockRate),
                    SliderSpeed = calculateSpeed(sliderDistance, sliderTime, clockRate),
                    Speed = calculateSpeed(
                        jumpDistance + sliderDistance,
                        jumpTime + sliderTime,
                        clockRate),
                    EffectiveDurationWeightMs = weights[i]
                });
            }

            return results;
        }

        // Splits overlapped windows' shared timeline equally, matching ObjectDensity's
        // overlap-aware weighting convention.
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

            var boundaries = new List<double>(windows.Count * 2 + activeIntervals.Count * 2);

            foreach (var window in windows)
            {
                boundaries.Add(window.Start);
                boundaries.Add(window.End);
            }

            foreach (var interval in activeIntervals)
            {
                boundaries.Add(interval.Start);
                boundaries.Add(interval.End);
            }

            boundaries.Sort();

            var unique = new List<double>();
            foreach (double boundary in boundaries)
            {
                if (unique.Count == 0 || boundary - unique[^1] > Epsilon)
                    unique.Add(boundary);
            }

            for (int i = 0; i < unique.Count - 1; i++)
            {
                double segmentStart = unique[i];
                double segmentEnd = unique[i + 1];

                if (segmentEnd - segmentStart <= Epsilon)
                    continue;

                double midpoint = (segmentStart + segmentEnd) * 0.5;
                bool active = activeIntervals.Any(
                    a => midpoint >= a.Start && midpoint < a.End);

                if (!active)
                    continue;

                var covering = new List<int>();

                for (int w = 0; w < windows.Count; w++)
                {
                    if (windows[w].Start <= midpoint && midpoint < windows[w].End)
                        covering.Add(w);
                }

                if (covering.Count == 0)
                    continue;

                double share = (segmentEnd - segmentStart) / covering.Count;

                foreach (int index in covering)
                    weights[index] += share;
            }

            return weights;
        }

        private static void validateOptions(MovementSpeedOptions options)
        {
            if (!double.IsFinite(options.WindowMs) || options.WindowMs <= 0.0)
                throw new ArgumentOutOfRangeException(
                    nameof(options), "WindowMs must be positive and finite.");

            if (!double.IsFinite(options.StepMs) || options.StepMs < 0.0)
                throw new ArgumentOutOfRangeException(
                    nameof(options), "StepMs must be non-negative and finite.");
        }

        private static double calculateSpeed(double distance, double timeMs, double clockRate)
        {
            if (!double.IsFinite(distance) ||
                !double.IsFinite(timeMs) ||
                distance <= 0.0 ||
                timeMs <= Epsilon)
                return 0.0;

            return clean(distance * 1000.0 * clockRate / timeMs);
        }

        private static double clean(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;

        private static Computation empty(double start = 0.0, double end = 0.0)
            => new(
                new List<LocalMovementSpeedResult>(),
                0, 0, 0, 0, 0, 0, start, end, 0);
    }
}
