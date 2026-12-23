using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OsuFinder.App;

bool serveMode = args.Any(a => string.Equals(a, "--serve", StringComparison.OrdinalIgnoreCase));
bool jsonMode = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
bool batchMode = args.Any(a => string.Equals(a, "--batch", StringComparison.OrdinalIgnoreCase));
bool verifyBatchMode = args.Any(a => string.Equals(a, "--verify-batch", StringComparison.OrdinalIgnoreCase));
bool profileBatchMode = args.Any(a => string.Equals(a, "--profile-batch", StringComparison.OrdinalIgnoreCase));
bool verifyMlMode = args.Any(a => string.Equals(a, "--verify-ml", StringComparison.OrdinalIgnoreCase));
bool buildIndexMode = args.Any(a => string.Equals(a, "--build-index", StringComparison.OrdinalIgnoreCase));
bool benchmarkDbMode = args.Any(a => string.Equals(a, "--benchmark-db", StringComparison.OrdinalIgnoreCase));

if (buildIndexMode || benchmarkDbMode)
{
    bool rebuild = buildIndexMode && args.Any(a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));
    using var engine = OsuFinderQueryEngine.Load(
        forceRebuildHnsw: rebuild,
        logger: Console.WriteLine);

    // Quick sanity query test (Mode 1 + Mode 2)
    var sim = engine.SearchSimilarByBeatmap(1000684, rawModsMask: 0, topK: 5);
    Console.WriteLine($"\n[Sanity Mode 1] Query: {sim.QueryBeatmap.Artist} - {sim.QueryBeatmap.Title} [{sim.QueryBeatmap.Version}] ({sim.QueryBeatmap.Stars:0.00}*, {sim.QueryBeatmap.ModsText})");
    Console.WriteLine($"  Plan: {sim.Plan.ChosenPlan} | Latency: {sim.Plan.ElapsedMs:0.000} ms");
    foreach (var hit in sim.Results)
        Console.WriteLine($"    -> [{hit.MatchPercent,5:0.0}%] ID {hit.BeatmapId} ({hit.ModsText}, {hit.Stars:0.00}*, {hit.Bpm:0} BPM) {hit.Artist} - {hit.Title} [{hit.Version}] | [{string.Join(", ", hit.ActiveSkillsets.Select(s => s.Key))}]");

    if (benchmarkDbMode)
    {
        string outReport = Path.Combine(engine.DbDirectory, "stage4_benchmark_metrics.json");
        engine.RunAcademicBenchmarks(outReport, Console.WriteLine);
    }

    return 0;
}

if (verifyMlMode)
{
    string beatmapsDir = BeatmapScorer.FindDataBeatmapsDirectory() ?? throw new DirectoryNotFoundException("No data/beatmaps.");
    string extractedDir = Path.Combine(Directory.GetParent(beatmapsDir)!.FullName, "extracted");
    string weightsPath = Path.Combine(extractedDir, "skillset_encoder_weights.bin");
    string metricsPath = Path.Combine(extractedDir, "stage3_ml_metrics.json");

    var model = SkillsetModelInference.Load(weightsPath);
    var (maxEmbDiff, maxSkillDiff, maskMismatches) = model.VerifyParityFixture(metricsPath);
    Console.WriteLine($"C# vs PyTorch ML Parity: maxEmbDiff={maxEmbDiff:E3} | maxSkillDiff={maxSkillDiff:E3} | maskMismatches={maskMismatches}");

    string sampleMap = BeatmapScorer.ResolveBeatmapPath("1000684");
    var scored = BeatmapScorer.ScoreFile(sampleMap, 0);
    var pred = model.Predict(scored);
    Console.WriteLine($"Sample 1000684 ({scored.Artist} - {scored.Title} [{scored.Version}], {scored.StarRating:0.00}*):");
    Console.WriteLine($"  Active Skillsets: [{string.Join(", ", pred.GetActiveSkillsetKeys())}]");
    for (int k = 0; k < 16; k++)
        Console.WriteLine($"    {SkillsetModelInference.SkillsetLabels[k],-30}: {pred.SkillScores18[k],5:0.0}");

    return (maxEmbDiff < 1e-4 && maxSkillDiff < 1e-2 && maskMismatches == 0) ? 0 : 2;
}

if (profileBatchMode)
{
    int count = 25;
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], "--limit", StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out int lim))
            count = lim;
    }

    string dir = BeatmapScorer.FindDataBeatmapsDirectory() ?? throw new DirectoryNotFoundException("No data/beatmaps.");
    var totals = BatchBeatmapScorer.ProfileSample(dir, count);
    double sumAll = totals.Values.Sum();
    Console.WriteLine($"Single-thread profile over {count} maps (total {sumAll:0.0} ms = {sumAll / count:0.0} ms/map):");
    foreach (var kv in totals.OrderByDescending(k => k.Value))
        Console.WriteLine($"  {kv.Key,-30} : {kv.Value,8:0.0} ms ({kv.Value * 100.0 / Math.Max(1.0, sumAll),5:0.0}%)");
    return 0;
}

if (serveMode)
{
    int port = 5050;
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out int parsed))
            port = parsed;
    }

    return await RunServerAsync(port);
}

if (verifyBatchMode)
{
    string? verifyTarget = null;
    for (int i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal))
            verifyTarget ??= args[i];
    }

    string path = BeatmapScorer.ResolveBeatmapPath(verifyTarget);
    if (!BatchBeatmapScorer.TryScoreNineVariants(path, out var meta, out var batchRecs))
    {
        Console.Error.WriteLine("Beatmap had < 2 gameplay objects.");
        return 1;
    }

    var fields = typeof(VariantFeatureRecord).GetFields(BindingFlags.Public | BindingFlags.Instance);
    double maxDiff = 0.0;
    string worstField = "none";
    int worstMask = 0;

    foreach (var rec in batchRecs)
    {
        var single = BatchBeatmapScorer.FromSingleResult(BeatmapScorer.ScoreFile(path, rec.MechModsMask));
        object boxedBatch = rec;
        object boxedSingle = single;

        foreach (var f in fields)
        {
            if (f.FieldType == typeof(int))
            {
                int a = (int)f.GetValue(boxedBatch)!;
                int b = (int)f.GetValue(boxedSingle)!;
                if (a != b)
                {
                    Console.Error.WriteLine($"INT MISMATCH on mask {rec.MechModsMask}, field {f.Name}: batch={a} vs single={b}");
                    return 2;
                }
            }
            else if (f.FieldType == typeof(float))
            {
                float a = (float)f.GetValue(boxedBatch)!;
                float b = (float)f.GetValue(boxedSingle)!;
                double rel = Math.Abs(a - b) / Math.Max(1.0, Math.Abs(b));
                if (rel > maxDiff)
                {
                    maxDiff = rel;
                    worstField = f.Name;
                    worstMask = rec.MechModsMask;
                }
            }
        }
    }

    Console.WriteLine($"Verified 9 variants x {fields.Length} fields on {meta.FileName} (ID {meta.BeatmapId}): max relative diff = {maxDiff:E3} (field={worstField}, mask={worstMask})");
    return maxDiff < 1e-5 ? 0 : 3;
}

