import importlib.util
import json
import os
import sys
import time
import numpy as np
import pandas as pd
import pyarrow as pa
import pyarrow.parquet as pq


def main():
    src_dir = sys.argv[1]
    dst_dir = sys.argv[2]
    os.makedirs(dst_dir, exist_ok=True)

    t0 = time.perf_counter()
    schema_path = os.path.join(src_dir, "variants_schema.json")
    bin_path = os.path.join(src_dir, "beatmap_variants.bin")
    meta_path = os.path.join(src_dir, "beatmaps_meta.tsv")

    with open(schema_path, "r", encoding="utf-8") as f:
        schema_doc = json.load(f)

    dtype_fields = []
    for fld in schema_doc["fields"]:
        np_type = np.int32 if fld["type"] == "int32" else np.float32
        dtype_fields.append((fld["name"], np_type))

    struct_dtype = np.dtype(dtype_fields, align=False)
    assert struct_dtype.itemsize == schema_doc["record_size_bytes"], (
        f"Expected {schema_doc['record_size_bytes']} bytes, got {struct_dtype.itemsize}"
    )

    raw = np.fromfile(bin_path, dtype=struct_dtype)
    assert len(raw) == schema_doc["variants_count"], (
        f"Expected {schema_doc['variants_count']} rows, got {len(raw)}"
    )

    meta_df = pd.read_csv(
        meta_path,
        sep="\t",
        dtype={
            "beatmap_id": "int32",
            "file_name": "string",
            "artist": "string",
            "title": "string",
            "creator": "string",
            "version": "string",
            "circle_count": "int32",
            "slider_count": "int32",
            "spinner_count": "int32",
            "total_objects": "int32",
            "base_cs": "float32",
            "base_ar": "float32",
            "base_od": "float32",
            "base_hp": "float32",
            "base_bpm": "float32",
            "base_length_s": "float32",
            "base_drain_s": "float32",
        },
        keep_default_na=False,
        quoting=3,  # QUOTE_NONE
    )

    # Verify 1-to-1 lockstep alignment between beatmaps_meta.tsv and 9-variant blocks in beatmap_variants.bin,
    # and assign canonical numeric filename IDs (fixing 33 maps with stale copy-pasted BeatmapID text headers).
    assert len(raw) == len(meta_df) * 9, f"Row mismatch: {len(raw)} vs {len(meta_df)} * 9"
    old_meta_ids = np.repeat(meta_df["beatmap_id"].to_numpy(dtype=np.int32), 9)
    assert np.array_equal(raw["BeatmapId"], old_meta_ids), "Alignment mismatch between meta TSV and binary blocks!"

    true_ids = meta_df["file_name"].str.replace(".osu", "", regex=False).astype("int32").to_numpy()
    assert len(np.unique(true_ids)) == len(meta_df), "Filename beatmap IDs are not unique!"
    meta_df["beatmap_id"] = true_ids
    raw["BeatmapId"] = np.repeat(true_ids, 9)

    # Sort deterministically by (BeatmapId, MechModsMask) for optimal Parquet row-group zone maps!
    order = np.lexsort((raw["MechModsMask"], raw["BeatmapId"]))
    raw = raw[order]

    arrays = {}
    nan_count = 0
    for name, _ in dtype_fields:
        col = np.ascontiguousarray(raw[name])
        if col.dtype == np.float32:
            bad = int(np.count_nonzero(~np.isfinite(col)))
            if bad > 0:
                nan_count += bad
                col = np.nan_to_num(col, nan=0.0, posinf=0.0, neginf=0.0)
        arrays[name] = pa.array(col)

    variants_table = pa.table(arrays)
    variants_parquet = os.path.join(dst_dir, "beatmap_variants.parquet")
    pq.write_table(
        variants_table,
        variants_parquet,
        compression="zstd",
        compression_level=6,
        row_group_size=65536,
        use_dictionary=False,
    )

    meta_df = meta_df.sort_values("beatmap_id", kind="mergesort").reset_index(drop=True)
    meta_parquet = os.path.join(dst_dir, "beatmaps.parquet")
    meta_df.to_parquet(meta_parquet, engine="pyarrow", compression="zstd", index=False)

    # Copy schema JSON for reference
    with open(os.path.join(dst_dir, "variants_schema.json"), "w", encoding="utf-8") as f:
        json.dump(schema_doc, f, indent=2)

    dt = time.perf_counter() - t0
    v_mb = os.path.getsize(variants_parquet) / (1024 * 1024)
    m_mb = os.path.getsize(meta_parquet) / (1024 * 1024)
    unique_ids = len(np.unique(raw["BeatmapId"]))

    print(f"Converted to ZSTD Parquet in {dt:.2f}s:")
    print(f"  beatmaps.parquet         : {len(meta_df):,} rows ({unique_ids:,} unique IDs) | {m_mb:.2f} MB")
    print(f"  beatmap_variants.parquet : {len(raw):,} rows x {len(dtype_fields)} cols | {v_mb:.2f} MB (non-finite fixed: {nan_count})")
    print(f"  StarsBase percentiles    : P10={np.percentile(raw['StarsBase'], 10):.2f} | P50={np.percentile(raw['StarsBase'], 50):.2f} | P90={np.percentile(raw['StarsBase'], 90):.2f} | Max={np.max(raw['StarsBase']):.2f}")
    print(f"  BpmMain percentiles      : P10={np.percentile(raw['BpmMain'], 10):.1f} | P50={np.percentile(raw['BpmMain'], 50):.1f} | P90={np.percentile(raw['BpmMain'], 90):.1f}")

    pkgs = ["duckdb", "torch", "sklearn", "scipy", "faiss", "usearch", "onnxruntime", "lightgbm"]
    avail = {p: (importlib.util.find_spec(p) is not None) for p in pkgs}
    print(f"  Python packages          : {avail}")


if __name__ == "__main__":
    main()
