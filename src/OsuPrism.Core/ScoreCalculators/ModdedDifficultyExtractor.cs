#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Difficulty.Utils;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Aim;
using osu.Game.Rulesets.Osu.Difficulty.Evaluators.Speed;
using osu.Game.Rulesets.Osu.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Difficulty.Skills;
using osu.Game.Rulesets.Osu.Features;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Osu.Objects;

namespace OsuFinder.App
{
    /// <summary>
    /// Complete difficulty, inline {Base, HD, FL, HDFL} projections, and sub-evaluator metrics
    /// extracted in a single pass over <see cref="OsuFeatureAccess.DifficultyObjects"/> without
    /// spawning WorkingBeatmap LongRunning threads or running legacy score combo simulation.
    /// </summary>
    public sealed class ModdedDifficultySummary
    {
        // --- Inline Star Rating projections across visibility/memory mods ---
        public double StarsBase { get; init; }
        public double StarsHd { get; init; }
        public double StarsFl { get; init; }
        public double StarsHdFl { get; init; }

        // --- Core osu! skill difficulty ratings ---
        public double AimRating { get; init; }
        public double AimNoSlidersRating { get; init; }
        public double SliderAimDelta => Math.Max(0.0, AimRating - AimNoSlidersRating);
        public double SliderFactor { get; init; }
        public double SpeedRating { get; init; }
        public double ReadingBaseRating { get; init; }
        public double ReadingHdRating { get; init; }
        public double FlashlightBaseRating { get; init; }
        public double FlashlightHdRating { get; init; }

        // --- Strain counts & relevant note counts ---
        public double AimDifficultStrainCount { get; init; }
        public double AimDifficultSliderCount { get; init; }
        public double SpeedDifficultStrainCount { get; init; }
        public double SpeedNoteCount { get; init; }
        public double ReadingDifficultNoteCount { get; init; }

        // --- Sub-evaluator breakdown (for the 16+1 Multi-Label Skillsets) ---
        public double SnapAimMean { get; init; }
        public double SnapAimP95 { get; init; }
        public double FlowAimMean { get; init; }
        public double FlowAimP95 { get; init; }
        public double AgilityMean { get; init; }
        public double AgilityP95 { get; init; }
        public double FlowShare { get; init; }

        public double RawSpeedMean { get; init; }
        public double RawSpeedP95 { get; init; }
        public double RhythmComplexityMean { get; init; }
        public double RhythmComplexityP95 { get; init; }

        // --- Pacing / diff-spike ratios & visual overlap density ---
        public double AimSpikeRatio { get; init; }
        public double SpeedSpikeRatio { get; init; }
        public double MeanVisibleObjects { get; init; }
        public int MaxVisibleObjects { get; init; }

        /// <summary>
        /// Ready-to-use <see cref="OsuSkillBreakdown"/> matching the caller's active mods,
        /// allowing <see cref="LocalDifficultyFinder"/> to run without recalculating skills.
        /// </summary>
        public OsuSkillBreakdown Breakdown { get; init; } = null!;
    }

    public static class ModdedDifficultyExtractor
    {
        // Multipliers matching Aim.cs lines 59-61.
        private const double SkillMultiplierSnap = 70.9;
        private const double SkillMultiplierAgility = 2.35;
        private const double SkillMultiplierFlow = 242.0;

