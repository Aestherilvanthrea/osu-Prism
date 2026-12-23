# osu!Prism

**osu!Prism** is a hybrid columnar + AVX2 SIMD + HNSW beatmap similarity and skillset discovery engine for **osu!standard**. Instead of matching maps solely by Star Rating, BPM, or metadata tags, it analyzes the actual physical cursor trajectories, rhythmic structure, slider geometry, and pattern evolution of **69,744 beatmaps** across **36 legal mod combinations** (**627,696 modded variants**), trained on **56.99M historical player score rows** to surface maps that genuinely *play* alike.

---

## Key Capabilities & Web UI Modes

1. **Beatmap Similarity (Mode 1)**
   - Paste any osu! beatmap URL/ID or drop an unseen `.osu` file directly onto the UI.
   - Live `.osu` files are parsed, difficulty-calculated, scored across all **29 gameplay dimensions** (128 features), and encoded via a zero-dependency C# neural forward pass (`< 0.15 ms` ML inference) with **zero cold-start**.
   - Adjust **16 interactive skillset sliders** in real time to weight which aspects of the map matter most (e.g., match *Flow Aim* and *Stamina* while ignoring *Slider Tech*) without re-indexing.
2. **Player Top-Plays Discovery (Mode 2)**
   - Enter any osu! username or profile URL to fetch their top PP plays, aggregate their personal skillset signature, and recommend unplayed maps matching their playstyle and star range.
3. **Multi-Skillset & Mod Explorer (Mode 3)**
   - Sub-millisecond multi-filter search across all `627,696` variants with bitwise multi-skillset filtering (`UINT32` bitmask), Star Rating, BPM, AR/CS/OD, length, and 36 mod combinations, plus instant inspection of all 29 underlying gameplay scores.

---

## System Architecture

```mermaid
flowchart TD
    subgraph Offline["Offline Data Engineering & ML Pipeline"]
        OSU["69,744 Raw .osu Files"] -->|"Stage 1: 16-Core C# Batch Scorer (154.6 var/s)"| BIN["627,696 x 512B Binary Records\nbeatmaps.parquet + beatmap_variants.parquet"]
        HIS["hiscore_updates.parquet\n56,995,129 Player Score Rows"] -->|"Stage 2: 8-Shard Zero-Spill DuckDB ETL (25.1s)"| COPLAY["39.1M Canonical Plays\n1,257,980 Cross-Song PMI Co-Play Pairs"]
        BIN --> ML["Stage 3: PyTorch 16-Branch Contrastive Encoder\nInfoNCE + Same-Star Hard Negatives + Decorrelation"]
        COPLAY --> ML
        ML -->|"16.5s Batch Inference"| EMB["variant_embeddings_128d.f32 (306.5 MB)\n16+1 Skillset Scores + UINT32 Mask\nskillset_encoder_weights.bin (1.22 MB)"]
    end

    subgraph Storage["Stage 4: Tiered Columnar + Vector Storage"]
        BIN --> HOT["Hot In-Memory SoA Store: hot_soa.bin (101.8 MB)\n627,696 x 43 Contiguous Columns"]
        EMB --> HNSW["Flat-Array Layer-0 Inner-Product HNSW\nhnsw_128d.bin (80.6 MB)"]
        BIN --> COLD["Cold Late-Materialization Store: cold_details_512.bin (306.5 MB)\nO(1) RandomAccess.Read (2.2 us/row)"]
    end

    subgraph Online["Stage 5: C# Query Engine & Web Server"]
        HOT --> PLAN["Cost-Based Adaptive Hybrid Query Planner\n512-Row Stride Selectivity Estimator (35% Crossover)"]
        HNSW --> PLAN
        COLD --> PLAN
        LIVE["Live .osu Upload / Player Top Plays"] -->|"C# Scorer + SIMD MLP"| PLAN
        PLAN -->|"Sub-ms Search"| UI["Web UI (localhost:5050)"]
    end
```

---

## How It Works Under the Hood

### 1. 36 Mod Combinations Compressed into 9 Mechanical Rows (`4×` Compression)
osu!standard has **36 legal gameplay mod combinations**:
- **Size / Spatial:** `None`, `EZ`, `HR` (`3`)
- **Clock Rate:** `None (1.0×)`, `DT/NC (1.5×)`, `HT (0.75×)` (`3`)
- **Visibility:** `None`, `HD` (`2`) × `None`, `FL` (`2`)

Because `HD` and `FL` do not change hit-object coordinates or cursor trajectories, osu!Prism stores only the **9 mechanical variants per beatmap** (`69,744 × 9 = 627,696` rows) and keeps `{Base, HD, FL, HDFL}` Star Ratings, Reading/Flashlight skillsets, and play stats as inline column projections. This cuts vector memory from `1.22 GB` to `306.5 MB` and prevents 4 near-duplicate copies of the same map from flooding Top-K results.

### 2. 29 Gameplay Similarity Scores (128 Extracted Features)
Every mechanical variant is simulated in C# (`OsuPrism.Core`) across **29 independent gameplay metrics**:
- **Spatial & Movement (12):** Spatial Distribution, Spatial Clustering, Relative Geometry, Movement Distance (raw/lazy/min), Movement Direction, Directional Change, Direction Reversal, Movement Speed, Movement Acceleration, Spatial-Temporal Intensity, Movement Curvature, Movement Path Efficiency.
- **Rhythm (5):** Rhythm Rate, Rhythm Variation, Rhythm Irregularity, Rhythmic Motif Repetition, Rhythm-Movement Coupling.
- **Sliders (6):** Slider Frequency, Slider Path Scale, Slider Shape Complexity, Slider Traversal Complexity, Slider Movement Intensity, Slider Transition Complexity.
- **Gameplay Structure (6):** Object Density, Density Variation, Pattern Diversity, Pattern Repetition, Pattern Evolution, Pattern Transition Complexity.

