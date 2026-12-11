"""Standalone PC-to-UTK Wi-Fi map server (ports 8053/8054).

Serves a saved UTK map (general.db, map_<id>.db, kf_<id>.db) directly from the PC
to one or multiple receiver trackers simultaneously (up to 10 concurrent) over the
trackers' native LAN map-sync protocol — without needing a second source tracker
online, USB, or a VIVE Business+ account.
"""

from __future__ import annotations

import argparse
import asyncio
import base64
from collections import deque
from dataclasses import dataclass, field
from ipaddress import IPv4Address
import hashlib
import json
import os
from pathlib import Path
import socket
import sqlite3
import struct
import sys
import time
import zlib


HUB_DIR = Path(__file__).resolve().parents[1] / "hub"
MAX_PARALLEL_PUSH = 10

# Captured RSA public key and gravity_info template from a native UTK LAN transfer
DEFAULT_PUBKEY_PEM = base64.b64decode(
    "LS0tLS1CRUdJTiBSU0EgUFVCTElDIEtFWS0tLS0tCk1JSUJDZ0tDQVFFQXNmNzd2dVU3bE1kWnI2SVVuUVRzOVMzaU9zSEpueHorNmVyMnY2SG85WDYzaHdTVjZtSGQKTkhLTGg2VkU5bUdheTVmb3htSFBPYnNRWnNJZUdBcHQ2QStOYkVhT2ZOOVJ5QU9IUTBzZzdLY3YvNGl1bU93cApPM3JhTUhEWEZidE5UQ0Jhb1lOOXg2TjdIeGlxZ2FRM1NLbTNOaCtXU0hOMlV3N0dncC9GZThaa2lsbWVDdGJ2CkRyMTJValBsck44NGtEZks2TmJZQy91b29nWHd3UmlKS0R1a1A2SHRkQVV6MWx0QkkxcTJEcVFnbTg4Wm1QMmUKbFV2UWpHSlNnYWRHNEdZTHNDU2NORktqRmJycHVESnBHN1pCTUJzUkxnODY4RE9Hcno5Q2ZDYklJS0t4aDJsaQozSU0yeTJ2NThHM3V5TzM3aWhJZWRkUUJFVmpUOHhTSGdRSURBUUFCCi0tLS0tRU5EIFJTQSBQVUJMSUMgS0VZLS0tLS0K"
)
DEFAULT_GRAVITY_INFO = base64.b64decode(
    "yc3MPQAAAICuauq/AAAAYBgM4j8AAACgyIyVPwAAAGB9PKC/AAAAACs+kb8AAADABu2JPwAAAKAu/u+/AAAA4MrIjz8AAACgQA3ivwAAAIAVbOq/AAAA4KpAT78AAABABamjvwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPA/bMC6+SR74z9f474GEnrQv0PwSVhLA+g/AAAAAAAAAACMY9bzBGPpPyqmH5mQUsk/6pPvnHls4r8AAAAAAAAAAAB0SK5W+S2/n5MZNS9E7j8S/8mLlsfUPwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA8D/gTGSuHr0LwAir5mKpHSJAxRHtqCgy97/NWVE7sP6hvyJsjJkaD6K/YycM+AK3zT8g1t7QyBswP897YukQVAI/5CjMD9rWID8DAAAA"
)


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        while chunk := fh.read(512 * 1024):
            h.update(chunk)
    return h.hexdigest()


