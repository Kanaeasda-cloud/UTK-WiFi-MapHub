"""Multi-UTK same-origin high-confidence map merger (v2).

Merges multiple UTK map snapshots (general.db, map_<id>.db, kf_<id>.db) that share
the same base coordinate frame (same-origin evolved maps from up to 5 trackers) into
one higher-confidence map with:
  - Coordinate-frame sanity verification via shared-MapPoint median 3D drift
  - Spatial-angular diversity selection for donor KeyFrames (blind-spot coverage first,
    skipping redundant KFs within 8 cm & 10 deg of existing KFs)
  - Multi-tracker cross-verification & confidence-weighted 3D position / normal fusion
    for shared MapPoints, with outlier-safe rejection of >15 cm BA drift disagreements
    and majority-bad pruning
  - 3D spatial-hash + 256-bit ORB Hamming descriptor deduplication & fusion for new
    donor MapPoints (within 3.8 cm & Hamming <= 38 bits)
  - Full SLAM graph referential integrity repair:
      * KeyFrame_main.mpParent re-parenting to nearest valid KF (zero dangling parents)
      * KeyFrame_container covisibility graph pruning (mConnectedKeyFrameWeights,
        mvpOrderedConnectedKeyFrames, mvOrderedWeights, mspChildrens)
      * MapPoint_container.mObservations_0/_1 dangling KF reference pruning
      * Map_container (mspKeyFrames, mspMapPoints, mlpBadKeyFrames, mlpBadMapPoints)
  - Merged KeyFrame_pyramid (kf_<id>.db) and BoW inverted index (general.db/database)
  - Capacity cap to prevent unbounded DB growth on the tracker
  - Fresh 64-bit Map_main.uuid_ so all UTKs accept the updated map over Wi-Fi
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import sqlite3
import struct
import time


DEFAULT_MAX_KEYFRAMES = 220
DEFAULT_MAX_MAPPOINTS = 2500

# Spatial-angular diversity thresholds for donor KeyFrames
MIN_KF_DIST_M = 0.08          # 8 cm
MIN_KF_ANGLE_DEG = 10.0       # 10 degrees

# Multi-tracker MapPoint fusion & deduplication thresholds (calibrated on real UTK maps)
SHARED_MP_FUSE_DIST_M = 0.045    # <= 4.5 cm: mutually confirmed -> confidence-weighted fuse
SHARED_MP_OUTLIER_DIST_M = 0.15  # > 15 cm: local BA divergence -> keep higher confidence, don't average
SHARED_MP_SEVERE_DIST_M = 0.50   # > 50 cm on low-obs 2-tracker point -> mark unstable (mbBad=1)
SHARED_MP_MAX_HAMMING = 48       # max 256-bit ORB Hamming distance for fusion

GEOM_DEDUP_CELL_M = 0.05         # 5 cm 3D spatial hash cell
GEOM_DEDUP_DIST_M = 0.038        # <= 3.8 cm
GEOM_DEDUP_MAX_HAMMING = 38      # <= 38 / 256 bits

# Coordinate-frame sanity threshold across same-origin donors
MAX_FRAME_DRIFT_P50_M = 0.08     # 8 cm median drift indicates misaligned frame -> skip donor


def read_map_meta(map_dir: Path) -> dict:
    gen = map_dir / "general.db"
    if not gen.is_file():
        raise FileNotFoundError(f"Missing {gen}")
    gcon = sqlite3.connect(f"file:{gen}?mode=ro", uri=True)
    try:
        row = gcon.execute("SELECT map_id FROM multimap_file LIMIT 1").fetchone()
    finally:
        gcon.close()
    if not row:
        raise ValueError(f"No map_id in {gen}")
    map_id = int(row[0])
    map_db = map_dir / f"map_{map_id}.db"
    kf_db = map_dir / f"kf_{map_id}.db"
    if not map_db.is_file() or not kf_db.is_file():
        raise FileNotFoundError(f"Incomplete map files in {map_dir}")
    mcon = sqlite3.connect(f"file:{map_db}?mode=ro", uri=True)
    try:
        urow = mcon.execute("SELECT uuid_, create_sys_time_, mnInitKeyframeId FROM Map_main LIMIT 1").fetchone()
        good_kfs = mcon.execute("SELECT count(*) FROM KeyFrame_main WHERE mbBad=0").fetchone()[0]
        good_mps = mcon.execute("SELECT count(*) FROM MapPoint_main WHERE mbBad=0").fetchone()[0]
        obs_sum = mcon.execute("SELECT COALESCE(SUM(nObs), 0) FROM MapPoint_main WHERE mbBad=0").fetchone()[0]
    finally:
        mcon.close()
    return {
        "dir": map_dir,
        "map_id": map_id,
        "uuid": str(urow[0]) if urow else "",
        "create_sys_time": urow[1] if urow else "",
        "init_kf_id": int(urow[2]) if urow and urow[2] is not None else -1,
        "good_kfs": int(good_kfs),
        "good_mps": int(good_mps),
        "obs_sum": int(obs_sum or 0),
        "general_db": gen,
        "map_db": map_db,
        "kf_db": kf_db,
    }


def _pack_id_pairs(pairs: list[tuple[int, int]]) -> bytes:
    buf = bytearray(len(pairs) * 16)
    for i, (dev_id, mn_id) in enumerate(pairs):
        struct.pack_into("<qq", buf, i * 16, dev_id, mn_id)
    return bytes(buf)


def _copy_rows(src_con: sqlite3.Connection, dst_con: sqlite3.Connection, table: str, where_sql: str, params: tuple) -> int:
    cols = [r[1] for r in src_con.execute(f'PRAGMA table_info("{table}")').fetchall()]
    col_list = ", ".join(f'"{c}"' for c in cols)
    placeholders = ", ".join("?" for _ in cols)
    rows = src_con.execute(f'SELECT {col_list} FROM "{table}" WHERE {where_sql}', params).fetchall()
    if rows:
        dst_con.executemany(f'INSERT OR IGNORE INTO "{table}" ({col_list}) VALUES ({placeholders})', rows)
    return len(rows)


def _decode_tcw_pose(blob: bytes | None) -> tuple[float, float, float, float, float, float, float] | None:
    """Decode UTK KeyFrame_container.mTcw_0 (28 bytes = 7 floats: qx, qy, qz, qw, tx, ty, tz).

    Returns (cx, cy, cz, qx, qy, qz, qw) where C = -R^T * t is the camera center in world frame.
    """
    if not blob or len(blob) != 28:
        return None
    qx, qy, qz, qw, tx, ty, tz = struct.unpack("<7f", blob)
    qn = math.sqrt(qx * qx + qy * qy + qz * qz + qw * qw)
    if not math.isfinite(qn) or qn < 1e-6:
        return None
    qx /= qn
    qy /= qn
    qz /= qn
    qw /= qn
    r00 = 1.0 - 2.0 * (qy * qy + qz * qz)
    r01 = 2.0 * (qx * qy - qz * qw)
    r02 = 2.0 * (qx * qz + qy * qw)
    r10 = 2.0 * (qx * qy + qz * qw)
    r11 = 1.0 - 2.0 * (qx * qx + qz * qz)
    r12 = 2.0 * (qy * qz - qx * qw)
    r20 = 2.0 * (qx * qz - qy * qw)
    r21 = 2.0 * (qy * qz + qx * qw)
    r22 = 1.0 - 2.0 * (qx * qx + qy * qy)
    cx = -(r00 * tx + r10 * ty + r20 * tz)
    cy = -(r01 * tx + r11 * ty + r21 * tz)
    cz = -(r02 * tx + r12 * ty + r22 * tz)
    if not (math.isfinite(cx) and math.isfinite(cy) and math.isfinite(cz)):
        return None
    return (cx, cy, cz, qx, qy, qz, qw)


def _quat_angle_deg(q1: tuple[float, float, float, float], q2: tuple[float, float, float, float]) -> float:
    dot = abs(q1[0] * q2[0] + q1[1] * q2[1] + q1[2] * q2[2] + q1[3] * q2[3])
    dot = min(1.0, max(0.0, dot))
    return math.degrees(2.0 * math.acos(dot))


def _mp_weight(n_obs: int, found: int, vis: int, mono: int) -> float:
    obs_w = max(1.0, float(n_obs or 0))
    found_w = 1.0 + math.log1p(max(0.0, float(found or 0)))
    ratio_w = 0.5 + (float(found or 0) / max(1.0, float(vis or 1)))
    mono_w = 0.55 if mono else 1.0
    return obs_w * found_w * ratio_w * mono_w


def _mp_rank_score(n_obs: int, found: int, vis: int, mono: int, support_count: int = 1) -> float:
    ratio = float(found or 0) / max(1.0, float(vis or 1))
    return (
        float(n_obs or 0) * 2.0
        + math.log1p(max(0.0, float(found or 0))) * 1.5
        + ratio * 4.0
        + (0.0 if mono else 2.0)
        + max(0, support_count - 1) * 5.0
    )


def _dist3(a: tuple[float, float, float], b: tuple[float, float, float]) -> float:
    dx = a[0] - b[0]
    dy = a[1] - b[1]
    dz = a[2] - b[2]
    return math.sqrt(dx * dx + dy * dy + dz * dz)


def _normalize3(v: tuple[float, float, float]) -> tuple[float, float, float] | None:
    n = math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])
    if not math.isfinite(n) or n < 1e-6:
        return None
    return (v[0] / n, v[1] / n, v[2] / n)


def _load_kf_poses(con: sqlite3.Connection) -> dict[tuple[int, int], tuple[float, float, float, float, float, float, float]]:
    poses: dict[tuple[int, int], tuple[float, float, float, float, float, float, float]] = {}
    for did, mid, data in con.execute("SELECT deviceId, mnId, data FROM KeyFrame_container WHERE name='mTcw_0'"):
        p = _decode_tcw_pose(data)
        if p is not None:
            poses[(did, mid)] = p
    return poses


def _load_mp_state(con: sqlite3.Connection) -> dict[tuple[int, int], dict]:
    mps: dict[tuple[int, int], dict] = {}
    for did, mid, ref_dev, ref_kf, n_obs, found, vis, mono, bad in con.execute(
        "SELECT deviceId, mnId, mpRefKF_deviceId, mpRefKF, nObs, mnFound, mnVisible, mbMono, mbBad FROM MapPoint_main"
    ):
        mps[(did, mid)] = {
            "ref_kf": (int(ref_dev), int(ref_kf)),
            "nObs": int(n_obs or 0),
            "mnFound": int(found or 0),
            "mnVisible": int(vis or 0),
            "mbMono": int(mono or 0),
            "mbBad": int(bad or 0),
            "pos": None,
            "normal": None,
            "desc": None,
        }
    for did, mid, name, data in con.execute(
        "SELECT deviceId, mnId, name, data FROM MapPoint_mat WHERE name IN ('mWorldPos', 'mNormalVector', 'mDescriptor')"
    ):
        rec = mps.get((did, mid))
        if rec is None or not data:
            continue
        if name == "mWorldPos" and len(data) == 12:
            xyz = struct.unpack("<3f", data)
            if all(math.isfinite(x) for x in xyz):
                rec["pos"] = xyz
        elif name == "mNormalVector" and len(data) == 12:
            nrm = struct.unpack("<3f", data)
            if all(math.isfinite(x) for x in nrm):
                rec["normal"] = nrm
        elif name == "mDescriptor" and len(data) == 32:
            rec["desc"] = int.from_bytes(data, "little")
    return mps


def _grid_key(pos: tuple[float, float, float], cell: float = GEOM_DEDUP_CELL_M) -> tuple[int, int, int]:
    return (int(math.floor(pos[0] / cell)), int(math.floor(pos[1] / cell)), int(math.floor(pos[2] / cell)))


def _repair_graph_integrity(m_dst: sqlite3.Connection) -> dict[str, int]:
    """Repair all SLAM graph pointers so zero dangling KF references remain."""
    all_kf_rows = m_dst.execute(
        "SELECT deviceId, mnId, mpParent_deviceId, mpParent, mbBad FROM KeyFrame_main"
    ).fetchall()
    all_kf_set = {(int(r[0]), int(r[1])) for r in all_kf_rows}
    all_kf_mnids = {int(r[1]) for r in all_kf_rows}
    good_kf_set = {(int(r[0]), int(r[1])) for r in all_kf_rows if not r[4]}
    kf_poses = _load_kf_poses(m_dst)

    # 1. Re-parent any KF whose mpParent is missing from merged KeyFrame_main
    repaired_parents = 0
    good_pose_items = [(k, kf_poses[k][:3]) for k in good_kf_set if k in kf_poses]
    for did, mid, pdev, pid, _bad in all_kf_rows:
        if pid is None or pid < 0:
            continue
        pkey = (int(pdev), int(pid))
        if pkey in all_kf_set:
            continue
        my_key = (int(did), int(mid))
        my_pose = kf_poses.get(my_key)
        best_parent = None
        if my_pose is not None and good_pose_items:
            my_c = my_pose[:3]
            best_d = float("inf")
            for cand_k, cand_c in good_pose_items:
                if cand_k == my_key:
                    continue
                d = _dist3(my_c, cand_c)
                if d < best_d:
                    best_d = d
                    best_parent = cand_k
        if best_parent is None:
            # Fallback to any valid good KF (excluding self)
            for cand_k in good_kf_set:
                if cand_k != my_key:
                    best_parent = cand_k
                    break
        if best_parent is not None:
            m_dst.execute(
                "UPDATE KeyFrame_main SET mpParent_deviceId=?, mpParent=? WHERE deviceId=? AND mnId=?",
                (best_parent[0], best_parent[1], did, mid),
            )
            repaired_parents += 1

    # 2. Prune dangling references in KeyFrame_container covisibility & children blobs
    pruned_covis_edges = 0
    cw_rows = m_dst.execute(
        "SELECT deviceId, mnId, data, data_size FROM KeyFrame_container WHERE name='mConnectedKeyFrameWeights' AND data IS NOT NULL AND data_size > 0"
    ).fetchall()
    for did, mid, blob, sz in cw_rows:
        if len(blob) < sz * 24:
            continue
        kept: list[tuple[int, int, int, int]] = []
        dropped = 0
        for i in range(sz):
            ndid, nkid, w, pad = struct.unpack_from("<qqii", blob, i * 24)
            if (ndid, nkid) in all_kf_set:
                kept.append((ndid, nkid, w, pad))
            else:
                dropped += 1
        if dropped > 0:
            pruned_covis_edges += dropped
            # Rebuild mConnectedKeyFrameWeights
            cw_buf = bytearray(len(kept) * 24)
            for i, (ndid, nkid, w, pad) in enumerate(kept):
                struct.pack_into("<qqii", cw_buf, i * 24, ndid, nkid, w, pad)
            m_dst.execute(
                "UPDATE KeyFrame_container SET data=?, data_size=? WHERE deviceId=? AND mnId=? AND name='mConnectedKeyFrameWeights'",
                (bytes(cw_buf) if kept else None, len(kept), did, mid),
            )
            # Keep mvpOrderedConnectedKeyFrames and mvOrderedWeights synchronized (sorted by weight DESC)
            ordered = sorted(kept, key=lambda x: x[2], reverse=True)
            ord_kf_buf = bytearray(len(ordered) * 16)
            ord_w_buf = bytearray(len(ordered) * 4)
            for i, (ndid, nkid, w, _pad) in enumerate(ordered):
                struct.pack_into("<qq", ord_kf_buf, i * 16, ndid, nkid)
                struct.pack_into("<i", ord_w_buf, i * 4, w)
            m_dst.execute(
                "UPDATE KeyFrame_container SET data=?, data_size=? WHERE deviceId=? AND mnId=? AND name='mvpOrderedConnectedKeyFrames'",
                (bytes(ord_kf_buf) if ordered else None, len(ordered), did, mid),
            )
            m_dst.execute(
                "UPDATE KeyFrame_container SET data=?, data_size=? WHERE deviceId=? AND mnId=? AND name='mvOrderedWeights'",
                (bytes(ord_w_buf) if ordered else None, len(ordered), did, mid),
            )

    # Also prune mspChildrens if non-empty
    ch_rows = m_dst.execute(
        "SELECT deviceId, mnId, data, data_size FROM KeyFrame_container WHERE name='mspChildrens' AND data IS NOT NULL AND data_size > 0"
    ).fetchall()
    for did, mid, blob, sz in ch_rows:
        if len(blob) < sz * 16:
            continue
        kept_ch = []
        for i in range(sz):
            cdid, ckid = struct.unpack_from("<qq", blob, i * 16)
            if (cdid, ckid) in all_kf_set:
                kept_ch.append((cdid, ckid))
        if len(kept_ch) != sz:
            m_dst.execute(
                "UPDATE KeyFrame_container SET data=?, data_size=? WHERE deviceId=? AND mnId=? AND name='mspChildrens'",
                (_pack_id_pairs(kept_ch) if kept_ch else None, len(kept_ch), did, mid),
            )

    # 3. Prune dangling KF references in MapPoint_container.mObservations_0 / _1
    pruned_mp_obs = 0
    obs_rows = m_dst.execute(
        "SELECT deviceId, mnId, name, data, data_size FROM MapPoint_container "
        "WHERE name IN ('mObservations_0', 'mObservations_1') AND data IS NOT NULL AND data_size > 0"
    ).fetchall()
    for did, mid, cname, blob, sz in obs_rows:
        if len(blob) < sz * 24:
            continue
        kept_chunks = []
        dropped = 0
        for i in range(sz):
            off = i * 24
            _q0, kf_id = struct.unpack_from("<qq", blob, off)
            if kf_id in all_kf_mnids:
                kept_chunks.append(blob[off : off + 24])
            else:
                dropped += 1
        if dropped > 0:
            pruned_mp_obs += dropped
            new_blob = b"".join(kept_chunks) if kept_chunks else None
            m_dst.execute(
                "UPDATE MapPoint_container SET data=?, data_size=? WHERE deviceId=? AND mnId=? AND name=?",
                (new_blob, len(kept_chunks), did, mid, cname),
            )

    return {
        "repaired_kf_parents": repaired_parents,
        "pruned_dangling_covis_edges": pruned_covis_edges,
        "pruned_dangling_mp_obs": pruned_mp_obs,
    }


def merge_same_origin_maps(
    source_dirs: list[Path],
    out_dir: Path,
    max_keyframes: int = DEFAULT_MAX_KEYFRAMES,
    max_mappoints: int = DEFAULT_MAX_MAPPOINTS,
    progress=None,
) -> dict:
    """Merge 1+ same-origin UTK maps into out_dir with multi-tracker confidence fusion.

    Only maps sharing the same base coordinate frame (same map_id, same create_sys_time_
    or init_kf_id, and median shared-point drift <= 8 cm) are merged; incompatible or
    frame-drifted maps are skipped safely and reported in the result.
    """
    log = progress or (lambda msg: None)
    if not source_dirs:
        raise ValueError("至少需要一个地图目录。")

    # Guard against out_dir colliding with or containing any input source directory
    out_resolved = out_dir.resolve()
    for p in source_dirs:
        src_resolved = Path(p).resolve()
        if out_resolved == src_resolved or out_resolved in src_resolved.parents or src_resolved in out_resolved.parents:
            raise ValueError(f"输出目录 {out_dir} 不能与输入源目录 {p} 相同或存在包含关系。")

    metas = [read_map_meta(Path(p)) for p in source_dirs]

    # Group maps by same-origin cohort so the MAJORITY cohort (most trackers sharing the same scan)
    # wins as base — preventing a single stale/old-map tracker with more KFs from hijacking the merge!
    cohorts: dict[tuple, list[dict]] = {}
    for m in metas:
        if m["create_sys_time"]:
            ckey: tuple = ("ctime", m["map_id"], m["create_sys_time"])
        elif m["init_kf_id"] > 0:
            ckey = ("initkf", m["map_id"], m["init_kf_id"])
        else:
            ckey = ("single", str(m["dir"]))
        cohorts.setdefault(ckey, []).append(m)

    for grp in cohorts.values():
        grp.sort(key=lambda m: (m["good_kfs"], m["good_mps"], m["obs_sum"]), reverse=True)

    ranked_cohorts = sorted(
        cohorts.values(),
        key=lambda g: (len(g), g[0]["good_kfs"], g[0]["good_mps"], g[0]["obs_sum"]),
        reverse=True,
    )
    compatible = list(ranked_cohorts[0])
    base = compatible[0]
    map_id = base["map_id"]

    skipped = []
    for other_grp in ranked_cohorts[1:]:
        for m in other_grp:
            skipped.append(
                {
                    "dir": str(m["dir"]),
                    "map_id": m["map_id"],
                    "create_sys_time": m["create_sys_time"],
                    "reason": f"不同次扫描的独立地图（地图 {m['map_id']}，坐标系与主流 {len(compatible)} 台地图 {map_id} 不同），已自动跳过",
                }
            )

    out_resolved.parent.mkdir(parents=True, exist_ok=True)
    stage_dir = out_resolved.parent / f".merge-stage-{int(time.time() * 1000)}-{os.getpid()}"
    stage_dir.mkdir(parents=True, exist_ok=False)

    dst_gen = stage_dir / "general.db"
    dst_map = stage_dir / f"map_{map_id}.db"
    dst_kf = stage_dir / f"kf_{map_id}.db"

    log(f"以主流同源组（{len(compatible)}/{len(metas)} 台 · 地图 {map_id}）中的 {base['dir'].name}（{base['good_kfs']} 关键帧 / {base['good_mps']} 地图点）为基底…")
    shutil.copy2(base["general_db"], dst_gen)
    shutil.copy2(base["map_db"], dst_map)
    shutil.copy2(base["kf_db"], dst_kf)
    for m in compatible:
        grav_src = m["dir"] / "gravity_info.bin"
        if grav_src.is_file():
            shutil.copy2(grav_src, stage_dir / "gravity_info.bin")
            break

    g_dst = sqlite3.connect(str(dst_gen))
    m_dst = sqlite3.connect(str(dst_map))
    k_dst = sqlite3.connect(str(dst_kf))

    added_kfs_total = 0
    skipped_redundant_kfs = 0
    added_mps_total = 0
    fused_shared_mps = 0
    deduped_geom_mps = 0
    pruned_unstable_mps = 0
    sources_actually_merged = 1
    donor_p50_drifts_mm: list[float] = []

    try:
        existing_kfs = set(m_dst.execute("SELECT deviceId, mnId FROM KeyFrame_main").fetchall())
        existing_kf_poses = _load_kf_poses(m_dst)
        good_kf_count = m_dst.execute("SELECT count(*) FROM KeyFrame_main WHERE mbBad=0").fetchone()[0]

        # Load base MapPoint state & build 3D spatial hash for fast geometric+ORB deduplication
        mp_state = _load_mp_state(m_dst)
        existing_mps = set(mp_state.keys())
        good_mp_count = sum(1 for v in mp_state.values() if not v["mbBad"])

        # Track per-MapPoint multi-tracker observations for consensus clustering & confidence-weighted fusion
        mp_accum: dict[tuple[int, int], dict] = {}
        spatial_grid: dict[tuple[int, int, int], list[tuple[int, int]]] = {}
        for k, rec in mp_state.items():
            w = _mp_weight(rec["nObs"], rec["mnFound"], rec["mnVisible"], rec["mbMono"])
            obs_list = []
            if not rec["mbBad"] and rec["pos"] is not None:
                obs_list.append((w, rec["pos"], rec["normal"], rec["desc"], rec["nObs"], rec["mnFound"], rec["mnVisible"]))
            mp_accum[k] = {
                "obs": obs_list,
                "good_votes": 0 if rec["mbBad"] else 1,
                "bad_votes": 1 if rec["mbBad"] else 0,
                "found_max": rec["mnFound"] if not rec["mbBad"] else 0,
                "vis_max": rec["mnVisible"] if not rec["mbBad"] else 0,
                "nobs_max": rec["nObs"] if not rec["mbBad"] else 0,
                "dirty": False,
                "severe_conflict": False,
            }
            if not rec["mbBad"] and rec["pos"] is not None:
                spatial_grid.setdefault(_grid_key(rec["pos"]), []).append(k)

        def _fuse_into_existing(target_key: tuple[int, int], src_rec: dict, is_shared_id: bool) -> str:
            """Record a donor observation into an existing MapPoint for multi-tracker consensus fusion.

            Returns: 'fused', 'bad_vote', or 'noop'.
            """
            acc = mp_accum[target_key]
            if src_rec["mbBad"]:
                acc["bad_votes"] += 1
                return "bad_vote"

            acc["good_votes"] += 1
            src_pos = src_rec["pos"]
            if src_pos is None:
                return "noop"

            src_w = _mp_weight(src_rec["nObs"], src_rec["mnFound"], src_rec["mnVisible"], src_rec["mbMono"])
            acc["obs"].append((src_w, src_pos, src_rec["normal"], src_rec["desc"], src_rec["nObs"], src_rec["mnFound"], src_rec["mnVisible"]))
            acc["found_max"] = max(acc["found_max"], src_rec["mnFound"])
            acc["vis_max"] = max(acc["vis_max"], src_rec["mnVisible"])
            acc["nobs_max"] = max(acc["nobs_max"], src_rec["nObs"])
            acc["dirty"] = True
            return "fused"

        for donor in compatible[1:]:
            log(f"正在交叉验证并融合 {donor['dir'].name}（{donor['good_kfs']} 关键帧 / {donor['good_mps']} 地图点）…")
            g_src = sqlite3.connect(f"file:{donor['general_db']}?mode=ro", uri=True)
            m_src = sqlite3.connect(f"file:{donor['map_db']}?mode=ro", uri=True)
            k_src = sqlite3.connect(f"file:{donor['kf_db']}?mode=ro", uri=True)
            try:
                donor_mps = _load_mp_state(m_src)

                # 0. Coordinate-frame sanity check via shared good MapPoints
                shared_drifts: list[float] = []
                for k, drec in donor_mps.items():
                    if drec["mbBad"] or drec["pos"] is None:
                        continue
                    brec = mp_state.get(k)
                    if brec is not None and not brec["mbBad"] and brec["pos"] is not None:
                        shared_drifts.append(_dist3(drec["pos"], brec["pos"]))
                if len(shared_drifts) >= 20:
                    shared_drifts.sort()
                    p50_m = shared_drifts[len(shared_drifts) // 2]
                    if p50_m > MAX_FRAME_DRIFT_P50_M:
                        skipped.append(
                            {
                                "dir": str(donor["dir"]),
                                "map_id": donor["map_id"],
                                "create_sys_time": donor["create_sys_time"],
                                "reason": f"共享地图点中位漂移达 {p50_m * 1000:.1f}mm（>80mm），坐标系已偏离，自动跳过",
                            }
                        )
                        continue
                    donor_p50_drifts_mm.append(round(p50_m * 1000.0, 2))

                sources_actually_merged += 1

                # 1. Select new non-colliding GOOD keyframes with spatial-angular diversity
                #    Prioritize mature KFs that cover blind spots (farthest from existing KFs).
                donor_kf_poses = _load_kf_poses(m_src)
                donor_kfs = m_src.execute(
                    "SELECT deviceId, mnId, bIsAlreadyMature FROM KeyFrame_main WHERE mbBad=0"
                ).fetchall()

                kf_candidates: list[tuple[int, float, int, int, tuple | None]] = []
                existing_pose_list = list(existing_kf_poses.values())
                for dev_id, kf_id, mature in donor_kfs:
                    key = (dev_id, kf_id)
                    if key in existing_kfs:
                        continue
                    pose = donor_kf_poses.get(key)
                    min_dist = 999.0
                    redundant = False
                    if pose is not None and existing_pose_list:
                        pc = pose[:3]
                        pq = pose[3:]
                        for ep in existing_pose_list:
                            d = _dist3(pc, ep[:3])
                            if d < min_dist:
                                min_dist = d
                            if d < MIN_KF_DIST_M and _quat_angle_deg(pq, ep[3:]) < MIN_KF_ANGLE_DEG:
                                redundant = True
                                break
                    if redundant:
                        skipped_redundant_kfs += 1
                        continue
                    kf_candidates.append((int(mature or 0), min_dist, dev_id, kf_id, pose))

                # Sort by (mature DESC, farthest blind-spot distance DESC)
                kf_candidates.sort(key=lambda x: (x[0], x[1]), reverse=True)

                new_kf_keys: list[tuple[int, int]] = []
                for _mature, _mdist, dev_id, kf_id, pose in kf_candidates:
                    if good_kf_count + len(new_kf_keys) >= max_keyframes:
                        break
                    # Also check diversity against already-accepted donor KFs in this pass
                    if pose is not None:
                        pc = pose[:3]
                        pq = pose[3:]
                        if any(
                            _dist3(pc, ep[:3]) < MIN_KF_DIST_M and _quat_angle_deg(pq, ep[3:]) < MIN_KF_ANGLE_DEG
                            for ep in existing_pose_list
                        ):
                            skipped_redundant_kfs += 1
                            continue
                        existing_pose_list.append(pose)
                        existing_kf_poses[(dev_id, kf_id)] = pose
                    new_kf_keys.append((dev_id, kf_id))

                if new_kf_keys:
                    for dev_id, kf_id in new_kf_keys:
                        _copy_rows(m_src, m_dst, "KeyFrame_main", "deviceId=? AND mnId=?", (dev_id, kf_id))
                        _copy_rows(m_src, m_dst, "KeyFrame_container", "deviceId=? AND mnId=?", (dev_id, kf_id))
                        _copy_rows(m_src, m_dst, "KeyFrame_mat", "deviceId=? AND mnId=?", (dev_id, kf_id))
                        _copy_rows(k_src, k_dst, "KeyFrame_pyramid", "deviceId=? AND mnId=?", (dev_id, kf_id))
                        _copy_rows(
                            g_src,
                            g_dst,
                            "database",
                            "keyframe_device_id=? AND keyframe_id=? AND map_id=?",
                            (dev_id, kf_id, map_id),
                        )
                    existing_kfs.update(new_kf_keys)
                    good_kf_count += len(new_kf_keys)
                    added_kfs_total += len(new_kf_keys)

                # 2. Cross-verify shared MapPoints & deduplicate/fuse or import new MapPoints
                new_mp_candidates: list[tuple[float, tuple[int, int], dict]] = []
                for key, drec in donor_mps.items():
                    if key in existing_mps:
                        outcome = _fuse_into_existing(key, drec, is_shared_id=True)
                        if outcome == "fused":
                            fused_shared_mps += 1
                        continue

                    if drec["mbBad"]:
                        continue

                    # Check 3D geometric + 256-bit ORB descriptor match against existing good MapPoints
                    pos = drec["pos"]
                    desc = drec["desc"]
                    matched_key = None
                    if pos is not None and desc is not None:
                        gx, gy, gz = _grid_key(pos)
                        best_ham = GEOM_DEDUP_MAX_HAMMING + 1
                        for dx in (-1, 0, 1):
                            for dy in (-1, 0, 1):
                                for dz in (-1, 0, 1):
                                    for cand_k in spatial_grid.get((gx + dx, gy + dy, gz + dz), ()):
                                        crec = mp_state[cand_k]
                                        if crec["mbBad"] or crec["pos"] is None or crec["desc"] is None:
                                            continue
                                        if _dist3(pos, crec["pos"]) <= GEOM_DEDUP_DIST_M:
                                            ham = (desc ^ crec["desc"]).bit_count()
                                            if ham < best_ham:
                                                best_ham = ham
                                                matched_key = cand_k
                    if matched_key is not None:
                        outcome = _fuse_into_existing(matched_key, drec, is_shared_id=False)
                        if outcome == "fused":
                            deduped_geom_mps += 1
                        continue

                    # Truly new MapPoint: verify reference KF is in merged map & meets confidence floor
                    if drec["ref_kf"] not in existing_kfs:
                        continue
                    if drec["nObs"] < 2:
                        continue
                    if drec["mbMono"] and drec["nObs"] < 3 and drec["mnFound"] < 20:
                        continue

                    score = _mp_rank_score(drec["nObs"], drec["mnFound"], drec["mnVisible"], drec["mbMono"], 1)
                    new_mp_candidates.append((score, key, drec))

                new_mp_candidates.sort(key=lambda x: x[0], reverse=True)
                room = max(0, max_mappoints - good_mp_count)
                for _score, key, drec in new_mp_candidates[:room]:
                    dev_id, mp_id = key
                    _copy_rows(m_src, m_dst, "MapPoint_main", "deviceId=? AND mnId=?", (dev_id, mp_id))
                    _copy_rows(m_src, m_dst, "MapPoint_container", "deviceId=? AND mnId=?", (dev_id, mp_id))
                    _copy_rows(m_src, m_dst, "MapPoint_mat", "deviceId=? AND mnId=?", (dev_id, mp_id))
                    existing_mps.add(key)
                    mp_state[key] = drec
                    w = _mp_weight(drec["nObs"], drec["mnFound"], drec["mnVisible"], drec["mbMono"])
                    obs_init = [(w, drec["pos"], drec["normal"], drec["desc"], drec["nObs"], drec["mnFound"], drec["mnVisible"])] if drec["pos"] else []
                    mp_accum[key] = {
                        "obs": obs_init,
                        "good_votes": 1,
                        "bad_votes": 0,
                        "found_max": drec["mnFound"],
                        "vis_max": drec["mnVisible"],
                        "nobs_max": drec["nObs"],
                        "dirty": False,
                        "severe_conflict": False,
                    }
                    if drec["pos"] is not None:
                        spatial_grid.setdefault(_grid_key(drec["pos"]), []).append(key)
                    good_mp_count += 1
                    added_mps_total += 1
            finally:
                g_src.close()
                m_src.close()
                k_src.close()

        # 3. Multi-tracker consensus clustering: fuse inliers, revive base-bad points confirmed by healthy donors,
        #    and prune majority-bad or severe low-obs BA-conflict outliers!
        revived_mps = 0
        for (dev_id, mp_id), acc in mp_accum.items():
            rec = mp_state[(dev_id, mp_id)]
            # Majority-bad pruning
            if acc["bad_votes"] > acc["good_votes"] and not rec["mbBad"]:
                m_dst.execute(
                    "UPDATE MapPoint_main SET mbBad=1 WHERE deviceId=? AND mnId=?",
                    (dev_id, mp_id),
                )
                rec["mbBad"] = 1
                pruned_unstable_mps += 1
                continue

            if not acc["dirty"] or not acc["obs"]:
                continue

            obs = acc["obs"]
            # Find highest-support consensus cluster (within SHARED_MP_FUSE_DIST_M & ORB Hamming <= SHARED_MP_MAX_HAMMING)
            best_cluster: list[int] = []
            best_cluster_w = -1.0
            for i, oi in enumerate(obs):
                cl = [i]
                cw = oi[0]
                for j, oj in enumerate(obs):
                    if i == j:
                        continue
                    if _dist3(oi[1], oj[1]) <= SHARED_MP_FUSE_DIST_M:
                        if oi[3] is None or oj[3] is None or (oi[3] ^ oj[3]).bit_count() <= SHARED_MP_MAX_HAMMING:
                            cl.append(j)
                            cw += oj[0]
                if len(cl) > len(best_cluster) or (len(cl) == len(best_cluster) and cw > best_cluster_w):
                    best_cluster = cl
                    best_cluster_w = cw

            # Check severe 2-tracker low-obs conflict (> 50 cm apart, no consensus)
            if len(obs) == 2 and len(best_cluster) == 1:
                d01 = _dist3(obs[0][1], obs[1][1])
                if d01 > SHARED_MP_SEVERE_DIST_M and max(obs[0][4], obs[1][4]) <= 4:
                    if not rec["mbBad"]:
                        m_dst.execute(
                            "UPDATE MapPoint_main SET mbBad=1 WHERE deviceId=? AND mnId=?",
                            (dev_id, mp_id),
                        )
                        rec["mbBad"] = 1
                        pruned_unstable_mps += 1
                    continue

            # Fuse consensus cluster via confidence-weighted average
            w_sum = 0.0
            px = py = pz = 0.0
            nx = ny = nz = 0.0
            nrm_w = 0.0
            for idx in best_cluster:
                wi, pi, ni, _di, _no, _nf, _nv = obs[idx]
                w_sum += wi
                px += pi[0] * wi
                py += pi[1] * wi
                pz += pi[2] * wi
                if ni is not None:
                    nrm_w += wi
                    nx += ni[0] * wi
                    ny += ni[1] * wi
                    nz += ni[2] * wi

            if w_sum > 0:
                m_dst.execute(
                    "UPDATE MapPoint_mat SET data=? WHERE deviceId=? AND mnId=? AND name='mWorldPos'",
                    (struct.pack("<3f", px / w_sum, py / w_sum, pz / w_sum), dev_id, mp_id),
                )
            if nrm_w > 0:
                nrm = _normalize3((nx, ny, nz))
                if nrm is not None:
                    m_dst.execute(
                        "UPDATE MapPoint_mat SET data=? WHERE deviceId=? AND mnId=? AND name='mNormalVector'",
                        (struct.pack("<3f", nrm[0], nrm[1], nrm[2]), dev_id, mp_id),
                    )
            if rec["mbBad"] and acc["good_votes"] > acc["bad_votes"]:
                revived_mps += 1
                rec["mbBad"] = 0
            confirm_bonus = min(max(0, len(best_cluster) - 1), 4)
            new_found = max(rec["mnFound"], acc["found_max"]) + confirm_bonus * 10
            new_vis = max(rec["mnVisible"], acc["vis_max"], new_found)
            new_nobs = max(rec["nObs"], acc["nobs_max"])
            m_dst.execute(
                "UPDATE MapPoint_main SET mnFound=?, mnVisible=?, nObs=?, mbBad=0 WHERE deviceId=? AND mnId=?",
                (new_found, new_vis, new_nobs, dev_id, mp_id),
            )

        # 4. Repair SLAM graph referential integrity (zero dangling parents/covisibility/observations)
        integrity_stats = _repair_graph_integrity(m_dst)

        # 5. Rebuild Map_container lists (mspKeyFrames, mspMapPoints, mlpBadKeyFrames, mlpBadMapPoints)
        all_kfs = m_dst.execute("SELECT deviceId, mnId FROM KeyFrame_main ORDER BY mnId ASC").fetchall()
        bad_kfs = m_dst.execute("SELECT deviceId, mnId FROM KeyFrame_main WHERE mbBad!=0 ORDER BY mnId ASC").fetchall()
        all_mps = m_dst.execute("SELECT deviceId, mnId FROM MapPoint_main ORDER BY mnId ASC").fetchall()
        bad_mps = m_dst.execute("SELECT deviceId, mnId FROM MapPoint_main WHERE mbBad!=0 ORDER BY mnId ASC").fetchall()

        good_kf_count = len(all_kfs) - len(bad_kfs)
        good_mp_count = len(all_mps) - len(bad_mps)

        for cname, pairs in (
            ("mspKeyFrames", all_kfs),
            ("mlpBadKeyFrames", bad_kfs),
            ("mspMapPoints", all_mps),
            ("mlpBadMapPoints", bad_mps),
        ):
            blob = _pack_id_pairs(pairs) if pairs else None
            m_dst.execute(
                "UPDATE Map_container SET data=?, data_size=? WHERE name=?",
                (blob, len(pairs), cname),
            )

        avg_nobs = m_dst.execute("SELECT COALESCE(AVG(nObs), 0) FROM MapPoint_main WHERE mbBad=0").fetchone()[0]
        confirmed_multi = sum(1 for acc in mp_accum.values() if acc["good_votes"] >= 2)

        # 6. Generate a fresh 64-bit unsigned UUID so all UTKs recognize this as a new map version
        new_uuid = int.from_bytes(os.urandom(8), "little")
        m_dst.execute("UPDATE Map_main SET uuid_=?", (str(new_uuid),))

        # Commit and optimize all three DBs
        for con in (g_dst, m_dst, k_dst):
            con.execute("PRAGMA optimize")
            con.commit()

        # Run SQLite integrity checks
        for name, con in (("general.db", g_dst), (f"map_{map_id}.db", m_dst), (f"kf_{map_id}.db", k_dst)):
            chk = con.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise RuntimeError(f"融合后 {name} 完整性校验失败: {chk}")
    except Exception:
        g_dst.close()
        m_dst.close()
        k_dst.close()
        shutil.rmtree(stage_dir, ignore_errors=True)
        raise
    else:
        g_dst.close()
        m_dst.close()
        k_dst.close()

    files_info = {}
    total_bytes = 0
    for p in (dst_gen, dst_map, dst_kf):
        sz = p.stat().st_size
        total_bytes += sz
        files_info[p.name] = {"bytes": sz, "sha256": hashlib.sha256(p.read_bytes()).hexdigest()}

    # Composite map confidence score (0-100)
    kf_cov = min(1.0, good_kf_count / 150.0)
    mp_cov = min(1.0, good_mp_count / 1000.0)
    obs_qual = min(1.0, float(avg_nobs or 0.0) / 10.0)
    multi_ratio = (confirmed_multi / max(1, good_mp_count)) if sources_actually_merged > 1 else 0.5
    confidence_score = round((kf_cov * 30.0 + mp_cov * 25.0 + obs_qual * 25.0 + min(1.0, multi_ratio) * 20.0), 1)

    result = {
        "map_id": map_id,
        "uuid": str(new_uuid),
        "merger_version": "2.1-consensus-fusion",
        "merged_at": time.strftime("%Y-%m-%d %H:%M:%S"),
        "base_dir": str(base["dir"]),
        "sources_merged": sources_actually_merged,
        "sources_skipped": skipped,
        "added_keyframes": added_kfs_total,
        "skipped_redundant_keyframes": skipped_redundant_kfs,
        "added_mappoints": added_mps_total,
        "fused_shared_mappoints": fused_shared_mps,
        "deduped_geom_mappoints": deduped_geom_mps,
        "revived_mappoints": revived_mps,
        "pruned_unstable_mappoints": pruned_unstable_mps,
        "multi_tracker_confirmed_mappoints": confirmed_multi,
        "repaired_kf_parents": integrity_stats["repaired_kf_parents"],
        "pruned_dangling_covis_edges": integrity_stats["pruned_dangling_covis_edges"],
        "pruned_dangling_mp_obs": integrity_stats["pruned_dangling_mp_obs"],
        "cross_tracker_drift_p50_mm": donor_p50_drifts_mm,
        "avg_mappoint_nobs": round(float(avg_nobs or 0.0), 2),
        "confidence_score": confidence_score,
        "total_good_keyframes": good_kf_count,
        "total_good_mappoints": good_mp_count,
        "total_bytes": total_bytes,
        "files": files_info,
    }
    (stage_dir / "manifest.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    if out_resolved.exists():
        shutil.rmtree(out_resolved)
    stage_dir.rename(out_resolved)
    return result


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sources", nargs="+", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--max-kf", type=int, default=DEFAULT_MAX_KEYFRAMES)
    parser.add_argument("--max-mp", type=int, default=DEFAULT_MAX_MAPPOINTS)
    args = parser.parse_args()
    res = merge_same_origin_maps(
        args.sources,
        args.out,
        max_keyframes=args.max_kf,
        max_mappoints=args.max_mp,
        progress=lambda m: print(m, flush=True),
    )
    print(json.dumps(res, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