        /// <summary>
        /// Canonical osu!standard mod bitmask helper:
        /// EZ = 2, HD = 8, HR = 16, DT = 64 (NC=512 folded), HT = 256, FL = 1024.
        /// Non-mechanical mods (NF=1, SD=32, PF=16384, SO=4096) are ignored.
        /// </summary>
        public static Mod[] CreateModsFromBitmask(int modMask)
        {
            bool hasEz = (modMask & 2) != 0;
            bool hasHr = (modMask & 16) != 0 && !hasEz;
            bool hasDt = ((modMask & 64) != 0) || ((modMask & 512) != 0);
            bool hasHt = (modMask & 256) != 0 && !hasDt;
            bool hasHd = (modMask & 8) != 0;
            bool hasFl = (modMask & 1024) != 0;

            var list = new List<Mod>(4);
            if (hasEz) list.Add(new OsuModEasy());
            if (hasHr) list.Add(new OsuModHardRock());
            if (hasDt) list.Add(new OsuModDoubleTime());
            if (hasHt) list.Add(new OsuModHalfTime());
            if (hasHd) list.Add(new OsuModHidden());
            if (hasFl) list.Add(new OsuModFlashlight());
            return list.ToArray();
        }

        public static int ToCanonicalBitmask(IEnumerable<Mod>? mods)
        {
            if (mods == null)
                return 0;

            int mask = 0;
            foreach (var m in mods)
            {
                switch (m)
                {
                    case OsuModEasy:
                        mask |= 2;
                        break;
                    case OsuModHidden:
                        mask |= 8;
                        break;
                    case OsuModHardRock:
                        mask |= 16;
                        break;
                    case OsuModDoubleTime: // includes OsuModNightcore subclass
                        mask |= 64;
                        break;
                    case OsuModHalfTime: // includes OsuModDaycore subclass
                        mask |= 256;
                        break;
                    case OsuModFlashlight:
                        mask |= 1024;
                        break;
                }
            }

            // Enforce mutual exclusion rules: EZ vs HR, DT vs HT.
            if ((mask & 2) != 0 && (mask & 16) != 0)
                mask &= ~16;
            if ((mask & 64) != 0 && (mask & 256) != 0)
                mask &= ~256;

            return mask;
        }