def inspect_map_dir(map_dir: Path, verify_integrity: bool = True) -> tuple[int, int, Path, Path, Path]:
    general = map_dir / "general.db"
    if not general.is_file():
        raise FileNotFoundError(f"Missing {general}")
    con = sqlite3.connect(f"file:{general}?mode=ro", uri=True)
    try:
        if verify_integrity:
            chk = con.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise ValueError(f"general.db 完整性校验失败: {chk}")
        row = con.execute("SELECT map_id FROM multimap_file LIMIT 1").fetchone()
    finally:
        con.close()
    if not row:
        raise ValueError(f"No map_id found in {general}")
    map_id = int(row[0])
    map_db = map_dir / f"map_{map_id}.db"
    kf_db = map_dir / f"kf_{map_id}.db"
    for p in (general, map_db, kf_db):
        if not p.is_file():
            raise FileNotFoundError(f"Missing {p}")
        with p.open("rb") as fh:
            if fh.read(16) != b"SQLite format 3\x00":
                raise ValueError(f"{p} is not a valid SQLite 3 database")

    mcon = sqlite3.connect(f"file:{map_db}?mode=ro", uri=True)
    try:
        if verify_integrity:
            chk = mcon.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise ValueError(f"map_{map_id}.db 完整性校验失败: {chk}")
        urow = mcon.execute("SELECT mnId, uuid_ FROM Map_main LIMIT 1").fetchone()
        good_kfs = int(mcon.execute("SELECT count(*) FROM KeyFrame_main WHERE mbBad=0").fetchone()[0])
        good_mps = int(mcon.execute("SELECT count(*) FROM MapPoint_main WHERE mbBad=0").fetchone()[0])
    finally:
        mcon.close()
    if not urow or urow[1] is None:
        raise ValueError(f"No uuid_ found in {map_db}")
    internal_id = int(urow[0]) if urow[0] is not None else map_id
    if internal_id != map_id:
        raise ValueError(f"地图编号不一致：general.db={map_id}, map_{map_id}.db 内部 mnId={internal_id}，拒绝回灌！")
    map_uuid = int(urow[1])
    if map_uuid == 0:
        raise ValueError(f"map_{map_id}.db 的 uuid_ 为 0，拒绝回灌！")
    if verify_integrity and (good_kfs < 5 or good_mps < 20):
        raise ValueError(f"地图 {map_id} 数据异常过少（{good_kfs} 帧 / {good_mps} 点），拒绝回灌！")

    if verify_integrity:
        kcon = sqlite3.connect(f"file:{kf_db}?mode=ro", uri=True)
        try:
            chk = kcon.execute("PRAGMA integrity_check").fetchone()[0]
            if chk != "ok":
                raise ValueError(f"kf_{map_id}.db 完整性校验失败: {chk}")
            pyr_cnt = int(kcon.execute("SELECT count(*) FROM KeyFrame_pyramid").fetchone()[0])
            if pyr_cnt < 1:
                raise ValueError(f"kf_{map_id}.db 关键帧图像金字塔为空，拒绝回灌！")
        finally:
            kcon.close()

        # Verify manifest.json SHA-256 checksums if present (prevents corrupted or mixed-up files)
        mf = map_dir / "manifest.json"
        if mf.is_file():
            try:
                mdata = json.loads(mf.read_text(encoding="utf-8"))
            except Exception:
                mdata = {}
            files_meta = mdata.get("files") if isinstance(mdata, dict) else None
            if isinstance(files_meta, dict):
                for p in (general, map_db, kf_db):
                    finfo = files_meta.get(p.name)
                    if isinstance(finfo, dict) and finfo.get("sha256"):
                        actual_sha = _sha256_file(p)
                        if actual_sha.lower() != str(finfo["sha256"]).lower():
                            raise ValueError(f"文件 {p.name} SHA-256 校验不匹配（文件可能已损坏或被替换），拒绝回灌！")

    return map_id, map_uuid, general, map_db, kf_db


def xor_bytes(data: bytes, key: int) -> bytes:
    if key == 0:
        return data
    table = bytes(i ^ key for i in range(256))
    return data.translate(table)


async def close_writer(writer: asyncio.StreamWriter) -> None:
    writer.close()
    try:
        await asyncio.wait_for(writer.wait_closed(), 3)
    except (OSError, TimeoutError):
        pass


@dataclass
class ClientState:
    ip: str
    offer_kind: int = 0
    uid_to_filekey: dict[int, str] = field(default_factory=dict)
    acked_keys: set[str] = field(default_factory=set)
    bytes_sent: int = 0
    files_acked: int = 0


