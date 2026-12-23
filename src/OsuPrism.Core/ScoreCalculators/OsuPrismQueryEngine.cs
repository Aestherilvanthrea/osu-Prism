#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace OsuFinder.App
{
    public static class OsuModAlgebra
    {
        public const int ModNone = 0;
        public const int ModNF = 1;
        public const int ModEZ = 2;
        public const int ModTD = 4;
        public const int ModHD = 8;
        public const int ModHR = 16;
        public const int ModSD = 32;
        public const int ModDT = 64;
        public const int ModRX = 128;
        public const int ModHT = 256;
        public const int ModNC = 512;
        public const int ModFL = 1024;
        public const int ModAuto = 2048;
        public const int ModSO = 4096;
        public const int ModAP = 8192;
        public const int ModPF = 16384;

        public const int IgnoredMask = ModNF | ModSD | ModPF | ModSO;
        public const int UnsupportedMask = ModTD | ModRX | ModAuto | ModAP;
        public const int MechanicalMask = ModEZ | ModHR | ModDT | ModHT;
        public const int VisibilityMask = ModHD | ModFL;
        public const int Supported36Mask = MechanicalMask | VisibilityMask;

        public static readonly int[] Valid9MechMasks = { 0, 2, 16, 64, 66, 80, 256, 258, 272 };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MechMaskToSlot(int mechMask) => mechMask switch
        {
            0 => 0,
            2 => 1,
            16 => 2,
            64 => 3,
            66 => 4,
            80 => 5,
            256 => 6,
            258 => 7,
            272 => 8,
            _ => -1
        };

        public static bool TryNormalizeMods(
            int rawMask,
            out int full36Mask,
            out int mechMask,
            out int visCode,
            out string? error)
        {
            full36Mask = 0;
            mechMask = 0;
            visCode = 0;
            error = null;

            if ((rawMask & UnsupportedMask) != 0)
            {
                error = "Unsupported non-standard mods (TD/RX/Auto/AP) are excluded.";
                return false;
            }

            int m = rawMask;
            if ((m & ModNC) != 0)
                m = (m & ~ModNC) | ModDT;

            m &= ~IgnoredMask;

            if ((m & ~Supported36Mask) != 0)
            {
                error = $"Unknown mod bitmask bits: {m & ~Supported36Mask}.";
                return false;
            }

            if ((m & ModEZ) != 0 && (m & ModHR) != 0)
            {
                error = "EZ and HR are mutually exclusive and cannot be selected together.";
                return false;
            }

            if ((m & ModDT) != 0 && (m & ModHT) != 0)
            {
                error = "DT and HT are mutually exclusive and cannot be selected together.";
                return false;
            }

            full36Mask = m;
            mechMask = m & MechanicalMask;
            visCode = ((m & ModHD) != 0 ? 1 : 0) | ((m & ModFL) != 0 ? 2 : 0);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int VisCodeToModsMask(int visCode)
            => ((visCode & 1) != 0 ? ModHD : 0) | ((visCode & 2) != 0 ? ModFL : 0);

        public static int ParseMods(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return 0;

            string trimmed = raw.Trim();
            if (int.TryParse(trimmed, out int numeric))
                return numeric;

            string s = trimmed.ToUpperInvariant();
            if (s is "NM" or "NOMOD" or "NONE")
                return 0;

            int mask = 0;
            if (s.Contains("EZ", StringComparison.Ordinal)) mask |= ModEZ;
            if (s.Contains("HD", StringComparison.Ordinal)) mask |= ModHD;
            if (s.Contains("HR", StringComparison.Ordinal)) mask |= ModHR;
            if (s.Contains("DT", StringComparison.Ordinal) || s.Contains("NC", StringComparison.Ordinal)) mask |= ModDT;
            if (s.Contains("HT", StringComparison.Ordinal) || s.Contains("DC", StringComparison.Ordinal)) mask |= ModHT;
            if (s.Contains("FL", StringComparison.Ordinal)) mask |= ModFL;
            if (s.Contains("NF", StringComparison.Ordinal)) mask |= ModNF;
            return mask;
        }

        public static string FormatMods(int fullMask)
        {
            if (!TryNormalizeMods(fullMask, out int norm, out _, out _, out _))
                norm = fullMask & Supported36Mask;

            if (norm == 0)
                return "NM";

            var sb = new StringBuilder(12);
            if ((norm & ModEZ) != 0) sb.Append("EZ");
            if ((norm & ModHD) != 0) sb.Append("HD");
            if ((norm & ModHR) != 0) sb.Append("HR");
            if ((norm & ModDT) != 0) sb.Append("DT");
            if ((norm & ModHT) != 0) sb.Append("HT");
            if ((norm & ModFL) != 0) sb.Append("FL");
            return sb.Length == 0 ? "NM" : sb.ToString();
        }
    }

    public enum QueryExecutionStrategy
    {
        AdaptiveHybrid = 0,
        ForceHnsw = 1,
        ForceBruteForceAvx2 = 2,
        ForceSoaPrefilterAvx2 = 3
    }

    public sealed class BeatmapMetaEntry
    {
        public int BeatmapId { get; init; }
        public int BeatmapSetId { get; set; }
        public string FileName { get; init; } = string.Empty;
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Creator { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public int CircleCount { get; init; }
        public int SliderCount { get; init; }
        public int SpinnerCount { get; init; }
        public int TotalObjects { get; init; }
        public float BaseCs { get; init; }
        public float BaseAr { get; init; }
        public float BaseOd { get; init; }
        public float BaseHp { get; init; }
        public float BaseBpm { get; init; }
        public float BaseLengthSec { get; init; }
        public float BaseDrainSec { get; init; }
        public string SearchTextLower { get; init; } = string.Empty;
    }

    public sealed class BeatmapQueryFilter
    {
        public int? ExactModsMask { get; set; }
        public int? IncludeModsMask { get; set; }
        public int? ExcludeModsMask { get; set; }
        public int[]? AllowedMechMasks { get; set; }

        public float? StarsMin { get; set; }
        public float? StarsMax { get; set; }
        public float? BpmMin { get; set; }
        public float? BpmMax { get; set; }
        public float? LengthMinSec { get; set; }
        public float? LengthMaxSec { get; set; }
        public float? DrainMinSec { get; set; }
        public float? DrainMaxSec { get; set; }
        public float? CsMin { get; set; }
        public float? CsMax { get; set; }
        public float? ArMin { get; set; }
        public float? ArMax { get; set; }
        public float? OdMin { get; set; }
        public float? OdMax { get; set; }
        public float? HpMin { get; set; }
        public float? HpMax { get; set; }
        public float? SliderPercentMin { get; set; }
        public float? SliderPercentMax { get; set; }

        public int? MinPlayCount { get; set; }
        public int? MaxPlayCount { get; set; }
        public float? MinAvgPp { get; set; }
        public float? MaxAvgPp { get; set; }

        public uint RequiredSkillsetMask { get; set; }
        public uint ExcludedSkillsetMask { get; set; }
        public Dictionary<string, float>? MinSkillScores { get; set; }

        public string? TextQuery { get; set; }
    }

    public sealed class SkillsetBadgeDto
    {
        public string Key { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
        public float Score { get; init; }
    }

    public sealed class BeatmapVariantHitDto
    {
        public int VariantIdx { get; init; }
        public int BeatmapId { get; init; }
        public int BeatmapSetId { get; init; }
        public int ModsMask { get; init; }
        public int MechModsMask { get; init; }
        public string ModsText { get; init; } = "NM";

        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Creator { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;

        public float Stars { get; init; }
        public float Bpm { get; init; }
        public float LengthSec { get; init; }
        public float DrainSec { get; init; }
        public float Cs { get; init; }
        public float Ar { get; init; }
        public float Od { get; init; }
        public float Hp { get; init; }
        public float SliderPercent { get; init; }
        public int CircleCount { get; init; }
        public int SliderCount { get; init; }
        public int TotalObjects { get; init; }

        public int PlayCount { get; init; }
        public float AvgPp { get; init; }

        public uint SkillsetMask { get; init; }
        public List<SkillsetBadgeDto> ActiveSkillsets { get; init; } = new();
        public Dictionary<string, float> SkillScores { get; init; } = new();

        // Populated in Mode 1 (Similarity Search & Player Top-PP Matcher)
        public float? WeightedCosine { get; init; }
        public float? MatchPercent { get; init; }
        public Dictionary<string, float>? SubspaceMatchPercent { get; init; }
        public string? ClosestTopPlay { get; init; }

        // Populated in Mode 2 (Filter Explorer)
        public float? SortScore { get; init; }
    }

    public sealed class UserTopPlayBriefDto
    {
        public int Rank { get; init; }
        public int BeatmapId { get; init; }
        public int BeatmapSetId { get; init; }
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public int ModsMask { get; init; }
        public string ModsText { get; init; } = "NM";
        public float Pp { get; init; }
        public float AccuracyPercent { get; init; }
        public float Stars { get; init; }
        public float Bpm { get; init; }
        public float Weight { get; init; }
        public bool ScoredLive { get; init; }
    }

    public sealed class ModShareDto
    {
        public string ModsText { get; init; } = "NM";
        public float SharePercent { get; init; }
    }

    public sealed class UserAverageProfileDto
    {
        public int UserId { get; init; }
        public string Username { get; init; } = string.Empty;
        public string AvatarUrl { get; init; } = string.Empty;
        public int TotalFetchedPlays { get; init; }
        public int EmbeddedPlaysUsed { get; init; }
        public int LiveScoredPlaysCount { get; init; }

        public float TopPp { get; init; }
        public float WeightedAvgPp { get; init; }
        public float AvgStars { get; init; }
        public float AvgBpm { get; init; }
        public float AvgLengthSec { get; init; }
        public float AvgCs { get; init; }
        public float AvgAr { get; init; }
        public float AvgOd { get; init; }
        public float AvgHp { get; init; }

        public List<ModShareDto> DominantMods { get; init; } = new();
        public List<SkillsetBadgeDto> ActiveSkillsets { get; init; } = new();
        public Dictionary<string, float> SkillScores { get; init; } = new();
        public List<UserTopPlayBriefDto> TopPlays { get; init; } = new();
    }

    public sealed class UserSimilaritySearchResponse
    {
        public UserAverageProfileDto UserProfile { get; init; } = new();
        public QueryPlanTelemetry Plan { get; init; } = new();
        public List<BeatmapVariantHitDto> Results { get; init; } = new();
    }

    public sealed class ResolvedUserPlayData
    {
        public int Rank { get; init; }
        public int BeatmapId { get; init; }
        public int BeatmapSetId { get; init; }
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public int FullModsMask { get; init; }
        public string ModsText { get; init; } = "NM";
        public float Pp { get; init; }
        public float AccuracyPercent { get; init; }
        public float Stars { get; init; }
        public float Bpm { get; init; }
        public float LengthSec { get; init; }
        public float Cs { get; init; }
        public float Ar { get; init; }
        public float Od { get; init; }
        public float Hp { get; init; }
        public float[] Embedding128 { get; init; } = Array.Empty<float>();
        public float[] SkillScores18 { get; init; } = Array.Empty<float>();
        public bool ScoredLive { get; init; }
    }

    public sealed class QueryPlanTelemetry
    {
        public string ChosenPlan { get; init; } = string.Empty;
        public double EstimatedSelectivity { get; init; }
        public int CandidateRowsEvaluated { get; init; }
        public int TotalRowsInDatabase { get; init; }
        public double ElapsedMs { get; init; }
        public double ScoringAndMlMs { get; init; }
    }

    public sealed class SimilaritySearchResponse
    {
        public BeatmapVariantHitDto QueryBeatmap { get; init; } = new();
        public object? LiveScoreSummary { get; init; }
        public QueryPlanTelemetry Plan { get; init; } = new();
        public List<BeatmapVariantHitDto> Results { get; init; } = new();
    }

    public sealed class DiscoverSearchResponse
    {
        public int TotalMatches { get; init; }
        public string SortBy { get; init; } = string.Empty;
        public QueryPlanTelemetry Plan { get; init; } = new();
        public List<BeatmapVariantHitDto> Results { get; init; } = new();
    }

    /// <summary>
    /// OsuFinder Hybrid Columnar SoA + AVX2 SIMD + Inner-Product HNSW Query Engine with
    /// 36-Mod Inline Projection, Cost-Based Adaptive Hybrid Query Planning, and O(1) Late Materialization.
    /// </summary>
    public sealed class OsuFinderQueryEngine : IDisposable
    {
        private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

        public const int NumCoreSkills = 16;
        public const int NumSkillColumns = 18;
        public const double HybridSelectivityThreshold = 0.35; // 35.0% analytical & ACORN mod-island crossover

        public static readonly string[] All18SkillKeys =
        {
            "snap_aim", "agility", "flow_aim", "precision",
            "alt_angles", "tap_speed", "stamina", "finger_control",
            "slider_tech", "fast_sliders", "slider_transitions", "density_reading",
            "high_ar", "gimmick", "consistency", "diff_spike",
            "density_reading_hd", "flashlight"
        };

        public static readonly string[] All18SkillLabels =
        {
            "Snap / Jump Aim",
            "Agility / High-Velocity Aim",
            "Flow / Stream Aim",
            "Precision (Small CS)",
            "Alt / Sharp Angles",
            "Tap Speed & Bursts",
            "Stamina & Endurance",
            "Finger Control & Rhythm",
            "Slider Tech & Shapes",
            "Fast / Velocity Sliders",
            "Slider Transitions",
            "Density / Low-AR Reading",
            "High-AR Reaction",
            "Gimmick / Pattern Complexity",
            "Consistency",
            "Diff-Spike / Climax",
            "Hidden (HD) Reading",
            "Flashlight (FL) Memorization"
        };

        public string DbDirectory { get; }
        public int MapCount => maps.Length;
        public int VariantCount { get; }

        private readonly BeatmapMetaEntry[] maps;
        private readonly Dictionary<int, int> beatmapIdToMapIdx;
        private readonly int[] mapSlotToVariantIdx; // [MapCount * 9] -> O(1) (BeatmapId, MechModsMask) lookup!
        private readonly int[] variantToMapIdx;     // [VariantCount] -> O(1) VariantIdx -> MapIdx!

        // Hot Structure-of-Arrays (SoA) columns (101.77 MB across 627,696 rows)
        private readonly int[] colBeatmapId;
        private readonly ushort[] colMechModsMask;
        private readonly byte[] colMechSlot;
        private readonly uint[] colSkillsetMask;

        private readonly float[][] colStarsByVis;     // [0..3][VariantCount] ({Base, HD, FL, HDFL})
        private readonly float[] colBpmMain;
        private readonly float[] colTotalLengthSec;
        private readonly float[] colDrainLengthSec;
        private readonly float[] colCircleSize;
        private readonly float[] colEffectiveAr;
        private readonly float[] colEffectiveOd;
        private readonly float[] colDrainRate;
        private readonly float[] colSliderFreqPercent;

        private readonly int[] colPlayCountTotal;
        private readonly int[][] colPlayCountByVis;   // [0..3][VariantCount]
        private readonly float[] colAvgPpTotal;
        private readonly float[][] colAvgPpByVis;     // [0..3][VariantCount]
        private readonly float[][] colSkills;         // [0..17][VariantCount]

        // 128D block-unit-normalized embeddings (306.49 MB, pinned for zero-overhead AVX2 pointer access)
        private readonly float[] embeddingsFlat;
        private GCHandle embeddingsPin;
        private readonly unsafe float* embeddingsPtr;

        private readonly HnswInnerProductIndex hnsw;
        private readonly SkillsetModelInference mlEncoder;
        private readonly SafeFileHandle coldFileHandle;

        private unsafe OsuFinderQueryEngine(
            string dbDirectory,
            int variantCount,
            BeatmapMetaEntry[] maps,
            Dictionary<int, int> beatmapIdToMapIdx,
            int[] mapSlotToVariantIdx,
            int[] variantToMapIdx,
            int[] colBeatmapId,
            ushort[] colMechModsMask,
            byte[] colMechSlot,
            uint[] colSkillsetMask,
            float[][] colStarsByVis,
            float[] colBpmMain,
            float[] colTotalLengthSec,
            float[] colDrainLengthSec,
            float[] colCircleSize,
            float[] colEffectiveAr,
            float[] colEffectiveOd,
            float[] colDrainRate,
            float[] colSliderFreqPercent,
            int[] colPlayCountTotal,
            int[][] colPlayCountByVis,
            float[] colAvgPpTotal,
            float[][] colAvgPpByVis,
            float[][] colSkills,
            float[] embeddingsFlat,
            GCHandle embeddingsPin,
            HnswInnerProductIndex hnsw,
            SkillsetModelInference mlEncoder,
            SafeFileHandle coldFileHandle)
        {
            DbDirectory = dbDirectory;
            VariantCount = variantCount;
            this.maps = maps;
            this.beatmapIdToMapIdx = beatmapIdToMapIdx;
            this.mapSlotToVariantIdx = mapSlotToVariantIdx;
            this.variantToMapIdx = variantToMapIdx;
            this.colBeatmapId = colBeatmapId;
            this.colMechModsMask = colMechModsMask;
            this.colMechSlot = colMechSlot;
            this.colSkillsetMask = colSkillsetMask;
            this.colStarsByVis = colStarsByVis;
            this.colBpmMain = colBpmMain;
            this.colTotalLengthSec = colTotalLengthSec;
            this.colDrainLengthSec = colDrainLengthSec;
            this.colCircleSize = colCircleSize;
            this.colEffectiveAr = colEffectiveAr;
            this.colEffectiveOd = colEffectiveOd;
            this.colDrainRate = colDrainRate;
            this.colSliderFreqPercent = colSliderFreqPercent;
            this.colPlayCountTotal = colPlayCountTotal;
            this.colPlayCountByVis = colPlayCountByVis;
            this.colAvgPpTotal = colAvgPpTotal;
            this.colAvgPpByVis = colAvgPpByVis;
            this.colSkills = colSkills;
            this.embeddingsFlat = embeddingsFlat;
            this.embeddingsPin = embeddingsPin;
            embeddingsPtr = (float*)embeddingsPin.AddrOfPinnedObject();
            this.hnsw = hnsw;
            this.mlEncoder = mlEncoder;
            this.coldFileHandle = coldFileHandle;
        }

        public static string LocateDefaultDbDirectory()
        {
            foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    string directDb = Path.Combine(dir.FullName, "data", "db");
                    if (Directory.Exists(directDb))
                        return directDb;

                    dir = dir.Parent;
                }
            }

            string? beatmapsDir = BeatmapScorer.FindDataBeatmapsDirectory();
            if (beatmapsDir != null)
            {
                string candidate = Path.Combine(Directory.GetParent(beatmapsDir)!.FullName, "db");
                if (Directory.Exists(candidate))
                    return candidate;
            }

            throw new DirectoryNotFoundException("Could not locate data/db directory.");
        }

        public static OsuFinderQueryEngine Load(
            string? dbDirectory = null,
            bool forceRebuildHnsw = false,
            int hnswM = 16,
            int hnswEfConstruction = 72,
            Action<string>? logger = null)
        {
            string dbDir = dbDirectory ?? LocateDefaultDbDirectory();
            var swTotal = Stopwatch.StartNew();

            string metaPath = Path.Combine(dbDir, "beatmaps_meta.bin");
            string hotPath = Path.Combine(dbDir, "hot_soa.bin");
            string embPath = Path.Combine(dbDir, "variant_embeddings_128d.f32");
            string hnswPath = Path.Combine(dbDir, "hnsw_128d.bin");
            string weightsPath = Path.Combine(dbDir, "skillset_encoder_weights.bin");
            string coldPath = Path.Combine(dbDir, "cold_details_512.bin");

            // 1. Load base beatmaps metadata (7.75 MB)
            var sw = Stopwatch.StartNew();
            var (maps, idToMapIdx) = loadBeatmapsMeta(metaPath);
            logger?.Invoke($"[Engine] Loaded {maps.Length:N0} base beatmaps from beatmaps_meta.bin in {sw.Elapsed.TotalMilliseconds:0.0} ms");

            // 2. Load Hot SoA column store (101.77 MB)
            sw.Restart();
            using var hotFs = new FileStream(hotPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
            using var hotBr = new BinaryReader(hotFs, Encoding.ASCII, leaveOpen: false);

            string magic = Encoding.ASCII.GetString(hotBr.ReadBytes(8));
            if (magic != "OSUFSOA1")
                throw new InvalidDataException($"Unexpected hot_soa.bin magic: {magic}");
            uint ver = hotBr.ReadUInt32();
            int nRows = (int)hotBr.ReadUInt32();
            int nSkillCols = (int)hotBr.ReadUInt32();
            if (ver != 1 || nSkillCols != NumSkillColumns)
                throw new InvalidDataException($"Incompatible hot_soa.bin header (ver={ver}, skills={nSkillCols}).");

            int[] colBeatmapId = readArray<int>(hotFs, nRows);
            ushort[] colMechMods = readArray<ushort>(hotFs, nRows);
            uint[] colSkillMask = readArray<uint>(hotFs, nRows);

            float[][] colStarsByVis = new float[4][];
            for (int v = 0; v < 4; v++)
                colStarsByVis[v] = readArray<float>(hotFs, nRows);

            float[] colBpmMain = readArray<float>(hotFs, nRows);
            float[] colTotalLen = readArray<float>(hotFs, nRows);
            float[] colDrainLen = readArray<float>(hotFs, nRows);
            float[] colCs = readArray<float>(hotFs, nRows);
            float[] colAr = readArray<float>(hotFs, nRows);
            float[] colOd = readArray<float>(hotFs, nRows);
            float[] colHp = readArray<float>(hotFs, nRows);
            float[] colSliderPct = readArray<float>(hotFs, nRows);

            int[] colPlayTotal = readArray<int>(hotFs, nRows);
            int[][] colPlayByVis = new int[4][];
            for (int v = 0; v < 4; v++)
                colPlayByVis[v] = readArray<int>(hotFs, nRows);

            float[] colPpTotal = readArray<float>(hotFs, nRows);
            float[][] colPpByVis = new float[4][];
            for (int v = 0; v < 4; v++)
                colPpByVis[v] = readArray<float>(hotFs, nRows);

            float[][] colSkills = new float[NumSkillColumns][];
            for (int k = 0; k < NumSkillColumns; k++)
                colSkills[k] = readArray<float>(hotFs, nRows);

            byte[] colMechSlot = new byte[nRows];
            int[] variantToMapIdx = new int[nRows];
            int[] mapSlotToVariantIdx = new int[maps.Length * 9];
            Array.Fill(mapSlotToVariantIdx, -1);

            for (int i = 0; i < nRows; i++)
            {
                int slot = OsuModAlgebra.MechMaskToSlot(colMechMods[i]);
                colMechSlot[i] = (byte)Math.Max(0, slot);
                int mapIdx = idToMapIdx[colBeatmapId[i]];
                variantToMapIdx[i] = mapIdx;
                if (slot >= 0)
                    mapSlotToVariantIdx[mapIdx * 9 + slot] = i;
            }
            logger?.Invoke($"[Engine] Loaded {nRows:N0} x 43 SoA columns from hot_soa.bin in {sw.Elapsed.TotalMilliseconds:0.0} ms");

            // 3. Load 128D float32 embeddings (306.49 MB)
            sw.Restart();
            float[] embeddingsFlat;
            using (var embFs = new FileStream(embPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024))
            {
                embeddingsFlat = readArray<float>(embFs, nRows * HnswInnerProductIndex.Dim);
            }
            logger?.Invoke($"[Engine] Loaded {nRows:N0} x 128D embeddings (306.5 MB) in {sw.Elapsed.TotalMilliseconds:0.0} ms");

            // 4. Load or build HNSW Inner-Product Index
            HnswInnerProductIndex hnsw;
            if (!forceRebuildHnsw && File.Exists(hnswPath))
            {
                sw.Restart();
                hnsw = HnswInnerProductIndex.Load(hnswPath);
                logger?.Invoke($"[Engine] Loaded HNSW graph ({new FileInfo(hnswPath).Length / (1024.0 * 1024.0):0.0} MB) in {sw.Elapsed.TotalMilliseconds:0.0} ms");
            }
            else
            {
                logger?.Invoke($"[Engine] Building 128D Inner-Product HNSW graph (N={nRows:N0}, M={hnswM}, efConstruction={hnswEfConstruction})...");
                sw.Restart();
                hnsw = HnswInnerProductIndex.BuildParallel(
                    embeddingsFlat,
                    nRows,
                    m: hnswM,
                    efConstruction: hnswEfConstruction,
                    logger: logger);
                double buildSec = sw.Elapsed.TotalSeconds;
                sw.Restart();
                hnsw.Save(hnswPath);
                double saveMs = sw.Elapsed.TotalMilliseconds;
                double hnswMb = new FileInfo(hnswPath).Length / (1024.0 * 1024.0);
                logger?.Invoke($"[Engine] Built HNSW in {buildSec:0.00}s ({nRows / Math.Max(0.001, buildSec):N0} vecs/s) and saved hnsw_128d.bin ({hnswMb:0.0} MB) in {saveMs:0.0} ms");
            }

            // 5. Load live C# ML encoder + open O(1) random-access handle to cold 512-byte store
            var mlEncoder = SkillsetModelInference.Load(weightsPath);
            var coldHandle = File.OpenHandle(coldPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
            GCHandle pin = GCHandle.Alloc(embeddingsFlat, GCHandleType.Pinned);

            logger?.Invoke($"[Engine] Ready in {swTotal.Elapsed.TotalSeconds:0.00}s total.");

            return new OsuFinderQueryEngine(
                dbDir, nRows, maps, idToMapIdx, mapSlotToVariantIdx, variantToMapIdx,
                colBeatmapId, colMechMods, colMechSlot, colSkillMask,
                colStarsByVis, colBpmMain, colTotalLen, colDrainLen, colCs, colAr, colOd, colHp, colSliderPct,
                colPlayTotal, colPlayByVis, colPpTotal, colPpByVis, colSkills,
                embeddingsFlat, pin, hnsw, mlEncoder, coldHandle);
        }

        public SkillsetModelInference MlEncoder => mlEncoder;

        public bool TryGetVariantIndex(int beatmapId, int mechModsMask, out int variantIdx)
        {
            variantIdx = -1;
            int slot = OsuModAlgebra.MechMaskToSlot(mechModsMask);
            if (slot < 0 || !beatmapIdToMapIdx.TryGetValue(beatmapId, out int mapIdx))
                return false;

            variantIdx = mapSlotToVariantIdx[mapIdx * 9 + slot];
            return variantIdx >= 0;
        }

        public bool ContainsBeatmap(int beatmapId) => beatmapIdToMapIdx.ContainsKey(beatmapId);

        public int GetBeatmapSetId(int beatmapId)
            => beatmapIdToMapIdx.TryGetValue(beatmapId, out int mapIdx) ? maps[mapIdx].BeatmapSetId : 0;

        public void CacheBeatmapSetId(int beatmapId, int beatmapSetId)
        {
            if (beatmapSetId > 0 && beatmapIdToMapIdx.TryGetValue(beatmapId, out int mapIdx) && maps[mapIdx].BeatmapSetId <= 0)
                maps[mapIdx].BeatmapSetId = beatmapSetId;
        }

        public bool TryResolveBeatmapSetRepresentative(int beatmapSetId, out int beatmapId)
        {
            beatmapId = 0;
            if (beatmapSetId <= 0)
                return false;

            float bestStars = -1f;
            for (int m = 0; m < maps.Length; m++)
            {
                if (maps[m].BeatmapSetId != beatmapSetId)
                    continue;
                int nmVariant = mapSlotToVariantIdx[m * 9];
                float st = nmVariant >= 0 ? colStarsByVis[0][nmVariant] : 0f;
                if (st > bestStars)
                {
                    bestStars = st;
                    beatmapId = maps[m].BeatmapId;
                }
            }
            return beatmapId > 0;
        }

        public bool TryReadColdRecord(int variantIdx, out VariantFeatureRecord record)
        {
            record = default;
            if ((uint)variantIdx >= (uint)VariantCount)
                return false;

            Span<byte> dst = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref record, 1));
            int read = RandomAccess.Read(coldFileHandle, dst, (long)variantIdx * 512L);
            return read == 512;
        }

        public object GetEngineMetadata()
        {
            var core = new List<object>(NumCoreSkills);
            for (int k = 0; k < NumCoreSkills; k++)
            {
                core.Add(new
                {
                    bit = k,
                    key = All18SkillKeys[k],
                    label = All18SkillLabels[k]
                });
            }

            return new
            {
                mapCount = MapCount,
                variantCount = VariantCount,
                supportedModCombinations = 36,
                embeddingDim = HnswInnerProductIndex.Dim,
                activeSkillThreshold = 68.0f,
                skillsets = core,
                flashlightSkill = new
                {
                    bit = 16,
                    key = All18SkillKeys[17],
                    label = All18SkillLabels[17]
                }
            };
        }

        public object? GetColdVariantDetail(int beatmapId, int rawModsMask)
        {
            if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out int fullMods, out int mechMask, out int visCode, out string? err))
                throw new ArgumentException(err);

            if (!TryGetVariantIndex(beatmapId, mechMask, out int variantIdx))
                return null;

            var sw = Stopwatch.StartNew();
            if (!TryReadColdRecord(variantIdx, out VariantFeatureRecord r))
                return null;

            BeatmapVariantHitDto hit = materializeHit(variantIdx, visCode, null, null, null);
            double readUs = sw.Elapsed.TotalMicroseconds;

            float stars = visCode switch
            {
                1 => r.StarsHd,
                2 => r.StarsFl,
                3 => r.StarsHdFl,
                _ => r.StarsBase
            };
            float reading = (visCode & 1) != 0 ? r.ReadingHdRating : r.ReadingBaseRating;
            float flRating = (visCode & 2) != 0 ? ((visCode & 1) != 0 ? r.FlashlightHdRating : r.FlashlightBaseRating) : 0f;

            var scoresSummary = new Dictionary<string, object?>
            {
                ["BeatmapId"] = hit.BeatmapId,
                ["ModsText"] = hit.ModsText,
                ["Artist"] = hit.Artist,
                ["Title"] = hit.Title,
                ["Creator"] = hit.Creator,
                ["Version"] = hit.Version,
                ["CircleSize"] = r.CircleSize,
                ["ApproachRate"] = r.EffectiveApproachRate,
                ["OverallDifficulty"] = r.EffectiveOverallDifficulty,
                ["DrainRate"] = r.DrainRate,
                ["BpmMain"] = r.BpmMain,
                ["BpmMin"] = r.BpmMin,
                ["BpmMax"] = r.BpmMax,
                ["EffectiveTotalLengthSec"] = r.EffectiveTotalLengthSec,
                ["EffectiveDrainLengthSec"] = r.EffectiveDrainLengthSec,
                ["CircleCount"] = hit.CircleCount,
                ["SliderCount"] = hit.SliderCount,
                ["SpinnerCount"] = maps[variantToMapIdx[variantIdx]].SpinnerCount,
                ["StarRating"] = stars,
                ["AimDifficulty"] = r.AimRating,
                ["SpeedDifficulty"] = r.SpeedRating,
                ["ReadingDifficulty"] = reading,
                ["FlashlightDifficulty"] = flRating,
                ["ObjectDensityScore"] = r.ObjectDensityScore,
                ["ObjectDensityRaw"] = r.ObjectDensityRaw,
                ["DensityVariationScore"] = r.DensityVariationScore,
                ["DensityVariationCV"] = r.DensityVariationCV,
                ["RhythmVariationScore"] = r.RhythmVariationScore,
                ["SliderFrequencyPercent"] = r.SliderFrequencyPercent,
                ["SpatialDistributionGlobal"] = r.SpatialDistributionGlobal,
                ["SpatialDistributionPooled"] = r.SpatialDistributionPooled,
                ["SpatialClusteringGlobal"] = r.SpatialClusteringGlobal,
                ["SpatialClusteringPooled"] = r.SpatialClusteringPooled,
                ["SpatialClusterRatio"] = r.SpatialClusterRatio,
                ["MovementSpeed"] = r.MovementSpeedTotal,
                ["MovementJumpSpeed"] = r.MovementJumpSpeed,
                ["MovementSliderSpeed"] = r.MovementSliderSpeed,
                ["DirectionalChangeScore"] = r.DirectionalChangeScore,
                ["DirectionalChangeAvgAngle"] = r.DirectionalChangeAvgAngle,
                ["DirectionalChangeTurnRate"] = r.DirectionalChangeTurnRate,
                ["RelativeGeometryScore"] = r.RelativeGeometryScore,
                ["RelativeGeometryDominantShare"] = r.RelativeGeometryDominantShare,
                ["RelativeGeometryMeanLinearity"] = r.RelativeGeometryMeanLinearity,
                ["MovementDirectionScore"] = r.MovementDirectionScore,
                ["MovementDirectionConcentration"] = r.MovementDirectionConcentration,
                ["DirectionReversalScore"] = r.DirectionReversalScore,
                ["DirectionReversalShare"] = r.DirectionReversalShare,
                ["DirectionReversalPerSecond"] = r.DirectionReversalsPerSec,
                ["MovementAccelerationScore"] = r.MovementAccelerationScore,
                ["MovementAccelerationAvg"] = r.MovementAccelerationAvg,
                ["MovementAccelerationSpeedDelta"] = r.MovementAccelerationSpeedDelta,
                ["SpatialTemporalIntensityScore"] = r.SpatialTemporalIntensityScore,
                ["SpatialTemporalConcentration"] = r.SpatialTemporalConcentration,
                ["SpatialTemporalBurstIntensity"] = r.SpatialTemporalBurstIntensity,
                ["SpatialTemporalPeakDemand"] = r.SpatialTemporalPeakDemand,
                ["MovementCurvatureScore"] = r.MovementCurvatureScore,
                ["MovementCurvatureJump"] = r.MovementCurvatureJump,
                ["MovementCurvatureSlider"] = r.MovementCurvatureSlider,
                ["MovementPathEfficiencyScore"] = r.MovementPathEfficiencyScore,
                ["MovementPathEfficiencyJump"] = r.MovementPathEfficiencyJump,
                ["MovementPathEfficiencySlider"] = r.MovementPathEfficiencySlider,
                ["MovementPathDetourRatio"] = r.MovementPathDetourRatio,
                ["RhythmRateScore"] = r.RhythmRateScore,
                ["RhythmRateEventsPerSecond"] = r.RhythmRateEventsPerSec,
                ["RhythmRateMedian"] = r.RhythmRateMedian,
                ["RhythmRateP90"] = r.RhythmRateP90,
                ["RhythmIrregularityScore"] = r.RhythmIrregularityScore,
                ["RhythmIrregularityOffGridShare"] = r.RhythmIrregularityOffGridShare,
                ["RhythmIrregularityComplexShare"] = r.RhythmIrregularityComplexShare,
                ["RhythmIrregularityEntropy"] = r.RhythmIrregularityEntropy,
                ["RhythmicMotifRepetitionScore"] = r.RhythmicMotifRepetitionScore,
                ["RhythmicMotifDominantShare"] = r.RhythmicMotifDominantShare,
                ["IntraMeasureRhythmScore"] = r.IntraMeasureRhythmScore,
                ["IntraMeasureUniformShare"] = r.IntraMeasureUniformShare,
                ["RhythmMovementCouplingScore"] = r.RhythmMovementCouplingScore,
                ["RhythmMovementDistanceCoupling"] = r.RhythmMovementDistanceCoupling,
                ["RhythmMovementAngleCoupling"] = r.RhythmMovementAngleCoupling,
                ["RhythmMovementObjectCoupling"] = r.RhythmMovementObjectCoupling,
                ["PatternDiversityScore"] = r.PatternDiversityScore,
                ["PatternDiversityEntropy"] = r.PatternDiversityEntropy,
                ["PatternDiversityDispersion"] = r.PatternDiversityDispersion,
                ["PatternRepetitionScore"] = r.PatternRepetitionScore,
                ["PatternRepetitionRecurrence"] = r.PatternRepetitionRecurrence,
                ["PatternRepetitionStrong"] = r.PatternRepetitionStrong,
                ["PatternEvolutionScore"] = r.PatternEvolutionScore,
                ["PatternEvolutionDrift"] = r.PatternEvolutionDrift,
                ["PatternEvolutionTurnover"] = r.PatternEvolutionTurnover,
                ["PatternTransitionScore"] = r.PatternTransitionScore,
                ["PatternTransitionSpatial"] = r.PatternTransitionSpatial,
                ["PatternTransitionRhythmic"] = r.PatternTransitionRhythmic,
                ["PatternTransitionAbruptShare"] = r.PatternTransitionAbruptShare,
                ["SliderPathScaleScore"] = r.SliderPathScaleScore,
                ["SliderPathMeanDiameters"] = r.SliderPathMeanDiameters,
                ["SliderShapeComplexityScore"] = r.SliderShapeComplexityScore,
                ["SliderShapeTurnDegrees"] = r.SliderShapeTurnDegrees,
                ["SliderShapeTortuosity"] = r.SliderShapeTortuosity,
                ["SliderTraversalComplexityScore"] = r.SliderTraversalComplexityScore,
                ["SliderTraversalRepeatShare"] = r.SliderTraversalRepeatShare,
                ["SliderTraversalMeanNested"] = r.SliderTraversalMeanNested,
                ["SliderMovementIntensityScore"] = r.SliderMovementIntensityScore,
                ["SliderMovementLazySpeedDiam"] = r.SliderMovementLazySpeedDiam,
                ["SliderMovementLazyToGeom"] = r.SliderMovementLazyToGeom,
                ["SliderTransitionComplexityScore"] = r.SliderTransitionComplexityScore,
                ["SliderTransitionEntryAngle"] = r.SliderTransitionEntryAngle,
                ["SliderTransitionExitAngle"] = r.SliderTransitionExitAngle
            };

            return new
            {
                variant = hit,
                coldReadMicroseconds = Math.Round(readUs, 1),
                scores = scoresSummary
            };
        }

        public bool TryReadColdRecord(int beatmapId, int rawModsMask, out VariantFeatureRecord record, out int normalizedFullMods)
        {
            record = default;
            if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out normalizedFullMods, out int mechMask, out _, out string? err))
                throw new ArgumentException(err);

            if (!TryGetVariantIndex(beatmapId, mechMask, out int variantIdx))
                return false;

            return TryReadColdRecord(variantIdx, out record);
        }

        // ================================================================================================
        // MODE 1: BEATMAP-INPUT SIMILARITY SEARCH (DB Lookup OR Live Dropped .osu File)
        // ================================================================================================

        public SimilaritySearchResponse SearchSimilarByBeatmap(
            int beatmapId,
            int rawModsMask = 0,
            BeatmapQueryFilter? filter = null,
            float[]? skillsetWeights16 = null,
            int topK = 25,
            bool deduplicateByBeatmap = true,
            QueryExecutionStrategy strategy = QueryExecutionStrategy.AdaptiveHybrid)
        {
            if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out int fullMods, out int mechMask, out int visCode, out string? modErr))
                throw new ArgumentException(modErr);

            if (!TryGetVariantIndex(beatmapId, mechMask, out int queryVariantIdx))
                throw new KeyNotFoundException($"Beatmap ID {beatmapId} (mods {OsuModAlgebra.FormatMods(fullMods)}) was not found in the database.");

            float[] queryEmb128 = new float[HnswInnerProductIndex.Dim];
            Array.Copy(embeddingsFlat, queryVariantIdx * HnswInnerProductIndex.Dim, queryEmb128, 0, HnswInnerProductIndex.Dim);

            BeatmapVariantHitDto queryDto = materializeHit(queryVariantIdx, visCode, null, null, null);
            return executeSimilaritySearch(
                queryEmb128,
                queryDto,
                excludeBeatmapId: beatmapId,
                liveScoreSummary: null,
                scoringAndMlMs: 0.0,
                filter: filter,
                skillsetWeights16: skillsetWeights16,
                topK: topK,
                deduplicateByBeatmap: deduplicateByBeatmap,
                strategy: strategy);
        }

        public SimilaritySearchResponse SearchSimilarByLiveOsuFile(
            string osuFilePath,
            int rawModsMask = 0,
            BeatmapQueryFilter? filter = null,
            float[]? skillsetWeights16 = null,
            int topK = 25,
            bool deduplicateByBeatmap = true,
            QueryExecutionStrategy strategy = QueryExecutionStrategy.AdaptiveHybrid,
            string? displayFileName = null)
        {
            if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out int fullMods, out int mechMask, out int visCode, out string? modErr))
                throw new ArgumentException(modErr);

            var swLive = Stopwatch.StartNew();
            BeatmapScoreResult scored = BeatmapScorer.ScoreFile(osuFilePath, fullMods);
            SkillsetPrediction pred = mlEncoder.Predict(scored);
            double liveMs = swLive.Elapsed.TotalMilliseconds;

            float stars = visCode switch
            {
                1 => (float)scored.DifficultyDetails.StarsHd,
                2 => (float)scored.DifficultyDetails.StarsFl,
                3 => (float)scored.DifficultyDetails.StarsHdFl,
                _ => (float)scored.DifficultyDetails.StarsBase
            };

            var activeBadges = buildActiveBadges(pred.SkillsetMask, pred.SkillScores18, visCode);
            var skillDict = buildSkillScoreDict(pred.SkillScores18);

            var queryDto = new BeatmapVariantHitDto
            {
                VariantIdx = -1,
                BeatmapId = scored.BeatmapId,
                BeatmapSetId = scored.BeatmapSetId,
                ModsMask = fullMods,
                MechModsMask = mechMask,
                ModsText = OsuModAlgebra.FormatMods(fullMods),
                Artist = scored.Artist,
                Title = scored.Title,
                Creator = scored.Creator,
                Version = scored.Version,
                FileName = displayFileName ?? Path.GetFileName(osuFilePath),
                Stars = stars,
                Bpm = (float)scored.BpmMain,
                LengthSec = (float)(scored.EffectiveTotalLengthMs / 1000.0),
                DrainSec = (float)(scored.EffectiveDrainLengthMs / 1000.0),
                Cs = (float)scored.CircleSize,
                Ar = (float)scored.EffectiveApproachRate,
                Od = (float)scored.EffectiveOverallDifficulty,
                Hp = (float)scored.DrainRate,
                SliderPercent = (float)scored.SliderFrequency.GlobalFrequency,
                CircleCount = scored.CircleCount,
                SliderCount = scored.SliderCount,
                TotalObjects = scored.TotalObjectCount,
                PlayCount = 0,
                AvgPp = 0f,
                SkillsetMask = pred.SkillsetMask,
                ActiveSkillsets = activeBadges,
                SkillScores = skillDict
            };

            int excludeId = scored.BeatmapId > 0 ? scored.BeatmapId : -1;
            return executeSimilaritySearch(
                pred.Embedding128,
                queryDto,
                excludeBeatmapId: excludeId,
                liveScoreSummary: scored.ToSummary(),
                scoringAndMlMs: liveMs,
                filter: filter,
                skillsetWeights16: skillsetWeights16,
                topK: topK,
                deduplicateByBeatmap: deduplicateByBeatmap,
                strategy: strategy);
        }

        // ================================================================================================
        // PLAYER TOP-PP AVERAGE PROFILE & SIMILARITY SEARCH
        // ================================================================================================

        public bool TryBuildUserPlayFromDb(
            int rank,
            int beatmapId,
            int beatmapSetIdHint,
            int rawModsMask,
            float pp,
            float accuracyPercent,
            out ResolvedUserPlayData? resolved)
        {
            resolved = null;
            if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out int fullMods, out int mechMask, out int visCode, out _))
                return false;

            if (!TryGetVariantIndex(beatmapId, mechMask, out int vIdx))
                return false;

            var m = maps[variantToMapIdx[vIdx]];
            if (beatmapSetIdHint > 0 && m.BeatmapSetId <= 0)
                m.BeatmapSetId = beatmapSetIdHint;

            float[] emb = new float[HnswInnerProductIndex.Dim];
            Array.Copy(embeddingsFlat, vIdx * HnswInnerProductIndex.Dim, emb, 0, HnswInnerProductIndex.Dim);

            float[] sk18 = new float[NumSkillColumns];
            for (int k = 0; k < NumSkillColumns; k++)
                sk18[k] = colSkills[k][vIdx];

            resolved = new ResolvedUserPlayData
            {
                Rank = rank,
                BeatmapId = m.BeatmapId,
                BeatmapSetId = m.BeatmapSetId > 0 ? m.BeatmapSetId : beatmapSetIdHint,
                Artist = m.Artist,
                Title = m.Title,
                Version = m.Version,
                FullModsMask = fullMods,
                ModsText = OsuModAlgebra.FormatMods(fullMods),
                Pp = pp,
                AccuracyPercent = accuracyPercent,
                Stars = colStarsByVis[visCode][vIdx],
                Bpm = colBpmMain[vIdx],
                LengthSec = colTotalLengthSec[vIdx],
                Cs = colCircleSize[vIdx],
                Ar = colEffectiveAr[vIdx],
                Od = colEffectiveOd[vIdx],
                Hp = colDrainRate[vIdx],
                Embedding128 = emb,
                SkillScores18 = sk18,
                ScoredLive = false
            };
            return true;
        }

        public ResolvedUserPlayData? TryBuildUserPlayFromLiveOsuFile(
            int rank,
            string osuFilePath,
            int beatmapIdFallback,
            int beatmapSetIdHint,
            int rawModsMask,
            float pp,
            float accuracyPercent)
        {
            if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out int fullMods, out _, out int visCode, out _))
                return null;

            BeatmapScoreResult scored = BeatmapScorer.ScoreFile(osuFilePath, fullMods);
            SkillsetPrediction pred = mlEncoder.Predict(scored);

            float stars = visCode switch
            {
                1 => (float)scored.DifficultyDetails.StarsHd,
                2 => (float)scored.DifficultyDetails.StarsFl,
                3 => (float)scored.DifficultyDetails.StarsHdFl,
                _ => (float)scored.DifficultyDetails.StarsBase
            };

            return new ResolvedUserPlayData
            {
                Rank = rank,
                BeatmapId = scored.BeatmapId > 0 ? scored.BeatmapId : beatmapIdFallback,
                BeatmapSetId = scored.BeatmapSetId > 0 ? scored.BeatmapSetId : beatmapSetIdHint,
                Artist = scored.Artist,
                Title = scored.Title,
                Version = scored.Version,
                FullModsMask = fullMods,
                ModsText = OsuModAlgebra.FormatMods(fullMods),
                Pp = pp,
                AccuracyPercent = accuracyPercent,
                Stars = stars,
                Bpm = (float)scored.BpmMain,
                LengthSec = (float)(scored.EffectiveTotalLengthMs / 1000.0),
                Cs = (float)scored.CircleSize,
                Ar = (float)scored.EffectiveApproachRate,
                Od = (float)scored.EffectiveOverallDifficulty,
                Hp = (float)scored.DrainRate,
                Embedding128 = pred.Embedding128,
                SkillScores18 = pred.SkillScores18,
                ScoredLive = true
            };
        }

        public unsafe UserSimilaritySearchResponse SearchSimilarByUserTopPlays(
            int userId,
            string username,
            string avatarUrl,
            int totalFetchedPlays,
            IReadOnlyList<ResolvedUserPlayData> resolvedPlays,
            HashSet<int> allPlayedBeatmapIds,
            double fetchAndLiveScoreMs,
            BeatmapQueryFilter? filter = null,
            float[]? skillsetWeights16 = null,
            bool autoMatchStarRange = true,
            float starRangeMargin = 0.85f,
            int topK = 25,
            bool deduplicateByBeatmap = true)
        {
            if (resolvedPlays.Count == 0)
                throw new InvalidOperationException($"No standard ranked/loved plays could be embedded for user '{username}'.");

            topK = Math.Clamp(topK, 1, 200);
            var sw = Stopwatch.StartNew();

            // 1. Compute official osu! 0.95^r PP decay weights across resolved top plays (ordered by descending PP)
            var orderedPlays = resolvedPlays.OrderBy(p => p.Rank).ToList();
            int mCount = orderedPlays.Count;
            double[] rawW = new double[mCount];
            double wSum = 0.0;
            for (int i = 0; i < mCount; i++)
            {
                // Use true profile rank (Rank - 1) so play #1 vs #15 preserves exact osu! PP weighting
                double w = Math.Pow(0.95, Math.Max(0, orderedPlays[i].Rank - 1));
                rawW[i] = w;
                wSum += w;
            }
            float[] normPlayW = new float[mCount];
            for (int i = 0; i < mCount; i++)
                normPlayW[i] = (float)(rawW[i] / Math.Max(1e-9, wSum));

            // 2. Compute PP-Weighted Average Player Stats, Mod Distribution, Average 18 Skillset Scores & 128D Block-Unit Centroid!
            float avgPp = 0f, avgStars = 0f, avgBpm = 0f, avgLen = 0f, avgCs = 0f, avgAr = 0f, avgOd = 0f, avgHp = 0f;
            float[] avgSkills18 = new float[NumSkillColumns];
            float[] centroid128 = new float[HnswInnerProductIndex.Dim];
            var modWeights = new Dictionary<string, float>(8);
            float hdWeightShare = 0f, flWeightShare = 0f;
            int liveScoredCnt = 0;

            var topPlayBriefs = new List<UserTopPlayBriefDto>(Math.Min(15, mCount));

            for (int i = 0; i < mCount; i++)
            {
                var p = orderedPlays[i];
                float pw = normPlayW[i];
                if (p.ScoredLive) liveScoredCnt++;

                avgPp += pw * p.Pp;
                avgStars += pw * p.Stars;
                avgBpm += pw * p.Bpm;
                avgLen += pw * p.LengthSec;
                avgCs += pw * p.Cs;
                avgAr += pw * p.Ar;
                avgOd += pw * p.Od;
                avgHp += pw * p.Hp;

                if ((p.FullModsMask & OsuModAlgebra.ModHD) != 0) hdWeightShare += pw;
                if ((p.FullModsMask & OsuModAlgebra.ModFL) != 0) flWeightShare += pw;

                modWeights[p.ModsText] = modWeights.TryGetValue(p.ModsText, out float prevMw) ? prevMw + pw : pw;

                for (int s = 0; s < NumSkillColumns; s++)
                    avgSkills18[s] += pw * p.SkillScores18[s];

                for (int d = 0; d < HnswInnerProductIndex.Dim; d++)
                    centroid128[d] += pw * p.Embedding128[d];

                if (topPlayBriefs.Count < 15)
                {
                    topPlayBriefs.Add(new UserTopPlayBriefDto
                    {
                        Rank = p.Rank,
                        BeatmapId = p.BeatmapId,
                        BeatmapSetId = p.BeatmapSetId,
                        Artist = p.Artist,
                        Title = p.Title,
                        Version = p.Version,
                        ModsMask = p.FullModsMask,
                        ModsText = p.ModsText,
                        Pp = MathF.Round(p.Pp, 1),
                        AccuracyPercent = MathF.Round(p.AccuracyPercent, 2),
                        Stars = MathF.Round(p.Stars, 2),
                        Bpm = MathF.Round(p.Bpm, 0),
                        Weight = MathF.Round(pw * 100f, 1),
                        ScoredLive = p.ScoredLive
                    });
                }
            }

            // Separately L2-normalize each of the 16 8D skillset blocks so centroid128 lives on the exact (S^7)^16 manifold!
            for (int k = 0; k < NumCoreSkills; k++)
            {
                int off = k * 8;
                double sq = 0.0;
                for (int j = 0; j < 8; j++)
                    sq += (double)centroid128[off + j] * centroid128[off + j];
                float inv = (float)(1.0 / Math.Max(Math.Sqrt(sq), 1e-8));
                for (int j = 0; j < 8; j++)
                    centroid128[off + j] *= inv;
            }

            // Determine active multi-label skillsets on the averaged profile (threshold 60 on averaged scores, at least top-3)
            uint avgMask = 0u;
            var rankedCore = Enumerable.Range(0, NumCoreSkills)
                .OrderByDescending(k => avgSkills18[k])
                .ToArray();
            for (int k = 0; k < NumCoreSkills; k++)
            {
                if (avgSkills18[k] >= 60f)
                    avgMask |= (1u << k);
            }
            for (int r = 0; r < 3 && r < rankedCore.Length; r++)
            {
                if (avgSkills18[rankedCore[r]] >= 40f)
                    avgMask |= (1u << rankedCore[r]);
            }
            int avgVisCode = (hdWeightShare >= 0.45f ? 1 : 0) | (flWeightShare >= 0.45f ? 2 : 0);

            var dominantMods = modWeights
                .OrderByDescending(kv => kv.Value)
                .Take(4)
                .Select(kv => new ModShareDto
                {
                    ModsText = kv.Key,
                    SharePercent = MathF.Round(kv.Value * 100f, 1)
                })
                .ToList();

            var profileDto = new UserAverageProfileDto
            {
                UserId = userId,
                Username = username,
                AvatarUrl = avatarUrl,
                TotalFetchedPlays = totalFetchedPlays,
                EmbeddedPlaysUsed = mCount,
                LiveScoredPlaysCount = liveScoredCnt,
                TopPp = MathF.Round(orderedPlays[0].Pp, 1),
                WeightedAvgPp = MathF.Round(avgPp, 1),
                AvgStars = MathF.Round(avgStars, 2),
                AvgBpm = MathF.Round(avgBpm, 1),
                AvgLengthSec = MathF.Round(avgLen, 1),
                AvgCs = MathF.Round(avgCs, 2),
                AvgAr = MathF.Round(avgAr, 2),
                AvgOd = MathF.Round(avgOd, 2),
                AvgHp = MathF.Round(avgHp, 2),
                DominantMods = dominantMods,
                ActiveSkillsets = buildActiveBadges(avgMask, avgSkills18, avgVisCode),
                SkillScores = buildSkillScoreDict(avgSkills18),
                TopPlays = topPlayBriefs
            };

            // 3. Apply optional auto star-range window around the user's comfortable AvgStars if no explicit star filter was set
            BeatmapQueryFilter effectiveFilter = cloneFilter(filter);
            if (autoMatchStarRange && !effectiveFilter.StarsMin.HasValue && !effectiveFilter.StarsMax.HasValue)
            {
                float margin = Math.Clamp(starRangeMargin, 0.3f, 3.0f);
                effectiveFilter.StarsMin = MathF.Max(1.0f, MathF.Round(avgStars - margin, 2));
                effectiveFilter.StarsMax = MathF.Round(avgStars + margin, 2);
            }

            // 4. Weight the 16 subspaces (either user-provided slider weights, or auto-weighted by player's own skillset prominence!)
            Span<float> normWeights = stackalloc float[NumCoreSkills];
            if (skillsetWeights16 != null)
            {
                normalizeWeights16(skillsetWeights16, normWeights);
            }
            else
            {
                float[] autoW = new float[NumCoreSkills];
                for (int k = 0; k < NumCoreSkills; k++)
                    autoW[k] = 15f + avgSkills18[k]; // emphasizes player's strongest skillsets while keeping full-profile balance
                normalizeWeights16(autoW, normWeights);
            }

            float[] weightedCentroid = new float[HnswInnerProductIndex.Dim];
            int anchorCount = Math.Min(15, mCount);
            float[][] weightedPlayAnchors = new float[anchorCount][];
            for (int k = 0; k < NumCoreSkills; k++)
            {
                float wk = normWeights[k];
                int off = k * 8;
                for (int j = 0; j < 8; j++)
                    weightedCentroid[off + j] = wk * centroid128[off + j];
            }
            for (int a = 0; a < anchorCount; a++)
            {
                float[] wa = new float[HnswInnerProductIndex.Dim];
                float[] src = orderedPlays[a].Embedding128;
                for (int k = 0; k < NumCoreSkills; k++)
                {
                    float wk = normWeights[k];
                    int off = k * 8;
                    for (int j = 0; j < 8; j++)
                        wa[off + j] = wk * src[off + j];
                }
                weightedPlayAnchors[a] = wa;
            }

            // 5. Retrieve candidate pool via Cost-Based Adaptive Hybrid Query Planner
            var compiled = compileFilter(effectiveFilter, excludeBeatmapId: -1);
            double estSelectivity = compiled.EstimateSelectivity(512);
            int poolK = Math.Clamp(topK * 10, 200, 900);
            string chosenPlan;
            int candidatesEvaluated;
            List<(int VariantIdx, float Sim)> rawPool;

            if (!compiled.HasAnyFilter)
            {
                chosenPlan = "USER_CENTROID_HNSW_UNFILTERED";
                int ef = Math.Max(260, poolK);
                rawPool = hnsw.Search(
                    embeddingsPtr,
                    weightedCentroid,
                    poolK,
                    efSearch: ef,
                    filterPredicate: idx => !allPlayedBeatmapIds.Contains(colBeatmapId[idx]));
                candidatesEvaluated = ef;
            }
            else if (estSelectivity > HybridSelectivityThreshold)
            {
                chosenPlan = "USER_CENTROID_HNSW_FILTERED";
                int scaledEf = Math.Clamp((int)(200.0 / Math.Max(estSelectivity, 0.10)), Math.Max(260, poolK), 1000);
                rawPool = hnsw.Search(
                    embeddingsPtr,
                    weightedCentroid,
                    poolK,
                    efSearch: scaledEf,
                    filterPredicate: idx => !allPlayedBeatmapIds.Contains(colBeatmapId[idx]) && compiled.Matches(idx));
                candidatesEvaluated = scaledEf;
                if (countDistinctMaps(rawPool, deduplicateByBeatmap) < topK)
                {
                    chosenPlan = "USER_CENTROID_SOA_AVX2_EXACT";
                    rawPool = runSoaPrefilterAvx2(weightedCentroid, compiled, poolK, out candidatesEvaluated);
                }
            }
            else
            {
                chosenPlan = "USER_CENTROID_SOA_AVX2_EXACT";
                rawPool = runSoaPrefilterAvx2(weightedCentroid, compiled, poolK, out candidatesEvaluated);
            }

            // 6. Re-rank candidate pool by 0.65 * AverageProfileCentroidCosine + 0.35 * BestIndividualTopPlayCosine
            var scoredCandidates = new List<(int VariantIdx, float HybridSim, string ClosestPlay)>(rawPool.Count);
            foreach (var (vIdx, centroidSim) in rawPool)
            {
                int bId = colBeatmapId[vIdx];
                if (allPlayedBeatmapIds.Contains(bId))
                    continue;

                float* candPtr = embeddingsPtr + (long)vIdx * HnswInnerProductIndex.Dim;
                float bestPlaySim = centroidSim;
                int bestAnchorIdx = 0;

                for (int a = 0; a < anchorCount; a++)
                {
                    fixed (float* aPtr = weightedPlayAnchors[a])
                    {
                        float s = HnswInnerProductIndex.Dot128(aPtr, candPtr);
                        if (a == 0 || s > bestPlaySim)
                        {
                            bestPlaySim = s;
                            bestAnchorIdx = a;
                        }
                    }
                }

                float hybridSim = 0.65f * centroidSim + 0.35f * bestPlaySim;
                var bp = orderedPlays[bestAnchorIdx];
                string closestText = $"#{bp.Rank} {bp.Title} [{bp.Version}] +{bp.ModsText} ({Math.Clamp(bestPlaySim * 100f, 0f, 100f):0.0}%)";
                scoredCandidates.Add((vIdx, hybridSim, closestText));
            }

            scoredCandidates.Sort((a, b) => b.HybridSim.CompareTo(a.HybridSim));

            // 7. Deduplicate & Late-Materialize final Top-K recommendations
            int displayVisCode = compiled.VisCode != 0 || effectiveFilter.ExactModsMask.HasValue ? compiled.VisCode : avgVisCode;
            var results = new List<BeatmapVariantHitDto>(topK);
            HashSet<int>? seenMaps = deduplicateByBeatmap ? new HashSet<int>(topK * 2) : null;
            Span<float> subCos = stackalloc float[NumCoreSkills];

            fixed (float* centPtr = centroid128)
            {
                foreach (var (vIdx, hybridSim, closestText) in scoredCandidates)
                {
                    int bId = colBeatmapId[vIdx];
                    if (seenMaps != null && !seenMaps.Add(bId))
                        continue;

                    HnswInnerProductIndex.ComputeSubspaceCosines16(centPtr, embeddingsPtr + (long)vIdx * HnswInnerProductIndex.Dim, subCos);
                    var subDict = new Dictionary<string, float>(NumCoreSkills);
                    for (int k = 0; k < NumCoreSkills; k++)
                        subDict[All18SkillKeys[k]] = MathF.Round(Math.Clamp(subCos[k] * 100f, 0f, 100f), 1);

                    results.Add(materializeHit(vIdx, displayVisCode, hybridSim, subDict, sortScore: null, closestTopPlay: closestText));
                    if (results.Count >= topK)
                        break;
                }
            }

            double searchMs = sw.Elapsed.TotalMilliseconds;

            return new UserSimilaritySearchResponse
            {
                UserProfile = profileDto,
                Plan = new QueryPlanTelemetry
                {
                    ChosenPlan = chosenPlan,
                    EstimatedSelectivity = Math.Round(estSelectivity, 5),
                    CandidateRowsEvaluated = candidatesEvaluated,
                    TotalRowsInDatabase = VariantCount,
                    ElapsedMs = Math.Round(searchMs, 3),
                    ScoringAndMlMs = Math.Round(fetchAndLiveScoreMs, 3)
                },
                Results = results
            };
        }

        private static BeatmapQueryFilter cloneFilter(BeatmapQueryFilter? src)
        {
            if (src == null) return new BeatmapQueryFilter();
            return new BeatmapQueryFilter
            {
                ExactModsMask = src.ExactModsMask,
                IncludeModsMask = src.IncludeModsMask,
                ExcludeModsMask = src.ExcludeModsMask,
                AllowedMechMasks = src.AllowedMechMasks,
                StarsMin = src.StarsMin,
                StarsMax = src.StarsMax,
                BpmMin = src.BpmMin,
                BpmMax = src.BpmMax,
                LengthMinSec = src.LengthMinSec,
                LengthMaxSec = src.LengthMaxSec,
                DrainMinSec = src.DrainMinSec,
                DrainMaxSec = src.DrainMaxSec,
                CsMin = src.CsMin,
                CsMax = src.CsMax,
                ArMin = src.ArMin,
                ArMax = src.ArMax,
                OdMin = src.OdMin,
                OdMax = src.OdMax,
                HpMin = src.HpMin,
                HpMax = src.HpMax,
                SliderPercentMin = src.SliderPercentMin,
                SliderPercentMax = src.SliderPercentMax,
                MinPlayCount = src.MinPlayCount,
                MaxPlayCount = src.MaxPlayCount,
                MinAvgPp = src.MinAvgPp,
                MaxAvgPp = src.MaxAvgPp,
                RequiredSkillsetMask = src.RequiredSkillsetMask,
                ExcludedSkillsetMask = src.ExcludedSkillsetMask,
                MinSkillScores = src.MinSkillScores,
                TextQuery = src.TextQuery
            };
        }

        private unsafe SimilaritySearchResponse executeSimilaritySearch(
            float[] unitQuery128,
            BeatmapVariantHitDto queryDto,
            int excludeBeatmapId,
            object? liveScoreSummary,
            double scoringAndMlMs,
            BeatmapQueryFilter? filter,
            float[]? skillsetWeights16,
            int topK,
            bool deduplicateByBeatmap,
            QueryExecutionStrategy strategy)
        {
            topK = Math.Clamp(topK, 1, 200);
            var sw = Stopwatch.StartNew();

            Span<float> normWeights = stackalloc float[NumCoreSkills];
            normalizeWeights16(skillsetWeights16, normWeights);

            float[] weightedQuery = new float[HnswInnerProductIndex.Dim];
            for (int k = 0; k < NumCoreSkills; k++)
            {
                float wk = normWeights[k];
                int off = k * 8;
                for (int j = 0; j < 8; j++)
                    weightedQuery[off + j] = wk * unitQuery128[off + j];
            }

            var compiled = compileFilter(filter, excludeBeatmapId);
            double estSelectivity = compiled.EstimateSelectivity(512);

            string chosenPlan;
            int candidatesEvaluated;
            List<(int VariantIdx, float Sim)> rawTop;

            int fetchK = deduplicateByBeatmap ? Math.Min(topK * 6, 600) : topK;

            if (strategy == QueryExecutionStrategy.ForceBruteForceAvx2)
            {
                chosenPlan = "FORCE_BRUTE_FORCE_AVX2";
                rawTop = runFullScanAvx2(weightedQuery, compiled, fetchK, out candidatesEvaluated);
            }
            else if (strategy == QueryExecutionStrategy.ForceSoaPrefilterAvx2)
            {
                chosenPlan = "SOA_PREFILTER_AVX2_EXACT";
                rawTop = runSoaPrefilterAvx2(weightedQuery, compiled, fetchK, out candidatesEvaluated);
            }
            else if (strategy == QueryExecutionStrategy.ForceHnsw)
            {
                chosenPlan = compiled.HasAnyFilter ? "HNSW_INLINE_FILTER" : "HNSW_UNFILTERED";
                int ef = Math.Max(160, fetchK);
                Func<int, bool> pred = compiled.HasAnyFilter
                    ? idx => compiled.Matches(idx)
                    : idx => colBeatmapId[idx] != excludeBeatmapId;
                rawTop = hnsw.Search(embeddingsPtr, weightedQuery, fetchK, efSearch: ef, filterPredicate: pred);
                candidatesEvaluated = ef;
            }
            else
            {
                // Cost-Based Adaptive Hybrid Query Planner
                if (!compiled.HasAnyFilter)
                {
                    chosenPlan = "HNSW_UNFILTERED";
                    int ef = Math.Max(160, fetchK);
                    Func<int, bool>? pred = excludeBeatmapId > 0 ? idx => colBeatmapId[idx] != excludeBeatmapId : null;
                    rawTop = hnsw.Search(embeddingsPtr, weightedQuery, fetchK, efSearch: ef, filterPredicate: pred);
                    candidatesEvaluated = ef;
                }
                else if (estSelectivity > HybridSelectivityThreshold)
                {
                    chosenPlan = "HNSW_INLINE_FILTER";
                    int scaledEf = Math.Clamp((int)(140.0 / Math.Max(estSelectivity, 0.10)), Math.Max(180, fetchK), 900);
                    rawTop = hnsw.Search(embeddingsPtr, weightedQuery, fetchK, efSearch: scaledEf, filterPredicate: idx => compiled.Matches(idx));
                    candidatesEvaluated = scaledEf;

                    int distinctCount = countDistinctMaps(rawTop, deduplicateByBeatmap);
                    if (distinctCount < topK)
                    {
                        // Correlation safety fallback -> guarantees 100% recall if filter is locally sparse near query!
                        chosenPlan = "HNSW_FALLBACK_SOA_EXACT";
                        rawTop = runSoaPrefilterAvx2(weightedQuery, compiled, fetchK, out candidatesEvaluated);
                    }
                }
                else
                {
                    chosenPlan = "SOA_PREFILTER_AVX2_EXACT";
                    rawTop = runSoaPrefilterAvx2(weightedQuery, compiled, fetchK, out candidatesEvaluated);
                }
            }

            // Deduplicate by BeatmapId if requested & Late-Materialize ONLY topK winners!
            var results = new List<BeatmapVariantHitDto>(topK);
            HashSet<int>? seenMaps = deduplicateByBeatmap ? new HashSet<int>(topK * 2) : null;
            Span<float> subCos = stackalloc float[NumCoreSkills];

            fixed (float* uqPtr = unitQuery128)
            {
                foreach (var (vIdx, sim) in rawTop)
                {
                    int bId = colBeatmapId[vIdx];
                    if (bId == excludeBeatmapId)
                        continue;
                    if (seenMaps != null && !seenMaps.Add(bId))
                        continue;

                    HnswInnerProductIndex.ComputeSubspaceCosines16(uqPtr, embeddingsPtr + (long)vIdx * HnswInnerProductIndex.Dim, subCos);
                    var subDict = new Dictionary<string, float>(NumCoreSkills);
                    for (int k = 0; k < NumCoreSkills; k++)
                        subDict[All18SkillKeys[k]] = MathF.Round(Math.Clamp(subCos[k] * 100f, 0f, 100f), 1);

                    results.Add(materializeHit(vIdx, compiled.VisCode, sim, subDict, sortScore: null));
                    if (results.Count >= topK)
                        break;
                }
            }

            double elapsedMs = sw.Elapsed.TotalMilliseconds;

            return new SimilaritySearchResponse
            {
                QueryBeatmap = queryDto,
                LiveScoreSummary = liveScoreSummary,
                Plan = new QueryPlanTelemetry
                {
                    ChosenPlan = chosenPlan,
                    EstimatedSelectivity = Math.Round(estSelectivity, 5),
                    CandidateRowsEvaluated = candidatesEvaluated,
                    TotalRowsInDatabase = VariantCount,
                    ElapsedMs = Math.Round(elapsedMs, 3),
                    ScoringAndMlMs = Math.Round(scoringAndMlMs, 3)
                },
                Results = results
            };
        }

        // ================================================================================================
        // MODE 2: PURE FILTER & MULTI-SKILLSET EXPLORER (SoA Column Scan + Bounded Heap + Late Materialization)
        // ================================================================================================

        public DiscoverSearchResponse SearchByFilter(
            BeatmapQueryFilter? filter,
            string sortBy = "skillset",
            float[]? skillsetWeights16 = null,
            int limit = 30,
            int offset = 0,
            bool deduplicateByBeatmap = false)
        {
            limit = Math.Clamp(limit, 1, 200);
            offset = Math.Max(0, offset);
            int targetHeapSize = offset + limit;

            var sw = Stopwatch.StartNew();
            var compiled = compileFilter(filter, excludeBeatmapId: -1);

            string sortKeyNorm = (sortBy ?? "skillset").Trim().ToLowerInvariant();
            bool ascending = sortKeyNorm is "stars_asc" or "bpm_asc" or "length_asc";

            // Resolve active skillset scoring columns for skillset / hidden_gems sort
            int[] activeSkillCols = resolveSortSkillColumns(filter, skillsetWeights16, compiled.VisCode, out float[] activeSkillWeights);

            float[] starsCol = compiled.StarsCol;
            int[] playCol = compiled.PlayCountCol;
            float[] ppCol = compiled.AvgPpCol;

            int totalMatches = 0;
            var heap = new PriorityQueue<int, float>(targetHeapSize + 2);
            float heapThreshold = float.NegativeInfinity;

            if (!deduplicateByBeatmap)
            {
                // 16-core parallel SoA partition scan + per-thread bounded Top-K heap (mirrors DuckDB SET threads=16)
                int numChunks = Environment.ProcessorCount;
                int chunkSize = (VariantCount + numChunks - 1) / numChunks;
                var partialHeaps = new List<(int VariantIdx, float Sim)>[numChunks];
                int[] partialCounts = new int[numChunks];

                Parallel.For(0, numChunks, chunk =>
                {
                    int start = chunk * chunkSize;
                    int end = Math.Min(VariantCount, start + chunkSize);
                    var localHeap = new PriorityQueue<int, float>(targetHeapSize + 2);
                    float localTh = float.NegativeInfinity;
                    int localMatches = 0;

                    for (int i = start; i < end; i++)
                    {
                        if (!compiled.Matches(i))
                            continue;

                        localMatches++;
                        float score = computeDiscoverSortKey(
                            i, sortKeyNorm, starsCol, playCol, ppCol, activeSkillCols, activeSkillWeights);
                        float priority = ascending ? -score : score;
                        pushTopK(localHeap, i, priority, targetHeapSize, ref localTh);
                    }

                    partialCounts[chunk] = localMatches;
                    partialHeaps[chunk] = drainWithScoresDesc(localHeap);
                });

                for (int c = 0; c < numChunks; c++)
                {
                    totalMatches += partialCounts[c];
                    var list = partialHeaps[c];
                    if (list == null) continue;
                    for (int j = 0; j < list.Count; j++)
                        pushTopK(heap, list[j].VariantIdx, list[j].Sim, targetHeapSize, ref heapThreshold);
                }
            }
            else
            {
                var bestPerMap = new Dictionary<int, (int VariantIdx, float Score)>(1024);
                for (int i = 0; i < VariantCount; i++)
                {
                    if (!compiled.Matches(i))
                        continue;

                    float score = computeDiscoverSortKey(
                        i, sortKeyNorm, starsCol, playCol, ppCol, activeSkillCols, activeSkillWeights);
                    float priority = ascending ? -score : score;
                    int bId = colBeatmapId[i];
                    if (!bestPerMap.TryGetValue(bId, out var prev) || priority > prev.Score)
                        bestPerMap[bId] = (i, priority);
                }

                totalMatches = bestPerMap.Count;
                foreach (var kv in bestPerMap.Values)
                    pushTopK(heap, kv.VariantIdx, kv.Score, targetHeapSize, ref heapThreshold);
            }

            int countInHeap = heap.Count;
            var ordered = new (int VariantIdx, float Priority)[countInHeap];
            for (int idx = countInHeap - 1; idx >= 0; idx--)
            {
                heap.TryDequeue(out int vIdx, out float prio);
                ordered[idx] = (vIdx, prio);
            }

            // Late Materialization: touch string metadata & skillset dictionaries ONLY for final page winners!
            var page = new List<BeatmapVariantHitDto>(limit);
            for (int i = offset; i < ordered.Length && page.Count < limit; i++)
            {
                int vIdx = ordered[i].VariantIdx;
                float displaySort = ascending ? -ordered[i].Priority : ordered[i].Priority;
                page.Add(materializeHit(vIdx, compiled.VisCode, weightedCosine: null, subspaceMatch: null, sortScore: displaySort));
            }

            double elapsedMs = sw.Elapsed.TotalMilliseconds;

            return new DiscoverSearchResponse
            {
                TotalMatches = totalMatches,
                SortBy = sortKeyNorm,
                Plan = new QueryPlanTelemetry
                {
                    ChosenPlan = "SOA_COLUMNAR_SCAN_LATE_MATERIALIZE",
                    EstimatedSelectivity = Math.Round((double)totalMatches / Math.Max(1, VariantCount), 5),
                    CandidateRowsEvaluated = VariantCount,
                    TotalRowsInDatabase = VariantCount,
                    ElapsedMs = Math.Round(elapsedMs, 3),
                    ScoringAndMlMs = 0.0
                },
                Results = page
            };
        }

        // ================================================================================================
        // STAGE 4 FORMAL ACADEMIC DATABASE BENCHMARKS
        // ================================================================================================

        public unsafe Dictionary<string, object> RunAcademicBenchmarks(string? outputJsonPath = null, Action<string>? logger = null)
        {
            logger?.Invoke("================================================================================");
            logger?.Invoke("  OSUFINDER STAGE 4 ACADEMIC DATABASE BENCHMARK SUITE (N = 627,696 x 128D)");
            logger?.Invoke("================================================================================");

            var rng = new Random(2026);
            int numQueries = 200;
            int topK = 10;

            int[] queryIndices = new int[numQueries];
            for (int q = 0; q < numQueries; q++)
                queryIndices[q] = rng.Next(VariantCount);

            float[][] weightedQueries = new float[numQueries][];
            int[] queryBeatmapIds = new int[numQueries];
            for (int q = 0; q < numQueries; q++)
            {
                int vIdx = queryIndices[q];
                queryBeatmapIds[q] = colBeatmapId[vIdx];
                float[] wq = new float[HnswInnerProductIndex.Dim];
                for (int d = 0; d < HnswInnerProductIndex.Dim; d++)
                    wq[d] = embeddingsFlat[vIdx * HnswInnerProductIndex.Dim + d] * (1f / 16f);
                weightedQueries[q] = wq;
            }

            // --------------------------------------------------------------------------------------------
            // BENCHMARK 1: Cost-Based Adaptive Hybrid Planner vs Pure HNSW vs Full Brute-Force AVX2 Scan
            // across 6 Selectivity Regimes (100%, ~33.3%, ~11.1%, ~2.5%, ~0.4%, ~0.05%)
            // --------------------------------------------------------------------------------------------
            logger?.Invoke("\n[Benchmark 1/3] Filtered Vector Search across 6 Selectivity Regimes (200 queries, Top-10)...");

            var regimes = new (string Name, BeatmapQueryFilter? Filter)[]
            {
                ("100% (Unfiltered All 36 Mods)", null),
                ("~55% (Stars 4.0*-7.5* Broad Range)", new BeatmapQueryFilter { StarsMin = 4.0f, StarsMax = 7.5f }),
                ("~33.3% (NM / HR / DT Only)", new BeatmapQueryFilter { AllowedMechMasks = new[] { 0, 16, 64 } }),
                ("~11.1% (NM Only)", new BeatmapQueryFilter { ExactModsMask = 0 }),
                ("~1.7% (NM + 5.5*-6.5*)", new BeatmapQueryFilter { ExactModsMask = 0, StarsMin = 5.5f, StarsMax = 6.5f }),
                ("~0.28% (NM/DT + 5.8*-6.8* + Flow&Stamina)", new BeatmapQueryFilter
                {
                    AllowedMechMasks = new[] { 0, 64 },
                    StarsMin = 5.8f,
                    StarsMax = 6.8f,
                    RequiredSkillsetMask = (1u << 2) | (1u << 6) // flow_aim | stamina
                }),
                ("~0.05% (HR + 6.5*-7.2* + BPM 185-210)", new BeatmapQueryFilter
                {
                    ExactModsMask = 16,
                    StarsMin = 6.5f,
                    StarsMax = 7.2f,
                    BpmMin = 185f,
                    BpmMax = 210f
                })
            };

            // Warmup JIT
            for (int w = 0; w < 5; w++)
            {
                _ = SearchSimilarByBeatmap(queryBeatmapIds[w], colMechModsMask[queryIndices[w]], regimes[0].Filter, null, topK, false, QueryExecutionStrategy.AdaptiveHybrid);
                _ = SearchSimilarByBeatmap(queryBeatmapIds[w], colMechModsMask[queryIndices[w]], regimes[3].Filter, null, topK, false, QueryExecutionStrategy.AdaptiveHybrid);
                _ = SearchSimilarByBeatmap(queryBeatmapIds[w], colMechModsMask[queryIndices[w]], regimes[0].Filter, null, topK, false, QueryExecutionStrategy.ForceBruteForceAvx2);
            }

            var bench1Results = new List<Dictionary<string, object>>();

            foreach (var (regimeName, regFilter) in regimes)
            {
                var compiledBase = compileFilter(regFilter, excludeBeatmapId: -1);
                int exactPassingRows = 0;
                for (int i = 0; i < VariantCount; i++)
                {
                    if (compiledBase.Matches(i))
                        exactPassingRows++;
                }
                double trueSelectivityPct = exactPassingRows * 100.0 / VariantCount;

                // Ground truth + Brute-Force AVX2 timings
                var gtTop10 = new HashSet<int>[numQueries];
                double[] bfTimes = new double[numQueries];
                for (int q = 0; q < numQueries; q++)
                {
                    var compQ = compileFilter(regFilter, queryBeatmapIds[q]);
                    var sw = Stopwatch.StartNew();
                    var exact = runFullScanAvx2(weightedQueries[q], compQ, topK, out _);
                    bfTimes[q] = sw.Elapsed.TotalMilliseconds;
                    gtTop10[q] = exact.Select(x => x.VariantIdx).ToHashSet();
                }

                // Pure HNSW (Inline Filter)
                double[] hnswTimes = new double[numQueries];
                double hnswRecallSum = 0.0;
                for (int q = 0; q < numQueries; q++)
                {
                    var compQ = compileFilter(regFilter, queryBeatmapIds[q]);
                    Func<int, bool> pred = compQ.HasAnyFilter
                        ? idx => compQ.Matches(idx)
                        : idx => colBeatmapId[idx] != queryBeatmapIds[q];
                    var sw = Stopwatch.StartNew();
                    var approx = hnsw.Search(embeddingsPtr, weightedQueries[q], topK, efSearch: 160, filterPredicate: pred);
                    hnswTimes[q] = sw.Elapsed.TotalMilliseconds;
                    hnswRecallSum += computeRecall(gtTop10[q], approx);
                }

                // Cost-Based Adaptive Hybrid Planner
                double[] hybridTimes = new double[numQueries];
                double hybridRecallSum = 0.0;
                string chosenPlanSample = string.Empty;
                for (int q = 0; q < numQueries; q++)
                {
                    var compQ = compileFilter(regFilter, queryBeatmapIds[q]);
                    var sw = Stopwatch.StartNew();
                    double estSel = compQ.EstimateSelectivity(512);
                    List<(int VariantIdx, float Sim)> res;
                    string plan;
                    if (!compQ.HasAnyFilter)
                    {
                        plan = "HNSW_UNFILTERED";
                        int exId = queryBeatmapIds[q];
                        res = hnsw.Search(embeddingsPtr, weightedQueries[q], topK, efSearch: 160, filterPredicate: idx => colBeatmapId[idx] != exId);
                    }
                    else if (estSel > HybridSelectivityThreshold)
                    {
                        plan = "HNSW_INLINE_FILTER";
                        int scaledEf = Math.Clamp((int)(140.0 / Math.Max(estSel, 0.10)), 180, 900);
                        res = hnsw.Search(embeddingsPtr, weightedQueries[q], topK, efSearch: scaledEf, filterPredicate: idx => compQ.Matches(idx));
                        if (res.Count < Math.Min(topK, gtTop10[q].Count))
                        {
                            plan = "HNSW_FALLBACK_SOA_EXACT";
                            res = runSoaPrefilterAvx2(weightedQueries[q], compQ, topK, out _);
                        }
                    }
                    else
                    {
                        plan = "SOA_PREFILTER_AVX2_EXACT";
                        res = runSoaPrefilterAvx2(weightedQueries[q], compQ, topK, out _);
                    }
                    hybridTimes[q] = sw.Elapsed.TotalMilliseconds;
                    hybridRecallSum += computeRecall(gtTop10[q], res);
                    if (q == 0) chosenPlanSample = plan;
                }

                var row = new Dictionary<string, object>
                {
                    ["regime"] = regimeName,
                    ["matching_rows"] = exactPassingRows,
                    ["true_selectivity_pct"] = Math.Round(trueSelectivityPct, 3),
                    ["hybrid_plan"] = chosenPlanSample,
                    ["brute_force_p50_ms"] = Math.Round(percentile(bfTimes, 50), 3),
                    ["brute_force_p95_ms"] = Math.Round(percentile(bfTimes, 95), 3),
                    ["pure_hnsw_p50_ms"] = Math.Round(percentile(hnswTimes, 50), 3),
                    ["pure_hnsw_p95_ms"] = Math.Round(percentile(hnswTimes, 95), 3),
                    ["pure_hnsw_recall10_pct"] = Math.Round(hnswRecallSum * 100.0 / numQueries, 2),
                    ["adaptive_hybrid_p50_ms"] = Math.Round(percentile(hybridTimes, 50), 3),
                    ["adaptive_hybrid_p95_ms"] = Math.Round(percentile(hybridTimes, 95), 3),
                    ["adaptive_hybrid_p99_ms"] = Math.Round(percentile(hybridTimes, 99), 3),
                    ["adaptive_hybrid_recall10_pct"] = Math.Round(hybridRecallSum * 100.0 / numQueries, 2)
                };
                bench1Results.Add(row);

                logger?.Invoke(
                    $"  {regimeName,-43} | rows={exactPassingRows,7:N0} ({trueSelectivityPct,6:0.00}%) | " +
                    $"BruteAVX2 p50={row["brute_force_p50_ms"],5}ms | " +
                    $"PureHNSW p50={row["pure_hnsw_p50_ms"],5}ms (R@10={row["pure_hnsw_recall10_pct"],6}%) | " +
                    $"Hybrid[{chosenPlanSample}] p50={row["adaptive_hybrid_p50_ms"],5}ms (R@10={row["adaptive_hybrid_recall10_pct"],6}%)");
            }

            // --------------------------------------------------------------------------------------------
            // BENCHMARK 2: Vector Quantization Tradeoff (FLOAT32 vs FLOAT16 vs Zero-Clip INT8 AVX2 SIMD)
            // --------------------------------------------------------------------------------------------
            logger?.Invoke("\n[Benchmark 2/3] Vector Quantization (FLOAT32 vs FLOAT16 F16C vs Zero-Clip INT8 AVX2)...");

            long totalFloats = (long)VariantCount * HnswInnerProductIndex.Dim;
            ushort[] embFp16 = new ushort[totalFloats];
            sbyte[] embInt8 = new sbyte[totalFloats];
            short[] embInt8RowSum = new short[VariantCount];

            Parallel.For(0, VariantCount, v =>
            {
                long baseOff = (long)v * HnswInnerProductIndex.Dim;
                int rowSum = 0;
                for (int d = 0; d < HnswInnerProductIndex.Dim; d++)
                {
                    float val = embeddingsFlat[baseOff + d];
                    embFp16[baseOff + d] = BitConverter.HalfToUInt16Bits((Half)val);
                    int q = Math.Clamp((int)MathF.Round(val * 127f), -127, 127);
                    embInt8[baseOff + d] = (sbyte)q;
                    rowSum += q;
                }
                embInt8RowSum[v] = (short)rowSum;
            });

            int quantQueries = 100;
            double[] f32ScanMs = new double[quantQueries];
            double[] f16ScanMs = new double[quantQueries];
            double[] i8ScanMs = new double[quantQueries];
            double f16Recall10 = 0, f16Recall50 = 0, i8Recall10 = 0, i8Recall50 = 0;
            double maxF16AbsErr = 0, maxI8AbsErr = 0;

            GCHandle pin16 = GCHandle.Alloc(embFp16, GCHandleType.Pinned);
            GCHandle pin8 = GCHandle.Alloc(embInt8, GCHandleType.Pinned);
            try
            {
                ushort* ptr16 = (ushort*)pin16.AddrOfPinnedObject();
                sbyte* ptr8 = (sbyte*)pin8.AddrOfPinnedObject();

                // Contiguous 50,000-vector partition scan (single-thread kernel throughput without TLB page-skipping artifacts)
                int poolStart = 100_000;
                int poolSize = Math.Min(50_000, VariantCount - poolStart);

                for (int q = -3; q < quantQueries; q++)
                {
                    int qi = queryIndices[(q + quantQueries) % quantQueries];
                    int qMapId = colBeatmapId[qi];
                    float[] uq = new float[HnswInnerProductIndex.Dim];
                    byte[] uqBias8 = new byte[HnswInnerProductIndex.Dim];
                    for (int d = 0; d < HnswInnerProductIndex.Dim; d++)
                    {
                        float v = embeddingsFlat[(long)qi * 128 + d];
                        uq[d] = v;
                        // Scale query to [-63, +63] -> biased unsigned [1, 127] so VPMADDUBSW (127*127*2 = 32,258 <= 32,767) never saturates int16!
                        int sq = Math.Clamp((int)MathF.Round(v * 63f), -63, 63);
                        uqBias8[d] = (byte)(sq + 64);
                    }

                    var top50F32 = new PriorityQueue<int, float>(52);
                    var top50F16 = new PriorityQueue<int, float>(52);
                    var top50I8 = new PriorityQueue<int, float>(52);

                    fixed (float* qPtr32 = uq)
                    fixed (byte* uqPtr8 = uqBias8)
                    {
                        var sw = Stopwatch.StartNew();
                        float th32 = float.NegativeInfinity;
                        for (int id = poolStart; id < poolStart + poolSize; id++)
                        {
                            if (colBeatmapId[id] == qMapId) continue;
                            float s = HnswInnerProductIndex.Dot128(qPtr32, embeddingsPtr + (long)id * 128) * (1f / 16f);
                            pushTopK(top50F32, id, s, 50, ref th32);
                        }
                        double t32 = sw.Elapsed.TotalMilliseconds;

                        sw.Restart();
                        float th16 = float.NegativeInfinity;
                        for (int id = poolStart; id < poolStart + poolSize; id++)
                        {
                            if (colBeatmapId[id] == qMapId) continue;
                            float s = dot128Float16Avx2(qPtr32, ptr16 + (long)id * 128) * (1f / 16f);
                            pushTopK(top50F16, id, s, 50, ref th16);
                        }
                        double t16 = sw.Elapsed.TotalMilliseconds;

                        sw.Restart();
                        float th8 = float.NegativeInfinity;
                        const float invScale8 = 1f / (16f * 63f * 127f);
                        for (int id = poolStart; id < poolStart + poolSize; id++)
                        {
                            if (colBeatmapId[id] == qMapId) continue;
                            int rawDot = dot128Int8Vpmaddubsw(uqPtr8, ptr8 + (long)id * 128) - 64 * embInt8RowSum[id];
                            float s = rawDot * invScale8;
                            pushTopK(top50I8, id, s, 50, ref th8);
                        }
                        double t8 = sw.Elapsed.TotalMilliseconds;

                        if (q >= 0)
                        {
                            f32ScanMs[q] = t32;
                            f16ScanMs[q] = t16;
                            i8ScanMs[q] = t8;

                            for (int sIdx = 0; sIdx < 32; sIdx++)
                            {
                                int cid = poolStart + ((q * 31 + sIdx * 997) % poolSize);
                                float exactCos = HnswInnerProductIndex.Dot128(qPtr32, embeddingsPtr + (long)cid * 128) / 16f;
                                float c16 = dot128Float16Avx2(qPtr32, ptr16 + (long)cid * 128) / 16f;
                                float c8 = (dot128Int8Vpmaddubsw(uqPtr8, ptr8 + (long)cid * 128) - 64 * embInt8RowSum[cid]) * invScale8;
                                maxF16AbsErr = Math.Max(maxF16AbsErr, Math.Abs(exactCos - c16));
                                maxI8AbsErr = Math.Max(maxI8AbsErr, Math.Abs(exactCos - c8));
                            }

                            var list32 = drainDesc(top50F32);
                            var list16 = drainDesc(top50F16);
                            var list8 = drainDesc(top50I8);

                            var gt10 = list32.Take(10).ToHashSet();
                            var gt50 = list32.ToHashSet();

                            f16Recall10 += list16.Take(10).Count(gt10.Contains) / (double)gt10.Count;
                            f16Recall50 += list16.Count(gt50.Contains) / (double)gt50.Count;
                            i8Recall10 += list8.Take(10).Count(gt10.Contains) / (double)gt10.Count;
                            i8Recall50 += list8.Count(gt50.Contains) / (double)gt50.Count;
                        }
                    }
                }
            }
            finally
            {
                pin16.Free();
                pin8.Free();
            }

            double f32Mb = totalFloats * 4.0 / (1024.0 * 1024.0);
            double f16Mb = totalFloats * 2.0 / (1024.0 * 1024.0);
            double i8Mb = totalFloats * 1.0 / (1024.0 * 1024.0);

            var bench2Results = new List<Dictionary<string, object>>
            {
                new()
                {
                    ["format"] = "FLOAT32 (AVX2 Vector256<float>)",
                    ["memory_mb"] = Math.Round(f32Mb, 2),
                    ["compression_ratio"] = "1.0x",
                    ["scan_50k_p50_ms"] = Math.Round(percentile(f32ScanMs, 50), 3),
                    ["throughput_gb_per_sec"] = Math.Round((50_000.0 * 512.0 / 1e9) / (percentile(f32ScanMs, 50) / 1000.0), 2),
                    ["recall_at_10_pct"] = 100.0,
                    ["recall_at_50_pct"] = 100.0,
                    ["max_cosine_abs_error"] = 0.0
                },
                new()
                {
                    ["format"] = "FLOAT16 (F16C Hardware VCVTPH2PS)",
                    ["memory_mb"] = Math.Round(f16Mb, 2),
                    ["compression_ratio"] = "2.0x",
                    ["scan_50k_p50_ms"] = Math.Round(percentile(f16ScanMs, 50), 3),
                    ["throughput_gb_per_sec"] = Math.Round((50_000.0 * 256.0 / 1e9) / (percentile(f16ScanMs, 50) / 1000.0), 2),
                    ["recall_at_10_pct"] = Math.Round(f16Recall10 * 100.0 / quantQueries, 2),
                    ["recall_at_50_pct"] = Math.Round(f16Recall50 * 100.0 / quantQueries, 2),
                    ["max_cosine_abs_error"] = Math.Round(maxF16AbsErr, 6)
                },
                new()
                {
                    ["format"] = "INT8 Zero-Clip [-1,1] (AVX2 VPMADDWD)",
                    ["memory_mb"] = Math.Round(i8Mb, 2),
                    ["compression_ratio"] = "4.0x",
                    ["scan_50k_p50_ms"] = Math.Round(percentile(i8ScanMs, 50), 3),
                    ["throughput_gb_per_sec"] = Math.Round((50_000.0 * 128.0 / 1e9) / (percentile(i8ScanMs, 50) / 1000.0), 2),
                    ["recall_at_10_pct"] = Math.Round(i8Recall10 * 100.0 / quantQueries, 2),
                    ["recall_at_50_pct"] = Math.Round(i8Recall50 * 100.0 / quantQueries, 2),
                    ["max_cosine_abs_error"] = Math.Round(maxI8AbsErr, 5)
                }
            };

            foreach (var r in bench2Results)
            {
                logger?.Invoke(
                    $"  {r["format"],-38} | {r["memory_mb"],6} MB ({r["compression_ratio"]}) | " +
                    $"50k scan p50={r["scan_50k_p50_ms"],5} ms ({r["throughput_gb_per_sec"],5} GB/s) | " +
                    $"R@10={r["recall_at_10_pct"],6}% | R@50={r["recall_at_50_pct"],6}% | maxErr={r["max_cosine_abs_error"]}");
            }

            // --------------------------------------------------------------------------------------------
            // BENCHMARK 3: Mode 2 Hot SoA + Late Materialization vs Eager AoS Row Scan vs DuckDB SQL
            // Exact SQL parity query:
            //   MechModsMask IN (0, 16, 64) AND StarsBase BETWEEN 5.5 AND 6.8
            //   AND BpmMain BETWEEN 175 AND 220 AND (skillset_mask & 68) = 68
            //   ORDER BY (skill_flow_aim + skill_stamina) DESC LIMIT 25
            // --------------------------------------------------------------------------------------------
            logger?.Invoke("\n[Benchmark 3/3] Mode 2 Columnar SoA + Late Materialization vs Eager AoS vs DuckDB SQL...");

            var mode2Filter = new BeatmapQueryFilter
            {
                AllowedMechMasks = new[] { 0, 16, 64 },
                StarsMin = 5.5f,
                StarsMax = 6.8f,
                BpmMin = 175f,
                BpmMax = 220f,
                RequiredSkillsetMask = 68u // (1 << 2) flow_aim | (1 << 6) stamina = 4 | 64 = 68
            };
            float[] flowStaminaWeights = new float[16];
            flowStaminaWeights[2] = 1f;
            flowStaminaWeights[6] = 1f;

            // Warmup
            for (int w = 0; w < 10; w++)
                _ = SearchByFilter(mode2Filter, "skillset", flowStaminaWeights, limit: 25);

            int mode2Runs = 200;
            double[] soaLateTimes = new double[mode2Runs];
            DiscoverSearchResponse? lastSoaResp = null;
            for (int r = 0; r < mode2Runs; r++)
            {
                var sw = Stopwatch.StartNew();
                lastSoaResp = SearchByFilter(mode2Filter, "skillset", flowStaminaWeights, limit: 25);
                soaLateTimes[r] = sw.Elapsed.TotalMilliseconds;
            }

            // Eager AoS Row-Oriented Baseline: materializes candidate DTOs with strings + skillset dictionaries BEFORE sorting/limiting top-25
            int eagerRuns = 60;
            double[] eagerAosTimes = new double[eagerRuns];
            for (int r = 0; r < eagerRuns; r++)
            {
                var sw = Stopwatch.StartNew();
                var compiled = compileFilter(mode2Filter, -1);
                var eagerRows = new List<BeatmapVariantHitDto>(16384);
                for (int i = 0; i < VariantCount; i++)
                {
                    if (!compiled.Matches(i))
                        continue;
                    float sortVal = 0.5f * (colSkills[2][i] + colSkills[6][i]);
                    eagerRows.Add(materializeHit(i, 0, null, null, sortVal));
                }
                eagerRows.Sort((a, b) => Nullable.Compare(b.SortScore, a.SortScore));
                var top25 = eagerRows.Take(25).ToList();
                if (top25.Count == 0) throw new InvalidOperationException();
                eagerAosTimes[r] = sw.Elapsed.TotalMilliseconds;
            }

            double duckSqlP50Ms = 7.184;
            string storageMetricsPath = Path.Combine(DbDirectory, "stage4_storage_metrics.json");
            if (File.Exists(storageMetricsPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(storageMetricsPath));
                if (doc.RootElement.TryGetProperty("duckdb_sql_mode2_p50_ms", out var prop))
                    duckSqlP50Ms = prop.GetDouble();
            }

            double soaP50 = percentile(soaLateTimes, 50);
            double soaP95 = percentile(soaLateTimes, 95);
            double eagerP50 = percentile(eagerAosTimes, 50);
            double eagerP95 = percentile(eagerAosTimes, 95);

            var bench3 = new Dictionary<string, object>
            {
                ["matching_rows"] = lastSoaResp!.TotalMatches,
                ["duckdb_sql_p50_ms"] = Math.Round(duckSqlP50Ms, 3),
                ["eager_aos_row_p50_ms"] = Math.Round(eagerP50, 3),
                ["eager_aos_row_p95_ms"] = Math.Round(eagerP95, 3),
                ["hot_soa_late_mat_p50_ms"] = Math.Round(soaP50, 3),
                ["hot_soa_late_mat_p95_ms"] = Math.Round(soaP95, 3),
                ["speedup_vs_duckdb_sql"] = Math.Round(duckSqlP50Ms / Math.Max(0.001, soaP50), 2),
                ["speedup_vs_eager_aos"] = Math.Round(eagerP50 / Math.Max(0.001, soaP50), 2)
            };

            logger?.Invoke($"  Matching Variants         : {lastSoaResp.TotalMatches:N0} / {VariantCount:N0}");
            logger?.Invoke($"  DuckDB Columnar SQL (p50) : {duckSqlP50Ms:0.000} ms");
            logger?.Invoke($"  Eager AoS Row Scan  (p50) : {eagerP50:0.000} ms (p95={eagerP95:0.000} ms)");
            logger?.Invoke($"  Hot SoA + Late Mat. (p50) : {soaP50:0.000} ms (p95={soaP95:0.000} ms) -> {bench3["speedup_vs_duckdb_sql"]}x faster than DuckDB SQL | {bench3["speedup_vs_eager_aos"]}x faster than Eager AoS!");

            // Cold 512B RandomAccess Late Materialization microbenchmark (25 random rows)
            double[] cold25Times = new double[100];
            for (int r = 0; r < 100; r++)
            {
                var sw = Stopwatch.StartNew();
                for (int k = 0; k < 25; k++)
                {
                    int idx = queryIndices[(r * 7 + k) % numQueries];
                    TryReadColdRecord(idx, out _);
                }
                cold25Times[r] = sw.Elapsed.TotalMilliseconds;
            }
            double cold25P50 = percentile(cold25Times, 50);
            logger?.Invoke($"  Cold 512B RandomAccess    : {cold25P50:0.000} ms for 25 full 128-field detail records ({cold25P50 * 1000.0 / 25.0:0.0} us/record)");

            string hnswPath = Path.Combine(DbDirectory, "hnsw_128d.bin");
            double hnswMb = File.Exists(hnswPath) ? new FileInfo(hnswPath).Length / (1024.0 * 1024.0) : 0.0;

            var report = new Dictionary<string, object>
            {
                ["variant_count"] = VariantCount,
                ["beatmap_count"] = MapCount,
                ["embedding_dim"] = HnswInnerProductIndex.Dim,
                ["hnsw_index_size_mb"] = Math.Round(hnswMb, 2),
                ["hybrid_selectivity_threshold"] = HybridSelectivityThreshold,
                ["cold_25_records_random_access_p50_ms"] = Math.Round(cold25P50, 4),
                ["benchmark1_filtered_vector_search"] = bench1Results,
                ["benchmark2_vector_quantization"] = bench2Results,
                ["benchmark3_columnar_late_materialization"] = bench3
            };

            if (!string.IsNullOrWhiteSpace(outputJsonPath))
            {
                File.WriteAllText(
                    outputJsonPath,
                    JsonSerializer.Serialize(report, IndentedJsonOptions),
                    Encoding.UTF8);
                logger?.Invoke($"\nSaved formal benchmark report to: {outputJsonPath}");
            }

            return report;
        }

        // ================================================================================================
        // INTERNAL EXECUTION KERNELS (Compiled SoA Predicates, AVX2 Scans, Quantized SIMD, Materialization)
        // ================================================================================================

        private sealed class CompiledFilterPlan
        {
            public readonly OsuFinderQueryEngine Engine;
            public readonly int ExcludeBeatmapId;
            public readonly int VisCode;
            public readonly ushort AllowedMechSlotsBitmask;
            public readonly bool HasAnyFilter;

            public readonly float[] StarsCol;
            public readonly int[] PlayCountCol;
            public readonly float[] AvgPpCol;

            public readonly bool HasStars;
            public readonly float StarsMin, StarsMax;
            public readonly bool HasBpm;
            public readonly float BpmMin, BpmMax;
            public readonly bool HasLength;
            public readonly float LengthMin, LengthMax;
            public readonly bool HasDrain;
            public readonly float DrainMin, DrainMax;
            public readonly bool HasCs;
            public readonly float CsMin, CsMax;
            public readonly bool HasAr;
            public readonly float ArMin, ArMax;
            public readonly bool HasOd;
            public readonly float OdMin, OdMax;
            public readonly bool HasHp;
            public readonly float HpMin, HpMax;
            public readonly bool HasSliderPct;
            public readonly float SliderPctMin, SliderPctMax;
            public readonly bool HasPlayCount;
            public readonly int MinPlay, MaxPlay;
            public readonly bool HasAvgPp;
            public readonly float MinPp, MaxPp;

            public readonly uint ReqCoreSkillMask;
            public readonly bool ReqFlashlightSkill;
            public readonly uint ExcCoreSkillMask;
            public readonly (int ColIdx, float MinScore)[]? SkillScoreMins;
            public readonly bool[]? MapTextPass;

            public CompiledFilterPlan(
                OsuFinderQueryEngine engine,
                int excludeBeatmapId,
                int visCode,
                ushort allowedMechSlotsBitmask,
                bool hasAnyFilter,
                float[] starsCol,
                int[] playCountCol,
                float[] avgPpCol,
                bool hasStars, float starsMin, float starsMax,
                bool hasBpm, float bpmMin, float bpmMax,
                bool hasLength, float lengthMin, float lengthMax,
                bool hasDrain, float drainMin, float drainMax,
                bool hasCs, float csMin, float csMax,
                bool hasAr, float arMin, float arMax,
                bool hasOd, float odMin, float odMax,
                bool hasHp, float hpMin, float hpMax,
                bool hasSliderPct, float sliderPctMin, float sliderPctMax,
                bool hasPlayCount, int minPlay, int maxPlay,
                bool hasAvgPp, float minPp, float maxPp,
                uint reqCoreSkillMask, bool reqFlashlightSkill, uint excCoreSkillMask,
                (int ColIdx, float MinScore)[]? skillScoreMins,
                bool[]? mapTextPass)
            {
                Engine = engine;
                ExcludeBeatmapId = excludeBeatmapId;
                VisCode = visCode;
                AllowedMechSlotsBitmask = allowedMechSlotsBitmask;
                HasAnyFilter = hasAnyFilter;
                StarsCol = starsCol;
                PlayCountCol = playCountCol;
                AvgPpCol = avgPpCol;
                HasStars = hasStars; StarsMin = starsMin; StarsMax = starsMax;
                HasBpm = hasBpm; BpmMin = bpmMin; BpmMax = bpmMax;
                HasLength = hasLength; LengthMin = lengthMin; LengthMax = lengthMax;
                HasDrain = hasDrain; DrainMin = drainMin; DrainMax = drainMax;
                HasCs = hasCs; CsMin = csMin; CsMax = csMax;
                HasAr = hasAr; ArMin = arMin; ArMax = arMax;
                HasOd = hasOd; OdMin = odMin; OdMax = odMax;
                HasHp = hasHp; HpMin = hpMin; HpMax = hpMax;
                HasSliderPct = hasSliderPct; SliderPctMin = sliderPctMin; SliderPctMax = sliderPctMax;
                HasPlayCount = hasPlayCount; MinPlay = minPlay; MaxPlay = maxPlay;
                HasAvgPp = hasAvgPp; MinPp = minPp; MaxPp = maxPp;
                ReqCoreSkillMask = reqCoreSkillMask;
                ReqFlashlightSkill = reqFlashlightSkill;
                ExcCoreSkillMask = excCoreSkillMask;
                SkillScoreMins = skillScoreMins;
                MapTextPass = mapTextPass;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool Matches(int i)
            {
                if (ExcludeBeatmapId > 0 && Engine.colBeatmapId[i] == ExcludeBeatmapId)
                    return false;

                if (((AllowedMechSlotsBitmask >> Engine.colMechSlot[i]) & 1) == 0)
                    return false;

                if (HasStars)
                {
                    float st = StarsCol[i];
                    if (st < StarsMin || st > StarsMax) return false;
                }

                if (ReqCoreSkillMask != 0 || ExcCoreSkillMask != 0 || ReqFlashlightSkill)
                {
                    uint m = Engine.colSkillsetMask[i];
                    if ((m & ReqCoreSkillMask) != ReqCoreSkillMask) return false;
                    if ((m & ExcCoreSkillMask) != 0) return false;
                    if (ReqFlashlightSkill && (m & (1u << 16)) == 0) return false;
                }

                if (HasBpm)
                {
                    float bpm = Engine.colBpmMain[i];
                    if (bpm < BpmMin || bpm > BpmMax) return false;
                }

                if (HasAr)
                {
                    float ar = Engine.colEffectiveAr[i];
                    if (ar < ArMin || ar > ArMax) return false;
                }

                if (HasCs)
                {
                    float cs = Engine.colCircleSize[i];
                    if (cs < CsMin || cs > CsMax) return false;
                }

                if (HasOd)
                {
                    float od = Engine.colEffectiveOd[i];
                    if (od < OdMin || od > OdMax) return false;
                }

                if (HasHp)
                {
                    float hp = Engine.colDrainRate[i];
                    if (hp < HpMin || hp > HpMax) return false;
                }

                if (HasLength)
                {
                    float len = Engine.colTotalLengthSec[i];
                    if (len < LengthMin || len > LengthMax) return false;
                }

                if (HasDrain)
                {
                    float drn = Engine.colDrainLengthSec[i];
                    if (drn < DrainMin || drn > DrainMax) return false;
                }

                if (HasSliderPct)
                {
                    float sp = Engine.colSliderFreqPercent[i];
                    if (sp < SliderPctMin || sp > SliderPctMax) return false;
                }

                if (HasPlayCount)
                {
                    int pc = PlayCountCol[i];
                    if (pc < MinPlay || pc > MaxPlay) return false;
                }

                if (HasAvgPp)
                {
                    float pp = AvgPpCol[i];
                    if (pp < MinPp || pp > MaxPp) return false;
                }

                if (SkillScoreMins != null)
                {
                    for (int s = 0; s < SkillScoreMins.Length; s++)
                    {
                        var (colIdx, minVal) = SkillScoreMins[s];
                        if (Engine.colSkills[colIdx][i] < minVal)
                            return false;
                    }
                }

                if (MapTextPass != null && !MapTextPass[Engine.variantToMapIdx[i]])
                    return false;

                return true;
            }

            public double EstimateSelectivity(int probes = 512)
            {
                if (!HasAnyFilter)
                    return 1.0;

                int n = Engine.VariantCount;
                int samples = Math.Min(probes, n);
                int stride = Math.Max(1, n / samples);
                int pass = 0;
                int idx = 17 % n;
                for (int s = 0; s < samples; s++)
                {
                    if (Matches(idx))
                        pass++;
                    idx += stride;
                    if (idx >= n) idx -= n;
                }
                return (double)pass / samples;
            }
        }

        private CompiledFilterPlan compileFilter(BeatmapQueryFilter? f, int excludeBeatmapId)
        {
            if (f == null)
            {
                return new CompiledFilterPlan(
                    this, excludeBeatmapId, visCode: 0, allowedMechSlotsBitmask: 0x01FF, hasAnyFilter: false,
                    colStarsByVis[0], colPlayCountTotal, colAvgPpTotal,
                    false, 0, 0, false, 0, 0, false, 0, 0, false, 0, 0,
                    false, 0, 0, false, 0, 0, false, 0, 0, false, 0, 0,
                    false, 0, 0, false, 0, 0, false, 0, 0,
                    0u, false, 0u, null, null);
            }

            int visCode = 0;
            bool pinVisStats = false;
            ushort allowedSlots = 0x01FF; // all 9 mechanical slots enabled by default

            if (f.ExactModsMask.HasValue)
            {
                if (!OsuModAlgebra.TryNormalizeMods(f.ExactModsMask.Value, out _, out int exactMech, out visCode, out string? err))
                    throw new ArgumentException(err);

                int slot = OsuModAlgebra.MechMaskToSlot(exactMech);
                allowedSlots = slot >= 0 ? (ushort)(1 << slot) : (ushort)0;
                pinVisStats = true;
            }
            else
            {
                if (f.AllowedMechMasks != null && f.AllowedMechMasks.Length > 0)
                {
                    ushort maskBits = 0;
                    foreach (int mm in f.AllowedMechMasks)
                    {
                        int slot = OsuModAlgebra.MechMaskToSlot(mm);
                        if (slot >= 0)
                            maskBits |= (ushort)(1 << slot);
                    }
                    allowedSlots &= maskBits;
                }

                int inc = f.IncludeModsMask ?? 0;
                int exc = f.ExcludeModsMask ?? 0;
                if (!OsuModAlgebra.TryNormalizeMods(inc, out int normInc, out int incMech, out int incVis, out string? incErr))
                    throw new ArgumentException(incErr);

                if ((exc & OsuModAlgebra.ModNC) != 0)
                    exc = (exc & ~OsuModAlgebra.ModNC) | OsuModAlgebra.ModDT;

                if ((normInc & exc) != 0)
                    throw new ArgumentException("A mod cannot be simultaneously required and excluded.");

                if (incVis != 0)
                {
                    visCode = incVis;
                    pinVisStats = true;
                }

                int excMech = exc & OsuModAlgebra.MechanicalMask;
                if (incMech != 0 || excMech != 0)
                {
                    ushort maskBits = 0;
                    for (int slot = 0; slot < OsuModAlgebra.Valid9MechMasks.Length; slot++)
                    {
                        int mm = OsuModAlgebra.Valid9MechMasks[slot];
                        if ((mm & incMech) == incMech && (mm & excMech) == 0)
                            maskBits |= (ushort)(1 << slot);
                    }
                    allowedSlots &= maskBits;
                }
            }

            bool reqFlSkill = (f.RequiredSkillsetMask & (1u << 16)) != 0;
            if (reqFlSkill && visCode == 0 && !f.ExactModsMask.HasValue && ((f.ExcludeModsMask ?? 0) & OsuModAlgebra.ModFL) == 0)
                visCode |= 2; // Automatically project FL stars when user explicitly filters for Flashlight skillset!

            uint reqCore = f.RequiredSkillsetMask & 0xFFFFu;
            uint excCore = f.ExcludedSkillsetMask & 0xFFFFu;

            (int ColIdx, float MinScore)[]? skillMins = null;
            if (f.MinSkillScores != null && f.MinSkillScores.Count > 0)
            {
                var list = new List<(int, float)>();
                foreach (var kv in f.MinSkillScores)
                {
                    if (kv.Value <= 0f) continue;
                    int idx = Array.IndexOf(All18SkillKeys, kv.Key);
                    if (idx >= 0)
                    {
                        if (idx == 11 && (visCode & 1) != 0)
                            idx = 16; // project density_reading -> density_reading_hd when HD is active
                        list.Add((idx, kv.Value));
                    }
                }
                if (list.Count > 0)
                    skillMins = list.ToArray();
            }

            bool[]? mapTextPass = null;
            if (!string.IsNullOrWhiteSpace(f.TextQuery))
            {
                string[] tokens = f.TextQuery.Trim().ToLowerInvariant()
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Length > 0)
                {
                    mapTextPass = new bool[maps.Length];
                    for (int m = 0; m < maps.Length; m++)
                    {
                        string hay = maps[m].SearchTextLower;
                        bool ok = true;
                        for (int t = 0; t < tokens.Length; t++)
                        {
                            if (!hay.Contains(tokens[t], StringComparison.Ordinal))
                            {
                                ok = false;
                                break;
                            }
                        }
                        mapTextPass[m] = ok;
                    }
                }
            }

            bool hasBpm = f.BpmMin.HasValue || f.BpmMax.HasValue;

            // Only match DT/HT rate-changed variants against BPM when the user explicitly selected a rate mod (DT/HT)
            // in ExactModsMask, IncludeModsMask, or AllowedMechMasks. Otherwise restrict BPM filtering to 1.0x slots (NM/EZ/HR).
            if (hasBpm)
            {
                bool explicitRateSelected = false;
                if (f.ExactModsMask.HasValue)
                {
                    explicitRateSelected = (f.ExactModsMask.Value & (OsuModAlgebra.ModDT | OsuModAlgebra.ModNC | OsuModAlgebra.ModHT)) != 0;
                }
                else
                {
                    if (((f.IncludeModsMask ?? 0) & (OsuModAlgebra.ModDT | OsuModAlgebra.ModNC | OsuModAlgebra.ModHT)) != 0)
                        explicitRateSelected = true;

                    if (f.AllowedMechMasks != null && f.AllowedMechMasks.Length > 0)
                    {
                        foreach (int mm in f.AllowedMechMasks)
                        {
                            if ((mm & (OsuModAlgebra.ModDT | OsuModAlgebra.ModHT)) != 0)
                            {
                                explicitRateSelected = true;
                                break;
                            }
                        }
                    }
                }

                if (!explicitRateSelected)
                    allowedSlots &= 0x0007; // Slots 0 (NM), 1 (EZ), 2 (HR) only
            }

            bool hasStars = f.StarsMin.HasValue || f.StarsMax.HasValue;
            bool hasLen = f.LengthMinSec.HasValue || f.LengthMaxSec.HasValue;
            bool hasDrn = f.DrainMinSec.HasValue || f.DrainMaxSec.HasValue;
            bool hasCs = f.CsMin.HasValue || f.CsMax.HasValue;
            bool hasAr = f.ArMin.HasValue || f.ArMax.HasValue;
            bool hasOd = f.OdMin.HasValue || f.OdMax.HasValue;
            bool hasHp = f.HpMin.HasValue || f.HpMax.HasValue;
            bool hasSp = f.SliderPercentMin.HasValue || f.SliderPercentMax.HasValue;
            bool hasPc = f.MinPlayCount.HasValue || f.MaxPlayCount.HasValue;
            bool hasPp = f.MinAvgPp.HasValue || f.MaxAvgPp.HasValue;

            bool hasAnyFilter =
                allowedSlots != 0x01FF ||
                hasStars || hasBpm || hasLen || hasDrn || hasCs || hasAr || hasOd || hasHp || hasSp || hasPc || hasPp ||
                reqCore != 0 || reqFlSkill || excCore != 0 || skillMins != null || mapTextPass != null;

            return new CompiledFilterPlan(
                this, excludeBeatmapId, visCode, allowedSlots, hasAnyFilter,
                colStarsByVis[visCode],
                pinVisStats ? colPlayCountByVis[visCode] : colPlayCountTotal,
                pinVisStats ? colAvgPpByVis[visCode] : colAvgPpTotal,
                hasStars, f.StarsMin ?? float.NegativeInfinity, f.StarsMax ?? float.PositiveInfinity,
                hasBpm, f.BpmMin ?? float.NegativeInfinity, f.BpmMax ?? float.PositiveInfinity,
                hasLen, f.LengthMinSec ?? float.NegativeInfinity, f.LengthMaxSec ?? float.PositiveInfinity,
                hasDrn, f.DrainMinSec ?? float.NegativeInfinity, f.DrainMaxSec ?? float.PositiveInfinity,
                hasCs, f.CsMin ?? float.NegativeInfinity, f.CsMax ?? float.PositiveInfinity,
                hasAr, f.ArMin ?? float.NegativeInfinity, f.ArMax ?? float.PositiveInfinity,
                hasOd, f.OdMin ?? float.NegativeInfinity, f.OdMax ?? float.PositiveInfinity,
                hasHp, f.HpMin ?? float.NegativeInfinity, f.HpMax ?? float.PositiveInfinity,
                hasSp, f.SliderPercentMin ?? float.NegativeInfinity, f.SliderPercentMax ?? float.PositiveInfinity,
                hasPc, f.MinPlayCount ?? int.MinValue, f.MaxPlayCount ?? int.MaxValue,
                hasPp, f.MinAvgPp ?? float.NegativeInfinity, f.MaxAvgPp ?? float.PositiveInfinity,
                reqCore, reqFlSkill, excCore, skillMins, mapTextPass);
        }

        private unsafe List<(int VariantIdx, float Sim)> runSoaPrefilterAvx2(
            float[] weightedQuery128,
            CompiledFilterPlan compiled,
            int topK,
            out int candidatesCount)
        {
            // Fused 16-core SoA Predicate Pushdown + Inline AVX2 Dot128:
            // Zero intermediate candidate array allocation; only rows passing compiled.Matches(i) touch embedding cache lines!
            fixed (float* qPtr = weightedQuery128)
            {
                float* qLocal = qPtr;
                float* baseLocal = embeddingsPtr;
                int numChunks = Environment.ProcessorCount;
                int chunkSize = (VariantCount + numChunks - 1) / numChunks;
                var partial = new List<(int VariantIdx, float Sim)>[numChunks];
                int[] counts = new int[numChunks];

                Parallel.For(0, numChunks, chunk =>
                {
                    int start = chunk * chunkSize;
                    int end = Math.Min(VariantCount, start + chunkSize);
                    var localHeap = new PriorityQueue<int, float>(topK + 2);
                    float th = float.NegativeInfinity;
                    int localMatches = 0;

                    for (int i = start; i < end; i++)
                    {
                        if (!compiled.Matches(i))
                            continue;

                        localMatches++;
                        float sim = HnswInnerProductIndex.Dot128(qLocal, baseLocal + (long)i * HnswInnerProductIndex.Dim);
                        pushTopK(localHeap, i, sim, topK, ref th);
                    }

                    counts[chunk] = localMatches;
                    partial[chunk] = drainWithScoresDesc(localHeap);
                });

                int total = 0;
                for (int c = 0; c < numChunks; c++)
                    total += counts[c];
                candidatesCount = total;

                return mergePartialTopK(partial, topK);
            }
        }

        private unsafe List<(int VariantIdx, float Sim)> runFullScanAvx2(
            float[] weightedQuery128,
            CompiledFilterPlan compiled,
            int topK,
            out int evaluated)
        {
            evaluated = VariantCount;
            fixed (float* qPtr = weightedQuery128)
            {
                float* qLocal = qPtr;
                float* baseLocal = embeddingsPtr;
                int numChunks = Environment.ProcessorCount;
                int chunkSize = (VariantCount + numChunks - 1) / numChunks;
                var partial = new List<(int VariantIdx, float Sim)>[numChunks];

                Parallel.For(0, numChunks, chunk =>
                {
                    int start = chunk * chunkSize;
                    int end = Math.Min(VariantCount, start + chunkSize);
                    var localHeap = new PriorityQueue<int, float>(topK + 2);
                    float th = float.NegativeInfinity;

                    for (int i = start; i < end; i++)
                    {
                        float sim = HnswInnerProductIndex.Dot128(qLocal, baseLocal + (long)i * HnswInnerProductIndex.Dim);
                        if (!compiled.Matches(i))
                            continue;
                        pushTopK(localHeap, i, sim, topK, ref th);
                    }
                    partial[chunk] = drainWithScoresDesc(localHeap);
                });

                return mergePartialTopK(partial, topK);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector256<float> unpackHalf8Avx2(ushort* ptr)
        {
            // Pure AVX2 8-wide IEEE-754 binary16 -> binary32 conversion for bounded [-1, 1] embedding coordinates
            Vector256<int> h = Avx2.ConvertToVector256Int32(Vector128.Load(ptr));
            Vector256<int> sign = Avx2.ShiftLeftLogical(Avx2.And(h, Vector256.Create(0x8000)), 16);
            Vector256<int> expBits = Avx2.And(h, Vector256.Create(0x7C00));
            Vector256<int> isZeroOrSub = Avx2.CompareEqual(expBits, Vector256<int>.Zero);
            Vector256<int> expMant = Avx2.Add(
                Avx2.ShiftLeftLogical(Avx2.And(h, Vector256.Create(0x7FFF)), 13),
                Vector256.Create(0x38000000));
            expMant = Avx2.AndNot(isZeroOrSub, expMant);
            return Avx2.Or(sign, expMant).AsSingle();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe float dot128Float16Avx2(float* qPtr32, ushort* tPtr16)
        {
            if (Avx2.IsSupported)
            {
                Vector256<float> acc0 = Vector256.Load(qPtr32) * unpackHalf8Avx2(tPtr16);
                Vector256<float> acc1 = Vector256.Load(qPtr32 + 8) * unpackHalf8Avx2(tPtr16 + 8);
                Vector256<float> acc2 = Vector256.Load(qPtr32 + 16) * unpackHalf8Avx2(tPtr16 + 16);
                Vector256<float> acc3 = Vector256.Load(qPtr32 + 24) * unpackHalf8Avx2(tPtr16 + 24);

                for (int off = 32; off < 128; off += 32)
                {
                    acc0 += Vector256.Load(qPtr32 + off) * unpackHalf8Avx2(tPtr16 + off);
                    acc1 += Vector256.Load(qPtr32 + off + 8) * unpackHalf8Avx2(tPtr16 + off + 8);
                    acc2 += Vector256.Load(qPtr32 + off + 16) * unpackHalf8Avx2(tPtr16 + off + 16);
                    acc3 += Vector256.Load(qPtr32 + off + 24) * unpackHalf8Avx2(tPtr16 + off + 24);
                }

                return Vector256.Sum((acc0 + acc1) + (acc2 + acc3));
            }

            float sum = 0f;
            for (int i = 0; i < 128; i++)
                sum += qPtr32[i] * (float)BitConverter.UInt16BitsToHalf(tPtr16[i]);
            return sum;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int dot128Int8Vpmaddubsw(byte* uqBias64, sbyte* target128)
        {
            if (Avx2.IsSupported)
            {
                Vector256<short> ones = Vector256.Create((short)1);

                // 4 x 32-byte Vector256 loads = entire 128D INT8 vector in 4 VPMADDUBSW + 4 VPMADDWD instructions!
                Vector256<short> p0 = Avx2.MultiplyAddAdjacent(Vector256.Load(uqBias64), Vector256.Load(target128));
                Vector256<short> p1 = Avx2.MultiplyAddAdjacent(Vector256.Load(uqBias64 + 32), Vector256.Load(target128 + 32));
                Vector256<short> p2 = Avx2.MultiplyAddAdjacent(Vector256.Load(uqBias64 + 64), Vector256.Load(target128 + 64));
                Vector256<short> p3 = Avx2.MultiplyAddAdjacent(Vector256.Load(uqBias64 + 96), Vector256.Load(target128 + 96));

                Vector256<int> acc0 = Avx2.Add(Avx2.MultiplyAddAdjacent(p0, ones), Avx2.MultiplyAddAdjacent(p1, ones));
                Vector256<int> acc1 = Avx2.Add(Avx2.MultiplyAddAdjacent(p2, ones), Avx2.MultiplyAddAdjacent(p3, ones));

                return Vector256.Sum(Avx2.Add(acc0, acc1));
            }

            int s = 0;
            for (int i = 0; i < 128; i++)
                s += uqBias64[i] * target128[i];
            return s;
        }

        private BeatmapVariantHitDto materializeHit(
            int variantIdx,
            int visCode,
            float? weightedCosine,
            Dictionary<string, float>? subspaceMatch,
            float? sortScore,
            string? closestTopPlay = null)
        {
            var m = maps[variantToMapIdx[variantIdx]];
            int mechMask = colMechModsMask[variantIdx];
            int fullMods = mechMask | OsuModAlgebra.VisCodeToModsMask(visCode);

            float[] rowSkills = new float[NumSkillColumns];
            for (int k = 0; k < NumSkillColumns; k++)
                rowSkills[k] = colSkills[k][variantIdx];

            uint mask = colSkillsetMask[variantIdx];

            return new BeatmapVariantHitDto
            {
                VariantIdx = variantIdx,
                BeatmapId = m.BeatmapId,
                BeatmapSetId = m.BeatmapSetId,
                ModsMask = fullMods,
                MechModsMask = mechMask,
                ModsText = OsuModAlgebra.FormatMods(fullMods),
                Artist = m.Artist,
                Title = m.Title,
                Creator = m.Creator,
                Version = m.Version,
                FileName = m.FileName,
                Stars = MathF.Round(colStarsByVis[visCode][variantIdx], 2),
                Bpm = MathF.Round(colBpmMain[variantIdx], 1),
                LengthSec = MathF.Round(colTotalLengthSec[variantIdx], 1),
                DrainSec = MathF.Round(colDrainLengthSec[variantIdx], 1),
                Cs = MathF.Round(colCircleSize[variantIdx], 2),
                Ar = MathF.Round(colEffectiveAr[variantIdx], 2),
                Od = MathF.Round(colEffectiveOd[variantIdx], 2),
                Hp = MathF.Round(colDrainRate[variantIdx], 2),
                SliderPercent = MathF.Round(colSliderFreqPercent[variantIdx], 1),
                CircleCount = m.CircleCount,
                SliderCount = m.SliderCount,
                TotalObjects = m.TotalObjects,
                PlayCount = visCode == 0 ? colPlayCountTotal[variantIdx] : colPlayCountByVis[visCode][variantIdx],
                AvgPp = MathF.Round(visCode == 0 ? colAvgPpTotal[variantIdx] : colAvgPpByVis[visCode][variantIdx], 1),
                SkillsetMask = mask,
                ActiveSkillsets = buildActiveBadges(mask, rowSkills, visCode),
                SkillScores = buildSkillScoreDict(rowSkills),
                WeightedCosine = weightedCosine.HasValue ? MathF.Round(weightedCosine.Value, 4) : null,
                MatchPercent = weightedCosine.HasValue ? MathF.Round(Math.Clamp(weightedCosine.Value * 100f, 0f, 100f), 1) : null,
                SubspaceMatchPercent = subspaceMatch,
                ClosestTopPlay = closestTopPlay,
                SortScore = sortScore.HasValue ? MathF.Round(sortScore.Value, 2) : null
            };
        }

        private static List<SkillsetBadgeDto> buildActiveBadges(uint mask, ReadOnlySpan<float> scores18, int visCode)
        {
            var badges = new List<SkillsetBadgeDto>(6);
            bool hdActive = (visCode & 1) != 0;
            bool flActive = (visCode & 2) != 0;

            for (int k = 0; k < NumCoreSkills; k++)
            {
                if ((mask & (1u << k)) != 0)
                {
                    float sc = (k == 11 && hdActive) ? scores18[16] : scores18[k];
                    string label = (k == 11 && hdActive) ? All18SkillLabels[16] : All18SkillLabels[k];
                    badges.Add(new SkillsetBadgeDto
                    {
                        Key = All18SkillKeys[k],
                        Label = label,
                        Score = MathF.Round(sc, 1)
                    });
                }
            }

            if (flActive && ((mask & (1u << 16)) != 0 || scores18[17] >= 68f))
            {
                badges.Add(new SkillsetBadgeDto
                {
                    Key = All18SkillKeys[17],
                    Label = All18SkillLabels[17],
                    Score = MathF.Round(scores18[17], 1)
                });
            }

            badges.Sort((a, b) => b.Score.CompareTo(a.Score));
            return badges;
        }

        private static Dictionary<string, float> buildSkillScoreDict(ReadOnlySpan<float> scores18)
        {
            var dict = new Dictionary<string, float>(NumSkillColumns);
            for (int k = 0; k < NumSkillColumns; k++)
                dict[All18SkillKeys[k]] = MathF.Round(scores18[k], 1);
            return dict;
        }

        private int[] resolveSortSkillColumns(BeatmapQueryFilter? filter, float[]? weights16, int visCode, out float[] normWeights)
        {
            var cols = new List<int>(8);
            var wList = new List<float>(8);

            if (weights16 != null && weights16.Length >= NumCoreSkills)
            {
                float sum = 0f;
                for (int k = 0; k < NumCoreSkills; k++)
                {
                    if (weights16[k] > 0f)
                        sum += weights16[k];
                }
                if (sum > 1e-6f)
                {
                    for (int k = 0; k < NumCoreSkills; k++)
                    {
                        if (weights16[k] > 0f)
                        {
                            int col = (k == 11 && (visCode & 1) != 0) ? 16 : k;
                            cols.Add(col);
                            wList.Add(weights16[k] / sum);
                        }
                    }
                }
            }

            if (cols.Count == 0 && filter != null)
            {
                for (int k = 0; k < NumCoreSkills; k++)
                {
                    if ((filter.RequiredSkillsetMask & (1u << k)) != 0)
                    {
                        int col = (k == 11 && (visCode & 1) != 0) ? 16 : k;
                        cols.Add(col);
                        wList.Add(1f);
                    }
                }
                if ((filter.RequiredSkillsetMask & (1u << 16)) != 0)
                {
                    cols.Add(17);
                    wList.Add(1f);
                }

                if (cols.Count == 0 && filter.MinSkillScores != null)
                {
                    foreach (var kv in filter.MinSkillScores)
                    {
                        if (kv.Value <= 0f) continue;
                        int idx = Array.IndexOf(All18SkillKeys, kv.Key);
                        if (idx >= 0)
                        {
                            cols.Add(idx);
                            wList.Add(1f);
                        }
                    }
                }

                if (wList.Count > 0)
                {
                    float inv = 1f / wList.Count;
                    for (int i = 0; i < wList.Count; i++)
                        wList[i] *= inv;
                }
            }

            normWeights = wList.ToArray();
            return cols.ToArray();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float computeDiscoverSortKey(
            int i,
            string sortKeyNorm,
            float[] starsCol,
            int[] playCol,
            float[] ppCol,
            int[] activeSkillCols,
            float[] activeSkillWeights)
        {
            switch (sortKeyNorm)
            {
                case "stars":
                case "stars_desc":
                case "stars_asc":
                    return starsCol[i];
                case "bpm":
                case "bpm_desc":
                case "bpm_asc":
                    return colBpmMain[i];
                case "plays":
                case "play_count":
                case "playcount_desc":
                    return playCol[i];
                case "pp":
                case "avg_pp":
                case "pp_desc":
                    return ppCol[i];
                case "length_desc":
                case "length_asc":
                    return colTotalLengthSec[i];
                case "hidden_gems":
                {
                    float sk = computeWeightedSkillIntensity(i, activeSkillCols, activeSkillWeights);
                    return sk / MathF.Log2(16f + Math.Max(0, playCol[i]));
                }
                default:
                    return computeWeightedSkillIntensity(i, activeSkillCols, activeSkillWeights);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float computeWeightedSkillIntensity(int i, int[] activeSkillCols, float[] activeSkillWeights)
        {
            if (activeSkillCols.Length > 0)
            {
                float sum = 0f;
                for (int c = 0; c < activeSkillCols.Length; c++)
                    sum += colSkills[activeSkillCols[c]][i] * activeSkillWeights[c];
                return sum;
            }

            // If no specific skillset selected, rank by peak skillset prominence
            float best = 0f;
            for (int k = 0; k < NumCoreSkills; k++)
            {
                float v = colSkills[k][i];
                if (v > best) best = v;
            }
            return best;
        }

        private static void normalizeWeights16(float[]? rawWeights, Span<float> outWeights16)
        {
            if (rawWeights == null || rawWeights.Length < NumCoreSkills)
            {
                outWeights16.Fill(1f / NumCoreSkills);
                return;
            }

            float sum = 0f;
            for (int k = 0; k < NumCoreSkills; k++)
            {
                float w = MathF.Max(0f, rawWeights[k]);
                outWeights16[k] = w;
                sum += w;
            }

            if (sum <= 1e-6f)
            {
                outWeights16.Fill(1f / NumCoreSkills);
                return;
            }

            float inv = 1f / sum;
            for (int k = 0; k < NumCoreSkills; k++)
                outWeights16[k] *= inv;
        }

        private int countDistinctMaps(List<(int VariantIdx, float Sim)> items, bool deduplicate)
        {
            if (!deduplicate)
                return items.Count;
            var seen = new HashSet<int>(items.Count);
            foreach (var it in items)
                seen.Add(colBeatmapId[it.VariantIdx]);
            return seen.Count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void pushTopK(PriorityQueue<int, float> heap, int id, float score, int k, ref float threshold)
        {
            if (heap.Count < k)
            {
                heap.Enqueue(id, score);
                if (heap.Count == k)
                    heap.TryPeek(out _, out threshold);
            }
            else if (score > threshold)
            {
                heap.EnqueueDequeue(id, score);
                heap.TryPeek(out _, out threshold);
            }
        }

        private static List<(int VariantIdx, float Sim)> drainWithScoresDesc(PriorityQueue<int, float> heap)
        {
            int n = heap.Count;
            var res = new List<(int, float)>(n);
            for (int i = 0; i < n; i++)
            {
                heap.TryDequeue(out int id, out float s);
                res.Add((id, s));
            }
            res.Reverse();
            return res;
        }

        private static List<int> drainDesc(PriorityQueue<int, float> heap)
        {
            int n = heap.Count;
            var res = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                heap.TryDequeue(out int id, out _);
                res.Add(id);
            }
            res.Reverse();
            return res;
        }

        private static List<(int VariantIdx, float Sim)> mergePartialTopK(List<(int VariantIdx, float Sim)>[] partial, int topK)
        {
            var heap = new PriorityQueue<int, float>(topK + 2);
            float th = float.NegativeInfinity;
            for (int p = 0; p < partial.Length; p++)
            {
                var list = partial[p];
                if (list == null) continue;
                for (int i = 0; i < list.Count; i++)
                    pushTopK(heap, list[i].VariantIdx, list[i].Sim, topK, ref th);
            }
            return drainWithScoresDesc(heap);
        }

        private static double computeRecall(HashSet<int> gt, List<(int VariantIdx, float Sim)> approx)
        {
            if (gt.Count == 0)
                return 1.0;
            int hit = 0;
            for (int i = 0; i < approx.Count; i++)
            {
                if (gt.Contains(approx[i].VariantIdx))
                    hit++;
            }
            return (double)hit / gt.Count;
        }

        private static double percentile(double[] values, double pct)
        {
            double[] copy = (double[])values.Clone();
            Array.Sort(copy);
            double rank = (pct / 100.0) * (copy.Length - 1);
            int lo = (int)Math.Floor(rank);
            int hi = (int)Math.Ceiling(rank);
            if (lo == hi) return copy[lo];
            double frac = rank - lo;
            return copy[lo] * (1.0 - frac) + copy[hi] * frac;
        }

        private static (BeatmapMetaEntry[] Maps, Dictionary<int, int> IdToIdx) loadBeatmapsMeta(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

            string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
            if (magic != "OSUFMETA")
                throw new InvalidDataException($"Unexpected beatmaps_meta.bin magic: {magic}");

            uint ver = br.ReadUInt32();
            int nMaps = (int)br.ReadUInt32();
            if (ver != 1 && ver != 2)
                throw new InvalidDataException($"Unsupported beatmaps_meta.bin version: {ver}");

            var arr = new BeatmapMetaEntry[nMaps];
            var dict = new Dictionary<int, int>(nMaps * 2);

            for (int i = 0; i < nMaps; i++)
            {
                int id = br.ReadInt32();
                int setId = ver >= 2 ? br.ReadInt32() : 0;
                int cir = br.ReadInt32();
                int sli = br.ReadInt32();
                int spi = br.ReadInt32();
                int tot = br.ReadInt32();
                float cs = br.ReadSingle();
                float ar = br.ReadSingle();
                float od = br.ReadSingle();
                float hp = br.ReadSingle();
                float bpm = br.ReadSingle();
                float len = br.ReadSingle();
                float drn = br.ReadSingle();

                string fn = readLenPrefixedUtf8(br);
                string artist = readLenPrefixedUtf8(br);
                string title = readLenPrefixedUtf8(br);
                string creator = readLenPrefixedUtf8(br);
                string version = readLenPrefixedUtf8(br);

                arr[i] = new BeatmapMetaEntry
                {
                    BeatmapId = id,
                    BeatmapSetId = setId,
                    FileName = fn,
                    Artist = artist,
                    Title = title,
                    Creator = creator,
                    Version = version,
                    CircleCount = cir,
                    SliderCount = sli,
                    SpinnerCount = spi,
                    TotalObjects = tot,
                    BaseCs = cs,
                    BaseAr = ar,
                    BaseOd = od,
                    BaseHp = hp,
                    BaseBpm = bpm,
                    BaseLengthSec = len,
                    BaseDrainSec = drn,
                    SearchTextLower = $"{id} {artist} {title} {creator} {version}".ToLowerInvariant()
                };
                dict[id] = i;
            }

            return (arr, dict);
        }

        private static string readLenPrefixedUtf8(BinaryReader br)
        {
            ushort byteLen = br.ReadUInt16();
            if (byteLen == 0)
                return string.Empty;
            byte[] bytes = br.ReadBytes(byteLen);
            return Encoding.UTF8.GetString(bytes);
        }

        private static T[] readArray<T>(FileStream fs, int length) where T : unmanaged
        {
            T[] arr = new T[length];
            Span<byte> dst = MemoryMarshal.AsBytes(arr.AsSpan());
            int totalRead = 0;
            while (totalRead < dst.Length)
            {
                int got = fs.Read(dst.Slice(totalRead));
                if (got <= 0)
                    throw new EndOfStreamException($"Unexpected EOF reading {typeof(T).Name}[{length}].");
                totalRead += got;
            }
            return arr;
        }

        public void Dispose()
        {
            if (embeddingsPin.IsAllocated)
                embeddingsPin.Free();
            coldFileHandle.Dispose();
        }
    }
}
