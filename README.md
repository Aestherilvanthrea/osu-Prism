# osu!Prism

Hybrid columnar + AVX2 SIMD + HNSW beatmap discovery and skillset recommendation engine for osu! (standard ruleset), paired with a local web UI.

## Project Structure

```text
├── src/
│   ├── OsuPrism.Cli/         # CLI entrypoint & local HTTP server (port 5050)
│   └── OsuPrism.Core/        # Feature extraction, difficulty breakdown, & query engine (uses ppy.osu.Game.Rulesets.Osu NuGet)
├── website/                  # Three-tab discovery web UI served by OsuPrism.Cli --serve
├── scripts/                  # Offline Python ETL, skillset ML training, and index-building pipeline
├── data/                     # (gitignored) Raw beatmaps, extracted Parquet files, and runtime binary stores
└── start-website.bat         # Windows launcher for the local web UI
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/)
- Python 3.10+ (only required if re-running the offline `scripts/` pipeline)

## Running the Web UI

1. Ensure the runtime index files exist in `data/db/` (`beatmaps_meta.bin`, `hot_soa.bin`, `hnsw_128d.bin`, `cold_details_512.bin`).
2. Build and start the server:

```bash
dotnet run --project src/OsuPrism.Cli/OsuPrism.Cli.csproj -c Release -- --serve
```

Or on Windows, double-click `start-website.bat`, then open `http://localhost:5050`.
