import concurrent.futures
import os
import re
import shutil
import struct
import time
import duckdb
import numpy as np
import pyarrow as pa
import pyarrow.parquet as pq

SET_ID_RE = re.compile(rb"BeatmapSetID\s*:\s*(-?\d+)")


def main():
    t0 = time.perf_counter()
    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    data_dir = os.path.join(repo_root, "data")
    beatmaps_dir = os.path.join(data_dir, "beatmaps")
    ext_dir = os.path.join(data_dir, "extracted")
    db_dir = os.path.join(data_dir, "db")

    beatmaps_pq = os.path.join(ext_dir, "beatmaps.parquet")
    btbl = pq.read_table(beatmaps_pq)
    n_maps = btbl.num_rows
    file_names = btbl["file_name"].to_pylist()

    def parse_one(fn: str) -> int:
        p = os.path.join(beatmaps_dir, fn)
        try:
            with open(p, "rb") as f:
                head = f.read(4096)
            m = SET_ID_RE.search(head)
            if m:
                val = int(m.group(1))
                return val if val > 0 else 0
        except OSError:
            pass
        return 0

    print(f"Scanning {n_maps:,} .osu headers for BeatmapSetID across 16 threads...", flush=True)
    with concurrent.futures.ThreadPoolExecutor(max_workers=16) as ex:
        set_ids = list(ex.map(parse_one, file_names, chunksize=512))

    set_ids_arr = np.array(set_ids, dtype=np.int32)
    found_cnt = int(np.sum(set_ids_arr > 0))
    print(f"Extracted BeatmapSetID > 0 for {found_cnt:,} / {n_maps:,} beatmaps ({found_cnt * 100.0 / n_maps:.1f}%) in {time.perf_counter() - t0:.2f}s", flush=True)

    # 1. Update beatmaps.parquet (replace or insert beatmap_set_id column right after beatmap_id)
    cols = {}
    for name in btbl.column_names:
        if name == "beatmap_set_id":
            continue
        cols[name] = btbl[name]
        if name == "beatmap_id":
            cols["beatmap_set_id"] = pa.array(set_ids_arr, type=pa.int32())

    new_btbl = pa.table(cols)
    pq.write_table(new_btbl, beatmaps_pq, compression="zstd")
    print("Updated extracted/beatmaps.parquet with beatmap_set_id.", flush=True)

    # 2. Update osufinder.duckdb via scratch copy to avoid OneDrive lock issues
    final_db = os.path.join(db_dir, "osufinder.duckdb")
    scratch_db = r"C:\Users\Yuna\.gemini\antigravity\brain\a93451f3-7443-454e-b14c-8b848b022fbd\scratch\osufinder_upd.duckdb"
    if os.path.exists(final_db):
        shutil.copy2(final_db, scratch_db)
        con = duckdb.connect(scratch_db)
        bpq_posix = beatmaps_pq.replace("\\", "/")
        con.execute("DROP TABLE IF EXISTS beatmaps;")
        con.execute(f"CREATE TABLE beatmaps AS SELECT * FROM read_parquet('{bpq_posix}') ORDER BY beatmap_id;")
        con.execute("CREATE UNIQUE INDEX idx_beatmaps_pk ON beatmaps(beatmap_id);")
        con.execute("CHECKPOINT;")
        con.close()
        shutil.move(scratch_db, final_db)
        print("Updated data/db/osufinder.duckdb beatmaps table.", flush=True)

    # 3. Write OSUFMETA v2 beatmaps_meta.bin with beatmap_set_id
    b_ids = new_btbl["beatmap_id"].to_numpy()
    b_sids = new_btbl["beatmap_set_id"].to_numpy()
    b_fn = new_btbl["file_name"].to_pylist()
    b_ar_str = new_btbl["artist"].to_pylist()
    b_ti_str = new_btbl["title"].to_pylist()
    b_cr_str = new_btbl["creator"].to_pylist()
    b_ve_str = new_btbl["version"].to_pylist()
    b_cir = new_btbl["circle_count"].to_numpy()
    b_sli = new_btbl["slider_count"].to_numpy()
    b_spi = new_btbl["spinner_count"].to_numpy()
    b_tot = new_btbl["total_objects"].to_numpy()
    b_cs = new_btbl["base_cs"].to_numpy()
    b_ar = new_btbl["base_ar"].to_numpy()
    b_od = new_btbl["base_od"].to_numpy()
    b_hp = new_btbl["base_hp"].to_numpy()
    b_bpm = new_btbl["base_bpm"].to_numpy()
    b_len = new_btbl["base_length_s"].to_numpy()
    b_drn = new_btbl["base_drain_s"].to_numpy()

    meta_bin_path = os.path.join(db_dir, "beatmaps_meta.bin")
    with open(meta_bin_path, "wb") as f:
        f.write(b"OSUFMETA")
        f.write(struct.pack("<II", 2, n_maps))
        for i in range(n_maps):
            f.write(struct.pack(
                "<iiiiii7f",
                int(b_ids[i]), int(b_sids[i]), int(b_cir[i]), int(b_sli[i]), int(b_spi[i]), int(b_tot[i]),
                float(b_cs[i]), float(b_ar[i]), float(b_od[i]), float(b_hp[i]),
                float(b_bpm[i]), float(b_len[i]), float(b_drn[i]),
            ))
            for s in (b_fn[i], b_ar_str[i], b_ti_str[i], b_cr_str[i], b_ve_str[i]):
                enc = (s or "").encode("utf-8")
                f.write(struct.pack("<H", len(enc)))
                f.write(enc)

    print(f"Wrote OSUFMETA v2 beatmaps_meta.bin ({os.path.getsize(meta_bin_path) / (1024*1024):.2f} MB) in {time.perf_counter() - t0:.2f}s total.", flush=True)


if __name__ == "__main__":
    main()
