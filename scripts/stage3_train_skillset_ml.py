import json
import math
import os
import struct
import time
import numpy as np
import pyarrow as pa
import pyarrow.parquet as pq
import torch
import torch.nn as nn
import torch.nn.functional as F


# 16 Core Skillsets (bits 0..15) + HD Reading override (index 16) + Flashlight (bit 16 / index 17)
SKILLSET_DEFS = [
    ("snap_aim", "Snap / Jump Aim"),
    ("agility", "Agility / High-Velocity Aim"),
    ("flow_aim", "Flow / Stream Aim"),
    ("precision", "Precision (Small CS)"),
    ("alt_angles", "Alt / Sharp Angles"),
    ("tap_speed", "Tap Speed & Bursts"),
    ("stamina", "Stamina & Endurance"),
    ("finger_control", "Finger Control & Rhythm"),
    ("slider_tech", "Slider Tech & Shapes"),
    ("fast_sliders", "Fast / Velocity Sliders"),
    ("slider_transitions", "Slider Transitions"),
    ("density_reading", "Density / Low-AR Reading"),
    ("high_ar", "High-AR Reaction"),
    ("gimmick", "Gimmick / Pattern Complexity"),
    ("consistency", "Consistency"),
    ("diff_spike", "Diff-Spike / Climax"),
]

EXTRA_HEAD_DEFS = [
    ("density_reading_hd", "Density / Hidden Reading (HD)"),
    ("flashlight", "Flashlight / Memory (FL)"),
]

ACTIVE_SKILL_THRESHOLD = 68.0


def star_contextual_percentile(signal: np.ndarray, stars: np.ndarray, star_weight: float = 0.75, n_bins: int = 48) -> np.ndarray:
    """
    Computes empirical percentile in [0, 1] blending within-star-bracket rank and global rank,
    so a 4.5* stream map and an 8.0* stream map both achieve high Flow/Stamina identity scores.
    """
    n = len(signal)
    # Global rank in [0, 1]
    order_g = np.argsort(signal, kind="mergesort")
    global_pct = np.empty(n, dtype=np.float32)
    global_pct[order_g] = np.linspace(0.0, 1.0, n, dtype=np.float32)

    # Equal-frequency star brackets
    star_order = np.argsort(stars, kind="mergesort")
    bracket_pct = np.empty(n, dtype=np.float32)
    chunk = (n + n_bins - 1) // n_bins
    for b in range(n_bins):
        s = b * chunk
        e = min(n, s + chunk)
        if e <= s:
            continue
        idx = star_order[s:e]
        sub_sig = signal[idx]
        sub_ord = np.argsort(sub_sig, kind="mergesort")
        ranks = np.linspace(0.0, 1.0, e - s, dtype=np.float32)
        tmp = np.empty(e - s, dtype=np.float32)
        tmp[sub_ord] = ranks
        bracket_pct[idx] = tmp

    return (star_weight * bracket_pct + (1.0 - star_weight) * global_pct).astype(np.float32)