        /// <summary>
        /// Evaluates all skills, inline {Base, HD, FL, HDFL} ratings, and sub-evaluators from an
        /// already-constructed <see cref="OsuFeatureAccess"/>.
        /// </summary>
        public static ModdedDifficultySummary Extract(OsuFeatureAccess map, IReadOnlyList<Mod>? activeMods = null)
        {
            ArgumentNullException.ThrowIfNull(map);

            IBeatmap playable = map.Beatmap.Beatmap;
            double clockRate = map.Beatmap.ClockRate;
            var requestedMods = activeMods?.ToArray() ?? Array.Empty<Mod>();

            bool activeHasHd = requestedMods.Any(m => m is OsuModHidden);
            bool activeHasFl = requestedMods.Any(m => m is OsuModFlashlight);

            // Mechanical-only mod array (strips HD and FL so base skills evaluate cleanly).
            Mod[] mechMods = requestedMods
                .Where(m => m is not OsuModHidden && m is not OsuModFlashlight)
                .ToArray();

            var diffObjects = map.DifficultyObjects;
            int totalHits = playable.HitObjects.Count;
            var (meanVis, maxVis) = computeVisibleObjectStats(map.Gameplay, map.Beatmap.TimePreempt);

            if (totalHits == 0 || diffObjects.Count == 0)
            {
                var emptyAttrs = new OsuDifficultyAttributes
                {
                    Mods = requestedMods,
                    FlashlightDifficulty = activeHasFl ? 0.0 : null
                };

                var emptyBreakdown = new OsuSkillBreakdown(
                    playable,
                    requestedMods,
                    clockRate,
                    Array.Empty<OsuDifficultyHitObject>(),
                    Array.Empty<double>(),
                    Array.Empty<double>(),
                    Array.Empty<double>(),
                    Array.Empty<double>(),
                    activeHasFl ? Array.Empty<double>() : null,
                    emptyAttrs);

                return new ModdedDifficultySummary
                {
                    SliderFactor = 1.0,
                    MeanVisibleObjects = meanVis,
                    MaxVisibleObjects = maxVis,
                    Breakdown = emptyBreakdown
                };
            }

            Mod[] modsHd = mechMods.Append<Mod>(new OsuModHidden()).ToArray();
            Mod[] modsFl = mechMods.Append<Mod>(new OsuModFlashlight()).ToArray();
            Mod[] modsHdFl = mechMods.Concat(new Mod[] { new OsuModHidden(), new OsuModFlashlight() }).ToArray();

            var aim = new Aim(mechMods, true);
            var aimNoSliders = new Aim(mechMods, false);
            var speed = new Speed(mechMods);
            var readingBase = new Reading(mechMods);
            var flashlightBase = new Flashlight(modsFl, totalHits);

            var readingHd = new Reading(modsHd);
            var flashlightHd = new Flashlight(modsHdFl, totalHits);

            int n = diffObjects.Count;
            var snapVals = new List<double>(n);
            var flowVals = new List<double>(n);
            var agilityVals = new List<double>(n);
            var rawSpeedVals = new List<double>(n);
            var rhythmVals = new List<double>(n);

            // Ensure non-HD fade-in values are active during the base pass (in case playable had OsuModHidden applied).
            List<(OsuHitObject Obj, double SavedFadeIn)>? restoredIfPlayableWasHd = null;
            if (activeHasHd)
                restoredIfPlayableWasHd = setStandardFadeIn(playable);

            for (int i = 0; i < n; i++)
            {
                var d = diffObjects[i];
                aim.Process(d);
                aimNoSliders.Process(d);
                speed.Process(d);
                readingBase.Process(d);
                flashlightBase.Process(d);

                if (d.BaseObject is not Spinner)
                {
                    double snap = SnapAimEvaluator.EvaluateDifficultyOf(d, true) * SkillMultiplierSnap;
                    double flow = FlowAimEvaluator.EvaluateDifficultyOf(d, true) * SkillMultiplierFlow;
                    double agil = AgilityEvaluator.EvaluateDifficultyOf(d) * SkillMultiplierAgility;
                    double spd = SpeedEvaluator.EvaluateDifficultyOf(d);
                    double rhy = RhythmEvaluator.EvaluateDifficultyOf(d);

                    if (double.IsFinite(snap) && snap > 0.0) snapVals.Add(snap);
                    if (double.IsFinite(flow) && flow > 0.0) flowVals.Add(flow);
                    if (double.IsFinite(agil) && agil > 0.0) agilityVals.Add(agil);
                    if (double.IsFinite(spd) && spd > 0.0) rawSpeedVals.Add(spd);
                    if (double.IsFinite(rhy) && rhy > 1.0) rhythmVals.Add(rhy - 1.0);
                    else if (double.IsFinite(rhy)) rhythmVals.Add(0.0);
                }
            }

            // Temporarily apply OsuModHidden circle fade-in rule (TimePreempt * 0.4) for exact HD Reading & HDFL evaluation.
            var savedFadeIns = applyHiddenFadeIn(playable);
            try
            {
                for (int i = 0; i < n; i++)
                {
                    var d = diffObjects[i];
                    readingHd.Process(d);
                    flashlightHd.Process(d);
                }
            }
            finally
            {
                restoreFadeIn(savedFadeIns);
                if (restoredIfPlayableWasHd != null)
                    restoreFadeIn(restoredIfPlayableWasHd);
            }

            double aimDiffVal = aim.DifficultyValue();
            double aimNoSlidersDiffVal = aimNoSliders.DifficultyValue();
            double speedDiffVal = speed.DifficultyValue();
            double readBaseDiffVal = readingBase.DifficultyValue();
            double readHdDiffVal = readingHd.DifficultyValue();
            double flBaseDiffVal = flashlightBase.DifficultyValue();
            double flHdDiffVal = flashlightHd.DifficultyValue();

            double aimRating = OsuFinderDifficultyCalculator.CalculateAimDifficultyRating(aimDiffVal);
            double aimNoSlidersRating = OsuFinderDifficultyCalculator.CalculateAimDifficultyRating(aimNoSlidersDiffVal);
            double sliderFactor = aimDiffVal > 0 ? aimNoSlidersRating / aimRating : 1.0;

            double speedRating = OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(speedDiffVal);
            double readBaseRating = OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(readBaseDiffVal);
            double readHdRating = OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(readHdDiffVal);
            double flBaseRating = OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(flBaseDiffVal);
            double flHdRating = OsuFinderDifficultyCalculator.CalculateSkillDifficultyRating(flHdDiffVal);

            double aimPerf = OsuPerformanceCalculator.DifficultyToPerformance(aimRating);
            double speedPerf = HarmonicSkill.DifficultyToPerformance(speedRating);
            double readBasePerf = HarmonicSkill.DifficultyToPerformance(readBaseRating);
            double readHdPerf = HarmonicSkill.DifficultyToPerformance(readHdRating);
            double flBasePerf = Flashlight.DifficultyToPerformance(flBaseRating);
            double flHdPerf = Flashlight.DifficultyToPerformance(flHdRating);

            double cogBase = OsuFinderDifficultyCalculator.SumCognitionDifficulty(readBasePerf, 0.0);
            double cogHd = OsuFinderDifficultyCalculator.SumCognitionDifficulty(readHdPerf, 0.0);
            double cogFl = OsuFinderDifficultyCalculator.SumCognitionDifficulty(readBasePerf, flBasePerf);
            double cogHdFl = OsuFinderDifficultyCalculator.SumCognitionDifficulty(readHdPerf, flHdPerf);

            double normExp = OsuPerformanceCalculator.PERFORMANCE_NORM_EXPONENT;
            double starsBase = OsuFinderDifficultyCalculator.CalculateStarRating(DiffUtils.Norm(normExp, aimPerf, speedPerf, cogBase));
            double starsHd = OsuFinderDifficultyCalculator.CalculateStarRating(DiffUtils.Norm(normExp, aimPerf, speedPerf, cogHd));
            double starsFl = OsuFinderDifficultyCalculator.CalculateStarRating(DiffUtils.Norm(normExp, aimPerf, speedPerf, cogFl));
            double starsHdFl = OsuFinderDifficultyCalculator.CalculateStarRating(DiffUtils.Norm(normExp, aimPerf, speedPerf, cogHdFl));

            double aimStrainCount = aim.CountTopWeightedStrains(aimDiffVal);
            double speedStrainCount = speed.CountTopWeightedObjectDifficulties(speedDiffVal);
            var activeReadingSkill = activeHasHd ? readingHd : readingBase;
            double activeReadDiffVal = activeHasHd ? readHdDiffVal : readBaseDiffVal;
            double readNoteCount = activeReadingSkill.CountTopWeightedObjectDifficulties(activeReadDiffVal);
            double speedNotes = speed.RelevantObjectCount();
            double difficultSliders = aim.GetDifficultSliders();

            double[] aimStrains = aim.GetObjectDifficulties().ToArray();
            double[] aimNoSlidersStrains = aimNoSliders.GetObjectDifficulties().ToArray();
            double[] speedStrains = speed.GetObjectDifficulties().ToArray();
            double[] activeReadingStrains = activeReadingSkill.GetObjectDifficulties().ToArray();
            double[]? activeFlStrains = activeHasFl
                ? (activeHasHd ? flashlightHd : flashlightBase).GetObjectDifficulties().ToArray()
                : null;

            double activeStarRating = (activeHasHd, activeHasFl) switch
            {
                (false, false) => starsBase,
                (true, false) => starsHd,
                (false, true) => starsFl,
                (true, true) => starsHdFl
            };

            double activeReadRating = activeHasHd ? readHdRating : readBaseRating;
            double? activeFlRating = activeHasFl ? (activeHasHd ? flHdRating : flBaseRating) : null;

            var globalAttributes = new OsuDifficultyAttributes
            {
                StarRating = activeStarRating,
                Mods = requestedMods,
                AimDifficulty = aimRating,
                AimDifficultSliderCount = difficultSliders,
                SpeedDifficulty = speedRating,
                SpeedNoteCount = speedNotes,
                FlashlightDifficulty = activeFlRating,
                ReadingDifficulty = activeReadRating,
                SliderFactor = sliderFactor,
                AimDifficultStrainCount = aimStrainCount,
                SpeedDifficultStrainCount = speedStrainCount,
                ReadingDifficultNoteCount = readNoteCount,
                MaxCombo = playable.GetMaxCombo(),
                HitCircleCount = map.Beatmap.CircleCount,
                SliderCount = map.Beatmap.SliderCount,
                SpinnerCount = map.Beatmap.SpinnerCount
            };

            var breakdown = new OsuSkillBreakdown(
                playable,
                requestedMods,
                clockRate,
                diffObjects,
                aimStrains,
                aimNoSlidersStrains,
                speedStrains,
                activeReadingStrains,
                activeFlStrains,
                globalAttributes);

            var (snapMean, snapP95) = summarizeMeanAndP95(snapVals);
            var (flowMean, flowP95) = summarizeMeanAndP95(flowVals);
            var (agilMean, agilP95) = summarizeMeanAndP95(agilityVals);
            var (spdMean, spdP95) = summarizeMeanAndP95(rawSpeedVals);
            var (rhyMean, rhyP95) = summarizeMeanAndP95(rhythmVals);

            double flowShare = (flowP95 + snapP95) > 1e-9 ? flowP95 / (flowP95 + snapP95) : 0.0;
            double aimSpikeRatio = computeSpikeRatio(aimStrains);
            double speedSpikeRatio = computeSpikeRatio(speedStrains);

            return new ModdedDifficultySummary
            {
                StarsBase = clean(starsBase),
                StarsHd = clean(starsHd),
                StarsFl = clean(starsFl),
                StarsHdFl = clean(starsHdFl),
                AimRating = clean(aimRating),
                AimNoSlidersRating = clean(aimNoSlidersRating),
                SliderFactor = clean(sliderFactor),
                SpeedRating = clean(speedRating),
                ReadingBaseRating = clean(readBaseRating),
                ReadingHdRating = clean(readHdRating),
                FlashlightBaseRating = clean(flBaseRating),
                FlashlightHdRating = clean(flHdRating),
                AimDifficultStrainCount = clean(aimStrainCount),
                AimDifficultSliderCount = clean(difficultSliders),
                SpeedDifficultStrainCount = clean(speedStrainCount),
                SpeedNoteCount = clean(speedNotes),
                ReadingDifficultNoteCount = clean(readNoteCount),
                SnapAimMean = clean(snapMean),
                SnapAimP95 = clean(snapP95),
                FlowAimMean = clean(flowMean),
                FlowAimP95 = clean(flowP95),
                AgilityMean = clean(agilMean),
                AgilityP95 = clean(agilP95),
                FlowShare = Math.Clamp(clean(flowShare), 0.0, 1.0),
                RawSpeedMean = clean(spdMean),
                RawSpeedP95 = clean(spdP95),
                RhythmComplexityMean = clean(rhyMean),
                RhythmComplexityP95 = clean(rhyP95),
                AimSpikeRatio = clean(aimSpikeRatio),
                SpeedSpikeRatio = clean(speedSpikeRatio),
                MeanVisibleObjects = clean(meanVis),
                MaxVisibleObjects = maxVis,
                Breakdown = breakdown
            };
        }

