"""Standalone PC Wi-Fi map puller (ports 8053/8054).

Connects as a native UTK client to any online UTK tracker (in normal ATM21 host mode)
and downloads its current map (general.db, map_<id>.db, kf_<id>.db) over Wi-Fi —
without USB, without interrupting the tracker's tracking mode, and without VIVE Hub.
"""

from __future__ import annotations

import argparse
import asyncio
import base64
import hashlib
import json
from pathlib import Path
import sqlite3
import struct
import time
import zlib


CLIENT_PUBKEY_PEM = base64.b64decode(
    "LS0tLS1CRUdJTiBSU0EgUFVCTElDIEtFWS0tLS0tCk1JSUJDZ0tDQVFFQXJvREVlWVUyK2tiVHFQZ25SY0RlSk9CN0E2aDhCNENKYzVCUVVyUSsyejFZRDZDTEpOQ0kKTUtYK08rdWxnaXcyeEhGUm1ONDhwSGVldnFiYWZTV21yL3NTQlhGUjVjY3ZWb3NtWTRlQzVRR1hiM2Z0b2VhTQp2dGJtTkJrbjA1c1pJMEZ2eW92a2x2eWVxM1l1b3c1b29nNWt1a1l1K1h0aG9zMWx0QkkxcTJEcVFnbTg4Wm1QCjJlTFV2UWpHSlNnYWRHNEdZTHNDU2NORktqRmJycHVESnBHN1pCTUJzUkxnODY4RE9Hcno5Q2ZDYklJS0t4aDJsaQozSU0yeTJ2NThHM3V5TzM3aWhJZWRkUUJFVmpUOHhTSGdRSURBUUFCCi0tLS0tRU5EIFJTQSBQVUJMSUMgS0VZLS0tLS0K"
)


def xor_bytes(data: bytes, key: int) -> bytes:
    if key == 0:
        return data
    table = bytes(i ^ key for i in range(256))
    return data.translate(table)


async def close_writer(writer: asyncio.StreamWriter | None) -> None:
    if writer is None:
        return
    writer.close()
    try:
        await asyncio.wait_for(writer.wait_closed(), 3)
    except (OSError, TimeoutError):
        pass


def build_8054_client(msg: bytes = b"") -> bytes:
    pkt = bytearray(128)
    struct.pack_into("<HHB", pkt, 0, 0xA8C6, 32, 1)
    if msg:
        pkt[6 : 6 + len(msg)] = msg
        pkt[102] = len(msg)
    return bytes(pkt)


async def pull_map_from_tracker(
    source_ip: str,
    out_dir: Path,
    client_serial: str | None = None,
    progress=None,
    timeout: float = 180.0,
) -> dict:
    """Pull general.db, map_<id>.db, kf_<id>.db from an online UTK over Wi-Fi."""
    coro = _pull_map_from_tracker_impl(source_ip, out_dir, client_serial=client_serial, progress=progress)
    if timeout and timeout > 0:
        return await asyncio.wait_for(coro, timeout=timeout)
    return await coro


