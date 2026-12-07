"""Multi-UTK same-origin map merger.

Merges multiple UTK map snapshots (general.db, map_<id>.db, kf_<id>.db) that share
the same base coordinate frame (same-origin evolved maps from up to 5 trackers) into
one higher-confidence map with:
  - deduplicated / highest-confidence MapPoints and KeyFrames
  - consistent Map_container (mspKeyFrames, mspMapPoints, mlpBadKeyFrames, mlpBadMapPoints)
  - merged KeyFrame_pyramid (kf_<id>.db) and BoW inverted index (general.db/database)
  - capacity cap to prevent unbounded DB growth on the tracker
  - fresh 64-bit Map_main.uuid_ so all UTKs accept the updated map over Wi-Fi
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import struct
import time


DEFAULT_MAX_KEYFRAMES = 220
DEFAULT_MAX_MAPPOINTS = 2500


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


def merge_same_origin_maps(
    source_dirs: list[Path],
    out_dir: Path,
    max_keyframes: int = DEFAULT_MAX_KEYFRAMES,
    max_mappoints: int = DEFAULT_MAX_MAPPOINTS,
    progress=None,
) -> dict:
    """Merge 1+ same-origin UTK maps into out_dir.

    Only maps sharing the same base coordinate frame (same map_id and same
    create_sys_time_ or init_kf_id as the primary map) are merged; incompatible
    maps from different scans are skipped safely and reported in the result.
    """
    log = progress or (lambda msg: None)
    if not source_dirs:
        raise ValueError("至少需要一个地图目录。")

    metas = [read_map_meta(Path(p)) for p in source_dirs]
    # Pick the richest map (most good keyframes, then most good mappoints) as base
    metas.sort(key=lambda m: (m["good_kfs"], m["good_mps"]), reverse=True)
    base = metas[0]
    map_id = base["map_id"]

    compatible = [base]
    skipped = []
    for m in metas[1:]:
        same_origin = (
            m["map_id"] == base["map_id"]
            and (
                (m["create_sys_time"] and m["create_sys_time"] == base["create_sys_time"])
                or (m["init_kf_id"] >= 0 and m["init_kf_id"] == base["init_kf_id"])
            )
        )
        if same_origin:
            compatible.append(m)
        else:
            skipped.append(
                {
                    "dir": str(m["dir"]),
                    "map_id": m["map_id"],
                    "create_sys_time": m["create_sys_time"],
                    "reason": "不同次扫描的独立地图（坐标系不同），已自动跳过",
                }
            )

    if out_dir.exists():
        shutil.rmtree(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    dst_gen = out_dir / "general.db"
    dst_map = out_dir / f"map_{map_id}.db"
    dst_kf = out_dir / f"kf_{map_id}.db"

    log(f"以 {base['dir'].name}（{base['good_kfs']} 关键帧 / {base['good_mps']} 地图点）为基底…")
    shutil.copy2(base["general_db"], dst_gen)
    shutil.copy2(base["map_db"], dst_map)
    shutil.copy2(base["kf_db"], dst_kf)
    if (base["dir"] / "gravity_info.bin").is_file():
        shutil.copy2(base["dir"] / "gravity_info.bin", out_dir / "gravity_info.bin")

    g_dst = sqlite3.connect(str(dst_gen))
    m_dst = sqlite3.connect(str(dst_map))
    k_dst = sqlite3.connect(str(dst_kf))

    added_kfs_total = 0
    added_mps_total = 0

    try:
        existing_kfs = set(r[0] for r in m_dst.execute("SELECT mnId FROM KeyFrame_main"))
        existing_mps = set(r[0] for r in m_dst.execute("SELECT mnId FROM MapPoint_main"))
        good_kf_count = m_dst.execute("SELECT count(*) FROM KeyFrame_main WHERE mbBad=0").fetchone()[0]
        good_mp_count = m_dst.execute("SELECT count(*) FROM MapPoint_main WHERE mbBad=0").fetchone()[0]

        for donor in compatible[1:]:
            log(f"正在融合 {donor['dir'].name}（{donor['good_kfs']} 关键帧 / {donor['good_mps']} 地图点）…")
            g_src = sqlite3.connect(f"file:{donor['general_db']}?mode=ro", uri=True)
            m_src = sqlite3.connect(f"file:{donor['map_db']}?mode=ro", uri=True)
            k_src = sqlite3.connect(f"file:{donor['kf_db']}?mode=ro", uri=True)
            try:
                # 1. Select new non-colliding GOOD keyframes from donor, ranked by mature/fixed/timestamp
                donor_kfs = m_src.execute(
                    "SELECT mnId, mpParent FROM KeyFrame_main WHERE mbBad=0 ORDER BY bIsAlreadyMature DESC, mnId ASC"
                ).fetchall()
                new_kf_ids = []
                for kf_id, _parent in donor_kfs:
                    if kf_id in existing_kfs:
                        continue
                    if good_kf_count + len(new_kf_ids) >= max_keyframes:
                        break
                    new_kf_ids.append(kf_id)

                if new_kf_ids:
                    for kf_id in new_kf_ids:
                        _copy_rows(m_src, m_dst, "KeyFrame_main", "mnId=?", (kf_id,))
                        _copy_rows(m_src, m_dst, "KeyFrame_container", "mnId=?", (kf_id,))
                        _copy_rows(m_src, m_dst, "KeyFrame_mat", "mnId=?", (kf_id,))
                        _copy_rows(k_src, k_dst, "KeyFrame_pyramid", "mnId=?", (kf_id,))
                        _copy_rows(g_src, g_dst, "database", "keyframe_id=? AND map_id=?", (kf_id, map_id))
                    existing_kfs.update(new_kf_ids)
                    good_kf_count += len(new_kf_ids)
                    added_kfs_total += len(new_kf_ids)

                # 2. Select new non-colliding GOOD mappoints whose reference KF is in merged map
                #    Rank by confidence: (mnFound / max(mnVisible, 1)) and nObs
                donor_mps = m_src.execute(
                    "SELECT mnId, mpRefKF, nObs, mnFound, mnVisible FROM MapPoint_main WHERE mbBad=0"
                ).fetchall()
                candidates = []
                for mp_id, ref_kf, n_obs, found, vis in donor_mps:
                    if mp_id in existing_mps:
                        continue
                    if ref_kf not in existing_kfs:
                        continue
                    conf = (float(found or 0) / max(float(vis or 1), 1.0)) * 10.0 + float(n_obs or 0)
                    candidates.append((conf, mp_id))
                candidates.sort(reverse=True)

                room = max(0, max_mappoints - good_mp_count)
                new_mp_ids = [mp_id for _, mp_id in candidates[:room]]
                for mp_id in new_mp_ids:
                    _copy_rows(m_src, m_dst, "MapPoint_main", "mnId=?", (mp_id,))
                    _copy_rows(m_src, m_dst, "MapPoint_container", "mnId=?", (mp_id,))
                    _copy_rows(m_src, m_dst, "MapPoint_mat", "mnId=?", (mp_id,))
                existing_mps.update(new_mp_ids)
                good_mp_count += len(new_mp_ids)
                added_mps_total += len(new_mp_ids)
            finally:
                g_src.close()
                m_src.close()
                k_src.close()

        # 3. Rebuild Map_container lists (mspKeyFrames, mspMapPoints, mlpBadKeyFrames, mlpBadMapPoints)
        all_kfs = m_dst.execute("SELECT deviceId, mnId FROM KeyFrame_main ORDER BY mnId ASC").fetchall()
        bad_kfs = m_dst.execute("SELECT deviceId, mnId FROM KeyFrame_main WHERE mbBad!=0 ORDER BY mnId ASC").fetchall()
        all_mps = m_dst.execute("SELECT deviceId, mnId FROM MapPoint_main ORDER BY mnId ASC").fetchall()
        bad_mps = m_dst.execute("SELECT deviceId, mnId FROM MapPoint_main WHERE mbBad!=0 ORDER BY mnId ASC").fetchall()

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

        # 4. Generate a fresh 64-bit unsigned UUID so all UTKs recognize this as a new map version
        new_uuid = int.from_bytes(os.urandom(8), "little")
        m_dst.execute("UPDATE Map_main SET uuid_=?", (str(new_uuid),))

        # Commit all three DBs
        g_dst.commit()
        m_dst.commit()
        k_dst.commit()

        # Run integrity checks
        for name, con in (("general.db", g_dst), (f"map_{map_id}.db", m_dst), (f"kf_{map_id}.db", k_dst)):
            chk = con.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise RuntimeError(f"融合后 {name} 完整性校验失败: {chk}")
    finally:
        g_dst.close()
        m_dst.close()
        k_dst.close()

    files_info = {}
    total_bytes = 0
    for p in (dst_gen, dst_map, dst_kf):
        sz = p.stat().st_size
        total_bytes += sz
        files_info[p.name] = {"bytes": sz, "sha256": hashlib.sha256(p.read_bytes()).hexdigest()}

    result = {
        "map_id": map_id,
        "uuid": str(new_uuid),
        "merged_at": time.strftime("%Y-%m-%d %H:%M:%S"),
        "base_dir": str(base["dir"]),
        "sources_merged": len(compatible),
        "sources_skipped": skipped,
        "added_keyframes": added_kfs_total,
        "added_mappoints": added_mps_total,
        "total_good_keyframes": good_kf_count,
        "total_good_mappoints": good_mp_count,
        "total_bytes": total_bytes,
        "files": files_info,
    }
    (out_dir / "manifest.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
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