if (batchMode)
{
    int? limit = null;
    int? threads = null;
    int progress = 1000;
    string? outDir = null;
    string? inDir = null;

    for (int i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], "--limit", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int lim))
            limit = lim;
        else if (string.Equals(args[i], "--threads", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int th))
            threads = th;
        else if (string.Equals(args[i], "--progress", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int pr))
            progress = pr;
        else if (string.Equals(args[i], "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            outDir = args[++i];
        else if (string.Equals(args[i], "--in", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            inDir = args[++i];
    }

    string beatmapsDir = inDir ?? BeatmapScorer.FindDataBeatmapsDirectory()
        ?? throw new DirectoryNotFoundException("Could not locate data/beatmaps directory.");
    string resolvedOut = outDir ?? Path.Combine(Directory.GetParent(beatmapsDir)!.FullName, "extracted");

    var summary = BatchBeatmapScorer.RunBatch(
        beatmapsDir,
        resolvedOut,
        maxBeatmaps: limit,
        maxDegreeOfParallelism: threads,
        progressInterval: progress,
        logger: Console.WriteLine);

    Console.WriteLine("============================================================");
    Console.WriteLine($"Batch Complete in {summary.ElapsedSeconds:0.00}s");
    Console.WriteLine($"  Succeeded Maps : {summary.SucceededMaps:N0} / {summary.TotalFiles:N0} (skipped empty: {summary.SkippedEmptyMaps:N0}, failed: {summary.FailedMaps:N0})");
    Console.WriteLine($"  Variants Saved : {summary.VariantsWritten:N0} ({summary.MapsPerSecond:0.0} maps/s | {summary.VariantsPerSecond:0.0} variants/s)");
    Console.WriteLine($"  Binary Output  : {summary.VariantsBinPath}");
    Console.WriteLine($"  Metadata TSV   : {summary.MetadataTsvPath}");
    Console.WriteLine($"  Schema JSON    : {summary.SchemaJsonPath}");
    Console.WriteLine("============================================================");
    return 0;
}

string? modsArg = null;
string? targetArg = null;
for (int i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "--mods", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        modsArg = args[++i];
        continue;
    }

    if (!args[i].StartsWith("--", StringComparison.Ordinal))
        targetArg ??= args[i];
}

static int ParseModsArg(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw))
        return 0;
    if (int.TryParse(raw, out int numeric))
        return numeric;

    string s = raw.ToUpperInvariant();
    int mask = 0;
    if (s.Contains("EZ")) mask |= 2;
    if (s.Contains("HD")) mask |= 8;
    if (s.Contains("HR")) mask |= 16;
    if (s.Contains("DT") || s.Contains("NC")) mask |= 64;
    if (s.Contains("HT") || s.Contains("DC")) mask |= 256;
    if (s.Contains("FL")) mask |= 1024;
    return mask;
}