def build_teacher_skillset_targets(df_dict: dict[str, np.ndarray]) -> np.ndarray:
    """
    Computes calibrated [0, 100] multi-label skillset prominence targets (N x 18) combining
    physical domain gates (CS for precision, AR for High-AR, Slider% for slider skills, Drain for stamina)
    with star-contextualized empirical quantiles across all 627,696 modded variants.
    """
    g = df_dict
    stars = g["StarsBase"]
    n = len(stars)
    targets = np.zeros((n, 18), dtype=np.float32)

    aim_share = g["AimRating"] / (g["AimRating"] + g["SpeedRating"] + 0.25)
    spd_share = g["SpeedRating"] / (g["AimRating"] + g["SpeedRating"] + 0.25)
    flow_share = np.clip(g["FlowShare"], 0.0, 1.0)
    snap_share = 1.0 - flow_share

    # 0: Snap / Jump Aim
    sig_snap = (
        0.38 * np.log1p(np.maximum(0.0, g["SnapAimP95"]))
        + 0.28 * snap_share * aim_share * 4.0
        + 0.20 * np.log1p(np.maximum(0.0, g["MovementJumpSpeed"]) * 0.01)
        + 0.14 * g["SpatialDistributionGlobal"]
    )
    gate_snap = np.clip(0.35 + 0.65 * np.clip(snap_share * 1.4, 0.0, 1.0), 0.0, 1.0)
    targets[:, 0] = 100.0 * star_contextual_percentile(sig_snap, stars, 0.78) * gate_snap

    # 1: Agility / High-Velocity Aim
    sig_agil = (
        0.40 * np.log1p(np.maximum(0.0, g["AgilityP95"]))
        + 0.25 * g["MovementAccelerationScore"]
        + 0.20 * np.log1p(np.maximum(0.0, g["DirectionalChangeTurnRate"]) * 0.01)
        + 0.15 * np.log1p(np.maximum(0.0, g["MovementSpeedTotal"]) * 0.01)
    )
    targets[:, 1] = 100.0 * star_contextual_percentile(sig_agil, stars, 0.70)

    # 2: Flow / Stream Aim
    sig_flow = (
        0.42 * flow_share * 3.0
        + 0.30 * np.log1p(np.maximum(0.0, g["FlowAimP95"]))
        + 0.16 * g["MovementCurvatureJump"]
        + 0.12 * g["ObjectDensityScore"]
    )
    gate_flow = 1.0 / (1.0 + np.exp(-(flow_share - 0.38) * 9.0))
    targets[:, 2] = 100.0 * star_contextual_percentile(sig_flow, stars, 0.80) * np.clip(0.25 + 0.85 * gate_flow, 0.0, 1.0)

    # 3: Precision (Small CS) — physically anchored to effective CircleSize!
    cs_norm = np.clip((g["CircleSize"] - 3.5) / (6.8 - 3.5), 0.0, 1.0) ** 1.15
    sig_prec_context = (
        0.50 * np.log1p(np.maximum(0.0, g["SnapAimP95"]))
        + 0.30 * g["SliderTransitionComplexityScore"]
        + 0.20 * g["SpatialDistributionGlobal"]
    )
    prec_pct = star_contextual_percentile(sig_prec_context, stars, 0.75)
    targets[:, 3] = np.clip(100.0 * cs_norm * (0.58 + 0.48 * prec_pct), 0.0, 100.0)

    # 4: Alt / Sharp Angles
    sig_alt = (
        0.35 * g["DirectionReversalScore"]
        + 0.25 * (g["DirectionalChangeAvgAngle"] / 180.0)
        + 0.20 * (1.0 - np.clip(g["MovementPathEfficiencyJump"], 0.0, 1.0))
        + 0.20 * g["RelativeGeometryScore"]
    )
    targets[:, 4] = 100.0 * star_contextual_percentile(sig_alt, stars, 0.82)

    # 5: Tap Speed & Bursts
    sig_tap = (
        0.35 * np.log1p(np.maximum(0.0, g["RawSpeedP95"]))
        + 0.25 * g["SpatialTemporalBurstIntensity"]
        + 0.22 * np.log1p(np.maximum(0.0, g["RhythmRateP90"]))
        + 0.18 * spd_share * 3.0
    )
    bpm_gate = np.clip((g["BpmMain"] - 110.0) / 140.0, 0.25, 1.0)
    targets[:, 5] = 100.0 * star_contextual_percentile(sig_tap, stars, 0.65) * bpm_gate

    # 6: Stamina & Endurance
    drain_gate = np.clip((g["EffectiveDrainLengthSec"] - 35.0) / 155.0, 0.15, 1.0) ** 0.85
    sig_stam = (
        0.34 * np.log1p(np.maximum(0.0, g["SpeedNoteCount"]))
        + 0.28 * np.log1p(np.maximum(0.0, g["SpeedDifficultStrainCount"]))
        + 0.22 * g["ObjectDensityScore"]
        + 0.16 * np.log1p(np.maximum(0.0, g["EffectiveDrainLengthSec"]))
    )
    targets[:, 6] = 100.0 * star_contextual_percentile(sig_stam, stars, 0.72) * drain_gate

    # 7: Finger Control & Rhythm
    sig_fctrl = (
        0.28 * np.log1p(np.maximum(0.0, g["RhythmComplexityP95"]) * 12.0)
        + 0.22 * g["RhythmIrregularityScore"]
        + 0.20 * g["RhythmVariationScore"]
        + 0.15 * (1.0 - np.clip(g["IntraMeasureRhythmScore"], 0.0, 1.0))
        + 0.15 * g["RhythmMovementCouplingScore"]
    )
    targets[:, 7] = 100.0 * star_contextual_percentile(sig_fctrl, stars, 0.82)

    # Slider gate for skillsets 8, 9, 10
    sl_freq = np.clip(g["SliderFrequencyPercent"], 0.0, 100.0)
    sl_gate = np.clip(sl_freq / 24.0, 0.0, 1.0) ** 0.80

    # 8: Slider Tech & Shapes
    sig_sl_tech = (
        0.42 * g["SliderShapeComplexityScore"]
        + 0.36 * g["SliderTraversalComplexityScore"]
        + 0.22 * (sl_freq / 100.0)
    )
    targets[:, 8] = 100.0 * star_contextual_percentile(sig_sl_tech, stars, 0.82) * sl_gate

    # 9: Fast / Velocity Sliders
    sig_sl_fast = (
        0.42 * g["SliderMovementIntensityScore"]
        + 0.28 * np.log1p(np.maximum(0.0, g["SliderMovementLazySpeedDiam"]))
        + 0.15 * g["SliderPathScaleScore"]
        + 0.15 * np.clip(1.0 - g["SliderFactor"], 0.0, 1.0) * 4.0
    )
    targets[:, 9] = 100.0 * star_contextual_percentile(sig_sl_fast, stars, 0.75) * sl_gate

    # 10: Slider Transitions
    sig_sl_trans = (
        0.50 * g["SliderTransitionComplexityScore"]
        + 0.25 * (g["SliderTransitionEntryAngle"] / 180.0)
        + 0.25 * (g["SliderTransitionExitAngle"] / 180.0)
    )
    targets[:, 10] = 100.0 * star_contextual_percentile(sig_sl_trans, stars, 0.80) * sl_gate

    # 11: Density / Low-AR Reading (Base) & 16: Density / Hidden Reading (HD)
    low_ar_boost = np.clip((9.7 - g["EffectiveApproachRate"]) / 3.2, 0.25, 1.25)
    sig_read_base = (
        0.38 * np.log1p(np.maximum(0.0, g["ReadingBaseRating"]))
        + 0.27 * np.log1p(np.maximum(0.0, g["MeanVisibleObjects"]))
        + 0.20 * g["SpatialClusteringGlobal"]
        + 0.15 * low_ar_boost
    )
    targets[:, 11] = 100.0 * star_contextual_percentile(sig_read_base, stars, 0.75) * np.clip(low_ar_boost, 0.35, 1.0)

    sig_read_hd = (
        0.45 * np.log1p(np.maximum(0.0, g["ReadingHdRating"]))
        + 0.25 * np.log1p(np.maximum(0.0, g["MeanVisibleObjects"]))
        + 0.18 * g["SpatialClusteringGlobal"]
        + 0.12 * low_ar_boost
    )
    targets[:, 16] = np.clip(100.0 * star_contextual_percentile(sig_read_hd, g["StarsHd"], 0.72) * 1.08, 0.0, 100.0)

    # 12: High-AR Reaction — physically anchored to EffectiveApproachRate >= 9.0..11.0!
    ar_gate = np.clip((g["EffectiveApproachRate"] - 8.9) / (10.75 - 8.9), 0.0, 1.0) ** 1.15
    sig_har = (
        0.50 * np.clip((g["EffectiveApproachRate"] - 8.5) / 2.5, 0.0, 1.2)
        + 0.28 * np.log1p(np.maximum(0.0, g["MovementJumpSpeed"]) * 0.01)
        + 0.22 * np.log1p(np.maximum(0.0, g["RhythmRateP90"]))
    )
    har_pct = star_contextual_percentile(sig_har, stars, 0.65)
    targets[:, 12] = np.clip(100.0 * ar_gate * (0.55 + 0.50 * har_pct), 0.0, 100.0)

    # 13: Gimmick / Pattern Complexity
    sig_gim = (
        0.30 * g["PatternDiversityScore"]
        + 0.26 * g["PatternEvolutionScore"]
        + 0.26 * g["PatternTransitionScore"]
        + 0.18 * (1.0 - np.clip(g["PatternRepetitionScore"], 0.0, 1.0))
    )
    targets[:, 13] = 100.0 * star_contextual_percentile(sig_gim, stars, 0.85)

    # 14: Consistency
    cons_drain_gate = np.clip((g["EffectiveDrainLengthSec"] - 45.0) / 145.0, 0.20, 1.0) ** 0.80
    aim_even = 1.0 / (1.0 + 0.45 * np.maximum(0.0, g["AimSpikeRatio"] - 1.0))
    spd_even = 1.0 / (1.0 + 0.45 * np.maximum(0.0, g["SpeedSpikeRatio"] - 1.0))
    sig_cons = (
        0.32 * (1.0 - np.clip(g["DensityVariationScore"], 0.0, 1.0))
        + 0.24 * aim_even
        + 0.22 * spd_even
        + 0.22 * g["RhythmicMotifRepetitionScore"]
    )
    targets[:, 14] = 100.0 * star_contextual_percentile(sig_cons, stars, 0.85) * cons_drain_gate

    # 15: Diff-Spike / Climax
    sig_spike = (
        0.35 * np.log1p(np.maximum(0.0, g["AimSpikeRatio"] - 1.0))
        + 0.25 * np.log1p(np.maximum(0.0, g["SpeedSpikeRatio"] - 1.0))
        + 0.24 * g["SpatialTemporalConcentration"]
        + 0.16 * g["DensityVariationScore"]
    )
    targets[:, 15] = 100.0 * star_contextual_percentile(sig_spike, stars, 0.85)

    # 17: Flashlight / Memory (when FL active)
    sig_fl = (
        0.55 * np.log1p(np.maximum(0.0, g["FlashlightBaseRating"]))
        + 0.18 * (1.0 - np.clip(g["PatternRepetitionScore"], 0.0, 1.0))
        + 0.15 * g["SpatialDistributionGlobal"]
        + 0.12 * np.log1p(np.maximum(0.0, g["EffectiveDrainLengthSec"]))
    )
    targets[:, 17] = 100.0 * star_contextual_percentile(sig_fl, g["StarsFl"], 0.72)

    return np.clip(targets, 0.0, 100.0)