async def _pull_map_from_tracker_impl(
    source_ip: str,
    out_dir: Path,
    client_serial: str | None = None,
    progress=None,
) -> dict:
    out_dir.mkdir(parents=True, exist_ok=True)
    log = progress or (lambda msg: None)
    if not client_serial:
        client_serial = f"FA99P{int(time.time()) % 10000000:07d}"

    r8054, w8054 = await asyncio.wait_for(asyncio.open_connection(source_ip, 8054), 10)
    r8053 = w8053 = None
    keepalive_stop = asyncio.Event()
    keepalive_task: asyncio.Task | None = None
    try:
        # 1. Hello on 8054
        hello = bytearray(128)
        struct.pack_into("<HHB", hello, 0, 0xA8C6, 0, 31)
        ident = f"NWOT11,ID0,SN{client_serial}".encode("ascii")
        hello[6 : 6 + len(ident)] = ident
        w8054.write(hello)
        await w8054.drain()
        ack = await asyncio.wait_for(r8054.readexactly(128), 10)
        if struct.unpack_from("<H", ack, 0)[0] != 0xB9D7:
            raise RuntimeError("8054 握手失败：响应魔数不匹配。")

        lock_8054 = asyncio.Lock()
        latest_offer = 0
        latest_map_id: int | None = None

        async def step_8054(msg: bytes = b"") -> tuple[int, bytes]:
            nonlocal latest_offer, latest_map_id
            async with lock_8054:
                w8054.write(build_8054_client(msg))
                await w8054.drain()
                resp = await asyncio.wait_for(r8054.readexactly(128), 10)
                offer_str = resp[4:20].split(b"\x00", 1)[0].decode("ascii", "ignore")
                offer_num = int(offer_str) if offer_str.isdigit() else 0
                if offer_num > latest_offer:
                    latest_offer = offer_num
                rlen = resp[66]
                rmsg = resp[25 : 25 + rlen] if 0 < rlen <= 96 else b""
                if rmsg.startswith(b"P61:4,"):
                    try:
                        latest_map_id = int(rmsg.decode("ascii").split(",")[1])
                    except ValueError:
                        pass
                return offer_num, rmsg

        async def _keepalive_8054():
            try:
                while not keepalive_stop.is_set():
                    await asyncio.sleep(1.0)
                    if keepalive_stop.is_set():
                        break
                    await step_8054(b"")
            except (asyncio.CancelledError, OSError, asyncio.IncompleteReadError, TimeoutError):
                pass

        await step_8054(b"P61:5,0")
        await step_8054(b"P61:0,1")

        # Wait until host offers its first file ID (ASCII decimal integer in resp[4:20])
        host_uuid = None
        offer = 0
        for _ in range(25):
            offer, rmsg = await step_8054(b"")
            if rmsg.startswith(b"P82:1:") and len(rmsg) >= 14:
                host_uuid = struct.unpack_from("<Q", rmsg, 6)[0]
            if offer >= 1:
                break
            await asyncio.sleep(0.2)
        if offer < 1:
            raise TimeoutError(f"{source_ip} 未准备地图文件（offer={offer}），请确认该追踪器已正常定位。")
        base_file = offer
        keepalive_task = asyncio.create_task(_keepalive_8054())

        log(f"已连接 {source_ip}，开始握手…")
        r8053, w8053 = await asyncio.wait_for(asyncio.open_connection(source_ip, 8053), 10)
        uid = 0

        async def download_file(file_num: int, dest_path: Path | None = None) -> tuple[str, bytes | None, int]:
            nonlocal uid
            uid += 1
            req = bytearray(128)
            struct.pack_into("<HHB", req, 0, 0xA8C6, uid, 21)
            key_b = str(file_num).encode("ascii")
            req[5 : 5 + len(key_b)] = key_b
            req[38] = 1
            req[127] = 10
            w8053.write(req)
            await w8053.drain()

            hdr = await asyncio.wait_for(r8053.readexactly(128), 20)
            _, _, kind = struct.unpack_from("<HHB", hdr, 0)
            if kind != 22:
                raise RuntimeError(f"8053 下载文件 #{file_num} 失败：收到 kind={kind}")
            size = struct.unpack_from("<I", hdr, 6)[0]
            remote_path = hdr[12:108].split(b"\x00", 1)[0].decode("ascii", "replace")
            xkey = hdr[108] ^ hdr[109]
            log(f"  [8053] #{file_num} <- {remote_path} ({size:,} B)")

            crc = 0
            remaining = size
            buf = bytearray() if dest_path is None else None
            fh = dest_path.open("wb") if dest_path is not None else None
            try:
                while remaining > 0:
                    chunk = await asyncio.wait_for(r8053.read(min(256 * 1024, remaining)), 30)
                    if not chunk:
                        raise EOFError(f"下载 {remote_path} 中途断开")
                    plain = xor_bytes(chunk, xkey)
                    crc = zlib.crc32(plain, crc)
                    if fh is not None:
                        fh.write(plain)
                    else:
                        buf.extend(plain)
                    remaining -= len(chunk)
            finally:
                if fh is not None:
                    fh.close()

            trl = await asyncio.wait_for(r8053.readexactly(128), 20)
            _, _, tkind = struct.unpack_from("<HHB", trl, 0)
            expected_crc = struct.unpack_from("<I", trl, 5)[0]
            if tkind != 23 or (crc & 0xFFFFFFFF) != expected_crc:
                raise RuntimeError(
                    f"CRC-32 校验失败 ({remote_path}): calc=0x{crc & 0xFFFFFFFF:08x} exp=0x{expected_crc:08x}"
                )

            ack24 = bytearray(128)
            struct.pack_into("<HHB", ack24, 0, 0xA8C6, uid, 24)
            w8053.write(ack24)
            await w8053.drain()
            return remote_path, (bytes(buf) if buf is not None else None), size

        async def upload_file(remote_path: str, payload: bytes) -> None:
            nonlocal uid
            uid += 1
            req = bytearray(128)
            struct.pack_into("<HHB", req, 0, 0xA8C6, uid, 11)
            pb = remote_path.encode("ascii")
            req[5 : 5 + len(pb)] = pb
            struct.pack_into("<I", req, 101, len(payload))
            req[106] = 1
            req[127] = 10
            w8053.write(req)
            await w8053.drain()

            r12 = await asyncio.wait_for(r8053.readexactly(128), 15)
            xkey = r12[8] ^ r12[9]
            w8053.write(xor_bytes(payload, xkey))
            trl = bytearray(128)
            struct.pack_into("<HHB", trl, 0, 0xA8C6, uid, 13)
            struct.pack_into("<I", trl, 5, zlib.crc32(payload) & 0xFFFFFFFF)
            trl[9:12] = b"0,u"
            w8053.write(trl)
            await w8053.drain()

            # Read kind=15 and kind=14
            await asyncio.wait_for(r8053.readexactly(128), 15)
            await asyncio.wait_for(r8053.readexactly(128), 15)

        # Download first file (ed json)
        await download_file(base_file)

        # Send a different dummy UUID so host always transfers full map
        dummy_uuid = ((host_uuid or 0) ^ 0x55AA55AA55AA55AA) & 0xFFFFFFFFFFFFFFFF
        for _ in range(20):
            offer, rmsg = await step_8054(b"P82:1:" + struct.pack("<Q", dummy_uuid))
            if offer >= base_file + 1:
                break
            await asyncio.sleep(0.15)

        # Download second file (pubkey)
        await download_file(base_file + 1)

        # Upload our client pubkey pack (#3, #4)
        ts = int(time.time())
        up_json_path = f"/data/lambda/5/ed/file_pack_info_{ts}_0.json"
        up_pub_path = f"/data/lambda/5/ed/{ts}_0_pubkey.pem"
        up_json = json.dumps(
            {
                "file0": {
                    "device_id": "5",
                    "file_path": up_pub_path,
                    "file_type": "2",
                    "is_encrypted": "0",
                },
                "info": {"device_id": "5", "file_path": up_json_path},
            }
        ).encode("ascii")
        await upload_file(up_json_path, up_json)
        await upload_file(up_pub_path, CLIENT_PUBKEY_PEM)

        # Signal P61:1,1 and P61:2,1 to receive map_id and files #3..#N
        map_id = None
        offer, rmsg = await step_8054(b"P61:1,1")
        if rmsg.startswith(b"P61:4,"):
            map_id = int(rmsg.decode("ascii").split(",")[1])
        offer, rmsg = await step_8054(b"P61:2,1")
        if rmsg.startswith(b"P61:4,"):
            map_id = int(rmsg.decode("ascii").split(",")[1])

        async def wait_offer(target_file_num: int) -> None:
            nonlocal offer, map_id
            for _ in range(60):
                if max(offer, latest_offer) >= target_file_num:
                    offer = max(offer, latest_offer)
                    if latest_map_id is not None:
                        map_id = latest_map_id
                    return
                offer, rmsg = await step_8054(b"")
                if rmsg.startswith(b"P61:4,"):
                    map_id = int(rmsg.decode("ascii").split(",")[1])
                if max(offer, latest_offer) >= target_file_num:
                    offer = max(offer, latest_offer)
                    return
                await asyncio.sleep(0.25)
            raise TimeoutError(f"等待文件 #{target_file_num} 超时（当前 offer={max(offer, latest_offer)}）")

        import re
        saved_files = {}
        total_bytes = 0
        file_num = base_file + 2
        while file_num <= base_file + 16:
            await wait_offer(file_num)
            # Peek remote_path by streaming into a temporary file, then rename if it's a DB/gravity
            tmp_dest = out_dir / f".tmp_file_{file_num}"
            remote_path, _, sz = await download_file(file_num, tmp_dest)
            base = remote_path.rsplit("/", 1)[-1]
            m = re.search(r"(general\.db|(?:map|kf)_\d+\.db)$", base)
            if m:
                clean_name = m.group(1)
                final_dest = out_dir / clean_name
                if final_dest.exists():
                    final_dest.unlink()
                tmp_dest.rename(final_dest)
                total_bytes += sz
                saved_files[clean_name] = {
                    "bytes": sz,
                    "sha256": hashlib.sha256(final_dest.read_bytes()).hexdigest(),
                }
                log(f"已拉取 {clean_name} ({sz / (1024 * 1024):.1f} MB)")
            elif "gravity_info" in base and not base.endswith(".json"):
                final_dest = out_dir / "gravity_info.bin"
                if final_dest.exists():
                    final_dest.unlink()
                tmp_dest.rename(final_dest)
            else:
                tmp_dest.unlink(missing_ok=True)
            has_gen = "general.db" in saved_files
            has_map = any(k.startswith("map_") for k in saved_files)
            has_kf = any(k.startswith("kf_") for k in saved_files)
            if has_gen and has_map and has_kf:
                break
            file_num += 1

        if not ("general.db" in saved_files and any(k.startswith("map_") for k in saved_files) and any(k.startswith("kf_") for k in saved_files)):
            raise RuntimeError(f"拉取不完整，已收到: {sorted(saved_files)}")

        keepalive_stop.set()
        if keepalive_task is not None:
            keepalive_task.cancel()
            await asyncio.gather(keepalive_task, return_exceptions=True)
        await step_8054(b"P61:3,1")
        await step_8054(b"P61:5,1")

        # Verify SQLite integrity on all three DBs & read map_id/uuid
        gen_path = out_dir / "general.db"
        con = sqlite3.connect(f"file:{gen_path}?mode=ro", uri=True)
        try:
            chk = con.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise RuntimeError(f"general.db 完整性校验失败: {chk}")
            row = con.execute("SELECT map_id FROM multimap_file LIMIT 1").fetchone()
            if row:
                map_id = int(row[0])
        finally:
            con.close()

        map_db = out_dir / f"map_{map_id}.db"
        mcon = sqlite3.connect(f"file:{map_db}?mode=ro", uri=True)
        try:
            chk = mcon.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise RuntimeError(f"map_{map_id}.db 完整性校验失败: {chk}")
            urow = mcon.execute("SELECT uuid_, create_sys_time_ FROM Map_main LIMIT 1").fetchone()
            kf_cnt = mcon.execute("SELECT count(*) FROM KeyFrame_main").fetchone()[0]
            mp_cnt = mcon.execute("SELECT count(*) FROM MapPoint_main").fetchone()[0]
        finally:
            mcon.close()

        kf_db = out_dir / f"kf_{map_id}.db"
        kcon = sqlite3.connect(f"file:{kf_db}?mode=ro", uri=True)
        try:
            chk = kcon.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise RuntimeError(f"kf_{map_id}.db 完整性校验失败: {chk}")
        finally:
            kcon.close()

        manifest = {
            "source_ip": source_ip,
            "pulled_at": time.strftime("%Y-%m-%d %H:%M:%S"),
            "map_id": map_id,
            "uuid": str(urow[0]) if urow else "",
            "create_sys_time": urow[1] if urow else "",
            "keyframes": kf_cnt,
            "mappoints": mp_cnt,
            "total_bytes": total_bytes,
            "files": saved_files,
        }
        (out_dir / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        return manifest
    finally:
        keepalive_stop.set()
        if keepalive_task is not None:
            keepalive_task.cancel()
            await asyncio.gather(keepalive_task, return_exceptions=True)
        await close_writer(w8053)
        await close_writer(w8054)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, help="Source UTK IPv4 address")
    parser.add_argument("--out", type=Path, required=True, help="Output directory")
    args = parser.parse_args()
    res = asyncio.run(pull_map_from_tracker(args.source, args.out, progress=lambda m: print(m, flush=True)))
    print(json.dumps(res, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