try
{
    string beatmapPath = BeatmapScorer.ResolveBeatmapPath(targetArg);
    int modsMask = ParseModsArg(modsArg);
    BeatmapScoreResult result = BeatmapScorer.ScoreFile(beatmapPath, modsMask);

    if (jsonMode)
    {
        Console.WriteLine(JsonSerializer.Serialize(result.ToSummary(), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.WriteLine("============================================================");
    Console.WriteLine($"Beatmap   : {result.Artist} - {result.Title} [{result.Version}]");
    Console.WriteLine($"Mapper    : {result.Creator} | Mods Mask: {result.ModsBitmask} ({result.ClockRate:0.##}x)");
    Console.WriteLine($"File      : {result.FilePath}");
    Console.WriteLine($"Stats     : CS {result.CircleSize:0.##} | Eff.AR {result.EffectiveApproachRate:0.##} (raw {result.ApproachRate:0.##}) | Eff.OD {result.EffectiveOverallDifficulty:0.##} (raw {result.OverallDifficulty:0.##}) | HP {result.DrainRate:0.##}");
    Console.WriteLine($"BPM       : {result.BpmMain:0.##} (min {result.BpmMin:0.##}, max {result.BpmMax:0.##})");
    Console.WriteLine($"Objects   : {result.TotalObjectCount} total ({result.CircleCount} circles, {result.SliderCount} sliders, {result.SpinnerCount} spinners)");
    Console.WriteLine($"Length    : {TimeSpan.FromMilliseconds(result.EffectiveTotalLengthMs):mm\\:ss} (drain {TimeSpan.FromMilliseconds(result.EffectiveDrainLengthMs):mm\\:ss})");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine($"Star Rating          : {result.StarRating:0.000} (Base: {result.DifficultyDetails.StarsBase:0.000} | HD: {result.DifficultyDetails.StarsHd:0.000} | FL: {result.DifficultyDetails.StarsFl:0.000} | HDFL: {result.DifficultyDetails.StarsHdFl:0.000})");
    Console.WriteLine($"  Aim                : {result.AimDifficulty:0.000} (NoSliders: {result.DifficultyDetails.AimNoSlidersRating:0.000} | Spike: {result.DifficultyDetails.AimSpikeRatio:0.00}x)");
    Console.WriteLine($"  Sub-Aim (P95)      : Snap {result.DifficultyDetails.SnapAimP95:0.00} | Flow {result.DifficultyDetails.FlowAimP95:0.00} (FlowShare: {result.DifficultyDetails.FlowShare * 100:0.0}%) | Agility {result.DifficultyDetails.AgilityP95:0.00}");
    Console.WriteLine($"  Speed              : {result.SpeedDifficulty:0.000} (RawTap P95: {result.DifficultyDetails.RawSpeedP95:0.00} | Rhythm P95: +{result.DifficultyDetails.RhythmComplexityP95:0.000} | Spike: {result.DifficultyDetails.SpeedSpikeRatio:0.00}x)");
    Console.WriteLine($"  Reading            : {result.ReadingDifficulty:0.000} (Base: {result.DifficultyDetails.ReadingBaseRating:0.000} | HD: {result.DifficultyDetails.ReadingHdRating:0.000} | VisObj avg/max: {result.DifficultyDetails.MeanVisibleObjects:0.0}/{result.DifficultyDetails.MaxVisibleObjects})");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine($"Object Density       : {result.ObjectDensity.Score:0.0000} (raw: {result.ObjectDensity.RawDensity:0.00} obj/s, avg local diff: {result.ObjectDensity.AverageLocalDifficulty:0.000})");
    Console.WriteLine($"Density Variation    : {result.DensityVariation.Score:0.0000} (CV: {result.DensityVariation.CoefficientOfVariation:0.0000})");
    Console.WriteLine($"Rhythm Variation     : {result.RhythmVariation.Score:0.0000} ({result.RhythmVariation.ComparisonCount} comparisons)");
    Console.WriteLine($"Slider Frequency     : {result.SliderFrequency.GlobalFrequency:0.00}% ({result.SliderFrequency.SliderCount}/{result.SliderFrequency.TotalGameplayObjects})");
    Console.WriteLine($"Spatial Distribution : {result.SpatialDistributionGlobal:0.0000} (pooled: {result.SpatialDistributionPooled:0.0000})");
    Console.WriteLine($"Spatial Clustering   : {result.SpatialClusteringGlobal:0.0000} (pooled: {result.SpatialClusteringPooled:0.0000}, clusters: {result.SpatialClusteringAnalysis?.ClusterCount ?? 0})");
    Console.WriteLine($"Movement Speed       : {result.MovementSpeed.Speed:0.0} px/s (jump: {result.MovementSpeed.JumpSpeed:0.0}, slider: {result.MovementSpeed.SliderSpeed:0.0})");
    Console.WriteLine($"Directional Change   : {result.DirectionalChange.Score:0.0000} (avg: {result.DirectionalChange.AverageTurnAngleDegrees:0.0} deg, reversals: {result.DirectionalChange.ReversalCount})");
    Console.WriteLine($"Relative Geometry    : {result.RelativeGeometry.Score:0.0000} ({result.RelativeGeometry.UniqueConfigurationCount} unique shapes, linearity: {result.RelativeGeometry.MeanLinearity:0.00})");
    Console.WriteLine($"Movement Direction   : {result.MovementDirection.Score:0.0000} (concentration: {result.MovementDirection.CircularConcentration:0.00}, dominant: {result.MovementDirection.DominantAngleDegrees:0.0} deg)");
    Console.WriteLine($"Direction Reversal   : {result.DirectionReversal.Score:0.0000} ({result.DirectionReversal.ReversalCount} reversals, {result.DirectionReversal.ReversalShare * 100:0.0}% share)");
    Console.WriteLine($"Movement Accel       : {result.MovementAcceleration.Score:0.0000} (avg: {result.MovementAcceleration.AverageAcceleration:0.0} px/s^2, delta: {result.MovementAcceleration.AverageSpeedDelta:0.0} px/s)");
    Console.WriteLine($"Spatial-Temp Int.    : {result.SpatialTemporalIntensity.Score:0.0000} (conc: {result.SpatialTemporalIntensity.TemporalConcentration:0.00}, burst: {result.SpatialTemporalIntensity.BurstIntensity:0.00}, peak: {result.SpatialTemporalIntensity.PeakBurstDemand:0.0} diam/s)");
    Console.WriteLine($"Movement Curvature   : {result.MovementCurvature.Score:0.0000} (mean: {result.MovementCurvature.MeanCurvaturePerDiameter:0.000} rad/diam, jump: {result.MovementCurvature.JumpCurvature:0.000}, slider: {result.MovementCurvature.SliderCurvature:0.000})");
    Console.WriteLine($"Path Efficiency      : {result.MovementPathEfficiency.Score:0.0000} (jump: {result.MovementPathEfficiency.JumpEfficiency:0.000}, slider: {result.MovementPathEfficiency.SliderEfficiency:0.000}, detour: {result.MovementPathEfficiency.DetourRatio:0.00}x)");
    Console.WriteLine($"Rhythm Rate          : {result.RhythmRate.Score:0.0000} ({result.RhythmRate.EventsPerSecond:0.00} ev/s, median: {result.RhythmRate.MedianEventsPerSecond:0.00} ev/s, p90: {result.RhythmRate.P90EventsPerSecond:0.00} ev/s)");
    Console.WriteLine($"Rhythm Irregularity  : {result.RhythmIrregularity.Score:0.0000} (off-grid: {result.RhythmIrregularity.OffGridShare * 100:0.0}%, complex: {result.RhythmIrregularity.ComplexSnapShare * 100:0.0}%, entropy: {result.RhythmIrregularity.IntervalEntropy:0.00})");
    Console.WriteLine($"Rhythm Motif Rep.    : {result.RhythmicMotifRepetition.Score:0.0000} ({result.RhythmicMotifRepetition.UniqueMotifCount} unique, dominant: {result.RhythmicMotifRepetition.DominantMotifShare * 100:0.0}%, avg reps: {result.RhythmicMotifRepetition.MeanMotifRepetitions:0.0})");
    Console.WriteLine($"Intra-Bar Beat Rep.  : {result.IntraMeasureRhythmRepetition.Score:0.0000} (avg unique beats/bar: {result.IntraMeasureRhythmRepetition.AverageUniqueBeatsPerMeasure:0.00}, uniform bars: {result.IntraMeasureRhythmRepetition.UniformMeasureShare * 100:0.0}%)");
    Console.WriteLine($"Rhythm-Move Coupling : {result.RhythmMovementCoupling.Score:0.0000} (dist: {result.RhythmMovementCoupling.DistanceCoupling:0.00}, angle: {result.RhythmMovementCoupling.AngleCoupling:0.00}, obj: {result.RhythmMovementCoupling.ObjectTypeCoupling:0.00})");
    Console.WriteLine($"Pattern Diversity    : {result.PatternDiversity.Score:0.0000} ({result.PatternDiversity.UniquePatternCount}/{result.PatternDiversity.PatternCount} unique, entropy: {result.PatternDiversity.PatternEntropy:0.00}, disp: {result.PatternDiversity.FeatureDispersion:0.00})");
    Console.WriteLine($"Pattern Repetition   : {result.PatternRepetition.Score:0.0000} (recur: {result.PatternRepetition.RecurrenceShare * 100:0.0}%, strong: {result.PatternRepetition.StrongRepetitionShare * 100:0.0}%, sim: {result.PatternRepetition.MeanPriorSimilarity:0.00})");
    Console.WriteLine($"Pattern Evolution    : {result.PatternEvolution.Score:0.0000} (drift: {result.PatternEvolution.FeatureDrift:0.00}, turnover: {result.PatternEvolution.IdentityTurnover:0.00}, late novelty: {result.PatternEvolution.LateNoveltyShare * 100:0.0}%)");
    Console.WriteLine($"Pattern Transition   : {result.PatternTransitionComplexity.Score:0.0000} (spatial: {result.PatternTransitionComplexity.SpatialTransitionJump:0.00}, rhythm: {result.PatternTransitionComplexity.RhythmicTransitionJump:0.00}, abrupt: {result.PatternTransitionComplexity.AbruptTransitionShare * 100:0.0}%)");
    Console.WriteLine($"Slider Path Scale    : {result.SliderPathScale.Score:0.0000} (mean: {result.SliderPathScale.MeanPathDiameters:0.00} diam, median: {result.SliderPathScale.MedianPathDiameters:0.00} diam, {result.SliderPathScale.MeanPathPixels:0.0} px)");
    Console.WriteLine($"Slider Shape Compl.  : {result.SliderShapeComplexity.Score:0.0000} (turn: {result.SliderShapeComplexity.MeanTotalTurnDegrees:0.0} deg, tort: {result.SliderShapeComplexity.MeanTortuosity:0.00}, self-int: {result.SliderShapeComplexity.TotalSelfIntersections})");
    Console.WriteLine($"Slider Traversal     : {result.SliderTraversalComplexity.Score:0.0000} (repeats: {result.SliderTraversalComplexity.RepeatSliderShare * 100:0.0}%, avg repeats: {result.SliderTraversalComplexity.MeanRepeatCount:0.00}, nested: {result.SliderTraversalComplexity.MeanNestedCount:0.00})");
    Console.WriteLine($"Slider Move Int.     : {result.SliderMovementIntensity.Score:0.0000} (lazy: {result.SliderMovementIntensity.MeanLazySpeedDiametersPerSec:0.00} diam/s, geom: {result.SliderMovementIntensity.MeanGeometricSpeedDiametersPerSec:0.00} diam/s, ratio: {result.SliderMovementIntensity.LazyToGeometricRatio * 100:0.0}%)");
    Console.WriteLine($"Slider Transition    : {result.SliderTransitionComplexity.Score:0.0000} (entry: {result.SliderTransitionComplexity.MeanEntryAngleDegrees:0.0} deg, exit: {result.SliderTransitionComplexity.MeanExitAngleDegrees:0.0} deg)");
    Console.WriteLine("============================================================");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static string? FindWebsiteDirectory()
{
    foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "website");
            if (File.Exists(Path.Combine(candidate, "index.html")))
                return candidate;

            dir = dir.Parent;
        }
    }

    return null;
}

static async Task<int> RunServerAsync(int port)
{
    string? websiteDir = FindWebsiteDirectory();
    if (websiteDir == null)
    {
        Console.Error.WriteLine("Could not locate website/index.html.");
        return 1;
    }

    Console.WriteLine("Initializing osu!Prism Hybrid Columnar + AVX2 + HNSW Query Engine...");
    using var engine = OsuFinderQueryEngine.Load(logger: Console.WriteLine);
    using var webHelper = new OsuWebIntegrationService(engine);

    using var listener = new HttpListener();
    string prefix = $"http://localhost:{port}/";
    listener.Prefixes.Add(prefix);
    listener.Start();

    Console.WriteLine($"osu!Prism server listening at {prefix}");
    Console.WriteLine($"Serving Three-Tab Discovery UI from: {websiteDir}");
    Console.WriteLine("Press Ctrl+C to stop.");

    while (true)
    {
        HttpListenerContext ctx = await listener.GetContextAsync();
        _ = Task.Run(() => HandleRequestAsync(ctx, websiteDir, engine, webHelper));
    }
}

static async Task HandleRequestAsync(
    HttpListenerContext ctx,
    string websiteDir,
    OsuFinderQueryEngine engine,
    OsuWebIntegrationService webHelper)
{
    HttpListenerRequest req = ctx.Request;
    HttpListenerResponse res = ctx.Response;

    res.Headers["Access-Control-Allow-Origin"] = "*";
    res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
    res.Headers["Access-Control-Allow-Headers"] = "Content-Type";

    try
    {
        if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            res.StatusCode = 204;
            res.Close();
            return;
        }

        string path = req.Url?.AbsolutePath ?? "/";

        if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(path, "/api/meta", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, 200, engine.GetEngineMetadata());
                return;
            }

            if (string.Equals(path, "/api/cover", StringComparison.OrdinalIgnoreCase))
            {
                string? idStr = req.QueryString["beatmapId"];
                string type = req.QueryString["type"] ?? "cover";
                if (!int.TryParse(idStr, out int beatmapId) || beatmapId <= 0)
                {
                    res.StatusCode = 400;
                    res.Close();
                    return;
                }

                int setId = await webHelper.ResolveBeatmapSetIdAsync(beatmapId);
                if (setId <= 0)
                {
                    res.StatusCode = 404;
                    res.Close();
                    return;
                }

                string cdnUrl = string.Equals(type, "thumb", StringComparison.OrdinalIgnoreCase)
                    ? $"https://b.ppy.sh/thumb/{setId}l.jpg"
                    : $"https://assets.ppy.sh/beatmaps/{setId}/covers/cover.jpg";

                res.StatusCode = 302;
                res.RedirectLocation = cdnUrl;
                res.Headers["Cache-Control"] = "public, max-age=86400";
                res.Close();
                return;
            }

            if (string.Equals(path, "/api/variant", StringComparison.OrdinalIgnoreCase))
            {
                string? idStr = req.QueryString["beatmapId"];
                string? modsStr = req.QueryString["mods"];
                if (!int.TryParse(idStr, out int beatmapId))
                {
                    await WriteJsonAsync(res, 400, new { error = "Missing or invalid beatmapId query parameter." });
                    return;
                }

                int modsMask = OsuModAlgebra.ParseMods(modsStr);
                var detail = engine.GetColdVariantDetail(beatmapId, modsMask);
                if (detail == null)
                {
                    // Online fallback for brand-new beatmaps not in local 69,744 corpus
                    detail = await webHelper.TryScoreOnlineBeatmapDetailAsync(beatmapId, modsMask);
                }

                if (detail == null)
                {
                    await WriteJsonAsync(res, 404, new { error = $"Beatmap {beatmapId} ({OsuModAlgebra.FormatMods(modsMask)}) not found." });
                    return;
                }

                await WriteJsonAsync(res, 200, detail);
                return;
            }

            string fileName = path switch
            {
                "/" or "/index.html" => "index.html",
                "/style.css" => "style.css",
                _ => string.Empty
            };

            if (string.IsNullOrEmpty(fileName))
            {
                res.StatusCode = 404;
                res.Close();
                return;
            }

            string fullPath = Path.Combine(websiteDir, fileName);
            byte[] bytes = await File.ReadAllBytesAsync(fullPath);
            res.ContentType = fileName.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
                ? "text/css; charset=utf-8"
                : "text/html; charset=utf-8";
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes);
            res.Close();
            return;
        }

        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            // Browser fetch() always encodes JSON/text bodies as UTF-8 even when charset is omitted from Content-Type
            using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
            string bodyText = await reader.ReadToEndAsync();

            // Mode 1A: Beatmap-Input Similarity Search (Live .osu drop, Beatmap URL, OR Beatmap ID)
            if (string.Equals(path, "/api/similar", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                JsonElement root = doc.RootElement;

                int modsMask = ReadModsFromElement(root, "mods");
                BeatmapQueryFilter? filter = root.TryGetProperty("filter", out var fEl) && fEl.ValueKind == JsonValueKind.Object
                    ? ParseFilterJson(fEl)
                    : null;
                float[]? weights = ReadWeights16(root, "skillsetWeights");
                int limit = root.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out int lVal) ? lVal : 25;
                bool dedup = !root.TryGetProperty("deduplicateByBeatmap", out var ddEl) || ddEl.ValueKind != JsonValueKind.False;

                if (root.TryGetProperty("osuText", out var osuEl) && osuEl.ValueKind == JsonValueKind.String)
                {
                    string osuText = osuEl.GetString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(osuText))
                    {
                        await WriteJsonAsync(res, 400, new { error = "Empty .osu file content." });
                        return;
                    }

                    string? displayFile = root.TryGetProperty("fileName", out var fnEl) && fnEl.ValueKind == JsonValueKind.String
                        ? fnEl.GetString()
                        : null;

                    string tempFile = Path.Combine(Path.GetTempPath(), $"osufinder_{Guid.NewGuid():N}.osu");
                    try
                    {
                        await File.WriteAllTextAsync(tempFile, osuText, Encoding.UTF8);
                        var response = engine.SearchSimilarByLiveOsuFile(
                            tempFile,
                            rawModsMask: modsMask,
                            filter: filter,
                            skillsetWeights16: weights,
                            topK: limit,
                            deduplicateByBeatmap: dedup,
                            displayFileName: displayFile);
                        await WriteJsonAsync(res, 200, response);
                    }
                    finally
                    {
                        if (File.Exists(tempFile))
                            File.Delete(tempFile);
                    }
                    return;
                }

                string? rawBeatmapInput = null;
                if (root.TryGetProperty("beatmapInput", out var biEl) && biEl.ValueKind == JsonValueKind.String)
                    rawBeatmapInput = biEl.GetString();
                else if (root.TryGetProperty("beatmapId", out var idEl))
                    rawBeatmapInput = idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : idEl.GetRawText();

                if (!string.IsNullOrWhiteSpace(rawBeatmapInput))
                {
                    int beatmapId = await webHelper.ResolveBeatmapInputToIdAsync(rawBeatmapInput);
                    if (engine.ContainsBeatmap(beatmapId))
                    {
                        var response = engine.SearchSimilarByBeatmap(
                            beatmapId,
                            rawModsMask: modsMask,
                            filter: filter,
                            skillsetWeights16: weights,
                            topK: limit,
                            deduplicateByBeatmap: dedup);
                        await WriteJsonAsync(res, 200, response);
                    }
                    else
                    {
                        // Live zero-cold-start fallback: download .osu from osu.ppy.sh/osu/{beatmapId} and score live in C#!
                        var response = await webHelper.SearchSimilarByOnlineBeatmapAsync(
                            beatmapId, modsMask, filter, weights, limit, dedup);
                        await WriteJsonAsync(res, 200, response);
                    }
                    return;
                }

                await WriteJsonAsync(res, 400, new { error = "Provide a beatmap URL (osu.ppy.sh/...), a Beatmap ID, or drop a .osu file." });
                return;
            }

            // Mode 1B: Player Profile Top-PP Average Profile & Similarity Search
            if (string.Equals(path, "/api/user-similar", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                JsonElement root = doc.RootElement;

                string? userInput = root.TryGetProperty("userInput", out var uEl) && uEl.ValueKind == JsonValueKind.String
                    ? uEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(userInput))
                {
                    await WriteJsonAsync(res, 400, new { error = "Enter an osu! profile URL (osu.ppy.sh/users/...), username, or user ID." });
                    return;
                }

                BeatmapQueryFilter? filter = root.TryGetProperty("filter", out var fEl) && fEl.ValueKind == JsonValueKind.Object
                    ? ParseFilterJson(fEl)
                    : null;
                float[]? weights = ReadWeights16(root, "skillsetWeights");
                bool autoStarRange = !root.TryGetProperty("autoMatchStarRange", out var asEl) || asEl.ValueKind != JsonValueKind.False;
                float starMargin = ReadNullableFloat(root, "starRangeMargin") ?? 0.85f;
                int topPlaysLimit = ReadNullableInt(root, "topPlaysLimit") ?? 50;
                int limit = ReadNullableInt(root, "limit") ?? 25;
                bool dedup = !root.TryGetProperty("deduplicateByBeatmap", out var ddEl) || ddEl.ValueKind != JsonValueKind.False;

                var response = await webHelper.SearchSimilarForUserAsync(
                    userInput,
                    topPlaysLimit: topPlaysLimit,
                    filter: filter,
                    skillsetWeights: weights,
                    autoMatchStarRange: autoStarRange,
                    starRangeMargin: starMargin,
                    topK: limit,
                    deduplicateByBeatmap: dedup);

                await WriteJsonAsync(res, 200, response);
                return;
            }

            // Mode 2: Pure Filter & Multi-Skillset Discovery
            if (string.Equals(path, "/api/discover", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                JsonElement root = doc.RootElement;

                BeatmapQueryFilter? filter = root.TryGetProperty("filter", out var fEl) && fEl.ValueKind == JsonValueKind.Object
                    ? ParseFilterJson(fEl)
                    : null;
                string sortBy = root.TryGetProperty("sortBy", out var sEl) && sEl.ValueKind == JsonValueKind.String
                    ? (sEl.GetString() ?? "skillset")
                    : "skillset";
                float[]? weights = ReadWeights16(root, "skillsetWeights");
                int limit = root.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out int lVal) ? lVal : 30;
                int offset = root.TryGetProperty("offset", out var offEl) && offEl.TryGetInt32(out int oVal) ? oVal : 0;
                bool dedup = root.TryGetProperty("deduplicateByBeatmap", out var ddEl) && ddEl.ValueKind == JsonValueKind.True;

                var response = engine.SearchByFilter(
                    filter,
                    sortBy: sortBy,
                    skillsetWeights16: weights,
                    limit: limit,
                    offset: offset,
                    deduplicateByBeatmap: dedup);
                await WriteJsonAsync(res, 200, response);
                return;
            }

            // Legacy / standalone .osu scorer endpoint
            if (string.Equals(path, "/api/score", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(bodyText))
                {
                    await WriteJsonAsync(res, 400, new { error = "Empty .osu file." });
                    return;
                }

                int modsMask = OsuModAlgebra.ParseMods(req.QueryString["mods"]);
                string tempFile = Path.Combine(Path.GetTempPath(), $"osufinder_{Guid.NewGuid():N}.osu");
                try
                {
                    await File.WriteAllTextAsync(tempFile, bodyText, Encoding.UTF8);
                    BeatmapScoreResult result = BeatmapScorer.ScoreFile(tempFile, modsMask);
                    await WriteJsonAsync(res, 200, result.ToSummary());
                }
                finally
                {
                    if (File.Exists(tempFile))
                        File.Delete(tempFile);
                }
                return;
            }
        }

        res.StatusCode = 404;
        res.Close();
    }
    catch (ArgumentException ex)
    {
        await SafeWriteErrorAsync(res, 400, ex.Message);
    }
    catch (KeyNotFoundException ex)
    {
        await SafeWriteErrorAsync(res, 404, ex.Message);
    }
    catch (Exception ex)
    {
        await SafeWriteErrorAsync(res, 500, ex.Message);
    }
}

