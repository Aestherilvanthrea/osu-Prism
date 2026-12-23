#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Difficulty.Utils;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Difficulty.Skills;
using osu.Game.Rulesets.Osu.Features;
using osu.Game.Rulesets.Osu.Objects;

namespace OsuFinder.App
{
    /// <summary>
    /// Detailed osu! difficulty breakdown for a local time window of a beatmap.
    /// </summary>
    public sealed class LocalDifficultyResult
    {
        public double StartTimeMs { get; init; }
        public double EndTimeMs { get; init; }
        public double CenterTimeMs => (StartTimeMs + EndTimeMs) * 0.5;
        public double WindowMs => EndTimeMs - StartTimeMs;
        public double ActiveDurationMs { get; init; }
        public int ObjectCount { get; init; }

        public double AimDifficulty { get; init; }
        public double SpeedDifficulty { get; init; }
        public double ReadingDifficulty { get; init; }
        public double? FlashlightDifficulty { get; init; }

        /// <summary>
        /// Combined local difficulty on an osu! star-rating-equivalent scale.
        /// </summary>
        public double Difficulty { get; init; }
    }

    /// <summary>
    /// Calculates local beatmap difficulty over arbitrary time windows using the real
    /// <see cref="OsuDifficultyCalculator"/> skills (<see cref="Aim"/>, <see cref="Speed"/>,
    /// <see cref="Reading"/>, and <see cref="Flashlight"/> when enabled).
    /// </summary>
    public sealed class LocalDifficultyFinder
    {
        // osu! Aim and StrainSkill section constants.
        private const double strain_section_ms = 400.0;
        private const double strain_decay_weight = 0.9;

        // Exponential decay bases per real second from Aim, Speed, Reading, and Flashlight.
        private const double aim_decay_per_second = 0.2;
        private const double speed_decay_per_second = 0.3;
        private const double reading_decay_per_second = 0.8;
        private const double flashlight_decay_per_second = 0.15;

        // Reference effective counts to map local section-peak strain onto global osu! skill rating scale:
        //   Aim: sum_{k>=0} (0.9^k - 0.9^(k+1)) / (1 - 0.9) = 1 / (1 - 0.9) = 10.0
        //   Speed (HarmonicScale = 20, DecayExponent = 0.9): ~20.0 effective notes on standard maps
        //   Reading (HarmonicScale = 1, DecayExponent = 0.9): ~11.0 effective notes on standard maps
        //   Flashlight: 150 sections (60s reference duration)
        private const double aim_difficulty_scale = 1.0 / (1.0 - strain_decay_weight);
        private const double speed_reference_weight_sum = 20.0;
        private const double reading_reference_weight_sum = 11.0;
        private const double flashlight_reference_sections = 150.0;

        private readonly double[] diffObjectTimes;
        private readonly double[] gameplayObjectTimes;
        private readonly IReadOnlyList<(double Start, double End)> mergedBreaks;
        private readonly double playableStartMs;
        private readonly double playableEndMs;

        public OsuSkillBreakdown Breakdown { get; }
        public OsuDifficultyAttributes GlobalAttributes => Breakdown.GlobalAttributes;
        public double GlobalDifficulty => Breakdown.GlobalAttributes.StarRating;