        private static (double Mean, int Max) computeVisibleObjectStats(
            IReadOnlyList<HitObjectFeatures> gameplay,
            double timePreempt)
        {
            if (gameplay.Count == 0)
                return (0.0, 0);

            // Two-pointer sweep over gameplay objects sorted by StartTime.
            int left = 0;
            long sumVisible = 0;
            int maxVisible = 0;

            for (int i = 0; i < gameplay.Count; i++)
            {
                double t = gameplay[i].StartTime;
                while (left < i && gameplay[left].EndTime < t - timePreempt - 1.0)
                    left++;

                int vis = 0;
                for (int j = left; j < gameplay.Count; j++)
                {
                    if (gameplay[j].AppearTime > t)
                        break;
                    if (gameplay[j].EndTime >= t)
                        vis++;
                }

                sumVisible += vis;
                if (vis > maxVisible)
                    maxVisible = vis;
            }

            return ((double)sumVisible / gameplay.Count, maxVisible);
        }

        private static (double Mean, double P95) summarizeMeanAndP95(List<double> values)
        {
            if (values.Count == 0)
                return (0.0, 0.0);

            double sum = 0.0;
            for (int i = 0; i < values.Count; i++)
                sum += values[i];
            double mean = sum / values.Count;

            values.Sort();
            int idx = Math.Min(values.Count - 1, (int)Math.Floor(0.95 * (values.Count - 1)));
            return (mean, values[idx]);
        }