static async Task SafeWriteErrorAsync(HttpListenerResponse res, int status, string message)
{
    try
    {
        await WriteJsonAsync(res, status, new { error = message });
    }
    catch
    {
        res.Abort();
    }
}

static bool TryReadInt(JsonElement el, out int value)
{
    value = 0;
    if (el.ValueKind == JsonValueKind.Number)
        return el.TryGetInt32(out value);
    if (el.ValueKind == JsonValueKind.String)
        return int.TryParse(el.GetString(), out value);
    return false;
}

static float? ReadNullableFloat(JsonElement obj, string propName)
{
    if (!obj.TryGetProperty(propName, out var el))
        return null;
    if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float v) && float.IsFinite(v))
        return v;
    if (el.ValueKind == JsonValueKind.String && float.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sv))
        return sv;
    return null;
}

static int? ReadNullableInt(JsonElement obj, string propName)
{
    if (!obj.TryGetProperty(propName, out var el))
        return null;
    if (TryReadInt(el, out int v))
        return v;
    return null;
}

static int ReadModsFromElement(JsonElement obj, string propName)
{
    if (!obj.TryGetProperty(propName, out var el))
        return 0;
    if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int m))
        return m;
    if (el.ValueKind == JsonValueKind.String)
        return OsuModAlgebra.ParseMods(el.GetString());
    return 0;
}