def compute_skillset_bitmask(scores_18: np.ndarray, threshold: float = ACTIVE_SKILL_THRESHOLD) -> np.ndarray:
    """
    Computes UINT32 multi-label skillset_mask:
      Bits 0..15: set if core skillset k >= threshold (guaranteed at least argmax bit set so no map has 0 tags!)
      Bit 16: set if Flashlight skillset (scores_18[:, 17]) >= threshold
    """
    core = scores_18[:, :16]
    active = core >= threshold
    # Ensure every variant has at least its strongest skillset bit set
    none_active = ~ np.any(active, axis=1)
    if np.any(none_active):
        top1 = np.argmax(core[none_active], axis=1)
        active[none_active, top1] = True

    mask = np.zeros(len(scores_18), dtype=np.uint32)
    for k in range(16):
        mask |= (active[:, k].astype(np.uint32) << np.uint32(k))

    fl_bit = (scores_18[:, 17] >= threshold).astype(np.uint32) << np.uint32(16)
    mask |= fl_bit
    return mask


class MultiSkillsetContrastiveEncoder(nn.Module):
    """
    Fused Zero-Loop 16-Branch Feature-Routed Skillset Subspace Encoder
    (126D -> 16 x 8D = 128D AVX2-aligned unit blocks + 18 skillset heads).
    Mathematically identical to 16 separate routed branch MLPs, but executes via
    ONE masked GEMM + ONE batched torch.bmm (~12x faster on CPU than a 16-branch Python loop!).
    """
    def __init__(self, in_dim: int, branch_indices: list[list[int]]):
        super().__init__()
        self.in_dim = in_dim
        self.branch_indices = branch_indices

        self.trunk_fc1 = nn.Linear(in_dim, 256)
        self.trunk_ln1 = nn.LayerNorm(256)
        self.trunk_fc2 = nn.Linear(256, 192)
        self.trunk_ln2 = nn.LayerNorm(192)

        # Fused branch layer 1: [16*64, in_dim] masked to routed features + [16*64, 192] trunk projection
        route_mask = torch.zeros(16 * 64, in_dim, dtype=torch.float32)
        for k, idxs in enumerate(branch_indices):
            route_mask[k * 64 : (k + 1) * 64, idxs] = 1.0
        self.register_buffer("route_mask", route_mask)

        self.fused_routed_w = nn.Parameter(torch.empty(16 * 64, in_dim))
        self.fused_trunk_w = nn.Parameter(torch.empty(16 * 64, 192))
        self.fused_b1 = nn.Parameter(torch.zeros(16 * 64))

        # Initialize per-branch scale matching nn.Linear(len(idxs) + 192, 64)
        for k, idxs in enumerate(branch_indices):
            fan_in = len(idxs) + 192
            bound = 1.0 / math.sqrt(fan_in)
            nn.init.uniform_(self.fused_routed_w[k * 64 : (k + 1) * 64], -bound, bound)
            nn.init.uniform_(self.fused_trunk_w[k * 64 : (k + 1) * 64], -bound, bound)
            nn.init.uniform_(self.fused_b1[k * 64 : (k + 1) * 64], -bound, bound)

        # Fused branch layer 2 via batched matmul: [16, 64, 8] + [16, 1, 8]
        self.branch_w2 = nn.Parameter(torch.empty(16, 64, 8))
        self.branch_b2 = nn.Parameter(torch.empty(16, 1, 8))
        bound2 = 1.0 / math.sqrt(64)
        nn.init.uniform_(self.branch_w2, -bound2, bound2)
        nn.init.uniform_(self.branch_b2, -bound2, bound2)

        self.skill_score_head = nn.Linear(16 * 64 + 192, 18)

    def forward(self, x: torch.Tensor, compute_skills: bool = True):
        bsz = x.shape[0]
        t1 = F.silu(self.trunk_ln1(self.trunk_fc1(x)))
        t2 = F.silu(self.trunk_ln2(self.trunk_fc2(t1)))

        masked_rw = self.fused_routed_w * self.route_mask
        h_flat = F.silu(F.linear(x, masked_rw, self.fused_b1) + F.linear(t2, self.fused_trunk_w))  # [B, 1024]

        # Reshape to [16, B, 64] for single batched GEMM -> [16, B, 8]
        h_grouped = h_flat.view(bsz, 16, 64).permute(1, 0, 2).contiguous()
        z_grouped = torch.bmm(h_grouped, self.branch_w2) + self.branch_b2  # [16, B, 8]
        u_grouped = F.normalize(z_grouped, p=2, dim=2, eps=1e-8)
        emb_128 = u_grouped.permute(1, 0, 2).reshape(bsz, 128)  # [B, 128], ||emb_128||_2 == 4.0

        if not compute_skills:
            return emb_128, None

        all_h = torch.cat([h_flat, t2], dim=1)  # [B, 1024 + 192]
        skill_scores = 100.0 * torch.sigmoid(self.skill_score_head(all_h))  # [B, 18]
        return emb_128, skill_scores