        private static double computeSpikeRatio(double[] strains)
        {
            if (strains.Length == 0)
                return 1.0;

            double sum = 0.0;
            double max = 0.0;
            int count = 0;

            for (int i = 0; i < strains.Length; i++)
            {
                double v = strains[i];
                if (double.IsFinite(v) && v > 1e-9)
                {
                    sum += v;
                    count++;
                    if (v > max)
                        max = v;
                }
            }

            if (count == 0 || sum <= 1e-9)
                return 1.0;

            double mean = sum / count;
            return mean > 1e-9 ? max / mean : 1.0;
        }

        private static List<(OsuHitObject Obj, double SavedFadeIn)> applyHiddenFadeIn(IBeatmap beatmap)
        {
            var saved = new List<(OsuHitObject, double)>(beatmap.HitObjects.Count * 2);
            foreach (var obj in beatmap.HitObjects.OfType<OsuHitObject>())
                applyRecursive(obj, saved);
            return saved;

            static void applyRecursive(OsuHitObject osuObj, List<(OsuHitObject, double)> list)
            {
                if (osuObj is not Slider)
                {
                    list.Add((osuObj, osuObj.TimeFadeIn));
                    osuObj.TimeFadeIn = osuObj.TimePreempt * OsuModHidden.FADE_IN_DURATION_MULTIPLIER;
                }

                foreach (var nested in osuObj.NestedHitObjects.OfType<OsuHitObject>())
                    applyRecursive(nested, list);
            }
        }

        private static List<(OsuHitObject Obj, double SavedFadeIn)> setStandardFadeIn(IBeatmap beatmap)
        {
            var saved = new List<(OsuHitObject, double)>(beatmap.HitObjects.Count * 2);
            foreach (var obj in beatmap.HitObjects.OfType<OsuHitObject>())
                resetRecursive(obj, saved);
            return saved;

            static void resetRecursive(OsuHitObject osuObj, List<(OsuHitObject, double)> list)
            {
                if (osuObj is not Slider)
                {
                    list.Add((osuObj, osuObj.TimeFadeIn));
                    osuObj.TimeFadeIn = 400.0 * Math.Min(1.0, osuObj.TimePreempt / OsuHitObject.PREEMPT_MIN);
                }

                foreach (var nested in osuObj.NestedHitObjects.OfType<OsuHitObject>())
                    resetRecursive(nested, list);
            }
        }

        private static void restoreFadeIn(List<(OsuHitObject Obj, double SavedFadeIn)> saved)
        {
            for (int i = 0; i < saved.Count; i++)
                saved[i].Obj.TimeFadeIn = saved[i].SavedFadeIn;
        }

        private static double clean(double value)
            => double.IsFinite(value) && value >= 0.0 ? value : 0.0;
    }
}