class PCMapServer:
    """Multi-client 8053/8054 map server supporting up to 10 concurrent UTKs."""

    def __init__(self, listen_ip: str, receiver_ips: str | list[str] | set[str], map_dir: Path):
        self.listen_ip = listen_ip
        if isinstance(receiver_ips, str):
            self.allowed_ips = {receiver_ips}
        else:
            self.allowed_ips = set(receiver_ips)
        self.map_id, self.map_uuid, general_p, map_p, kf_p = inspect_map_dir(map_dir)
        self.map_uuid_bytes = struct.pack("<Q", self.map_uuid)

        ts1 = int(time.time())
        ts2 = ts1 + 2
        ts3 = ts1 + 4

        ed_json_path = f"/data/lambda/0/ed/file_pack_info_{ts1}_5.json"
        ed_pub_path = f"/data/lambda/0/ed/{ts1}_5_pubkey.pem"
        ed_json = json.dumps(
            {
                "file0": {
                    "device_id": "0",
                    "file_path": ed_pub_path,
                    "file_type": "2",
                    "is_encrypted": "0",
                },
                "info": {"device_id": "0", "file_path": ed_json_path},
            }
        ).encode("ascii")

        grav_json_path = f"/data/lambda/0/gravity_info/file_pack_info_{ts2}_5.json"
        grav_bin_path = f"/data/lambda/0/gravity_info/{ts2}_5_gravity_info_5"
        grav_json = json.dumps(
            {
                "file0": {
                    "device_id": "0",
                    "file_path": grav_bin_path,
                    "file_type": "3",
                    "is_encrypted": "0",
                },
                "info": {"device_id": "0", "file_path": grav_json_path},
            }
        ).encode("ascii")

        map_json_path = f"/data/lambda/0/general_map/file_pack_info_{ts3}_5.json"
        gen_remote = f"/data/lambda/0/general_map/{ts3}_5_general.db"
        map_remote = f"/data/lambda/0/general_map/{ts3}_5_map_{self.map_id}.db"
        kf_remote = f"/data/lambda/0/general_map/{ts3}_5_kf_{self.map_id}.db"
        map_json = json.dumps(
            {
                "file0": {
                    "device_id": "0",
                    "file_path": gen_remote,
                    "file_type": "0",
                    "is_encrypted": "0",
                },
                "file1": {
                    "device_id": "0",
                    "file_path": map_remote,
                    "file_type": "0",
                    "is_encrypted": "0",
                },
                "file2": {
                    "device_id": "0",
                    "file_path": kf_remote,
                    "file_type": "0",
                    "is_encrypted": "0",
                },
                "info": {"device_id": "0", "file_path": map_json_path},
            }
        ).encode("ascii")

        grav_path = map_dir / "gravity_info.bin"
        self.used_default_gravity = not grav_path.is_file()
        grav_bytes = grav_path.read_bytes() if grav_path.is_file() else DEFAULT_GRAVITY_INFO

        # Map file key ("1".."8") -> (remote_path, bytes_or_Path)
        self.files: dict[str, tuple[str, bytes | Path]] = {
            "1": (ed_json_path, ed_json),
            "2": (ed_pub_path, DEFAULT_PUBKEY_PEM),
            "3": (grav_json_path, grav_json),
            "4": (grav_bin_path, grav_bytes),
            "5": (map_json_path, map_json),
            "6": (gen_remote, general_p),
            "7": (map_remote, map_p),
            "8": (kf_remote, kf_p),
        }

        self.clients: dict[str, ClientState] = {ip: ClientState(ip) for ip in self.allowed_ips}
        self.servers: list[asyncio.AbstractServer] = []
        self.tasks: set[asyncio.Task] = set()

    def client(self, ip: str) -> ClientState:
        st = self.clients.get(ip)
        if st is None:
            st = ClientState(ip)
            self.clients[ip] = st
        return st

    async def __aenter__(self):
        try:
            s8054 = await asyncio.start_server(self._accept_8054, self.listen_ip, 8054)
            s8053 = await asyncio.start_server(self._accept_8053, self.listen_ip, 8053)
            self.servers = [s8054, s8053]
        except OSError:
            await self.__aexit__()
            raise
        return self

    async def __aexit__(self, *_):
        for s in self.servers:
            s.close()
        if self.tasks:
            _, pending = await asyncio.wait(tuple(self.tasks), timeout=2)
            for t in pending:
                t.cancel()
            await asyncio.gather(*pending, return_exceptions=True)
        await asyncio.gather(*(s.wait_closed() for s in self.servers))

    def _spawn(self, coro):
        task = asyncio.create_task(coro)
        self.tasks.add(task)
        task.add_done_callback(self.tasks.discard)

    def _accept_8054(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        self._spawn(self.handle_8054(reader, writer))

    def _accept_8053(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        self._spawn(self.handle_8053(reader, writer))

    @staticmethod
    def _build_8054_reply(kind: int, msg: bytes = b"") -> bytes:
        pkt = bytearray(128)
        struct.pack_into("<HHB", pkt, 0, 0xB9D7, 33, kind)
        if msg:
            pkt[25 : 25 + len(msg)] = msg
            pkt[66] = len(msg)
        return bytes(pkt)

    async def handle_8054(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        peer = writer.get_extra_info("peername")
        if peer is None or peer[0] not in self.allowed_ips:
            await close_writer(writer)
            return
        ip = peer[0]
        sock = writer.get_extra_info("socket")
        if sock is not None:
            try:
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 2 * 1024 * 1024)
            except OSError:
                pass
        st = self.client(ip)
        outbox: deque[tuple[int | None, bytes]] = deque()
        try:
            while True:
                pkt = await reader.readexactly(128)
                magic, uid, kind = struct.unpack_from("<HHB", pkt, 0)
                if kind == 31:
                    ack = bytearray(128)
                    struct.pack_into("<HHB", ack, 0, 0xB9D7, 0, 30)
                    writer.write(ack)
                    await writer.drain()
                    outbox.append((0, b"FK10"))
                    continue

                mlen = pkt[102]
                msg = pkt[6 : 6 + mlen] if 0 < mlen <= 96 else b""
                if msg == b"P61:0,1":
                    outbox.append((0, b"P61:0,1"))
                    outbox.append((49, b"P82:1:" + self.map_uuid_bytes))
                elif msg == b"P61:1,1":
                    outbox.append((50, f"P61:4,{self.map_id}".encode("ascii")))
                elif msg == b"P61:2,1":
                    st.offer_kind = 51  # '3' (gravity_info json)
                elif msg == b"P61:3,1":
                    st.offer_kind = 0

                if outbox:
                    forced_kind, out_msg = outbox.popleft()
                    if forced_kind is not None:
                        if forced_kind >= 49:
                            st.offer_kind = forced_kind
                        send_kind = forced_kind
                    else:
                        send_kind = st.offer_kind
                    reply = self._build_8054_reply(send_kind, out_msg)
                else:
                    reply = self._build_8054_reply(st.offer_kind)
                writer.write(reply)
                await writer.drain()
        except (asyncio.IncompleteReadError, ConnectionResetError, OSError):
            pass
        finally:
            await close_writer(writer)

    async def handle_8053(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        peer = writer.get_extra_info("peername")
        if peer is None or peer[0] not in self.allowed_ips:
            await close_writer(writer)
            return
        ip = peer[0]
        sock = writer.get_extra_info("socket")
        if sock is not None:
            try:
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 2 * 1024 * 1024)
            except OSError:
                pass
        st = self.client(ip)
        try:
            while True:
                hdr = await reader.readexactly(128)
                magic, uid, kind = struct.unpack_from("<HHB", hdr, 0)
                if kind == 21:
                    fkey = hdr[5:38].split(b"\x00", 1)[0].decode("ascii", "replace")
                    if fkey not in self.files:
                        continue
                    remote_path, src = self.files[fkey]
                    st.uid_to_filekey[uid] = fkey
                    size = src.stat().st_size if isinstance(src, Path) else len(src)
                    k1, k2 = os.urandom(2)
                    if k1 == 0:
                        k1 = 0xA7
                    if k2 == 0 or k2 == k1:
                        k2 = k1 ^ 0x5A
                    xkey = k1 ^ k2

                    out = bytearray(128)
                    struct.pack_into("<HHB", out, 0, 0xB9D7, uid, 22)
                    struct.pack_into("<I", out, 6, size)
                    struct.pack_into("<H", out, 10, 0x0400)
                    pb = remote_path.encode("ascii")
                    out[12 : 12 + len(pb)] = pb
                    out[108] = k1
                    out[109] = k2
                    writer.write(out)

                    crc = 0
                    if isinstance(src, Path):
                        with src.open("rb") as fh:
                            while chunk := fh.read(256 * 1024):
                                crc = zlib.crc32(chunk, crc)
                                writer.write(xor_bytes(chunk, xkey))
                                st.bytes_sent += len(chunk)
                                await writer.drain()
                    else:
                        crc = zlib.crc32(src)
                        writer.write(xor_bytes(src, xkey))
                        st.bytes_sent += len(src)
                        await writer.drain()

                    trl = bytearray(128)
                    struct.pack_into("<HHB", trl, 0, 0xB9D7, uid, 23)
                    struct.pack_into("<I", trl, 5, crc & 0xFFFFFFFF)
                    trl[9:12] = b"0,d"
                    writer.write(trl)
                    await writer.drain()

                elif kind == 24:
                    fkey = st.uid_to_filekey.get(uid, "")
                    if fkey and fkey not in st.acked_keys:
                        st.acked_keys.add(fkey)
                        st.files_acked += 1
                    if fkey == "1":
                        st.offer_kind = 50  # '2'
                    elif fkey in ("3", "4", "5", "6", "7"):
                        st.offer_kind = ord(fkey) + 1
                    elif fkey == "8":
                        st.offer_kind = 0

                elif kind == 11:
                    up_size = struct.unpack_from("<I", hdr, 101)[0]
                    k1, k2 = 0x7B, 0x36
                    resp12 = bytearray(128)
                    struct.pack_into("<HHB", resp12, 0, 0xB9D7, uid, 12)
                    resp12[7] = 0x04
                    resp12[8] = k1
                    resp12[9] = k2
                    writer.write(resp12)
                    await writer.drain()

                    _body = await reader.readexactly(up_size)
                    _trl13 = await reader.readexactly(128)

                    resp15 = bytearray(128)
                    struct.pack_into("<HHB", resp15, 0, 0xB9D7, uid, 15)
                    resp14 = bytearray(128)
                    struct.pack_into("<HHB", resp14, 0, 0xB9D7, uid, 14)
                    writer.write(resp15)
                    writer.write(resp14)
                    await writer.drain()
        except (asyncio.IncompleteReadError, ConnectionResetError, OSError):
            pass
        finally:
            await close_writer(writer)


async def push_map_to_trackers(
    listen_ip: str,
    receiver_ips: list[str],
    map_dir: Path,
    send_tracker,
    localize_timeout: int = 60,
    max_concurrency: int = MAX_PARALLEL_PUSH,
    cancelled=None,
    on_device_done=None,
    progress=None,
) -> list[dict]:
    """Push a local SQLite map directory simultaneously to up to max_concurrency UTKs over Wi-Fi."""
    from mapsync import LanMapSync

    targets = list(dict.fromkeys(receiver_ips))
    if not targets:
        return []
    log = progress or (lambda msg: None)
    results: list[dict] = []
    batch_size = max(1, min(MAX_PARALLEL_PUSH, int(max_concurrency)))

    for start in range(0, len(targets), batch_size):
        if cancelled is not None and cancelled.is_set():
            break
        batch = targets[start : start + batch_size]
        server = PCMapServer(listen_ip, batch, map_dir)

        async def _run_one(ip: str, idx: int) -> dict:
            # Slight stagger (0.35s) avoids simultaneous bridge raw-command bursts while still transferring in parallel
            if idx > 0:
                await asyncio.sleep(idx * 0.35)
            job = LanMapSync(
                listen_ip,
                ip,
                listen_ip,
                send_tracker,
                localize_timeout=localize_timeout,
                require_fresh_load=True,
            )
            task = asyncio.create_task(asyncio.to_thread(job.run))
            try:
                while not task.done():
                    if cancelled is not None and cancelled.is_set():
                        job.cancelled.set()
                    await asyncio.sleep(0.4)
                await task
            finally:
                if not task.done():
                    job.cancelled.set()
                    await asyncio.shield(task)
            cst = server.client(ip)
            raw_received = bool(job.state.get("received"))
            all_dbs_acked = {"6", "7", "8"}.issubset(cst.acked_keys)
            skipped_same_uuid = bool(raw_received and cst.files_acked == 0 and cst.bytes_sent == 0)
            err_msg = job.state.get("error", "")
            # Guard: if data started transferring but not all 3 SQLite DBs (keys 6,7,8) were ACKed, do NOT mark success!
            if raw_received and not all_dbs_acked and not skipped_same_uuid:
                raw_received = False
                err_msg = f"传输不完整（仅确认 {sorted(cst.acked_keys)}，缺少完整三库确认）"
            res = {
                "map_id": server.map_id,
                "uuid": str(server.map_uuid),
                "receiver": ip,
                "bytes_sent": cst.bytes_sent,
                "files_acked": cst.files_acked,
                "all_dbs_acked": all_dbs_acked,
                "skipped_same_uuid": skipped_same_uuid,
                "used_default_gravity": server.used_default_gravity,
                "received": raw_received,
                "localized": bool(job.state.get("localized")),
                "error": err_msg,
                "text": job.state.get("text", ""),
            }
            if on_device_done is not None:
                on_device_done(res)
            return res

        async with server:
            log(f"正在并发推送地图 {server.map_id} 到 {len(batch)} 台设备…")
            batch_res = await asyncio.gather(*(_run_one(ip, i) for i, ip in enumerate(batch)))
            results.extend(batch_res)

    return results


async def push_map_to_tracker(
    listen_ip: str,
    receiver_ip: str,
    map_dir: Path,
    send_tracker,
    localize_timeout: int = 60,
    cancelled=None,
    progress=None,
) -> dict:
    """Single-tracker convenience wrapper around push_map_to_trackers."""
    res = await push_map_to_trackers(
        listen_ip,
        [receiver_ip],
        map_dir,
        send_tracker,
        localize_timeout=localize_timeout,
        max_concurrency=1,
        cancelled=cancelled,
        progress=progress,
    )
    return res[0]


async def run(args) -> int:
    sys.path[:0] = [str(HUB_DIR), str(Path(__file__).resolve().parent)]
    from hub_server import devices, send_tracker

    active = devices()
    trackers = {row["ip"]: row for row in active["devices"]}
    if not active.get("mapSyncReady"):
        raise RuntimeError("UTK 桥接服务未就绪。")
    receivers = args.receivers
    for ip in receivers:
        if trackers.get(ip, {}).get("track") not in ("tracking", "lost"):
            raise RuntimeError(f"接收端 {ip} 当前不在线。")

    results = await push_map_to_trackers(
        args.listen,
        receivers,
        args.map_dir,
        send_tracker,
        localize_timeout=args.localize_timeout,
        progress=lambda m: print(m, flush=True),
    )
    print(json.dumps(results, ensure_ascii=False, indent=2), flush=True)
    return 0 if all(r["received"] for r in results) else 1


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--listen", required=True, help="PC LAN IPv4 address")
    parser.add_argument("--receiver", dest="receivers", action="append", required=True, help="Receiver UTK IPv4 (repeatable, up to 10)")
    parser.add_argument("--map-dir", type=Path, required=True, help="Directory with general.db, map_<id>.db, kf_<id>.db")
    parser.add_argument("--localize-timeout", type=int, default=90)
    args = parser.parse_args()
    try:
        for ip in [args.listen, *args.receivers]:
            addr = IPv4Address(ip)
            if not addr.is_private or addr.is_loopback or addr.is_unspecified:
                raise ValueError(f"请使用局域网 IPv4 地址: {ip}")
        return asyncio.run(run(args))
    except (OSError, RuntimeError, ValueError, sqlite3.Error) as exc:
        parser.exit(2, f"{exc}\n")


if __name__ == "__main__":
    raise SystemExit(main())
