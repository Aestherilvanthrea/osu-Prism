import json
import os
import shutil
import time
import duckdb
import numpy as np
import pyarrow as pa
import pyarrow.parquet as pq


def main():
    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    base_dir = os.path.join(repo_root, "data")
    hiscore_parquet = os.path.join(base_dir, "hiscore_updates.parquet").replace("\\", "/")
    extracted_dir = os.path.join(base_dir, "extracted")
    beatmaps_parquet = os.path.join(extracted_dir, "beatmaps.parquet").replace("\\", "/")
    variants_parquet = os.path.join(extracted_dir, "beatmap_variants.parquet").replace("\\", "/")

    # Clean up any leftover temp spill directories
    scratch_dir = r"C:\Users\Yuna\.gemini\antigravity\brain\a93451f3-7443-454e-b14c-8b848b022fbd\scratch"
    for stale in ["osufinder_etl.duckdb", "osufinder_etl.duckdb.wal", "duckdb_tmp"]:
        p = os.path.join(scratch_dir, stale)
        if os.path.isdir(p):
            shutil.rmtree(p, ignore_errors=True)
        elif os.path.exists(p):
            try:
                os.remove(p)
            except OSError:
                pass

    t_start = time.perf_counter()
    con = duckdb.connect(":memory:")
    con.execute("SET threads=16;")
    con.execute("SET preserve_insertion_order=false;")

    metrics = {"architecture": "8-shard zero-spill in-memory hash partitioning"}

    # 1. Load local mechanical variants (627,696 rows = ~18 MB in RAM)
    t0 = time.perf_counter()
    con.execute(f"""
        CREATE TABLE local_variants AS
        SELECT
            CAST(ROW_NUMBER() OVER (ORDER BY v.BeatmapId, v.MechModsMask) - 1 AS INTEGER) AS variant_idx,
            v.BeatmapId AS beatmap_id,
            v.MechModsMask AS mech_mods_mask,
            v.StarsBase AS stars_base,
            v.BpmMain AS bpm_main,
            HASH(LOWER(TRIM(b.artist)), LOWER(TRIM(b.title))) AS song_hash
        FROM read_parquet('{variants_parquet}') v
        JOIN read_parquet('{beatmaps_parquet}') b
          ON b.beatmap_id = v.BeatmapId;
    """)
    n_variants = con.execute("SELECT COUNT(*) FROM local_variants").fetchone()[0]
    raw_total = con.execute(f"SELECT COUNT(*) FROM read_parquet('{hiscore_parquet}')").fetchone()[0]
    metrics["load_variants_sec"] = round(time.perf_counter() - t0, 3)
    metrics["raw_parquet_rows"] = raw_total
    print(f"[1/4] Loaded {n_variants:,} local variants in {metrics['load_variants_sec']:.2f}s (raw scores: {raw_total:,})", flush=True)

    # 2. Zero-spill 8-shard user-partitioned in-memory deduplication + community stats + top-40 user plays!
    #    Because user_id % 8 partitions users disjointly, both deduplication (user_id, variant_idx, vis_mods_mask)
    #    and per-user top-40 ranking are 100% exact per shard while using <1.2 GB RAM with ZERO SSD spill!
    t0 = time.perf_counter()
    num_shards = 8

    cnt_total = np.zeros(n_variants, dtype=np.int32)
    cnt_base = np.zeros(n_variants, dtype=np.int32)
    cnt_hd = np.zeros(n_variants, dtype=np.int32)
    cnt_fl = np.zeros(n_variants, dtype=np.int32)
    cnt_hdfl = np.zeros(n_variants, dtype=np.int32)

    sum_total = np.zeros(n_variants, dtype=np.float64)
    sum_base = np.zeros(n_variants, dtype=np.float64)
    sum_hd = np.zeros(n_variants, dtype=np.float64)
    sum_fl = np.zeros(n_variants, dtype=np.float64)
    sum_hdfl = np.zeros(n_variants, dtype=np.float64)

    con.execute("""
        CREATE TABLE user_top_plays (
            user_id BIGINT,
            variant_idx INTEGER,
            beatmap_id INTEGER,
            song_hash UBIGINT,
            play_weight FLOAT
        );
    """)
    total_dedup_rows = 0
    total_unique_users = 0

    for shard in range(num_shards):
        ts = time.perf_counter()
        con.execute(f"""
            CREATE OR REPLACE TEMP TABLE shard_dedup AS
            SELECT
                CAST(h.user AS BIGINT) AS user_id,
                lv.variant_idx,
                CAST(h.mods & 1032 AS SMALLINT) AS vis_mods_mask,
                ARG_MAX(CAST(h.pp AS FLOAT), h.update_time) AS pp
            FROM read_parquet('{hiscore_parquet}') h
            JOIN local_variants lv
              ON lv.beatmap_id = CAST(h.beatmap_id AS INTEGER)
             AND lv.mech_mods_mask = (
                 (CAST(h.mods AS INTEGER) & 18) |
                 CASE
                     WHEN (h.mods & 576) != 0 THEN 64
                     WHEN (h.mods & 256) != 0 THEN 256
                     ELSE 0
                 END
             )
            WHERE h.mode = 0
              AND (h.user & 7) = {shard}
              AND h.pp IS NOT NULL AND h.pp > 0 AND h.pp < 3000
              AND (h.mods & 10372) = 0
              AND NOT ((h.mods & 2) != 0 AND (h.mods & 16) != 0)
              AND NOT ((h.mods & 576) != 0 AND (h.mods & 256) != 0)
            GROUP BY CAST(h.user AS BIGINT), lv.variant_idx, CAST(h.mods & 1032 AS SMALLINT);
        """)

        s_rows, s_users = con.execute("SELECT COUNT(*), COUNT(DISTINCT user_id) FROM shard_dedup").fetchone()
        total_dedup_rows += s_rows
        total_unique_users += s_users

        # Aggregate variant stats for this shard
        agg = con.execute("""
            SELECT
                variant_idx,
                CAST(COUNT(*) AS INTEGER) AS c_tot,
                CAST(SUM(CASE WHEN vis_mods_mask = 0 THEN 1 ELSE 0 END) AS INTEGER) AS c_base,
                CAST(SUM(CASE WHEN vis_mods_mask = 8 THEN 1 ELSE 0 END) AS INTEGER) AS c_hd,
                CAST(SUM(CASE WHEN vis_mods_mask = 1024 THEN 1 ELSE 0 END) AS INTEGER) AS c_fl,
                CAST(SUM(CASE WHEN vis_mods_mask = 1032 THEN 1 ELSE 0 END) AS INTEGER) AS c_hdfl,
                SUM(CAST(pp AS DOUBLE)) AS s_tot,
                COALESCE(SUM(CASE WHEN vis_mods_mask = 0 THEN CAST(pp AS DOUBLE) END), 0.0) AS s_base,
                COALESCE(SUM(CASE WHEN vis_mods_mask = 8 THEN CAST(pp AS DOUBLE) END), 0.0) AS s_hd,
                COALESCE(SUM(CASE WHEN vis_mods_mask = 1024 THEN CAST(pp AS DOUBLE) END), 0.0) AS s_fl,
                COALESCE(SUM(CASE WHEN vis_mods_mask = 1032 THEN CAST(pp AS DOUBLE) END), 0.0) AS s_hdfl
            FROM shard_dedup
            GROUP BY variant_idx;
        """).fetchnumpy()

        idx = agg["variant_idx"]
        cnt_total[idx] += agg["c_tot"]
        cnt_base[idx] += agg["c_base"]
        cnt_hd[idx] += agg["c_hd"]
        cnt_fl[idx] += agg["c_fl"]
        cnt_hdfl[idx] += agg["c_hdfl"]
        sum_total[idx] += agg["s_tot"]
        sum_base[idx] += agg["s_base"]
        sum_hd[idx] += agg["s_hd"]
        sum_fl[idx] += agg["s_fl"]
        sum_hdfl[idx] += agg["s_hdfl"]

        # Extract top-40 personal plays for active users (>= 10 mechanical variants played) directly into in-memory table
        con.execute("""
            INSERT INTO user_top_plays
            WITH user_mech AS (
                SELECT user_id, variant_idx, MAX(pp) AS best_pp
                FROM shard_dedup
                GROUP BY user_id, variant_idx
            ),
            active_users AS (
                SELECT user_id FROM user_mech GROUP BY user_id HAVING COUNT(*) >= 10
            ),
            ranked AS (
                SELECT
                    um.user_id,
                    um.variant_idx,
                    ROW_NUMBER() OVER (PARTITION BY um.user_id ORDER BY um.best_pp DESC) AS rn
                FROM user_mech um
                SEMI JOIN active_users au ON au.user_id = um.user_id
            )
            SELECT
                r.user_id,
                r.variant_idx,
                lv.beatmap_id,
                lv.song_hash,
                CAST(1.0 / SQRT(CAST(r.rn AS DOUBLE)) AS FLOAT) AS play_weight
            FROM ranked r
            JOIN local_variants lv ON lv.variant_idx = r.variant_idx
            WHERE r.rn <= 40;
        """)

        con.execute("DROP TABLE shard_dedup;")
        print(f"      Shard {shard + 1}/{num_shards}: {s_rows:,} canonical plays ({s_users:,} users) in {time.perf_counter() - ts:.2f}s", flush=True)

    covered_variants = int(np.count_nonzero(cnt_total > 0))
    metrics["dedup_etl_sec"] = round(time.perf_counter() - t0, 3)
    metrics["dedup_rows"] = total_dedup_rows
    metrics["unique_users"] = total_unique_users
    metrics["covered_variants"] = covered_variants
    print(
        f"[2/4] Zero-spill deduplicated {raw_total:,} -> {total_dedup_rows:,} canonical plays "
        f"({total_unique_users:,} users across {covered_variants:,} variants) in {metrics['dedup_etl_sec']:.2f}s "
        f"({raw_total / max(0.01, metrics['dedup_etl_sec']) / 1e6:.2f}M rows/s)",
        flush=True,
    )

    # 3. Write variant_community_stats.parquet (627,696 rows aligned 1-to-1 with beatmap_variants.parquet)
    t0 = time.perf_counter()
    lv_meta = con.execute("SELECT variant_idx, beatmap_id, mech_mods_mask FROM local_variants ORDER BY variant_idx").fetchnumpy()

    def safe_avg(s, c):
        out = np.zeros_like(s, dtype=np.float32)
        m = c > 0
        out[m] = (s[m] / c[m]).astype(np.float32)
        return out

    comm_table = pa.table({
        "variant_idx": pa.array(lv_meta["variant_idx"].astype(np.int32)),
        "beatmap_id": pa.array(lv_meta["beatmap_id"].astype(np.int32)),
        "mech_mods_mask": pa.array(lv_meta["mech_mods_mask"].astype(np.int32)),
        "play_count_total": pa.array(cnt_total),
        "play_count_base": pa.array(cnt_base),
        "play_count_hd": pa.array(cnt_hd),
        "play_count_fl": pa.array(cnt_fl),
        "play_count_hdfl": pa.array(cnt_hdfl),
        "avg_pp_total": pa.array(safe_avg(sum_total, cnt_total)),
        "avg_pp_base": pa.array(safe_avg(sum_base, cnt_base)),
        "avg_pp_hd": pa.array(safe_avg(sum_hd, cnt_hd)),
        "avg_pp_fl": pa.array(safe_avg(sum_fl, cnt_fl)),
        "avg_pp_hdfl": pa.array(safe_avg(sum_hdfl, cnt_hdfl)),
    })
    comm_parquet = os.path.join(extracted_dir, "variant_community_stats.parquet")
    pq.write_table(comm_table, comm_parquet, compression="zstd", compression_level=6)
    metrics["community_agg_sec"] = round(time.perf_counter() - t0, 3)
    print(f"[3/4] Wrote variant_community_stats.parquet ({n_variants:,} rows) in {metrics['community_agg_sec']:.2f}s", flush=True)

    # 4. Mine popularity-debiased cross-song PMI + Cosine co-play positive pairs in memory!
    t0 = time.perf_counter()
    n_active_users, n_top_plays = con.execute(
        "SELECT COUNT(DISTINCT user_id), COUNT(*) FROM user_top_plays"
    ).fetchone()
    print(f"      Active specialized users (>=10 plays): {n_active_users:,} ({n_top_plays:,} top-40 plays)", flush=True)

    con.execute("""
        CREATE TABLE variant_marginals AS
        SELECT
            variant_idx,
            COUNT(*) AS user_freq,
            SUM(play_weight * play_weight) AS weight_sq_sum
        FROM user_top_plays
        GROUP BY variant_idx
        HAVING COUNT(*) >= 3;
    """)

    coplay_parquet = os.path.join(extracted_dir, "coplay_pairs.parquet").replace("\\", "/")
    con.execute(f"""
        COPY (
            WITH raw_pairs AS (
                SELECT
                    a.variant_idx AS idx_a,
                    b.variant_idx AS idx_b,
                    COUNT(*) AS co_users,
                    SUM(a.play_weight * b.play_weight) AS co_weight
                FROM user_top_plays a
                JOIN user_top_plays b
                  ON a.user_id = b.user_id
                 AND a.variant_idx < b.variant_idx
                 AND a.beatmap_id != b.beatmap_id
                 AND a.song_hash != b.song_hash
                SEMI JOIN variant_marginals ma ON ma.variant_idx = a.variant_idx
                SEMI JOIN variant_marginals mb ON mb.variant_idx = b.variant_idx
                GROUP BY a.variant_idx, b.variant_idx
                HAVING COUNT(*) >= 3
            ),
            scored_pairs AS (
                SELECT
                    p.idx_a,
                    p.idx_b,
                    CAST(p.co_users AS INTEGER) AS co_users,
                    CAST(
                        (p.co_weight / SQRT((ma.weight_sq_sum + 5.0) * (mb.weight_sq_sum + 5.0)))
                        * LN(1.0 + (CAST(p.co_users AS DOUBLE) * {max(1, n_active_users)}) / (CAST(ma.user_freq AS DOUBLE) * CAST(mb.user_freq AS DOUBLE)))
                    AS FLOAT) AS affinity
                FROM raw_pairs p
                JOIN variant_marginals ma ON ma.variant_idx = p.idx_a
                JOIN variant_marginals mb ON mb.variant_idx = p.idx_b
            ),
            bidirectional_top AS (
                SELECT idx_a, idx_b, co_users, affinity,
                       ROW_NUMBER() OVER (PARTITION BY idx_a ORDER BY affinity DESC) AS rn_a,
                       ROW_NUMBER() OVER (PARTITION BY idx_b ORDER BY affinity DESC) AS rn_b
                FROM scored_pairs
                WHERE affinity > 0.01
            )
            SELECT
                idx_a,
                idx_b,
                co_users,
                affinity
            FROM bidirectional_top
            WHERE rn_a <= 25 OR rn_b <= 25
            ORDER BY affinity DESC
        ) TO '{coplay_parquet}' (FORMAT PARQUET, COMPRESSION ZSTD);
    """)

    n_pairs, distinct_pair_nodes = con.execute(f"""
        SELECT
            COUNT(*),
            (SELECT COUNT(DISTINCT v) FROM (
                SELECT idx_a AS v FROM read_parquet('{coplay_parquet}')
                UNION
                SELECT idx_b AS v FROM read_parquet('{coplay_parquet}')
            ))
        FROM read_parquet('{coplay_parquet}')
    """).fetchone()

    metrics["coplay_mining_sec"] = round(time.perf_counter() - t0, 3)
    metrics["active_users"] = n_active_users
    metrics["top_plays_used"] = n_top_plays
    metrics["coplay_pairs"] = n_pairs
    metrics["coplay_unique_variants"] = distinct_pair_nodes
    metrics["total_stage2_sec"] = round(time.perf_counter() - t_start, 3)

    print(
        f"[4/4] Mined {n_pairs:,} popularity-debiased cross-song PMI co-play pairs "
        f"(covering {distinct_pair_nodes:,} variants) in {metrics['coplay_mining_sec']:.2f}s",
        flush=True,
    )

    sample_rows = con.execute(f"""
        SELECT
            p.co_users,
            ROUND(p.affinity, 4) AS aff,
            ba.beatmap_id, la.mech_mods_mask, ba.artist || ' - ' || ba.title || ' [' || ba.version || ']' AS map_a, ROUND(la.stars_base, 2) AS sr_a,
            bb.beatmap_id, lb.mech_mods_mask, bb.artist || ' - ' || bb.title || ' [' || bb.version || ']' AS map_b, ROUND(lb.stars_base, 2) AS sr_b
        FROM read_parquet('{coplay_parquet}') p
        JOIN local_variants la ON la.variant_idx = p.idx_a
        JOIN local_variants lb ON lb.variant_idx = p.idx_b
        JOIN read_parquet('{beatmaps_parquet}') ba ON ba.beatmap_id = la.beatmap_id
        JOIN read_parquet('{beatmaps_parquet}') bb ON bb.beatmap_id = lb.beatmap_id
        ORDER BY p.affinity DESC
        LIMIT 8;
    """).fetchall()

    print("\nTop 8 Cross-Song Co-Play Affinity Pairs Sanity Check:")
    for r in sample_rows:
        print(f"  aff={r[1]:.4f} (co={r[0]:3d}) | ({r[2]}, mod={r[3]}, {r[5]}*) {r[4][:40]}  <-->  ({r[6]}, mod={r[7]}, {r[9]}*) {r[8][:40]}")

    con.close()

    metrics_path = os.path.join(extracted_dir, "stage2_etl_metrics.json")
    with open(metrics_path, "w", encoding="utf-8") as f:
        json.dump(metrics, f, indent=2)
    print(f"\nStage 2 ETL completed in {metrics['total_stage2_sec']:.2f}s -> saved {metrics_path}", flush=True)


if __name__ == "__main__":
    main()
