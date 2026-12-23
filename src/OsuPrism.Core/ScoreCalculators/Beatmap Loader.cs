// Turns a .osu file into a *playable* osu!standard beatmap (defaults applied, stacking applied, slider
// nested objects generated). OsuFeatureAccess.FromBeatmap() needs exactly this.
#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.IO;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Skinning;

namespace OsuFinder.App
{
    public static class BeatmapLoader
    {
        private static readonly OsuRuleset sharedRuleset = new OsuRuleset();

        static BeatmapLoader()
        {
            // Register a single shared AssemblyRulesetStore once per process instead of
            // scanning all assemblies via reflection on every single .osu file decode!
            Decoder.RegisterDependencies(new AssemblyRulesetStore());
        }

        /// <summary>Reads a .osu file and returns the processed osu!standard beatmap (with optional mods applied).</summary>
        public static IBeatmap Load(string osuFilePath, IReadOnlyList<Mod> mods = null)
        {
            var decoded = DecodeFromFile(osuFilePath);
            return ConvertToPlayable(decoded, mods);
        }

        /// <summary>
        /// Synchronously decodes a .osu file once without spawning WorkingBeatmap background LongRunning threads.
        /// Note: When converting multiple mod variants from the same decoded Beatmap, always convert HardRock LAST
        /// because OsuModHardRock reflects SliderPath control points in place.
        /// </summary>
        public static Beatmap DecodeFromFile(string osuFilePath)
        {
            using var stream = File.OpenRead(osuFilePath);
            using var reader = new LineBufferedReader(stream);
            var decoded = Decoder.GetDecoder<Beatmap>(reader).Decode(reader);
            decoded.BeatmapInfo.Ruleset = sharedRuleset.RulesetInfo;
            return decoded;
        }

        /// <summary>
        /// Synchronously converts a decoded <see cref="IBeatmap"/> into a playable osu!standard beatmap with the given mods,
        /// executing the exact same pipeline as <see cref="WorkingBeatmap.GetPlayableBeatmap(osu.Game.Rulesets.IRulesetInfo, IReadOnlyList{Mod}, CancellationToken)"/>
        /// without allocating a LongRunning OS thread.
        /// </summary>
        public static IBeatmap ConvertToPlayable(IBeatmap decodedBeatmap, IReadOnlyList<Mod> mods = null)
        {
            var modList = mods ?? Array.Empty<Mod>();
            var rulesetInstance = new OsuRuleset();
            var converter = rulesetInstance.CreateBeatmapConverter(decodedBeatmap);

            if (decodedBeatmap.HitObjects.Count > 0 && !converter.CanConvert())
                throw new InvalidOperationException("Beatmap cannot be converted for osu!standard.");

            foreach (var mod in modList.OfType<IApplicableToBeatmapConverter>())
                mod.ApplyToBeatmapConverter(converter);

            IBeatmap converted = converter.Convert(CancellationToken.None);

            foreach (var mod in modList.OfType<IApplicableAfterBeatmapConversion>())
                mod.ApplyToBeatmap(converted);

            if (modList.Any(m => m is IApplicableToDifficulty))
            {
                foreach (var mod in modList.OfType<IApplicableToDifficulty>())
                    mod.ApplyToDifficulty(converted.Difficulty);
            }

            var processor = rulesetInstance.CreateBeatmapProcessor(converted);
            if (processor != null)
            {
                foreach (var mod in modList.OfType<IApplicableToBeatmapProcessor>())
                    mod.ApplyToBeatmapProcessor(processor);

                processor.PreProcess();
            }

            foreach (var obj in converted.HitObjects)
                obj.ApplyDefaults(converted.ControlPointInfo, converted.Difficulty, CancellationToken.None);

            foreach (var mod in modList.OfType<IApplicableToHitObject>())
            {
                foreach (var obj in converted.HitObjects)
                    mod.ApplyToHitObject(obj);
            }

            processor?.PostProcess();

            foreach (var mod in modList.OfType<IApplicableToBeatmap>())
                mod.ApplyToBeatmap(converted);

            return converted;
        }
    }
}