static float[]? ReadWeights16(JsonElement obj, string propName)
{
    if (!obj.TryGetProperty(propName, out var el))
        return null;

    if (el.ValueKind == JsonValueKind.Array)
    {
        float[] arr = new float[OsuFinderQueryEngine.NumCoreSkills];
        int idx = 0;
        foreach (var item in el.EnumerateArray())
        {
            if (idx >= arr.Length) break;
            arr[idx++] = item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out float v) ? v : 0f;
        }
        return arr;
    }

    if (el.ValueKind == JsonValueKind.Object)
    {
        float[] arr = new float[OsuFinderQueryEngine.NumCoreSkills];
        bool any = false;
        for (int k = 0; k < OsuFinderQueryEngine.NumCoreSkills; k++)
        {
            string key = OsuFinderQueryEngine.All18SkillKeys[k];
            if (el.TryGetProperty(key, out var vEl) && vEl.ValueKind == JsonValueKind.Number && vEl.TryGetSingle(out float v))
            {
                arr[k] = v;
                any = true;
            }
        }
        return any ? arr : null;
    }

    return null;
}

static BeatmapQueryFilter ParseFilterJson(JsonElement f)
{
    var filter = new BeatmapQueryFilter
    {
        StarsMin = ReadNullableFloat(f, "starsMin"),
        StarsMax = ReadNullableFloat(f, "starsMax"),
        BpmMin = ReadNullableFloat(f, "bpmMin"),
        BpmMax = ReadNullableFloat(f, "bpmMax"),
        LengthMinSec = ReadNullableFloat(f, "lengthMinSec"),
        LengthMaxSec = ReadNullableFloat(f, "lengthMaxSec"),
        DrainMinSec = ReadNullableFloat(f, "drainMinSec"),
        DrainMaxSec = ReadNullableFloat(f, "drainMaxSec"),
        CsMin = ReadNullableFloat(f, "csMin"),
        CsMax = ReadNullableFloat(f, "csMax"),
        ArMin = ReadNullableFloat(f, "arMin"),
        ArMax = ReadNullableFloat(f, "arMax"),
        OdMin = ReadNullableFloat(f, "odMin"),
        OdMax = ReadNullableFloat(f, "odMax"),
        HpMin = ReadNullableFloat(f, "hpMin"),
        HpMax = ReadNullableFloat(f, "hpMax"),
        SliderPercentMin = ReadNullableFloat(f, "sliderPercentMin"),
        SliderPercentMax = ReadNullableFloat(f, "sliderPercentMax"),
        MinPlayCount = ReadNullableInt(f, "minPlayCount"),
        MaxPlayCount = ReadNullableInt(f, "maxPlayCount"),
        MinAvgPp = ReadNullableFloat(f, "minAvgPp"),
        MaxAvgPp = ReadNullableFloat(f, "maxAvgPp"),
        TextQuery = f.TryGetProperty("textQuery", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null
    };

    if (f.TryGetProperty("exactMods", out var exEl) && exEl.ValueKind != JsonValueKind.Null)
    {
        filter.ExactModsMask = exEl.ValueKind == JsonValueKind.Number && exEl.TryGetInt32(out int em)
            ? em
            : OsuModAlgebra.ParseMods(exEl.GetString());
    }

    if (f.TryGetProperty("includeMods", out var incEl) && incEl.ValueKind != JsonValueKind.Null)
    {
        filter.IncludeModsMask = incEl.ValueKind == JsonValueKind.Number && incEl.TryGetInt32(out int im)
            ? im
            : OsuModAlgebra.ParseMods(incEl.GetString());
    }

    if (f.TryGetProperty("excludeMods", out var excEl) && excEl.ValueKind != JsonValueKind.Null)
    {
        filter.ExcludeModsMask = excEl.ValueKind == JsonValueKind.Number && excEl.TryGetInt32(out int xm)
            ? xm
            : OsuModAlgebra.ParseMods(excEl.GetString());
    }

    if (f.TryGetProperty("requiredSkillsetMask", out var rmEl) && rmEl.ValueKind == JsonValueKind.Number && rmEl.TryGetUInt32(out uint rm))
        filter.RequiredSkillsetMask |= rm;

    if (f.TryGetProperty("requiredSkillsets", out var rsEl) && rsEl.ValueKind == JsonValueKind.Array)
    {
        foreach (var item in rsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string? k = item.GetString();
            if (string.Equals(k, "flashlight", StringComparison.OrdinalIgnoreCase))
                filter.RequiredSkillsetMask |= (1u << 16);
            else
            {
                int idx = Array.IndexOf(OsuFinderQueryEngine.All18SkillKeys, k);
                if (idx >= 0 && idx < 16)
                    filter.RequiredSkillsetMask |= (1u << idx);
            }
        }
    }

    if (f.TryGetProperty("excludedSkillsets", out var xsEl) && xsEl.ValueKind == JsonValueKind.Array)
    {
        foreach (var item in xsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            int idx = Array.IndexOf(OsuFinderQueryEngine.All18SkillKeys, item.GetString());
            if (idx >= 0 && idx < 16)
                filter.ExcludedSkillsetMask |= (1u << idx);
        }
    }

    if (f.TryGetProperty("minSkillScores", out var msEl) && msEl.ValueKind == JsonValueKind.Object)
    {
        var dict = new Dictionary<string, float>();
        foreach (var prop in msEl.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetSingle(out float val) && val > 0f)
                dict[prop.Name] = val;
        }
        if (dict.Count > 0)
            filter.MinSkillScores = dict;
    }

    return filter;
}