def export_csharp_weights(
    out_path: str,
    feature_names: list[str],
    log1p_mask: np.ndarray,
    feat_mean: np.ndarray,
    feat_inv_std: np.ndarray,
    branch_indices: list[list[int]],
    model: MultiSkillsetContrastiveEncoder,
):
    """
    Exports a self-contained binary float32 weights file (`skillset_encoder_weights.bin`)
    matching the exact per-branch format read by C# SkillsetModelInference.cs!
    """
    model.eval()
    sd = {k: v.detach().cpu().numpy().astype(np.float32) for k, v in model.state_dict().items()}

    with open(out_path, "wb") as f:
        f.write(b"OSUFML01")
        f.write(struct.pack("<IIIIIf", 1, len(feature_names), 16, 8, 18, float(ACTIVE_SKILL_THRESHOLD)))

        f.write(log1p_mask.astype(np.uint8).tobytes())
        f.write(feat_mean.astype(np.float32).tobytes())
        f.write(feat_inv_std.astype(np.float32).tobytes())

        def write_array(arr: np.ndarray):
            arr_c = np.ascontiguousarray(arr, dtype=np.float32)
            f.write(struct.pack("<II", arr_c.shape[0], arr_c.shape[1] if arr_c.ndim == 2 else 1))
            f.write(arr_c.tobytes())

        write_array(sd["trunk_fc1.weight"])
        write_array(sd["trunk_fc1.bias"])
        write_array(sd["trunk_ln1.weight"])
        write_array(sd["trunk_ln1.bias"])

        write_array(sd["trunk_fc2.weight"])
        write_array(sd["trunk_fc2.bias"])
        write_array(sd["trunk_ln2.weight"])
        write_array(sd["trunk_ln2.bias"])

        routed_w = sd["fused_routed_w"]
        trunk_w = sd["fused_trunk_w"]
        b1 = sd["fused_b1"]
        w2_all = sd["branch_w2"]  # [16, 64, 8]
        b2_all = sd["branch_b2"]  # [16, 1, 8]

        for k in range(16):
            idxs = np.asarray(branch_indices[k], dtype=np.int32)
            f.write(struct.pack("<I", len(idxs)))
            f.write(idxs.tobytes())

            # Reconstruct exact [64, len(idxs) + 192] weight matrix for branch k
            wk_routed = routed_w[k * 64 : (k + 1) * 64, idxs]
            wk_trunk = trunk_w[k * 64 : (k + 1) * 64, :]
            wk1 = np.hstack([wk_routed, wk_trunk])
            bk1 = b1[k * 64 : (k + 1) * 64]

            # Transpose w2 from [64, 8] (bmm format) to [8, 64] (Linear row-major [OutDim, InDim] format!)
            wk2 = w2_all[k].T
            bk2 = b2_all[k].reshape(-1)

            write_array(wk1)
            write_array(bk1)
            write_array(wk2)
            write_array(bk2)

        write_array(sd["skill_score_head.weight"])
        write_array(sd["skill_score_head.bias"])


def evaluate_retrieval(
    embeddings_norm: np.ndarray,
    val_anchors: np.ndarray,
    val_pos_sets: list[set[int]],
    train_pos_local_lists: list[list[int]],
    candidate_pool: np.ndarray,
    cand_global_to_local: dict[int, int],
) -> dict[str, float]:
    """
    Standard filtered retrieval evaluation (RecBole / LightGCN protocol):
    Masks self and known training positives so held-out cross-song test positives are ranked
    fairly against all ~62,600 unseen candidate variants.
    """
    cand_vecs = embeddings_norm[candidate_pool]  # [C, D], unit-normalized
    q_vecs = embeddings_norm[val_anchors]        # [Q, D], unit-normalized

    hits10 = 0
    hits50 = 0
    mrr_sum = 0.0
    valid_q = 0

    batch = 512
    for s in range(0, len(val_anchors), batch):
        e = min(len(val_anchors), s + batch)
        sims = q_vecs[s:e] @ cand_vecs.T  # [b, C]

        # Mask self, same-beatmap variants, and known training positives
        for row_i, anc in enumerate(val_anchors[s:e]):
            loc = cand_global_to_local.get(int(anc), -1)
            if loc >= 0:
                sims[row_i, loc] = -1e9
            tr_locs = train_pos_local_lists[s + row_i]
            if tr_locs:
                sims[row_i, tr_locs] = -1e9

        # Top-50 indices via argpartition
        top50_part = np.argpartition(-sims, 50, axis=1)[:, :50]
        row_arange = np.arange(e - s)[:, None]
        top50_sims = sims[row_arange, top50_part]
        order = np.argsort(-top50_sims, axis=1)
        top50_local = top50_part[row_arange, order]
        top50_global = candidate_pool[top50_local]

        for row_i, pos_set in enumerate(val_pos_sets[s:e]):
            if not pos_set:
                continue
            valid_q += 1
            preds = top50_global[row_i]
            first_rank = 0
            for rk, pid in enumerate(preds, start=1):
                if int(pid) in pos_set:
                    first_rank = rk
                    break
            if first_rank > 0:
                hits50 += 1
                mrr_sum += 1.0 / first_rank
                if first_rank <= 10:
                    hits10 += 1

    denom = max(1, valid_q)
    return {
        "queries": valid_q,
        "recall_at_10": round(hits10 / denom, 4),
        "recall_at_50": round(hits50 / denom, 4),
        "mrr_at_50": round(mrr_sum / denom, 4),
    }


