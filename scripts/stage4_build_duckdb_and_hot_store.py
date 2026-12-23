import json
import os
import shutil
import struct
import time
import duckdb
import numpy as np
import pyarrow.parquet as pq


def main():
    t_start = time.perf_counter()
    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    data_dir = os.path.join(repo_root, "data")
    ext_dir = os.path.join(data_dir, "extracted")
    db_dir = os.path.join(data_dir, "db")
    os.makedirs(db_dir, exist_ok=True)

    beatmaps_pq = os.path.join(ext_dir, "beatmaps.parquet").replace("\\", "/")
    variants_pq = os.path.join(ext_dir, "beatmap_variants.parquet").replace("\\", "/")
    comm_pq = os.path.join(ext_dir, "variant_community_stats.parquet").replace("\\", "/")
    skills_pq = os.path.join(ext_dir, "variant_skillsets.parquet").replace("\\", "/")
    schema_json = os.path.join(ext_dir, "variants_schema.json")

    # Build DuckDB in scratch first to avoid OneDrive locking during table creation, then copy cleanly to data/db/
    scratch_db = r"C:\Users\Yuna\.gemini\antigravity\brain\a93451f3-7443-454e-b14c-8b848b022fbd\scratch\osufinder.duckdb"
    final_db = os.path.join(db_dir, "osufinder.duckdb")
    for p in [scratch_db, scratch_db + ".wal", final_db]:
        if os.path.exists(p):
            os.remove(p)

    print("[1/4] Building persistent DuckDB analytical & relational database (osufinder.duckdb)...", flush=True)
    t0 = time.perf_counter()
    con = duckdb.connect(scratch_db)
    con.execute("SET threads=16;")

    con.execute(f"""
        CREATE TABLE beatmaps AS
        SELECT * FROM read_parquet('{beatmaps_pq}')
        ORDER BY beatmap_id;
    """)
    con.execute("CREATE UNIQUE INDEX idx_beatmaps_pk ON beatmaps(beatmap_id);")

    con.execute(f"""
        CREATE TABLE beatmap_variants AS
        SELECT
            s.variant_idx,
            v.*,
            c.play_count_total,
            c.play_count_base,
            c.play_count_hd,
            c.play_count_fl,
            c.play_count_hdfl,
            c.avg_pp_total,
            c.avg_pp_base,
            c.avg_pp_hd,
            c.avg_pp_fl,
            c.avg_pp_hdfl,
            s.skillset_mask,
            s.skill_snap_aim,
            s.skill_agility,
            s.skill_flow_aim,
            s.skill_precision,
            s.skill_alt_angles,
            s.skill_tap_speed,
            s.skill_stamina,
            s.skill_finger_control,
            s.skill_slider_tech,
            s.skill_fast_sliders,
            s.skill_slider_transitions,
            s.skill_density_reading,
            s.skill_high_ar,
            s.skill_gimmick,
            s.skill_consistency,
            s.skill_diff_spike,
            s.skill_density_reading_hd,
            s.skill_flashlight
        FROM read_parquet('{variants_pq}') v
        JOIN read_parquet('{comm_pq}') c
          ON c.beatmap_id = v.BeatmapId AND c.mech_mods_mask = v.MechModsMask
        JOIN read_parquet('{skills_pq}') s
          ON s.beatmap_id = v.BeatmapId AND s.mech_mods_mask = v.MechModsMask
        ORDER BY s.variant_idx;
    """)
    con.execute("CREATE UNIQUE INDEX idx_variants_pk ON beatmap_variants(BeatmapId, MechModsMask);")
    con.execute("CREATE INDEX idx_variants_stars ON beatmap_variants(StarsBase);")

    # Benchmark baseline DuckDB SQL Mode 2 multi-filter query + Mode 1 cosine scan in SQL
    duck_sql_times = []
    for _ in range(25):
        tq = time.perf_counter()
        con.execute("""
            SELECT v.BeatmapId, v.MechModsMask, b.artist, b.title, b.version, v.StarsBase, v.BpmMain, v.skill_flow_aim, v.skill_stamina
            FROM beatmap_variants v
            JOIN beatmaps b ON b.beatmap_id = v.BeatmapId
            WHERE v.MechModsMask IN (0, 16, 64)
              AND v.StarsBase BETWEEN 5.5 AND 6.8
              AND v.BpmMain BETWEEN 175 AND 220
              AND (v.skillset_mask & 68) = 68
            ORDER BY (v.skill_flow_aim + v.skill_stamina) DESC
            LIMIT 25;
        """).fetchall()
        duck_sql_times.append((time.perf_counter() - tq) * 1000.0)

    con.execute("CHECKPOINT;")
    con.close()
    shutil.move(scratch_db, final_db)
    duck_build_sec = time.perf_counter() - t0
    duck_mb = os.path.getsize(final_db) / (1024 * 1024)
    duck_p50_ms = float(np.median(duck_sql_times[3:]))
    print(f"      Built osufinder.duckdb ({duck_mb:.1f} MB) in {duck_build_sec:.2f}s | DuckDB SQL Mode-2 p50 = {duck_p50_ms:.2f} ms", flush=True)

    # 2. Export Cold 512-byte Detail Table (`cold_details_512.bin`) for O(1) Late Materialization!
    print("[2/4] Writing sorted 512-byte Late-Materialization cold store (cold_details_512.bin)...", flush=True)
    t0 = time.perf_counter()
    with open(schema_json, "r", encoding="utf-8") as f:
        schema_doc = json.load(f)

    vtbl = pq.read_table(variants_pq)
    n_rows = vtbl.num_rows
    dtype_fields = [
        (fld["name"], np.int32 if fld["type"] == "int32" else np.float32)
        for fld in schema_doc["fields"]
    ]
    struct_dtype = np.dtype(dtype_fields, align=False)
    assert struct_dtype.itemsize == 512

    cold_records = np.empty(n_rows, dtype=struct_dtype)
    for name, _ in dtype_fields:
        cold_records[name] = vtbl[name].to_numpy(zero_copy_only=False)

    cold_bin_path = os.path.join(db_dir, "cold_details_512.bin")
    cold_records.tofile(cold_bin_path)
    del cold_records
    print(f"      Wrote cold_details_512.bin ({os.path.getsize(cold_bin_path) / (1024*1024):.1f} MB) in {time.perf_counter() - t0:.2f}s", flush=True)

    # 3. Export Hot Structure-of-Arrays (SoA) Binary Column Store (`hot_soa.bin`) for sub-millisecond AVX2 scans!
    print("[3/4] Writing Hot Structure-of-Arrays (SoA) columnar store (hot_soa.bin)...", flush=True)
    t0 = time.perf_counter()
    ctbl = pq.read_table(comm_pq)
    stbl = pq.read_table(skills_pq)

    assert np.array_equal(vtbl["BeatmapId"].to_numpy(), ctbl["beatmap_id"].to_numpy())
    assert np.array_equal(vtbl["BeatmapId"].to_numpy(), stbl["beatmap_id"].to_numpy())
    assert np.array_equal(vtbl["MechModsMask"].to_numpy(), stbl["mech_mods_mask"].to_numpy())

    skill_col_names = [
        "skill_snap_aim", "skill_agility", "skill_flow_aim", "skill_precision",
        "skill_alt_angles", "skill_tap_speed", "skill_stamina", "skill_finger_control",
        "skill_slider_tech", "skill_fast_sliders", "skill_slider_transitions", "skill_density_reading",
        "skill_high_ar", "skill_gimmick", "skill_consistency", "skill_diff_spike",
        "skill_density_reading_hd", "skill_flashlight",
    ]

    hot_path = os.path.join(db_dir, "hot_soa.bin")
    with open(hot_path, "wb") as f:
        # Magic "OSUFSOA1", version=1, row_count=627696, num_skill_cols=18
        f.write(b"OSUFSOA1")
        f.write(struct.pack("<III", 1, n_rows, len(skill_col_names)))

        def w_col(arr, dtype):
            c = np.ascontiguousarray(arr, dtype=dtype)
            assert len(c) == n_rows
            f.write(c.tobytes())

        # Keys & Bitmasks
        w_col(vtbl["BeatmapId"].to_numpy(), np.int32)
        w_col(vtbl["MechModsMask"].to_numpy(), np.uint16)
        w_col(stbl["skillset_mask"].to_numpy(), np.uint32)

        # 4 inline Star Rating projections ({Base, HD, FL, HDFL})
        w_col(vtbl["StarsBase"].to_numpy(), np.float32)
        w_col(vtbl["StarsHd"].to_numpy(), np.float32)
        w_col(vtbl["StarsFl"].to_numpy(), np.float32)
        w_col(vtbl["StarsHdFl"].to_numpy(), np.float32)

        # Core modded difficulty & timing filter columns
        w_col(vtbl["BpmMain"].to_numpy(), np.float32)
        w_col(vtbl["EffectiveTotalLengthSec"].to_numpy(), np.float32)
        w_col(vtbl["EffectiveDrainLengthSec"].to_numpy(), np.float32)
        w_col(vtbl["CircleSize"].to_numpy(), np.float32)
        w_col(vtbl["EffectiveApproachRate"].to_numpy(), np.float32)
        w_col(vtbl["EffectiveOverallDifficulty"].to_numpy(), np.float32)
        w_col(vtbl["DrainRate"].to_numpy(), np.float32)
        w_col(vtbl["SliderFrequencyPercent"].to_numpy(), np.float32)

        # Community stats ({Total, Base, HD, FL, HDFL})
        w_col(ctbl["play_count_total"].to_numpy(), np.int32)
        w_col(ctbl["play_count_base"].to_numpy(), np.int32)
        w_col(ctbl["play_count_hd"].to_numpy(), np.int32)
        w_col(ctbl["play_count_fl"].to_numpy(), np.int32)
        w_col(ctbl["play_count_hdfl"].to_numpy(), np.int32)

        w_col(ctbl["avg_pp_total"].to_numpy(), np.float32)
        w_col(ctbl["avg_pp_base"].to_numpy(), np.float32)
        w_col(ctbl["avg_pp_hd"].to_numpy(), np.float32)
        w_col(ctbl["avg_pp_fl"].to_numpy(), np.float32)
        w_col(ctbl["avg_pp_hdfl"].to_numpy(), np.float32)

        # 18 SoA Skillset Score Columns (float32[627696] each -> contiguous per-skillset SIMD scans!)
        for sk_name in skill_col_names:
            w_col(stbl[sk_name].to_numpy(), np.float32)

    hot_mb = os.path.getsize(hot_path) / (1024 * 1024)
    print(f"      Wrote hot_soa.bin ({hot_mb:.2f} MB for all {n_rows:,} rows x 43 hot columns!) in {time.perf_counter() - t0:.2f}s", flush=True)

    # 4. Export compact Base Beatmaps Metadata Binary (`beatmaps_meta.bin`) & copy weights/embeddings link
    print("[4/4] Writing compact base beatmaps metadata table (beatmaps_meta.bin)...", flush=True)
    t0 = time.perf_counter()
    btbl = pq.read_table(beatmaps_pq)
    n_maps = btbl.num_rows
    b_ids = btbl["beatmap_id"].to_numpy()
    b_fn = btbl["file_name"].to_pylist()
    b_ar_str = btbl["artist"].to_pylist()
    b_ti_str = btbl["title"].to_pylist()
    b_cr_str = btbl["creator"].to_pylist()
    b_ve_str = btbl["version"].to_pylist()
    b_cir = btbl["circle_count"].to_numpy()
    b_sli = btbl["slider_count"].to_numpy()
    b_spi = btbl["spinner_count"].to_numpy()
    b_tot = btbl["total_objects"].to_numpy()
    b_cs = btbl["base_cs"].to_numpy()
    b_ar = btbl["base_ar"].to_numpy()
    b_od = btbl["base_od"].to_numpy()
    b_hp = btbl["base_hp"].to_numpy()
    b_bpm = btbl["base_bpm"].to_numpy()
    b_len = btbl["base_length_s"].to_numpy()
    b_drn = btbl["base_drain_s"].to_numpy()

    meta_bin_path = os.path.join(db_dir, "beatmaps_meta.bin")
    with open(meta_bin_path, "wb") as f:
        f.write(b"OSUFMETA")
        f.write(struct.pack("<II", 1, n_maps))
        for i in range(n_maps):
            f.write(struct.pack(
                "<iiiii7f",
                int(b_ids[i]), int(b_cir[i]), int(b_sli[i]), int(b_spi[i]), int(b_tot[i]),
                float(b_cs[i]), float(b_ar[i]), float(b_od[i]), float(b_hp[i]),
                float(b_bpm[i]), float(b_len[i]), float(b_drn[i]),
            ))
            for s in (b_fn[i], b_ar_str[i], b_ti[i] if False else b_ti_str[i], b_cr_str[i], b_ve_str[i]):
                enc = (s or "").encode("utf-8")
                f.write(struct.pack("<H", len(enc)))
                f.write(enc)

    # Copy 1.22 MB C# weights into db/ so db/ is 100% self-contained
    shutil.copy2(os.path.join(ext_dir, "skillset_encoder_weights.bin"), os.path.join(db_dir, "skillset_encoder_weights.bin"))
    # Move 306.5 MB embeddings file into db/ (avoid duplicating 306 MB on OneDrive)
    src_emb = os.path.join(ext_dir, "variant_embeddings_128d.f32")
    dst_emb = os.path.join(db_dir, "variant_embeddings_128d.f32")
    if os.path.exists(src_emb):
        if os.path.exists(dst_emb):
            os.remove(dst_emb)
        shutil.move(src_emb, dst_emb)

    stage4_prep = {
        "duckdb_build_sec": round(duck_build_sec, 3),
        "duckdb_size_mb": round(duck_mb, 2),
        "duckdb_sql_mode2_p50_ms": round(duck_p50_ms, 3),
        "hot_soa_size_mb": round(hot_mb, 2),
        "cold_details_size_mb": round(os.path.getsize(cold_bin_path) / (1024 * 1024), 2),
        "beatmaps_meta_size_mb": round(os.path.getsize(meta_bin_path) / (1024 * 1024), 2),
        "embeddings_f32_size_mb": round(os.path.getsize(dst_emb) / (1024 * 1024), 2),
        "total_prep_sec": round(time.perf_counter() - t_start, 3),
    }
    with open(os.path.join(db_dir, "stage4_storage_metrics.json"), "w", encoding="utf-8") as f:
        json.dump(stage4_prep, f, indent=2)

    print(f"      Wrote beatmaps_meta.bin ({stage4_prep['beatmaps_meta_size_mb']:.2f} MB) in {time.perf_counter() - t0:.2f}s", flush=True)
    print(f"Stage 4 storage build complete in {stage4_prep['total_prep_sec']:.2f}s!", flush=True)


if __name__ == "__main__":
    main()