        public LocalDifficultyFinder(OsuFeatureAccess map, IEnumerable<Mod>? mods = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            var modArray = mods?.ToArray();
            double? clockOverride = (modArray == null || modArray.Length == 0) ? map.Beatmap.ClockRate : null;

            Breakdown = OsuFinderDifficultyCalculator.CalculateSkillBreakdownFromPlayable(
                map.Beatmap.Beatmap,
                modArray,
                clockRateOverride: clockOverride
            );

            diffObjectTimes = extractDiffObjectTimes(Breakdown.DifficultyObjects);
            gameplayObjectTimes = extractGameplayObjectTimes(Breakdown.Beatmap);
            mergedBreaks = MergeBreaks(Breakdown.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
            (playableStartMs, playableEndMs) = getPlayableBounds(Breakdown.Beatmap);
        }

        public LocalDifficultyFinder(IBeatmap playableBeatmap, IEnumerable<Mod>? mods = null, double? clockRateOverride = null)
        {
            ArgumentNullException.ThrowIfNull(playableBeatmap);

            Breakdown = OsuFinderDifficultyCalculator.CalculateSkillBreakdownFromPlayable(
                playableBeatmap,
                mods,
                clockRateOverride: clockRateOverride
            );

            diffObjectTimes = extractDiffObjectTimes(Breakdown.DifficultyObjects);
            gameplayObjectTimes = extractGameplayObjectTimes(Breakdown.Beatmap);
            mergedBreaks = MergeBreaks(Breakdown.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
            (playableStartMs, playableEndMs) = getPlayableBounds(Breakdown.Beatmap);
        }

        public LocalDifficultyFinder(IWorkingBeatmap workingBeatmap, IEnumerable<Mod>? mods = null)
        {
            ArgumentNullException.ThrowIfNull(workingBeatmap);

            var calculator = new OsuFinderDifficultyCalculator(new OsuRuleset().RulesetInfo, workingBeatmap);
            Breakdown = calculator.CalculateSkillBreakdown(mods);

            diffObjectTimes = extractDiffObjectTimes(Breakdown.DifficultyObjects);
            gameplayObjectTimes = extractGameplayObjectTimes(Breakdown.Beatmap);
            mergedBreaks = MergeBreaks(Breakdown.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
            (playableStartMs, playableEndMs) = getPlayableBounds(Breakdown.Beatmap);
        }

        public LocalDifficultyFinder(OsuSkillBreakdown breakdown)
        {
            ArgumentNullException.ThrowIfNull(breakdown);

            Breakdown = breakdown;
            diffObjectTimes = extractDiffObjectTimes(Breakdown.DifficultyObjects);
            gameplayObjectTimes = extractGameplayObjectTimes(Breakdown.Beatmap);
            mergedBreaks = MergeBreaks(Breakdown.Beatmap.Breaks.Select(b => (b.StartTime, b.EndTime)));
            (playableStartMs, playableEndMs) = getPlayableBounds(Breakdown.Beatmap);
        }

        /// <summary>
        /// Calculates local difficulty for a section of width <paramref name="windowMs"/> centered at <paramref name="timeMs"/>.
        /// </summary>
        public double GetLocalDifficulty(double timeMs, double windowMs = 4000.0)
        {
            if (windowMs <= 0 || double.IsNaN(timeMs) || double.IsNaN(windowMs))
                return 0.0;

            double half = windowMs * 0.5;
            return EvaluateWindow(timeMs - half, timeMs + half).Difficulty;
        }

        /// <summary>
        /// Calculates detailed local skill difficulties for a section centered at <paramref name="timeMs"/>.
        /// </summary>
        public LocalDifficultyResult GetLocalDifficultyDetails(double timeMs, double windowMs = 4000.0)
        {
            if (windowMs <= 0 || double.IsNaN(timeMs) || double.IsNaN(windowMs))
            {
                return new LocalDifficultyResult
                {
                    StartTimeMs = timeMs,
                    EndTimeMs = timeMs,
                };
            }

            double half = windowMs * 0.5;
            return EvaluateWindow(timeMs - half, timeMs + half);
        }

        /// <summary>
        /// Calculates detailed local skill difficulties over the explicit beatmap time window [<paramref name="startTimeMs"/>, <paramref name="endTimeMs"/>].
        /// </summary>
        public LocalDifficultyResult EvaluateWindow(double startTimeMs, double endTimeMs)
        {
            if (double.IsNaN(startTimeMs) || double.IsNaN(endTimeMs) || endTimeMs <= startTimeMs || Breakdown.DifficultyObjects.Count == 0)
            {
                return new LocalDifficultyResult
                {
                    StartTimeMs = startTimeMs,
                    EndTimeMs = endTimeMs,
                };
            }

            double clampedStart = Math.Max(startTimeMs, playableStartMs);
            double clampedEnd = Math.Min(endTimeMs, playableEndMs);

            if (clampedEnd <= clampedStart)
            {
                return new LocalDifficultyResult
                {
                    StartTimeMs = startTimeMs,
                    EndTimeMs = endTimeMs,
                };
            }

            var activeIntervals = SubtractBreaks(clampedStart, clampedEnd, mergedBreaks);
            double activeDurationMs = 0.0;

            for (int i = 0; i < activeIntervals.Count; i++)
                activeDurationMs += activeIntervals[i].End - activeIntervals[i].Start;

            if (activeDurationMs <= 1e-9)
            {
                return new LocalDifficultyResult
                {
                    StartTimeMs = startTimeMs,
                    EndTimeMs = endTimeMs,
                };
            }

            int objectsInWindow = countObjectsInIntervals(gameplayObjectTimes, activeIntervals, inclusiveEnd: clampedEnd >= playableEndMs - 1e-6);

            double clockRate = Math.Max(1e-6, Breakdown.ClockRate);
            double sectionLengthMapMs = strain_section_ms * clockRate;

            bool hasFlashlight = Breakdown.FlashlightStrains != null;
            var aimPeaks = new List<(double Value, double NormalizedLength)>();
            var speedPeaks = new List<(double Value, double NormalizedLength)>();
            var readingPeaks = new List<(double Value, double NormalizedLength)>();
            var flPeaks = hasFlashlight ? new List<(double Value, double NormalizedLength)>() : null;

            foreach (var (intervalStart, intervalEnd) in activeIntervals)
            {
                double secStart = intervalStart;

                while (secStart < intervalEnd - 1e-9)
                {
                    double secEnd = Math.Min(intervalEnd, secStart + sectionLengthMapMs);
                    double normalizedLength = (secEnd - secStart) / sectionLengthMapMs;

                    int prevIdx = upperBound(diffObjectTimes, secStart) - 1;

                    double aimPeak = 0.0;
                    double speedPeak = 0.0;
                    double readingPeak = 0.0;
                    double flPeak = 0.0;

                    if (prevIdx >= 0)
                    {
                        double dtRealSec = Math.Max(0.0, (secStart - diffObjectTimes[prevIdx]) / (1000.0 * clockRate));

                        aimPeak = Breakdown.AimStrains[prevIdx] * Math.Pow(aim_decay_per_second, dtRealSec);
                        speedPeak = Breakdown.SpeedStrains[prevIdx] * Math.Pow(speed_decay_per_second, dtRealSec);
                        readingPeak = Breakdown.ReadingStrains[prevIdx] * Math.Pow(reading_decay_per_second, dtRealSec);

                        if (flPeaks != null)
                            flPeak = Breakdown.FlashlightStrains![prevIdx] * Math.Pow(flashlight_decay_per_second, dtRealSec);
                    }

                    int idx = lowerBound(diffObjectTimes, secStart);

                    while (idx < diffObjectTimes.Length && diffObjectTimes[idx] <= secEnd)
                    {
                        aimPeak = Math.Max(aimPeak, Breakdown.AimStrains[idx]);
                        speedPeak = Math.Max(speedPeak, Breakdown.SpeedStrains[idx]);
                        readingPeak = Math.Max(readingPeak, Breakdown.ReadingStrains[idx]);

                        if (flPeaks != null)
                            flPeak = Math.Max(flPeak, Breakdown.FlashlightStrains![idx]);

                        idx++;
                    }

                    aimPeaks.Add((aimPeak, normalizedLength));
                    speedPeaks.Add((speedPeak, normalizedLength));
                    readingPeaks.Add((readingPeak, normalizedLength));
                    flPeaks?.Add((flPeak, normalizedLength));

                    secStart = secEnd;
                }
            }

            double localAimStrain = aggregateSectionPeaks(aimPeaks);
            double localSpeedStrain = aggregateSectionPeaks(speedPeaks);
            double localReadingStrain = aggregateSectionPeaks(readingPeaks);
            double? localFlStrain = flPeaks != null ? aggregateSectionPeaks(flPeaks) : null;

            double aimRating = localAimStrain > 0
                ? OsuFinderDifficultyCalculator.CalculateAimDifficultyRating(localAimStrain * aim_difficulty_scale)
                : 0.0;

            double speedRating = localSpeedStrain > 0
                ? OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(localSpeedStrain * speed_reference_weight_sum)
                : 0.0;

            double readingRating = localReadingStrain > 0
                ? OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(localReadingStrain * reading_reference_weight_sum)
                : 0.0;

            double? flashlightRating = localFlStrain.HasValue
                ? (localFlStrain.Value > 0 ? OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(localFlStrain.Value * flashlight_reference_sections) : 0.0)
                : null;

            double baseAimPerf = OsuPerformanceCalculator.DifficultyToPerformance(aimRating);
            double baseSpeedPerf = HarmonicSkill.DifficultyToPerformance(speedRating);
            double baseReadingPerf = HarmonicSkill.DifficultyToPerformance(readingRating);
            double baseFlashlightPerf = flashlightRating.HasValue
                ? Flashlight.DifficultyToPerformance(flashlightRating.Value)
                : 0.0;

            double baseCognitionPerf = OsuFinderDifficultyCalculator.SumCognitionDifficulty(baseReadingPerf, baseFlashlightPerf);
            double basePerformance = DiffUtils.Norm(OsuPerformanceCalculator.PERFORMANCE_NORM_EXPONENT, baseAimPerf, baseSpeedPerf, baseCognitionPerf);
            double localStarRating = basePerformance > 0
                ? OsuFinderDifficultyCalculator.CalculateStarRating(basePerformance)
                : 0.0;

            return new LocalDifficultyResult
            {
                StartTimeMs = startTimeMs,
                EndTimeMs = endTimeMs,
                ActiveDurationMs = activeDurationMs,
                ObjectCount = objectsInWindow,
                AimDifficulty = sanitizeNonNegative(aimRating),
                SpeedDifficulty = sanitizeNonNegative(speedRating),
                ReadingDifficulty = sanitizeNonNegative(readingRating),
                FlashlightDifficulty = flashlightRating.HasValue ? sanitizeNonNegative(flashlightRating.Value) : null,
                Difficulty = sanitizeNonNegative(localStarRating),
            };
        }

        internal static IReadOnlyList<(double Start, double End)> MergeBreaks(IEnumerable<(double Start, double End)> rawBreaks)
        {
            var sorted = rawBreaks
                         .Where(b => b.End > b.Start)
                         .OrderBy(b => b.Start)
                         .ThenBy(b => b.End)
                         .ToList();

            if (sorted.Count == 0)
                return Array.Empty<(double Start, double End)>();

            var merged = new List<(double Start, double End)>(sorted.Count);
            var current = sorted[0];

            for (int i = 1; i < sorted.Count; i++)
            {
                var next = sorted[i];
                if (next.Start <= current.End)
                    current = (current.Start, Math.Max(current.End, next.End));
                else
                {
                    merged.Add(current);
                    current = next;
                }
            }

            merged.Add(current);
            return merged;
        }

        internal static List<(double Start, double End)> SubtractBreaks(
            double startMs,
            double endMs,
            IReadOnlyList<(double Start, double End)> mergedBreaks)
        {
            var result = new List<(double Start, double End)>();

            if (endMs <= startMs)
                return result;

            double cursor = startMs;

            for (int i = 0; i < mergedBreaks.Count; i++)
            {
                var (bStart, bEnd) = mergedBreaks[i];
                if (bEnd <= cursor)
                    continue;

                if (bStart >= endMs)
                    break;

                if (bStart > cursor)
                    result.Add((cursor, Math.Min(bStart, endMs)));

                cursor = Math.Max(cursor, bEnd);
                if (cursor >= endMs)
                    break;
            }

            if (cursor < endMs)
                result.Add((cursor, endMs));

            return result;
        }

        private static double aggregateSectionPeaks(List<(double Value, double NormalizedLength)> peaks)
        {
            if (peaks.Count == 0)
                return 0.0;

            peaks.Sort((a, b) => b.Value.CompareTo(a.Value));

            double weightedSum = 0.0;
            double time = 0.0;

            for (int i = 0; i < peaks.Count; i++)
            {
                double start = time;
                double end = time + peaks[i].NormalizedLength;
                double weight = DiffUtils.Pow(strain_decay_weight, start) - DiffUtils.Pow(strain_decay_weight, end);
                weightedSum += peaks[i].Value * weight;
                time = end;
            }

            double totalWeight = 1.0 - DiffUtils.Pow(strain_decay_weight, time);
            return totalWeight > 1e-12 ? weightedSum / totalWeight : 0.0;
        }

        private static double[] extractDiffObjectTimes(IReadOnlyList<OsuDifficultyHitObject> diffObjects)
        {
            var times = new double[diffObjects.Count];
            for (int i = 0; i < diffObjects.Count; i++)
                times[i] = diffObjects[i].BaseObject.StartTime;
            return times;
        }

        private static double[] extractGameplayObjectTimes(IBeatmap beatmap)
        {
            return beatmap.HitObjects
                          .Where(h => h is not Spinner)
                          .Select(h => h.StartTime)
                          .OrderBy(t => t)
                          .ToArray();
        }

        private static (double Start, double End) getPlayableBounds(IBeatmap beatmap)
        {
            if (beatmap.HitObjects.Count == 0)
                return (0.0, 0.0);

            double start = beatmap.HitObjects[0].StartTime;
            double end = beatmap.HitObjects.Max(h => h.GetEndTime());
            return (start, end);
        }

        private static int countObjectsInIntervals(double[] sortedTimes, List<(double Start, double End)> intervals, bool inclusiveEnd)
        {
            int count = 0;

            for (int i = 0; i < intervals.Count; i++)
            {
                var (start, end) = intervals[i];
                int lo = lowerBound(sortedTimes, start);
                int hi = (inclusiveEnd && i == intervals.Count - 1)
                    ? upperBound(sortedTimes, end)
                    : lowerBound(sortedTimes, end);

                if (hi > lo)
                    count += hi - lo;
            }

            return count;
        }

        internal static int lowerBound(double[] sorted, double value)
        {
            int lo = 0;
            int hi = sorted.Length;

            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (sorted[mid] < value)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            return lo;
        }

        internal static int upperBound(double[] sorted, double value)
        {
            int lo = 0;
            int hi = sorted.Length;

            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (sorted[mid] <= value)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            return lo;
        }

        private static double sanitizeNonNegative(double value)
            => double.IsFinite(value) && value > 0.0 ? value : 0.0;
    }
}