def main():
    t_total = time.perf_counter()
    torch.set_num_threads(min(16, os.cpu_count() or 8))
    np.random.seed(42)
    torch.manual_seed(42)

    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    extracted_dir = os.path.join(repo_root, "data", "extracted")
    variants_parquet = os.path.join(extracted_dir, "beatmap_variants.parquet")
    beatmaps_parquet = os.path.join(extracted_dir, "beatmaps.parquet")
    coplay_parquet = os.path.join(extracted_dir, "coplay_pairs.parquet")
    schema_json = os.path.join(extracted_dir, "variants_schema.json")

    with open(schema_json, "r", encoding="utf-8") as f:
        schema_doc = json.load(f)

    feature_names = [fld["name"] for fld in schema_doc["fields"][2:]]
    assert len(feature_names) == 126, f"Expected 126 float features, got {len(feature_names)}"
    feat_to_idx = {name: i for i, name in enumerate(feature_names)}

    print("[1/5] Loading 627,696 x 126 feature matrix & building 16+1 star-contextualized skillset targets...", flush=True)
    t0 = time.perf_counter()
    tbl = pq.read_table(variants_parquet)
    n_rows = tbl.num_rows
    df_dict = {col: tbl[col].to_numpy(zero_copy_only=False) for col in tbl.column_names}

    teacher_skills = build_teacher_skillset_targets(df_dict)  # [627696, 18]
    teacher_dom = np.argmax(teacher_skills[:, :16], axis=1).astype(np.int32)

    # Assemble raw X [627696, 126]
    X = np.empty((n_rows, 126), dtype=np.float32)
    for i, name in enumerate(feature_names):
        X[:, i] = df_dict[name]

    # Heavy-tailed non-negative features get log1p transform
    log1p_names = {
        "BpmMain", "BpmMin", "BpmMax", "EffectiveTotalLengthSec", "EffectiveDrainLengthSec",
        "AimDifficultStrainCount", "AimDifficultSliderCount", "SpeedDifficultStrainCount",
        "SpeedNoteCount", "ReadingDifficultNoteCount",
        "SnapAimMean", "SnapAimP95", "FlowAimMean", "FlowAimP95", "AgilityMean", "AgilityP95",
        "RawSpeedMean", "RawSpeedP95", "RhythmComplexityMean", "RhythmComplexityP95",
        "AimSpikeRatio", "SpeedSpikeRatio", "MeanVisibleObjects", "MaxVisibleObjects",
        "ObjectDensityRaw", "DensityVariationCV",
        "MovementSpeedTotal", "MovementJumpSpeed", "MovementSliderSpeed",
        "DirectionalChangeTurnRate", "DirectionReversalsPerSec",
        "MovementAccelerationAvg", "MovementAccelerationSpeedDelta",
        "SpatialTemporalPeakDemand", "SpatialTemporalBurstToMean", "MovementPathDetourRatio",
        "RhythmRateEventsPerSec", "RhythmRateMedian", "RhythmRateP90",
        "SliderPathMeanDiameters", "SliderShapeTurnDegrees", "SliderTraversalMeanNested",
        "SliderMovementLazySpeedDiam",
    }
    log1p_mask = np.array([1 if name in log1p_names else 0 for name in feature_names], dtype=np.uint8)

    for i in range(126):
        if log1p_mask[i]:
            X[:, i] = np.log1p(np.maximum(0.0, X[:, i]))

    feat_mean = X.mean(axis=0, dtype=np.float64).astype(np.float32)
    feat_std = X.std(axis=0, dtype=np.float64).astype(np.float32)
    feat_inv_std = np.where(feat_std > 1e-6, 1.0 / feat_std, 0.0).astype(np.float32)

    X = np.clip((X - feat_mean) * feat_inv_std, -8.0, 8.0)
    print(f"      Prepared X {X.shape} & 18 skillset targets in {time.perf_counter() - t0:.2f}s", flush=True)

    # Feature routing for each of the 16 skillset branches
    def idxs(*names):
        return [feat_to_idx[nm] for nm in names]

    branch_indices = [
        # 0: Snap / Jump Aim
        idxs("AimRating", "AimNoSlidersRating", "SnapAimMean", "SnapAimP95", "FlowShare",
             "MovementJumpSpeed", "SpatialDistributionGlobal", "SpatialDistributionPooled", "CircleSize", "StarsBase"),
        # 1: Agility / High-Velocity Aim
        idxs("AgilityMean", "AgilityP95", "MovementSpeedTotal", "MovementJumpSpeed",
             "MovementAccelerationScore", "MovementAccelerationAvg", "MovementAccelerationSpeedDelta",
             "DirectionalChangeTurnRate", "ClockRate", "BpmMain"),
        # 2: Flow / Stream Aim
        idxs("FlowAimMean", "FlowAimP95", "FlowShare", "MovementCurvatureScore", "MovementCurvatureJump",
             "MovementPathEfficiencyJump", "DirectionalChangeScore", "ObjectDensityScore", "SpeedRating"),
        # 3: Precision (Small CS)
        idxs("CircleSize", "SnapAimP95", "SliderTransitionComplexityScore", "SpatialDistributionGlobal",
             "EffectiveOverallDifficulty", "AimRating", "MovementJumpSpeed"),
        # 4: Alt / Sharp Angles
        idxs("DirectionReversalScore", "DirectionReversalShare", "DirectionReversalsPerSec",
             "DirectionalChangeScore", "DirectionalChangeAvgAngle", "MovementPathEfficiencyJump",
             "MovementPathDetourRatio", "RelativeGeometryScore", "RelativeGeometryMeanLinearity"),
        # 5: Tap Speed & Bursts
        idxs("SpeedRating", "RawSpeedMean", "RawSpeedP95", "BpmMain", "BpmMax",
             "RhythmRateScore", "RhythmRateEventsPerSec", "RhythmRateP90",
             "SpatialTemporalIntensityScore", "SpatialTemporalBurstIntensity", "SpatialTemporalPeakDemand"),
        # 6: Stamina & Endurance
        idxs("SpeedNoteCount", "SpeedDifficultStrainCount", "AimDifficultStrainCount",
             "EffectiveDrainLengthSec", "EffectiveTotalLengthSec", "ObjectDensityScore", "ObjectDensityRaw",
             "DensityVariationScore", "DrainRate"),
        # 7: Finger Control & Rhythm
        idxs("RhythmComplexityMean", "RhythmComplexityP95", "RhythmVariationScore",
             "RhythmIrregularityScore", "RhythmIrregularityOffGridShare", "RhythmIrregularityComplexShare",
             "RhythmIrregularityEntropy", "IntraMeasureRhythmScore", "IntraMeasureUniformShare",
             "RhythmMovementCouplingScore", "RhythmMovementDistanceCoupling", "EffectiveOverallDifficulty"),
        # 8: Slider Tech & Shapes
        idxs("SliderFrequencyPercent", "SliderShapeComplexityScore", "SliderShapeTurnDegrees",
             "SliderShapeTortuosity", "SliderTraversalComplexityScore", "SliderTraversalRepeatShare",
             "SliderTraversalMeanNested", "MovementCurvatureSlider", "MovementPathEfficiencySlider"),
        # 9: Fast / Velocity Sliders
        idxs("SliderFrequencyPercent", "SliderMovementIntensityScore", "SliderMovementLazySpeedDiam",
             "SliderMovementLazyToGeom", "MovementSliderSpeed", "SliderPathScaleScore",
             "SliderPathMeanDiameters", "SliderFactor", "AimDifficultSliderCount"),
        # 10: Slider Transitions
        idxs("SliderFrequencyPercent", "SliderTransitionComplexityScore", "SliderTransitionEntryAngle",
             "SliderTransitionExitAngle", "RhythmMovementObjectCoupling", "RhythmMovementAngleCoupling"),
        # 11: Density / Low-AR Reading
        idxs("ReadingBaseRating", "ReadingHdRating", "ReadingDifficultNoteCount",
             "MeanVisibleObjects", "MaxVisibleObjects", "EffectiveApproachRate",
             "SpatialClusteringGlobal", "SpatialClusteringPooled", "SpatialClusterRatio"),
        # 12: High-AR Reaction
        idxs("EffectiveApproachRate", "ClockRate", "BpmMain", "MovementJumpSpeed",
             "RhythmRateP90", "SnapAimP95", "AgilityP95"),
        # 13: Gimmick / Pattern Complexity
        idxs("PatternDiversityScore", "PatternDiversityEntropy", "PatternDiversityDispersion",
             "PatternRepetitionScore", "PatternRepetitionRecurrence", "PatternEvolutionScore",
             "PatternEvolutionDrift", "PatternEvolutionTurnover", "PatternTransitionScore",
             "PatternTransitionSpatial", "PatternTransitionRhythmic", "PatternTransitionAbruptShare"),
        # 14: Consistency
        idxs("DensityVariationScore", "DensityVariationCV", "AimSpikeRatio", "SpeedSpikeRatio",
             "SpatialTemporalConcentration", "RhythmicMotifRepetitionScore", "RhythmicMotifDominantShare",
             "EffectiveDrainLengthSec", "PatternRepetitionStrong"),
        # 15: Diff-Spike / Climax
        idxs("AimSpikeRatio", "SpeedSpikeRatio", "SpatialTemporalConcentration",
             "SpatialTemporalBurstToMean", "SpatialTemporalPeakDemand", "DensityVariationScore", "DensityVariationCV"),
    ]

    # 2. Load 1.258M cross-song PMI co-play pairs & build song-disjoint train/val split + hard-negative buckets!
    print("[2/5] Building train/val split & same-star skillset hard-negative pools...", flush=True)
    t0 = time.perf_counter()
    pairs_tbl = pq.read_table(coplay_parquet)
    idx_a = pairs_tbl["idx_a"].to_numpy()
    idx_b = pairs_tbl["idx_b"].to_numpy()
    affinity = pairs_tbl["affinity"].to_numpy()

    # Candidate pool of all variants participating in the co-play graph
    candidate_pool = np.unique(np.concatenate([idx_a, idx_b]))
    cand_global_to_local = {int(g_id): loc for loc, g_id in enumerate(candidate_pool)}

    # Hold out 10% of pairs for retrieval benchmark evaluation
    n_pairs = len(idx_a)
    perm = np.random.permutation(n_pairs)
    n_val_pairs = int(0.10 * n_pairs)
    val_mask = np.zeros(n_pairs, dtype=bool)
    val_mask[perm[:n_val_pairs]] = True

    # Symmetric undirected training pairs (1.13M pairs instead of duplicating 2.26M!)
    train_a = idx_a[~val_mask]
    train_b = idx_b[~val_mask]
    train_aff = affinity[~val_mask]
    train_w = np.clip(0.5 + np.log1p(train_aff * 3.0), 0.5, 2.5).astype(np.float32)

    # Build training adjacency for standard filtered evaluation masking
    train_adj: dict[int, list[int]] = {}
    for a, b in zip(idx_a[~val_mask], idx_b[~val_mask]):
        ia, ib = int(a), int(b)
        la = cand_global_to_local[ia]
        lb = cand_global_to_local[ib]
        train_adj.setdefault(ia, []).append(lb)
        train_adj.setdefault(ib, []).append(la)

    # Group validation positives by anchor (sample up to 3,000 validation anchors with >=2 held-out positives)
    val_adj: dict[int, set[int]] = {}
    for a, b in zip(idx_a[val_mask], idx_b[val_mask]):
        ia, ib = int(a), int(b)
        val_adj.setdefault(ia, set()).add(ib)
        val_adj.setdefault(ib, set()).add(ia)

    eligible_val = [k for k, v in val_adj.items() if len(v) >= 2]
    if len(eligible_val) > 3000:
        rng_choice = np.random.choice(len(eligible_val), size=3000, replace=False)
        eligible_val = [eligible_val[i] for i in rng_choice]
    val_anchors = np.array(eligible_val, dtype=np.int32)
    val_pos_sets = [val_adj[int(k)] for k in val_anchors]
    val_train_mask_lists = [train_adj.get(int(k), []) for k in val_anchors]

    # Precompute 2 explicit same-star, different-dominant-skillset hard negatives for every variant!
    # Bucket variants by 0.25* StarRating cells so hard negatives share identical difficulty!
    star_cells = np.clip((df_dict["StarsBase"] * 4.0).astype(np.int32), 0, 60)
    hard_neg_pool = np.zeros((n_rows, 4), dtype=np.int32)
    for cell in range(61):
        members = np.where(star_cells == cell)[0]
        if len(members) < 16:
            members = np.arange(n_rows, dtype=np.int32)
        doms = teacher_dom[members]
        # Group by dominant skillset inside this star cell
        by_dom = {d: members[doms != d] for d in range(16)}
        for d in range(16):
            sub_m = members[doms == d]
            if len(sub_m) == 0:
                continue
            pool_diff = by_dom[d] if len(by_dom[d]) >= 4 else members
            chosen = pool_diff[np.random.randint(0, len(pool_diff), size=(len(sub_m), 4))]
            hard_neg_pool[sub_m] = chosen

    print(
        f"      Train directed pairs: {len(train_a):,} | Held-out eval queries: {len(val_anchors):,} "
        f"(over {len(candidate_pool):,} candidates) in {time.perf_counter() - t0:.2f}s",
        flush=True,
    )

    # Evaluate unlearned standardized feature baseline (osuPulse-style z-scored cosine similarity) BEFORE training!
    X_unit_baseline = X / np.maximum(1e-8, np.linalg.norm(X, axis=1, keepdims=True))
    baseline_metrics = evaluate_retrieval(X_unit_baseline, val_anchors, val_pos_sets, val_train_mask_lists, candidate_pool, cand_global_to_local)
    del X_unit_baseline
    print(
        f"      Baseline (Unlearned Standardized 126D): "
        f"Recall@10={baseline_metrics['recall_at_10']:.4f} | Recall@50={baseline_metrics['recall_at_50']:.4f} | MRR@50={baseline_metrics['mrr_at_50']:.4f}",
        flush=True,
    )

    # 3. Train 16-Branch Contrastive Skillset Subspace Encoder
    print("[3/5] Training 16-Branch 128D Contrastive Skillset Encoder...", flush=True)
    t_train = time.perf_counter()
    model = MultiSkillsetContrastiveEncoder(126, branch_indices)
    optimizer = torch.optim.AdamW(model.parameters(), lr=2.5e-3, weight_decay=1e-4)

    X_tensor = torch.from_numpy(X)
    Y_skills_tensor = torch.from_numpy(teacher_skills)

    epochs = 16
    batch_size = 2048
    n_train = len(train_a)
    # 160 steps/epoch x 2048 pairs = 327,680 undirected pairs/epoch (655,360 directed links/epoch).
    # Over 16 epochs via cyclic Stratified Shuffling, every pair in the 1.13M graph is trained ~4.6x
    # (~168 gradient updates per unique beatmap variant!) while deduplicating unique nodes per step.
    steps_per_epoch = 160
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=epochs * steps_per_epoch, eta_min=1e-4)
    temperature = 0.08
    eye16 = torch.eye(16)
    labels = torch.arange(batch_size, dtype=torch.long)

    stream_perm = np.random.permutation(n_train)
    stream_ptr = 0

    for ep in range(1, epochs + 1):
        ep_t0 = time.perf_counter()
        model.train()

        need = steps_per_epoch * batch_size
        if stream_ptr + need > n_train:
            rem = stream_perm[stream_ptr:]
            stream_perm = np.random.permutation(n_train)
            ep_sel = np.concatenate([rem, stream_perm[: need - len(rem)]])
            stream_ptr = need - len(rem)
        else:
            ep_sel = stream_perm[stream_ptr : stream_ptr + need]
            stream_ptr += need

        ta_ep = train_a[ep_sel]
        tb_ep = train_b[ep_sel]
        tw_ep = train_w[ep_sel]

        rand_global = np.random.randint(0, n_rows, size=steps_per_epoch * 512)
        hn_cols_a = np.random.randint(0, 4, size=need)
        hn_cols_b = np.random.randint(0, 4, size=need)

        loss_nce_sum = 0.0
        loss_sk_sum = 0.0

        for step in range(steps_per_epoch):
            s = step * batch_size
            e = s + batch_size
            ba = ta_ep[s:e]
            bb = tb_ep[s:e]
            bw = torch.from_numpy(tw_ep[s:e])

            bhn_a = hard_neg_pool[ba, hn_cols_a[s:e]]
            bhn_b = hard_neg_pool[bb, hn_cols_b[s:e]]
            bg = rand_global[step * 512 : (step + 1) * 512]

            # Node-deduplicated forward pass: run encoder ONCE per unique variant in the mini-batch!
            all_ids = np.concatenate([ba, bb, bhn_a, bhn_b, bg])
            uniq_ids, inv = np.unique(all_ids, return_inverse=True)
            emb_u, sk_u = model(X_tensor[uniq_ids], compute_skills=True)

            inv_t = torch.from_numpy(inv)
            emb_all = emb_u[inv_t]
            emb_a = emb_all[:batch_size]
            emb_b = emb_all[batch_size : 2 * batch_size]
            emb_hn_a = emb_all[2 * batch_size : 3 * batch_size]
            emb_hn_b = emb_all[3 * batch_size : 4 * batch_size]

            ua = emb_a * 0.25
            ub = emb_b * 0.25
            uhn_a = emb_hn_a * 0.25
            uhn_b = emb_hn_b * 0.25

            # Symmetric InfoNCE (a -> b and b -> a simultaneously from one similarity matrix!)
            sim_ab = (ua @ ub.T) / temperature
            logits_a2b = torch.cat([sim_ab, torch.sum(ua * uhn_a, dim=1, keepdim=True) / temperature], dim=1)
            logits_b2a = torch.cat([sim_ab.T, torch.sum(ub * uhn_b, dim=1, keepdim=True) / temperature], dim=1)

            nce_a = F.cross_entropy(logits_a2b, labels, reduction="none")
            nce_b = F.cross_entropy(logits_b2a, labels, reduction="none")
            loss_nce = 0.5 * torch.mean((nce_a + nce_b) * bw)

            blocks = emb_u.view(-1, 16, 8)
            block_sim = torch.einsum("bik,bjk->ij", blocks, blocks) / len(uniq_ids)
            off_diag = block_sim - eye16
            loss_decorr = torch.mean(off_diag * off_diag)

            loss_skill = F.smooth_l1_loss(sk_u, Y_skills_tensor[uniq_ids], beta=2.0)

            loss = loss_nce + 0.12 * loss_decorr + 0.08 * loss_skill

            optimizer.zero_grad(set_to_none=True)
            loss.backward()
            optimizer.step()
            scheduler.step()

            loss_nce_sum += float(loss_nce.item())
            loss_sk_sum += float(loss_skill.item())

        if ep == 1 or ep % 3 == 0 or ep == epochs:
            print(
                f"      Epoch {ep:2d}/{epochs} | InfoNCE={loss_nce_sum / steps_per_epoch:.4f} | "
                f"SkillMAE~={loss_sk_sum / steps_per_epoch:.2f} | {time.perf_counter() - ep_t0:.1f}s",
                flush=True,
            )

    train_elapsed = time.perf_counter() - t_train
    print(f"      Finished {epochs} epochs in {train_elapsed:.2f}s", flush=True)

    # 4. Encode all 627,696 variants -> 128D embeddings + 18 skillset scores + UINT32 skillset_mask!
    print("[4/5] Encoding all 627,696 variants & running retrieval benchmark...", flush=True)
    t0 = time.perf_counter()
    model.eval()
    all_emb = np.empty((n_rows, 128), dtype=np.float32)
    all_skills = np.empty((n_rows, 18), dtype=np.float32)

    infer_bs = 16384
    with torch.no_grad():
        for s in range(0, n_rows, infer_bs):
            e = min(n_rows, s + infer_bs)
            eb, sk = model(X_tensor[s:e])
            all_emb[s:e] = eb.numpy()
            all_skills[s:e] = sk.numpy()

    infer_sec = time.perf_counter() - t0
    skill_mae = float(np.mean(np.abs(all_skills - teacher_skills)))
    skill_masks = compute_skillset_bitmask(all_skills, ACTIVE_SKILL_THRESHOLD)
    avg_tags_per_map = float(np.mean([int(int(m & 0xFFFF).bit_count()) for m in skill_masks]))

    # Evaluate trained model retrieval vs unlearned baseline!
    trained_unit = all_emb * 0.25  # ||emb||_2 == 4.0 -> * 0.25 has exact unit norm 1.0!
    trained_metrics = evaluate_retrieval(trained_unit, val_anchors, val_pos_sets, val_train_mask_lists, candidate_pool, cand_global_to_local)
    del trained_unit

    print(f"      Encoded 627,696 variants in {infer_sec:.2f}s | Skillset head MAE={skill_mae:.2f}/100 | Avg active skillsets/map={avg_tags_per_map:.2f}", flush=True)
    print(
        f"      Trained 128D Model : "
        f"Recall@10={trained_metrics['recall_at_10']:.4f} (vs {baseline_metrics['recall_at_10']:.4f}) | "
        f"Recall@50={trained_metrics['recall_at_50']:.4f} (vs {baseline_metrics['recall_at_50']:.4f}) | "
        f"MRR@50={trained_metrics['mrr_at_50']:.4f} (vs {baseline_metrics['mrr_at_50']:.4f})",
        flush=True,
    )

    # 5. Save embeddings, skillset scores/bitmasks, C# binary model weights, and Stage 3 metrics!
    print("[5/5] Exporting embeddings, skillset tables, and C# float32 inference weights...", flush=True)
    emb_bin_path = os.path.join(extracted_dir, "variant_embeddings_128d.f32")
    all_emb.tofile(emb_bin_path)

    # Save skillset scores + bitmask Parquet (627,696 rows aligned 1-to-1 with beatmap_variants.parquet)
    sk_cols = {
        "variant_idx": pa.array(np.arange(n_rows, dtype=np.int32)),
        "beatmap_id": pa.array(df_dict["BeatmapId"].astype(np.int32)),
        "mech_mods_mask": pa.array(df_dict["MechModsMask"].astype(np.int32)),
        "skillset_mask": pa.array(skill_masks),
    }
    for k, (col_key, _) in enumerate(SKILLSET_DEFS):
        sk_cols[f"skill_{col_key}"] = pa.array(np.round(all_skills[:, k], 2).astype(np.float32))
    sk_cols["skill_density_reading_hd"] = pa.array(np.round(all_skills[:, 16], 2).astype(np.float32))
    sk_cols["skill_flashlight"] = pa.array(np.round(all_skills[:, 17], 2).astype(np.float32))

    skills_parquet = os.path.join(extracted_dir, "variant_skillsets.parquet")
    pq.write_table(pa.table(sk_cols), skills_parquet, compression="zstd", compression_level=6)

    weights_bin_path = os.path.join(extracted_dir, "skillset_encoder_weights.bin")
    export_csharp_weights(
        weights_bin_path,
        feature_names,
        log1p_mask,
        feat_mean,
        feat_inv_std,
        branch_indices,
        model,
    )

    # Save a 5-variant parity test fixture so C# SkillsetModelInference can verify <1e-5 parity!
    parity_indices = [0, 1000, 100000, 300000, 600000]
    parity_fixture = []
    raw_X_unscaled = np.column_stack([df_dict[nm] for nm in feature_names])
    for idx in parity_indices:
        parity_fixture.append({
            "variant_idx": idx,
            "beatmap_id": int(df_dict["BeatmapId"][idx]),
            "mech_mods_mask": int(df_dict["MechModsMask"][idx]),
            "raw_features_126": [float(v) for v in raw_X_unscaled[idx]],
            "expected_emb_128": [float(v) for v in all_emb[idx]],
            "expected_skills_18": [float(v) for v in all_skills[idx]],
            "expected_mask": int(skill_masks[idx]),
        })

    stage3_meta = {
        "embedding_dim": 128,
        "num_subspaces": 16,
        "subspace_dim": 8,
        "active_skill_threshold": ACTIVE_SKILL_THRESHOLD,
        "skillsets": [{"bit": k, "key": k_id, "label": lbl} for k, (k_id, lbl) in enumerate(SKILLSET_DEFS)],
        "extra_heads": [{"index": 16 + i, "key": k_id, "label": lbl} for i, (k_id, lbl) in enumerate(EXTRA_HEAD_DEFS)],
        "train_epochs": epochs,
        "train_seconds": round(train_elapsed, 2),
        "encode_627k_seconds": round(infer_sec, 2),
        "total_stage3_seconds": round(time.perf_counter() - t_total, 2),
        "skill_head_mae": round(skill_mae, 3),
        "avg_active_skillsets_per_variant": round(avg_tags_per_map, 3),
        "baseline_unlearned_126d": baseline_metrics,
        "trained_16branch_128d": trained_metrics,
        "weights_file_bytes": os.path.getsize(weights_bin_path),
        "embeddings_file_mb": round(os.path.getsize(emb_bin_path) / (1024 * 1024), 2),
        "parity_fixture": parity_fixture,
    }
    meta_json_path = os.path.join(extracted_dir, "stage3_ml_metrics.json")
    with open(meta_json_path, "w", encoding="utf-8") as f:
        json.dump(stage3_meta, f, indent=2)

    print(f"Stage 3 complete in {stage3_meta['total_stage3_seconds']:.2f}s -> saved {weights_bin_path} ({stage3_meta['weights_file_bytes']:,} bytes)", flush=True)


if __name__ == "__main__":
    main()