### 3. 16-Branch Contrastive Metric Learning & AVX2 Subspaces
Instead of using unlearned `z-score` distances (which achieve only `3.97%` Recall@10 on held-out player co-play retrieval), osu!Prism trains a **16-branch contrastive PyTorch encoder** on **1,257,980 cross-song PMI + Cosine co-play pairs** mined from **254,888 active players' top-40 PP plays**:
- **16 Core Skillsets + Flashlight (`UINT32` bitmask):**
  - *Aim:* `snap_aim`, `agility`, `flow_aim`, `precision`, `alt_angles`
  - *Tapping:* `tap_speed`, `stamina`, `finger_control`
  - *Sliders:* `slider_tech`, `fast_sliders`, `slider_transitions`
  - *Reading & Structure:* `density_reading` (`+HD`), `high_ar`, `gimmick`, `consistency`, `diff_spike`, `flashlight`
- **Block-Unit-Normalized `128D` (`16 × 8D`) Embedding Space:**
  Each `8D` block is independently $L_2$-normalized (`32 bytes = 1 AVX2 Vector256<float>` register). Scaling a query's `8D` blocks by arbitrary user weights $w_0 \dots w_{15}$ turns a standard `128D` inner product into an exact weighted cosine similarity—supporting **real-time skillset sliders with a single HNSW index** and keeping all coordinates strictly in `[-1, 1]` for zero-clip `INT8` quantization.
- **Retrieval Accuracy (`3,000` held-out queries over `62,615` variants):**
  - `Recall@10`: **`19.43%`** vs `3.97%` baseline (**`4.89×`**)
  - `Recall@50`: **`41.43%`** vs `14.20%` baseline (**`2.92×`**)
  - `MRR@50`: **`0.0841`** vs `0.0157` baseline (**`5.36×`**)
  - C# vs PyTorch inference parity: max embedding diff `1.103e-6`, `0` tag mismatches.

### 4. Cost-Based Adaptive Hybrid Query Planner
- **Hot In-Memory SoA (`hot_soa.bin`, `101.8 MB`):** Contiguous primitive arrays (`float[]`, `uint[]`, `ushort[]`) for cache-friendly scanning with zero GC allocations.
- **Flat-Array Layer-0 HNSW (`hnsw_128d.bin`, `80.6 MB`):** Single contiguous `int[627696 * 32]` array with 4-way unrolled AVX2 `Dot128` (`27.11 GB/s`).
- **Adaptive Planner (`35%` selectivity crossover):** Probes `512` stride-sampled rows in `~2 µs`. Broad/unfiltered queries use HNSW (`p50 = 0.268 ms`, `100%` Recall@10); selective queries (`<= 35%`) switch to SoA predicate pushdown + exact AVX2 `Dot128` (`p50 = 0.328 – 1.415 ms`, **`100.0%` exact Recall@10**), avoiding HNSW's selective-filter recall collapse (`6.8%` Recall@10).
- **Mode 3 Multi-Filter Scan:** `p50 = 0.467 ms` (`p95 = 0.583 ms`), **`15.39×` faster** than 16-thread DuckDB SQL (`7.184 ms`).
- **Cold 512B Late Materialization (`cold_details_512.bin`):** $O(1)$ `RandomAccess.Read` (`2.2 µs/record`) only when inspecting a map's full 128 raw features.

---

## Project Structure

```text
├── src/
│   ├── OsuPrism.Cli/         # CLI entrypoint & local HTTP server (port 5050)
│   └── OsuPrism.Core/        # Feature extraction, difficulty breakdown, & query engine (ppy.osu.Game.Rulesets.Osu NuGet)
├── website/                  # Three-tab discovery web UI served by OsuPrism.Cli --serve
├── scripts/                  # Offline Python ETL, ML training, & index-building pipeline
├── data/                     # (gitignored) Runtime binary stores & offline datasets
└── start-website.bat         # Windows launcher for the local web UI
```

---

## Running Locally

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Python 3.10+ *(only required if re-running the offline `scripts/` pipeline)*

### Setup & Launch
1. Clone the repository:
   ```bash
   git clone https://github.com/Aestherilvanthrea/osu-Prism.git
   cd osu-Prism
   ```
2. Download **`osufinder-db.zip`** from the [GitHub Releases](https://github.com/Aestherilvanthrea/osu-Prism/releases) page and extract the 6 runtime files into `data/db/`:
   - `beatmaps_meta.bin`
   - `hot_soa.bin`
   - `hnsw_128d.bin`
   - `variant_embeddings_128d.f32`
   - `cold_details_512.bin`
   - `skillset_encoder_weights.bin`
3. Start the server:
   - **Windows:** Double-click `start-website.bat`
   - **macOS / Linux:**
     ```bash
     dotnet run --project src/OsuPrism.Cli/OsuPrism.Cli.csproj -c Release -- --serve
     ```
4. Open `http://localhost:5050` in your browser.

---

## License

This project is licensed under the **MIT License** — see [LICENSE](LICENSE) for details.
