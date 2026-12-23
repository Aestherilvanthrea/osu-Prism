using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Beatmaps;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Difficulty.Preprocessing;
using osu.Game.Rulesets.Difficulty.Skills;
using osu.Game.Rulesets.Difficulty.Utils;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Difficulty.Preprocessing;
using osu.Game.Rulesets.Osu.Difficulty.Skills;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Skinning;
using osu.Game.Utils;

namespace osu.Game.Rulesets.Osu.Difficulty
{
    public sealed class OsuSkillBreakdown
    {
        public IBeatmap Beatmap { get; }
        public IReadOnlyList<Mod> Mods { get; }
        public double ClockRate { get; }
        public IReadOnlyList<OsuDifficultyHitObject> DifficultyObjects { get; }
        public IReadOnlyList<double> AimStrains { get; }
        public IReadOnlyList<double> AimNoSlidersStrains { get; }
        public IReadOnlyList<double> SpeedStrains { get; }
        public IReadOnlyList<double> ReadingStrains { get; }
        public IReadOnlyList<double>? FlashlightStrains { get; }
        public OsuDifficultyAttributes GlobalAttributes { get; }

        public OsuSkillBreakdown(
            IBeatmap beatmap,
            IReadOnlyList<Mod> mods,
            double clockRate,
            IReadOnlyList<OsuDifficultyHitObject> difficultyObjects,
            IReadOnlyList<double> aimStrains,
            IReadOnlyList<double> aimNoSlidersStrains,
            IReadOnlyList<double> speedStrains,
            IReadOnlyList<double> readingStrains,
            IReadOnlyList<double>? flashlightStrains,
            OsuDifficultyAttributes globalAttributes)
        {
            Beatmap = beatmap;
            Mods = mods;
            ClockRate = clockRate;
            DifficultyObjects = difficultyObjects;
            AimStrains = aimStrains;
            AimNoSlidersStrains = aimNoSlidersStrains;
            SpeedStrains = speedStrains;
            ReadingStrains = readingStrains;
            FlashlightStrains = flashlightStrains;
            GlobalAttributes = globalAttributes;
        }
    }

    public class OsuFinderDifficultyCalculator : OsuDifficultyCalculator
    {
        private double? clockRateOverride;

        public OsuFinderDifficultyCalculator(IRulesetInfo ruleset, IWorkingBeatmap beatmap)
            : base(ruleset, beatmap)
        {
        }

        public OsuSkillBreakdown CalculateSkillBreakdown(IEnumerable<Mod>? mods = null, CancellationToken cancellationToken = default)
        {
            var modArray = (mods ?? Array.Empty<Mod>()).Select(m => m.DeepClone()).ToArray();
            var playableBeatmap = WorkingBeatmap.GetPlayableBeatmap(new OsuRuleset().RulesetInfo, modArray, cancellationToken);
            return calculateSkillBreakdownInternal(playableBeatmap, modArray, cancellationToken);
        }

        public static OsuSkillBreakdown CalculateSkillBreakdownFromPlayable(
            IBeatmap playableBeatmap,
            IEnumerable<Mod>? mods = null,
            double? clockRateOverride = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(playableBeatmap);

            var modArray = (mods ?? Array.Empty<Mod>()).Select(m => m.DeepClone()).ToArray();
            var working = new PlayableWorkingBeatmap(playableBeatmap);
            var calculator = new OsuFinderDifficultyCalculator(new OsuRuleset().RulesetInfo, working)
            {
                clockRateOverride = clockRateOverride
            };

            return calculator.calculateSkillBreakdownInternal(playableBeatmap, modArray, cancellationToken);
        }

        private OsuSkillBreakdown calculateSkillBreakdownInternal(IBeatmap playableBeatmap, Mod[] mods, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var skills = CreateSkills(playableBeatmap, mods);
            double effectiveClockRate = clockRateOverride ?? ModUtils.CalculateRateWithMods(mods);

            if (playableBeatmap.HitObjects.Count == 0)
            {
                var emptyAttributes = (OsuDifficultyAttributes)CreateDifficultyAttributes(playableBeatmap, mods, skills);
                return new OsuSkillBreakdown(
                    playableBeatmap,
                    mods,
                    effectiveClockRate,
                    Array.Empty<OsuDifficultyHitObject>(),
                    Array.Empty<double>(),
                    Array.Empty<double>(),
                    Array.Empty<double>(),
                    Array.Empty<double>(),
                    mods.Any(m => m is OsuModFlashlight) ? Array.Empty<double>() : null,
                    emptyAttributes
                );
            }

            var diffObjects = SortObjects(CreateDifficultyHitObjects(playableBeatmap, mods))
                              .Cast<OsuDifficultyHitObject>()
                              .ToList();

            foreach (var hitObject in diffObjects)
            {
                foreach (var skill in skills)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    skill.Process(hitObject);
                }
            }

            var attributes = (OsuDifficultyAttributes)CreateDifficultyAttributes(playableBeatmap, mods, skills);

            var aim = skills.OfType<Aim>().Single(a => a.IncludeSliders);
            var aimWithoutSliders = skills.OfType<Aim>().Single(a => !a.IncludeSliders);
            var speed = skills.OfType<Speed>().Single();
            var reading = skills.OfType<Reading>().Single();
            var flashlight = skills.OfType<Flashlight>().SingleOrDefault();

            return new OsuSkillBreakdown(
                playableBeatmap,
                mods,
                effectiveClockRate,
                diffObjects,
                aim.GetObjectDifficulties().ToArray(),
                aimWithoutSliders.GetObjectDifficulties().ToArray(),
                speed.GetObjectDifficulties().ToArray(),
                reading.GetObjectDifficulties().ToArray(),
                flashlight?.GetObjectDifficulties().ToArray(),
                attributes
            );
        }

        public static double CalculateAimDifficultyRating(double difficultyValue) => DiffUtils.Pow(difficultyValue, 0.63) * 0.02275;

        public static double CalculateSkillDifficultyRating(double difficultyValue) => Math.Sqrt(difficultyValue) * 0.0675;

        public static double CalculateStarRating(double basePerformance) => Math.Cbrt(basePerformance * OsuPerformanceCalculator.PERFORMANCE_BASE_MULTIPLIER);

        protected override IEnumerable<DifficultyHitObject> CreateDifficultyHitObjects(IBeatmap beatmap, Mod[] mods)
        {
            List<DifficultyHitObject> objects = new List<DifficultyHitObject>(beatmap.HitObjects.Count);

            double clockRate = clockRateOverride ?? ModUtils.CalculateRateWithMods(mods);

            for (int i = 1; i < beatmap.HitObjects.Count; i++)
            {
                objects.Add(new OsuDifficultyHitObject(beatmap.HitObjects[i], beatmap.HitObjects[i - 1], clockRate, objects, objects.Count));
            }

            return objects;
        }

        private sealed class PlayableWorkingBeatmap : WorkingBeatmap
        {
            private readonly IBeatmap playableBeatmap;

            public PlayableWorkingBeatmap(IBeatmap playableBeatmap)
                : base(playableBeatmap.BeatmapInfo ?? new BeatmapInfo(), null)
            {
                this.playableBeatmap = playableBeatmap;
            }

            public override IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken token) => playableBeatmap;

            protected override IBeatmap GetBeatmap() => playableBeatmap;
            public override Texture GetBackground() => null!;
            public override Stream GetStream(string storagePath) => null!;
            protected override Track GetBeatmapTrack() => null!;
            protected override ISkin GetSkin() => null!;
        }
    }
}