static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
{
    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    res.StatusCode = statusCode;
    res.ContentType = "application/json; charset=utf-8";
    res.ContentLength64 = bytes.Length;
    await res.OutputStream.WriteAsync(bytes);
    res.Close();
}

sealed class OsuWebIntegrationService : IDisposable
{
    private static readonly Regex BeatmapHashRegex = new(@"#(?:osu|taiko|fruits|mania)/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BeatmapPathRegex = new(@"/(?:beatmaps|b)/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BeatmapSetPathRegex = new(@"/(?:beatmapsets|s)/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UserUrlRegex = new(@"osu\.ppy\.sh/(?:users|u)/([^/?#\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CanonicalUserIdRegex = new(@"/users/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly OsuFinderQueryEngine engine;
    private readonly HttpClient httpClient;
    private readonly HttpClient noRedirectClient;

    private readonly ConcurrentDictionary<string, int> usernameToIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, int> onlineSetIdCache = new();
    private readonly ConcurrentDictionary<int, string> rawOsuCache = new();
    private readonly ConcurrentDictionary<(int BeatmapId, int FullMods), ResolvedUserPlayData> livePlayTemplateCache = new();
    private readonly ConcurrentDictionary<(int UserId, int Limit), CachedUserScores> userScoresCache = new();

    private sealed record CachedUserScores(
        DateTime FetchedUtc,
        int UserId,
        string Username,
        string AvatarUrl,
        int TotalFetchedCount,
        List<ResolvedUserPlayData> ResolvedPlays,
        HashSet<int> AllPlayedBeatmapIds);

    public OsuWebIntegrationService(OsuFinderQueryEngine engine)
    {
        this.engine = engine;

        var handlerFollow = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true
        };
        httpClient = new HttpClient(handlerFollow) { Timeout = TimeSpan.FromSeconds(12) };
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "osuPrism/1.0");

        var handlerNoRedirect = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        noRedirectClient = new HttpClient(handlerNoRedirect) { Timeout = TimeSpan.FromSeconds(8) };
        noRedirectClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "osuPrism/1.0");
    }

    public async Task<int> ResolveBeatmapInputToIdAsync(string raw)
    {
        string s = raw.Trim();
        if (int.TryParse(s, out int numericId) && numericId > 0)
            return numericId;

        if (s.StartsWith("osu://b/", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(s.AsSpan("osu://b/".Length).Trim('/'), out int directId) && directId > 0)
            return directId;

        Match mHash = BeatmapHashRegex.Match(s);
        if (mHash.Success && int.TryParse(mHash.Groups[1].Value, out int hashBeatmapId) && hashBeatmapId > 0)
            return hashBeatmapId;

        Match mPath = BeatmapPathRegex.Match(s);
        if (mPath.Success && int.TryParse(mPath.Groups[1].Value, out int pathBeatmapId) && pathBeatmapId > 0)
            return pathBeatmapId;

        Match mSet = BeatmapSetPathRegex.Match(s);
        if (mSet.Success && int.TryParse(mSet.Groups[1].Value, out int setId) && setId > 0)
        {
            if (engine.TryResolveBeatmapSetRepresentative(setId, out int localRepId))
                return localRepId;

            // Fetch beatmapset page HTML to extract an osu!standard beatmap ID
            using var resp = await httpClient.GetAsync($"https://osu.ppy.sh/beatmapsets/{setId}");
            if (resp.IsSuccessStatusCode)
            {
                string html = await resp.Content.ReadAsStringAsync();
                string decoded = WebUtility.HtmlDecode(html);
                Match mJsonId = Regex.Match(decoded, @"""beatmaps""\s*:\s*\[\s*\{[^}]*?""id""\s*:\s*(\d+)");
                if (mJsonId.Success && int.TryParse(mJsonId.Groups[1].Value, out int onlineRepId) && onlineRepId > 0)
                    return onlineRepId;
            }
        }

        throw new ArgumentException($"Could not extract a valid osu! Beatmap ID from '{raw}'. Paste a link like https://osu.ppy.sh/beatmapsets/...#osu/1000684, https://osu.ppy.sh/b/1000684, or a numeric ID.");
    }

    public async Task<int> ResolveBeatmapSetIdAsync(int beatmapId)
    {
        int localSetId = engine.GetBeatmapSetId(beatmapId);
        if (localSetId > 0)
            return localSetId;

        if (onlineSetIdCache.TryGetValue(beatmapId, out int cached))
            return cached;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, $"https://osu.ppy.sh/b/{beatmapId}");
            using var resp = await noRedirectClient.SendAsync(req);
            string? loc = resp.Headers.Location?.ToString();
            if (!string.IsNullOrEmpty(loc))
            {
                Match m = BeatmapSetPathRegex.Match(loc);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int resolvedSet) && resolvedSet > 0)
                {
                    onlineSetIdCache[beatmapId] = resolvedSet;
                    engine.CacheBeatmapSetId(beatmapId, resolvedSet);
                    return resolvedSet;
                }
            }
        }
        catch
        {
            // Ignore transient network errors
        }

        return 0;
    }

    public async Task<string> FetchRawOsuTextCachedAsync(int beatmapId)
    {
        if (rawOsuCache.TryGetValue(beatmapId, out string? existing))
            return existing;

        using var resp = await httpClient.GetAsync($"https://osu.ppy.sh/osu/{beatmapId}");
        if (!resp.IsSuccessStatusCode)
            throw new KeyNotFoundException($"Beatmap {beatmapId} is not in the local database and could not be downloaded from osu.ppy.sh (HTTP {(int)resp.StatusCode}).");

        string osuText = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(osuText) || !osuText.Contains("[HitObjects]", StringComparison.Ordinal))
            throw new KeyNotFoundException($"Beatmap {beatmapId} returned empty or invalid .osu content from osu.ppy.sh.");

        if (rawOsuCache.Count < 256)
            rawOsuCache[beatmapId] = osuText;
        return osuText;
    }

    public async Task<SimilaritySearchResponse> SearchSimilarByOnlineBeatmapAsync(
        int beatmapId,
        int modsMask,
        BeatmapQueryFilter? filter,
        float[]? weights,
        int limit,
        bool dedup)
    {
        string osuText = await FetchRawOsuTextCachedAsync(beatmapId);
        string tempFile = Path.Combine(Path.GetTempPath(), $"osufinder_online_{beatmapId}_{Guid.NewGuid():N}.osu");
        try
        {
            await File.WriteAllTextAsync(tempFile, osuText, Encoding.UTF8);
            return engine.SearchSimilarByLiveOsuFile(
                tempFile,
                rawModsMask: modsMask,
                filter: filter,
                skillsetWeights16: weights,
                topK: limit,
                deduplicateByBeatmap: dedup,
                displayFileName: $"{beatmapId}.osu (live from osu.ppy.sh)");
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    public async Task<object?> TryScoreOnlineBeatmapDetailAsync(int beatmapId, int rawModsMask)
    {
        if (!OsuModAlgebra.TryNormalizeMods(rawModsMask, out int fullMods, out int mechMask, out int visCode, out string? err))
            throw new ArgumentException(err);

        string osuText;
        try
        {
            osuText = await FetchRawOsuTextCachedAsync(beatmapId);
        }
        catch
        {
            return null;
        }

        string tempFile = Path.Combine(Path.GetTempPath(), $"osufinder_detail_{beatmapId}_{Guid.NewGuid():N}.osu");
        try
        {
            var sw = Stopwatch.StartNew();
            await File.WriteAllTextAsync(tempFile, osuText, Encoding.UTF8);
            BeatmapScoreResult scored = BeatmapScorer.ScoreFile(tempFile, fullMods);
            SkillsetPrediction pred = engine.MlEncoder.Predict(scored);
            double elapsedUs = sw.Elapsed.TotalMicroseconds;

            float stars = visCode switch
            {
                1 => (float)scored.DifficultyDetails.StarsHd,
                2 => (float)scored.DifficultyDetails.StarsFl,
                3 => (float)scored.DifficultyDetails.StarsHdFl,
                _ => (float)scored.DifficultyDetails.StarsBase
            };

            var activeBadges = new List<SkillsetBadgeDto>();
            for (int k = 0; k < 16; k++)
            {
                if ((pred.SkillsetMask & (1u << k)) != 0)
                {
                    activeBadges.Add(new SkillsetBadgeDto
                    {
                        Key = OsuFinderQueryEngine.All18SkillKeys[k],
                        Label = OsuFinderQueryEngine.All18SkillLabels[k],
                        Score = MathF.Round(pred.SkillScores18[k], 1)
                    });
                }
            }
            activeBadges.Sort((a, b) => b.Score.CompareTo(a.Score));

            var variantDto = new BeatmapVariantHitDto
            {
                VariantIdx = -1,
                BeatmapId = scored.BeatmapId > 0 ? scored.BeatmapId : beatmapId,
                BeatmapSetId = scored.BeatmapSetId,
                ModsMask = fullMods,
                MechModsMask = mechMask,
                ModsText = OsuModAlgebra.FormatMods(fullMods),
                Artist = scored.Artist,
                Title = scored.Title,
                Creator = scored.Creator,
                Version = scored.Version,
                FileName = $"{beatmapId}.osu",
                Stars = MathF.Round(stars, 2),
                Bpm = MathF.Round((float)scored.BpmMain, 1),
                LengthSec = MathF.Round((float)(scored.EffectiveTotalLengthMs / 1000.0), 1),
                DrainSec = MathF.Round((float)(scored.EffectiveDrainLengthMs / 1000.0), 1),
                Cs = MathF.Round((float)scored.CircleSize, 2),
                Ar = MathF.Round((float)scored.EffectiveApproachRate, 2),
                Od = MathF.Round((float)scored.EffectiveOverallDifficulty, 2),
                Hp = MathF.Round((float)scored.DrainRate, 2),
                SliderPercent = MathF.Round((float)scored.SliderFrequency.GlobalFrequency, 1),
                CircleCount = scored.CircleCount,
                SliderCount = scored.SliderCount,
                TotalObjects = scored.TotalObjectCount,
                ActiveSkillsets = activeBadges
            };

            return new
            {
                variant = variantDto,
                coldReadMicroseconds = Math.Round(elapsedUs, 1),
                scores = scored.ToSummary()
            };
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    public async Task<UserSimilaritySearchResponse> SearchSimilarForUserAsync(
        string rawUserInput,
        int topPlaysLimit,
        BeatmapQueryFilter? filter,
        float[]? skillsetWeights,
        bool autoMatchStarRange,
        float starRangeMargin,
        int topK,
        bool deduplicateByBeatmap)
    {
        var swFetch = Stopwatch.StartNew();
        int clampedPlays = Math.Clamp(topPlaysLimit, 10, 100);
        int userId = await ResolveUserIdAsync(rawUserInput);

        if (!userScoresCache.TryGetValue((userId, clampedPlays), out CachedUserScores? cached) ||
            (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes > 5.0)
        {
            cached = await FetchAndEmbedUserTopScoresAsync(userId, clampedPlays);
            userScoresCache[(userId, clampedPlays)] = cached;
        }

        double fetchMs = swFetch.Elapsed.TotalMilliseconds;

        return engine.SearchSimilarByUserTopPlays(
            userId: cached.UserId,
            username: cached.Username,
            avatarUrl: cached.AvatarUrl,
            totalFetchedPlays: cached.TotalFetchedCount,
            resolvedPlays: cached.ResolvedPlays,
            allPlayedBeatmapIds: cached.AllPlayedBeatmapIds,
            fetchAndLiveScoreMs: fetchMs,
            filter: filter,
            skillsetWeights16: skillsetWeights,
            autoMatchStarRange: autoMatchStarRange,
            starRangeMargin: starRangeMargin,
            topK: topK,
            deduplicateByBeatmap: deduplicateByBeatmap);
    }

    private async Task<int> ResolveUserIdAsync(string rawUserInput)
    {
        string trimmed = rawUserInput.Trim();

        Match mUrl = UserUrlRegex.Match(trimmed);
        string token = mUrl.Success ? Uri.UnescapeDataString(mUrl.Groups[1].Value) : trimmed;
        token = token.Trim().Trim('/');

        if (int.TryParse(token, out int directUserId) && directUserId > 0)
            return directUserId;

        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Please enter a valid osu! username, user ID, or https://osu.ppy.sh/users/... link.");

        if (usernameToIdCache.TryGetValue(token, out int cachedId))
            return cachedId;

        string encoded = Uri.EscapeDataString(token);
        using (var headReq = new HttpRequestMessage(HttpMethod.Head, $"https://osu.ppy.sh/users/{encoded}/osu"))
        using (var headResp = await noRedirectClient.SendAsync(headReq))
        {
            if (headResp.StatusCode == HttpStatusCode.NotFound)
                throw new KeyNotFoundException($"osu! user '{token}' was not found on osu.ppy.sh.");

            string? loc = headResp.Headers.Location?.ToString();
            if (!string.IsNullOrEmpty(loc))
            {
                Match mId = CanonicalUserIdRegex.Match(loc);
                if (mId.Success && int.TryParse(mId.Groups[1].Value, out int redirectedId) && redirectedId > 0)
                {
                    usernameToIdCache[token] = redirectedId;
                    return redirectedId;
                }
            }
        }

        // Fallback GET in case redirect was not issued
        using var getResp = await httpClient.GetAsync($"https://osu.ppy.sh/users/{encoded}/osu");
        if (!getResp.IsSuccessStatusCode)
            throw new KeyNotFoundException($"osu! user '{token}' could not be found on osu.ppy.sh (HTTP {(int)getResp.StatusCode}).");

        string? finalUri = getResp.RequestMessage?.RequestUri?.ToString();
        if (!string.IsNullOrEmpty(finalUri))
        {
            Match mFinal = CanonicalUserIdRegex.Match(finalUri);
            if (mFinal.Success && int.TryParse(mFinal.Groups[1].Value, out int fId) && fId > 0)
            {
                usernameToIdCache[token] = fId;
                return fId;
            }
        }

        string body = await getResp.Content.ReadAsStringAsync();
        Match mBody = Regex.Match(body, @"https://osu\.ppy\.sh/users/(\d+)");
        if (mBody.Success && int.TryParse(mBody.Groups[1].Value, out int bId) && bId > 0)
        {
            usernameToIdCache[token] = bId;
            return bId;
        }

        throw new KeyNotFoundException($"Could not resolve osu! user ID for '{token}'.");
    }

    private async Task<CachedUserScores> FetchAndEmbedUserTopScoresAsync(int userId, int limit)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://osu.ppy.sh/users/{userId}/scores/best?mode=osu&limit={limit}");
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var resp = await httpClient.SendAsync(req);

        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new KeyNotFoundException($"osu! user ID {userId} was not found.");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"osu.ppy.sh returned HTTP {(int)resp.StatusCode} while fetching top plays for user {userId}.");

        string json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            throw new InvalidOperationException($"User {userId} has no ranked osu!standard top plays on osu.ppy.sh.");

        string username = $"User #{userId}";
        string avatarUrl = $"https://a.ppy.sh/{userId}";
        int totalScores = doc.RootElement.GetArrayLength();

        var resolved = new List<ResolvedUserPlayData>(totalScores);
        var playedBeatmaps = new HashSet<int>(totalScores * 2);
        var missingForLiveFetch = new List<(int Rank, int BeatmapId, int BeatmapSetId, int FullMods, float Pp, float AccPct)>();

        int rank = 0;
        foreach (JsonElement sc in doc.RootElement.EnumerateArray())
        {
            rank++;
            if (rank == 1 && sc.TryGetProperty("user", out var uObj) && uObj.ValueKind == JsonValueKind.Object)
            {
                if (uObj.TryGetProperty("username", out var unEl) && unEl.ValueKind == JsonValueKind.String)
                    username = unEl.GetString() ?? username;
                if (uObj.TryGetProperty("avatar_url", out var avEl) && avEl.ValueKind == JsonValueKind.String)
                    avatarUrl = avEl.GetString() ?? avatarUrl;
            }

            int beatmapId = 0;
            int setId = 0;
            if (sc.TryGetProperty("beatmap", out var bObj) && bObj.ValueKind == JsonValueKind.Object &&
                bObj.TryGetProperty("id", out var bidEl) && bidEl.TryGetInt32(out int parsedBid))
            {
                beatmapId = parsedBid;
            }
            else if (sc.TryGetProperty("beatmap_id", out var flatBid) && flatBid.TryGetInt32(out int parsedFlat))
            {
                beatmapId = parsedFlat;
            }

            if (sc.TryGetProperty("beatmapset", out var bsObj) && bsObj.ValueKind == JsonValueKind.Object &&
                bsObj.TryGetProperty("id", out var sidEl) && sidEl.TryGetInt32(out int parsedSid))
            {
                setId = parsedSid;
            }

            if (beatmapId <= 0)
                continue;

            playedBeatmaps.Add(beatmapId);

            float pp = sc.TryGetProperty("pp", out var ppEl) && ppEl.ValueKind == JsonValueKind.Number && ppEl.TryGetSingle(out float ppVal)
                ? ppVal
                : 0f;
            float accRaw = sc.TryGetProperty("accuracy", out var accEl) && accEl.ValueKind == JsonValueKind.Number && accEl.TryGetSingle(out float aVal)
                ? aVal
                : 0f;
            float accPct = accRaw <= 1.0001f ? accRaw * 100f : accRaw;

            if (!TryParseLazerScoreMods(sc, out int fullMods))
                continue;

            if (engine.TryBuildUserPlayFromDb(rank, beatmapId, setId, fullMods, pp, accPct, out ResolvedUserPlayData? dbPlay) && dbPlay != null)
            {
                resolved.Add(dbPlay);
            }
            else if (livePlayTemplateCache.TryGetValue((beatmapId, fullMods), out ResolvedUserPlayData? cachedLive))
            {
                resolved.Add(new ResolvedUserPlayData
                {
                    Rank = rank,
                    BeatmapId = cachedLive.BeatmapId,
                    BeatmapSetId = cachedLive.BeatmapSetId > 0 ? cachedLive.BeatmapSetId : setId,
                    Artist = cachedLive.Artist,
                    Title = cachedLive.Title,
                    Version = cachedLive.Version,
                    FullModsMask = cachedLive.FullModsMask,
                    ModsText = cachedLive.ModsText,
                    Pp = pp,
                    AccuracyPercent = accPct,
                    Stars = cachedLive.Stars,
                    Bpm = cachedLive.Bpm,
                    LengthSec = cachedLive.LengthSec,
                    Cs = cachedLive.Cs,
                    Ar = cachedLive.Ar,
                    Od = cachedLive.Od,
                    Hp = cachedLive.Hp,
                    Embedding128 = cachedLive.Embedding128,
                    SkillScores18 = cachedLive.SkillScores18,
                    ScoredLive = true
                });
            }
            else
            {
                missingForLiveFetch.Add((rank, beatmapId, setId, fullMods, pp, accPct));
            }
        }

        // Live-embed missing signature top plays (any missing play in Top 8, or up to 10 plays if user mostly plays brand-new 2025/2026 maps!)
        var toLiveScore = missingForLiveFetch
            .Where(m => m.Rank <= 8 || resolved.Count < 12)
            .Take(8)
            .ToList();

        if (toLiveScore.Count > 0)
        {
            using var gate = new SemaphoreSlim(4);
            var tasks = toLiveScore.Select(async item =>
            {
                await gate.WaitAsync();
                string? tempFile = null;
                try
                {
                    string osuText = await FetchRawOsuTextCachedAsync(item.BeatmapId);
                    tempFile = Path.Combine(Path.GetTempPath(), $"osufinder_uplay_{item.BeatmapId}_{Guid.NewGuid():N}.osu");
                    await File.WriteAllTextAsync(tempFile, osuText, Encoding.UTF8);
                    var livePlay = engine.TryBuildUserPlayFromLiveOsuFile(
                        item.Rank, tempFile, item.BeatmapId, item.BeatmapSetId, item.FullMods, item.Pp, item.AccPct);
                    if (livePlay != null && livePlayTemplateCache.Count < 1024)
                        livePlayTemplateCache[(item.BeatmapId, item.FullMods)] = livePlay;
                    return livePlay;
                }
                catch
                {
                    return null;
                }
                finally
                {
                    if (tempFile != null && File.Exists(tempFile))
                        File.Delete(tempFile);
                    gate.Release();
                }
            }).ToArray();

            var liveResults = await Task.WhenAll(tasks);
            foreach (var lp in liveResults)
            {
                if (lp != null)
                    resolved.Add(lp);
            }
        }

        resolved.Sort((a, b) => a.Rank.CompareTo(b.Rank));

        return new CachedUserScores(
            DateTime.UtcNow,
            userId,
            username,
            avatarUrl,
            totalScores,
            resolved,
            playedBeatmaps);
    }

    private static bool TryParseLazerScoreMods(JsonElement scoreEl, out int normalizedFullMods)
    {
        normalizedFullMods = 0;
        if (!scoreEl.TryGetProperty("mods", out var modsEl) || modsEl.ValueKind != JsonValueKind.Array)
            return true;

        int rawMask = 0;
        foreach (JsonElement m in modsEl.EnumerateArray())
        {
            string? acronym = null;
            if (m.ValueKind == JsonValueKind.String)
            {
                acronym = m.GetString();
            }
            else if (m.ValueKind == JsonValueKind.Object)
            {
                if (m.TryGetProperty("acronym", out var acEl) && acEl.ValueKind == JsonValueKind.String)
                    acronym = acEl.GetString();

                // Skip custom lazer rate / difficulty-adjust plays (e.g. DT 1.25x or custom AR/CS)
                if (m.TryGetProperty("settings", out var setEl) && setEl.ValueKind == JsonValueKind.Object)
                {
                    if (setEl.TryGetProperty("speed_change", out _) ||
                        setEl.TryGetProperty("approach_rate", out _) ||
                        setEl.TryGetProperty("circle_size", out _) ||
                        setEl.TryGetProperty("overall_difficulty", out _))
                    {
                        return false;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(acronym))
                continue;

            switch (acronym.Trim().ToUpperInvariant())
            {
                case "EZ": rawMask |= OsuModAlgebra.ModEZ; break;
                case "HD": rawMask |= OsuModAlgebra.ModHD; break;
                case "HR": rawMask |= OsuModAlgebra.ModHR; break;
                case "DT":
                case "NC": rawMask |= OsuModAlgebra.ModDT; break;
                case "HT":
                case "DC": rawMask |= OsuModAlgebra.ModHT; break;
                case "FL": rawMask |= OsuModAlgebra.ModFL; break;
                case "CL":
                case "NF":
                case "SD":
                case "PF":
                case "SO":
                case "MR":
                case "AL":
                case "SG":
                case "V2":
                    break; // Non-mechanical / visual-only mods
                default:
                    return false; // Unsupported gameplay-altering mod (e.g. RX, AP, TD, DA, BL)
            }
        }

        return OsuModAlgebra.TryNormalizeMods(rawMask, out normalizedFullMods, out _, out _, out _);
    }

    public void Dispose()
    {
        httpClient.Dispose();
        noRedirectClient.Dispose();
    }
}
