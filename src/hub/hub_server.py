"""UTK Hub: a small local control panel for VIVE Ultimate Trackers in WiFi-only mode.

Serves a page on http://127.0.0.1:19010 (local only) that shows the connected trackers, powers
them off, blinks them, starts/stops the WiFi bridge service, and runs the guided map building
(mapbuild_live.py) with live progress.

Talks to the WiFi bridge (citrand's Vive_Ultimate_tracker_Wifi_Solution, with our local "raw"
patch) through its HTTP API on 127.0.0.1:19006.
"""

from __future__ import annotations

import argparse
import asyncio
import ipaddress
import json
import os
import shlex
import shutil
import socket
import sqlite3
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
MAPTOOLS = (ROOT / "maptools") if (ROOT / "maptools").is_dir() else (ROOT / "02-MapTools")
sys.path.insert(0, str(MAPTOOLS))
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(HERE))
import mapbuild_live  # noqa: E402
from mapsync import LanMapSync  # noqa: E402
import pc_map_merger  # noqa: E402
import pc_map_puller  # noqa: E402
import pc_map_server  # noqa: E402
import setup_guide  # noqa: E402

BRIDGE = mapbuild_live.BRIDGE
APP = BRIDGE / "app" / "UTK-WiFiOnly-App.ps1"
BRIDGE_API = "http://127.0.0.1:19006"
PORT = 19010
API_VERSION = 6
VERSION = "1.4.6"
NO_MAPS = "传图和房间扫描还没有开启。请打开“新手向导”，点“开启传图和房间扫描”。连接、拉图备份和校准不受影响。"
EXTENSION = HERE / "bridge_ext" / "utkhub_ext.py"
MAP_BACKUP_ROOT = Path(os.environ.get("LOCALAPPDATA", str(ROOT))) / "UTK Hub" / "Map Backups"
FUSED_MAP_DIR = MAP_BACKUP_ROOT / "01-融合地图"
PULLED_MAP_DIR = MAP_BACKUP_ROOT / "02-单台拉取"

_lock = threading.Lock()
_room = None
_map_sync: LanMapSync | None = None
_pc_map_job: "PcMapJob | None" = None
_service_job = {"busy": False, "last": "", "error": ""}
setup_memory = setup_guide.Memory(Path(os.environ.get("LOCALAPPDATA", str(ROOT))) / "UTK Hub" / "setup.json")
_usb_lock = threading.Lock()
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def find_adb() -> str | None:
    candidates = [
        ROOT / "03-USB-ADB" / "platform-tools" / "adb.exe",
        HERE.parent / "platform-tools" / "adb.exe",
        HERE / "platform-tools" / "adb.exe",
    ]
    local_app = os.environ.get("LOCALAPPDATA")
    if local_app:
        candidates.append(Path(local_app) / "Android" / "platform-tools" / "adb.exe")
    for p in candidates:
        if p.is_file():
            return str(p)
    found = shutil.which("adb")
    return found


def detect_lan_ips() -> list[str]:
    found: list[str] = []
    for probe in ("192.168.0.1", "192.168.1.1", "10.0.0.1", "8.8.8.8"):
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
                s.connect((probe, 80))
                ip = s.getsockname()[0]
                if ip and not ip.startswith("127.") and ip not in found:
                    found.append(ip)
        except OSError:
            pass
    try:
        for ip in socket.gethostbyname_ex(socket.gethostname())[2]:
            if ip and not ip.startswith("127.") and ip not in found:
                found.append(ip)
    except OSError:
        pass
    return found


def _run_adb(adb: str, args: list[str], timeout: float = 12.0) -> tuple[int, str, str]:
    proc = subprocess.run(
        [adb, *args],
        stdin=subprocess.DEVNULL,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        creationflags=_NO_WINDOW,
        timeout=timeout,
    )
    return proc.returncode, proc.stdout or "", proc.stderr or ""


def _adb_shell(adb: str, serial: str, cmd: str, timeout: float = 12.0) -> tuple[int, str, str]:
    wrapped = "ls -l /sdcard/ >/dev/null 2>&1; " + cmd
    last = (1, "", "adb shell failed")
    for _ in range(2):
        last = _run_adb(adb, ["-s", serial, "shell", wrapped], timeout=timeout)
        if last[0] == 0:
            return last
        if "closed" not in (last[1] + last[2]).lower():
            break
        time.sleep(0.3)
    return last


def usb_status() -> dict:
    ips = detect_lan_ips()
    adb = find_adb()
    if not adb:
        return {"ok": False, "adbFound": False, "lanIp": ips[0] if ips else "", "lanIps": ips, "device": None,
                "error": "还没有安装 USB 工具（adb）。请关闭这个窗口，按“新手向导”里的步骤安装。"}
    try:
        rc, out, err = _run_adb(adb, ["devices"], timeout=8.0)
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "adbFound": True, "lanIp": ips[0] if ips else "", "lanIps": ips, "device": None,
                "error": f"执行 adb 失败：{exc}"}
    if rc != 0:
        return {"ok": False, "adbFound": True, "lanIp": ips[0] if ips else "", "lanIps": ips, "device": None,
                "error": (err or out or "adb devices 失败").strip()}
    serials = []
    for line in out.splitlines()[1:]:
        parts = line.strip().split()
        if len(parts) >= 2 and parts[1] == "device":
            serials.append(parts[0])
    if not serials:
        other = any(len(line.split()) >= 2 for line in out.splitlines()[1:])
        return {"ok": True, "adbFound": True, "lanIp": ips[0] if ips else "", "lanIps": ips, "device": None,
                "error": "UTK 已经接上，但是还不能通信。请拔下来等 5 秒再插，或者换一个 USB 口。" if other else ""}
    serial = serials[0]
    keys = [
        "horusd.rom.version",
        "persist.horusd.wifi.only.mode",
        "persist.horusd.wifi.only.ssid",
        "persist.horusd.wifi.only.ip",
        "persist.horusd.wifi.only.port",
        "persist.horusd.wifi.only.cc",
        "persist.wifid.ip",
    ]
    cmd = "; ".join(f'echo "{k}=$(getprop {k})"' for k in keys)
    rc, out, err = _adb_shell(adb, serial, cmd, timeout=10.0)
    props: dict[str, str] = {}
    if rc == 0:
        for line in out.splitlines():
            if "=" in line:
                k, v = line.split("=", 1)
                props[k.strip()] = v.strip()
    mode_val = props.get("persist.horusd.wifi.only.mode", "0")
    return {
        "ok": True,
        "adbFound": True,
        "lanIp": ips[0] if ips else "",
        "lanIps": ips,
        "device": {
            "serial": serial,
            "firmware": props.get("horusd.rom.version", ""),
            "mode": "wifi" if mode_val == "1" else "dongle",
            "ssid": props.get("persist.horusd.wifi.only.ssid", ""),
            "serverIp": props.get("persist.horusd.wifi.only.ip", ""),
            "staticIp": props.get("persist.wifid.ip", ""),
            "country": props.get("persist.horusd.wifi.only.cc", "") or "CN",
        },
        "extraCount": max(0, len(serials) - 1),
    }


def _shq(val: str) -> str:
    return "'" + val.replace("'", "'\"'\"'") + "'"


def usb_apply_wifi(body: dict) -> dict:
    adb = find_adb()
    if not adb:
        return {"ok": False, "error": "未找到 adb.exe。"}
    server_ip = str(body.get("serverIp", "")).strip()
    try:
        server_ip = str(ipaddress.IPv4Address(server_ip))
    except ValueError:
        return {"ok": False, "error": "请输入有效的电脑局域网 IPv4 地址（例如 192.168.0.123）。"}
    static_ip = str(body.get("staticIp", "")).strip()
    if static_ip:
        try:
            static_ip = str(ipaddress.IPv4Address(static_ip))
        except ValueError:
            return {"ok": False, "error": "追踪器静态 IP 格式无效（留空则使用自动获取 DHCP）。"}
    ssid = str(body.get("ssid", "")).strip()
    password = str(body.get("password", ""))
    country = (str(body.get("country", "")).strip().upper() or "CN")[:2]
    if not country.isalpha() or len(country) != 2:
        country = "CN"

    with _usb_lock:
        st = usb_status()
        dev = st.get("device")
        if not dev:
            return {"ok": False, "error": "未检测到 USB 连接的追踪器，请先插好数据线。"}
        serial = dev["serial"]
        existing_ssid = dev.get("ssid", "")
        if not ssid and not existing_ssid:
            return {"ok": False, "error": "这台追踪器里还没有保存 WiFi，请填写 5GHz WiFi 名称和密码。"}
        if ssid and not password and ssid != existing_ssid:
            return {"ok": False, "error": "更换 WiFi 名称时，请同时填写新 WiFi 的密码。"}

        props_to_set = [
            ("persist.horusd.wifi.only.ip", server_ip),
            ("persist.horusd.wifi.only.port", "9005"),
            ("persist.horusd.wifi.only.proto", "udp"),
            ("persist.wifi.only.proto", "udp"),
            ("persist.horusd.wifi.only.cc", country),
            ("persist.horusd.wifi.only.freq", "0"),
            ("persist.horusd.wifi.only.mode", "1"),
            ("persist.lambda.tstatic.stby", "0"),
            ("persist.lambda.lost.stby", "0"),
            ("persist.horusd.timeout.recover", "0"),
            ("persist.horusd.connecting.sec", "60"),
            ("persist.wifid.ip", static_ip),
        ]
        if ssid:
            props_to_set.append(("persist.horusd.wifi.only.ssid", ssid))
        if password:
            props_to_set.append(("persist.horusd.wifi.only.pw", password))
            props_to_set.append(("persist.horusd.wifi.only.passwd", password))

        cmds = [f"setprop {k} {_shq(v)}" for k, v in props_to_set]
        cmds.append("setprop ctl.restart wifid")
        cmds.append("setprop ctl.restart horusd")
        cmds.append('echo "CHECK_MODE=$(getprop persist.horusd.wifi.only.mode)"')
        cmds.append('echo "CHECK_IP=$(getprop persist.horusd.wifi.only.ip)"')
        cmds.append('echo "CHECK_SSID=$(getprop persist.horusd.wifi.only.ssid)"')

        try:
            rc, out, err = _adb_shell(adb, serial, "; ".join(cmds), timeout=20.0)
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"写入失败：{exc}"}
        if rc != 0:
            return {"ok": False, "error": f"ADB 写入失败：{(err or out).strip()}"}
        check = {}
        for line in out.splitlines():
            if "=" in line:
                k, v = line.split("=", 1)
                check[k.strip()] = v.strip()
        if check.get("CHECK_MODE") != "1" or check.get("CHECK_IP") != server_ip:
            return {"ok": False, "error": f"写入校验未通过（mode={check.get('CHECK_MODE')} ip={check.get('CHECK_IP')}）。"}
        used_ssid = check.get("CHECK_SSID") or ssid or existing_ssid
        setup_memory.note(written=True, pcIp=server_ip)
        return {
            "ok": True,
            "message": f"写入成功！{serial} 已切为 WiFi 模式（WiFi: {used_ssid} → 电脑: {server_ip}）。现在可拔掉 USB 线。",
        }


def usb_restore_dongle() -> dict:
    adb = find_adb()
    if not adb:
        return {"ok": False, "error": "未找到 adb.exe。"}
    with _usb_lock:
        st = usb_status()
        dev = st.get("device")
        if not dev:
            return {"ok": False, "error": "未检测到 USB 连接的追踪器，请先插好数据线。"}
        serial = dev["serial"]
        cmds = [
            "setprop persist.horusd.wifi.only.mode 0",
            "setprop ctl.restart wifid",
            "setprop ctl.restart horusd",
            'echo "CHECK_MODE=$(getprop persist.horusd.wifi.only.mode)"',
        ]
        try:
            rc, out, err = _adb_shell(adb, serial, "; ".join(cmds), timeout=20.0)
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"切换失败：{exc}"}
        if rc != 0:
            return {"ok": False, "error": f"ADB 切换失败：{(err or out).strip()}"}
        if "CHECK_MODE=0" not in out:
            return {"ok": False, "error": "切换接收器模式校验未通过。"}
        return {"ok": True, "message": f"{serial} 已切回接收器模式（已保留原 WiFi 账号密码）。"}


class MotionWatcher:
    """Tails the bridge's debug log and flags trackers that are being shaken (fast rotation)."""

    SHAKE_DEG_PER_S = 150.0   # rotation speed that counts as shaking
    HOLD_S = 1.5              # keep the flag this long after the last fast movement

    def __init__(self):
        self.state: dict[str, dict] = {}   # ip -> {"q":..., "t":..., "until": wall time}
        self.path = None
        self.fh = None
        threading.Thread(target=self._loop, daemon=True).start()

    def shaking(self, ip: str) -> bool:
        s = self.state.get(ip)
        return bool(s and s.get("until", 0) > time.time())

    def _open_newest(self) -> None:
        try:
            newest = mapbuild_live.LogSource._newest()
        except SystemExit:
            return
        if self.fh:
            self.fh.close()
        self.path = newest
        self.fh = self.path.open("r", encoding="utf-8", errors="replace")
        self.fh.seek(0, os.SEEK_END)

    def _loop(self) -> None:
        last_check = 0.0
        while True:
            try:
                now = time.time()
                if self.fh is None or now - last_check > 5:
                    last_check = now
                    try:
                        newest = mapbuild_live.LogSource._newest()
                    except SystemExit:
                        newest = None
                    if newest is not None and (self.fh is None or newest != self.path or newest.stat().st_size < self.fh.tell()):
                        self._open_newest()
                if self.fh is None:
                    time.sleep(1)
                    continue
                got = False
                while True:
                    where = self.fh.tell()
                    line = self.fh.readline()
                    if not line:
                        break
                    if not line.endswith("\n"):
                        self.fh.seek(where)
                        break
                    got = True
                    if '"udp_recv"' in line and "compact_udp25" in line:
                        self._pose(line)
                if not got:
                    time.sleep(0.05)
            except Exception:  # noqa: BLE001 - keep watching whatever happens
                time.sleep(1)

    def _pose(self, line: str) -> None:
        try:
            e = json.loads(line)
            p = bytes.fromhex(e["preview_hex"])
        except (ValueError, KeyError):
            return
        if len(p) != 43:
            return
        fr = b"\x02" + p[5:43]
        if not fr[3] & 0x80 or (fr[38] & 0x0F) not in (2, 4):
            return
        import math
        import struct

        q = struct.unpack("<4e", fr[16:24])
        n = math.sqrt(sum(c * c for c in q)) or 1.0
        q = tuple(c / n for c in q)
        t = e["time_ns"] / 1e9
        ip = str(e.get("peer", "")).split(":")[0]
        s = self.state.setdefault(ip, {})
        if "q" in s and t - s["t"] >= 0.05:
            dot = abs(sum(a * b for a, b in zip(q, s["q"])))
            angle = math.degrees(2 * math.acos(min(1.0, dot)))
            if angle / (t - s["t"]) >= self.SHAKE_DEG_PER_S:
                s["until"] = time.time() + self.HOLD_S
            s["q"], s["t"] = q, t
        elif "q" not in s:
            s["q"], s["t"] = q, t


motion = None


def _candidate_bridge_keys() -> list[str]:
    paths = [BRIDGE / "configs" / "http_api_key.txt"]
    env_bridge = os.environ.get("UTK_BRIDGE_DIR")
    if env_bridge:
        paths.insert(0, Path(env_bridge) / "configs" / "http_api_key.txt")
    keys: list[str] = []
    for p in paths:
        try:
            k = p.read_text(encoding="utf-8").strip()
            if k and k not in keys:
                keys.append(k)
        except OSError:
            pass
    return keys or [""]


def bridge(method: str, path: str, body: dict | None = None, timeout: float = 3.0):
    # Windows tries a closed port for two seconds, longer than the desktop program waits for an answer
    try:
        socket.create_connection(("127.0.0.1", 19006), timeout=0.3).close()
    except OSError as exc:
        return 0, {"ok": False, "error": f"bridge not reachable: {exc}"}
    payload = None if body is None else json.dumps(body).encode("utf-8")
    last = (0, {"ok": False, "error": "bridge not reachable"})
    for key in _candidate_bridge_keys():
        req = urllib.request.Request(
            BRIDGE_API + path,
            data=payload,
            method=method,
            headers={"Authorization": f"Bearer {key}", "Content-Type": "application/json"},
        )
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return resp.status, json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            try:
                parsed = json.loads(exc.read().decode("utf-8"))
            except Exception:
                parsed = {"ok": False, "error": str(exc)}
            last = (exc.code, parsed)
            if exc.code in (401, 403):
                continue
            return last
        except (urllib.error.URLError, OSError, TimeoutError) as exc:
            return 0, {"ok": False, "error": f"bridge not reachable: {exc}"}
    return last


def describe_message(text: str) -> str:
    if not text:
        return ""
    if text.startswith("MS"):
        try:
            map_id, status = text[2:].split(",")
            return {
                "1": "有地图", "2": "没有地图", "3": "新地图已建立", "4": "地图已保存", "5": "地图保存失败",
                "6": "地图已加载", "7": "地图对不上", "8": "特征太少", "9": "建图：等待静止", "10": "建图中",
            }.get(status, text) + ("" if map_id == "-1" else f"（地图 {map_id}）")
        except ValueError:
            return text
    if text == "p83:0:0":
        return "丢失追踪"
    if text == "p83:0:8":
        return "已定位"
    if text.startswith("AHT"):
        return "闪灯"
    if text.startswith("NAV"):
        return "固件 " + text[3:]
    return text


def devices() -> dict:
    code, status = bridge("GET", "/status")
    if code != 200:
        return {
            "service": False, "debug": False, "devices": [], "error": status.get("error", ""),
            "apiVersion": API_VERSION, "poseOutput": {"mode": pose_output.mode, "active": False, "pending": False, "problem": ""},
        }
    code, data = bridge("GET", "/devices")
    rows = []
    for d in data.get("devices", []) if code == 200 else []:
        pose = str(d.get("PoseStatus") or "")
        nib = -1
        if pose.startswith("0x"):
            try:
                nib = int(pose[2:4], 16) & 0x0F
            except ValueError:
                pass
        age = float(d.get("LastPoseAgeMs") or 0)
        if d.get("State") == "udp_pose_active" or (nib >= 0 and age < 6000):
            track = {2: "tracking", 4: "tracking", 3: "lost"}.get(nib, "nodata")
        else:
            track = "nodata"
        fw = str(d.get("Firmware") or "")
        rows.append({
            "ip": d.get("IP"),
            "serial": d.get("TrackerSN") or "",
            "firmware": fw.split(".")[-1] if fw else "",
            "battery": d.get("BatteryPercent"),
            "track": track,
            "positionValid": nib == 2 and age < 6000,
            "last": d.get("LastCommand") or "",
            "lastText": describe_message(str(d.get("LastCommand") or "")),
            "shaking": bool(d.get("Shaking")) or bool(motion and motion.shaking(str(d.get("IP")))),
        })
    rows.sort(key=lambda r: r["serial"] or r["ip"] or "")
    return {
        "service": True, "debug": bool(status.get("debug_log") or status.get("utkhub_ext")), "devices": rows,
        "mapSyncReady": bool(status.get("map_sync_host_override") and (status.get("debug_log") or status.get("utkhub_ext"))),
        "mapsSupported": bridge_takes_map_commands(),
        "apiVersion": API_VERSION, "poseOutput": pose_output.state(status),
    }


class PoseOutput:
    """How the poses get from the bridge into SteamVR.

    relay   bridge -> UtkPoseRelay.exe (adds the space calibration) -> SteamVR driver. No SpaceCalibrator needed.
    driver  bridge -> SteamVR driver, as the bridge does by itself; SpaceCalibrator's driver adds the calibration.

    The relay is used through a config file of our own (server.utkhub.json), so a bridge that is started with its own
    scripts keeps sending directly. If anything the relay needs is missing, the service starts in the direct way.
    """

    LISTEN = 5567
    NEW_DRIVER = "SteamVR 驱动刚注册，重启一次服务后可用"

    def __init__(self, data_dir: Path | None = None, bridge_dir: Path | None = None, openvr_paths: Path | None = None):
        local = Path(os.environ.get("LOCALAPPDATA", str(ROOT)))
        self.bridge_dir = bridge_dir or BRIDGE
        self.file = (data_dir or local / "UTK Hub") / "pose_relay.json"
        self.openvr_paths = openvr_paths or local / "openvr" / "openvrpaths.vrpath"
        self.problem = ""

    @staticmethod
    def _read(path: Path) -> dict:
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig") or "{}")
            return data if isinstance(data, dict) else {}
        except (OSError, ValueError):
            return {}

    def _write(self, **changes) -> None:
        data = {"mode": "relay", "enabled": False, "listen": self.LISTEN, "forward": 5557, **self._read(self.file), **changes}
        self.file.parent.mkdir(parents=True, exist_ok=True)
        tmp = self.file.with_suffix(".tmp")
        tmp.write_text(json.dumps(data), encoding="utf-8")
        os.replace(tmp, self.file)

    @property
    def mode(self) -> str:
        return "driver" if self._read(self.file).get("mode") == "driver" else "relay"

    def set_mode(self, mode: str) -> None:
        self._write(mode=mode)

    @staticmethod
    def exe() -> Path | None:
        for p in (HERE / "overlay" / "UtkPoseRelay.exe", HERE.parent / "overlay" / "UtkPoseRelay.exe"):
            if p.is_file():
                return p
        return None

    def driver_settings(self) -> tuple[int, bool] | None:
        """UDP port this bridge's SteamVR driver listens on, and whether it looks ahead by itself; None when it is not registered yet.

        With its own route ("auto") the bridge registers the driver, so without it we must not use ours."""
        ours = os.path.normcase(os.path.abspath(self.bridge_dir / "steamvr_driver" / "build" / "utk_wifi_tracker"))
        for folder in self._read(self.openvr_paths).get("external_drivers") or []:
            package = Path(str(folder))
            if os.path.normcase(os.path.abspath(package)) != ours:
                continue
            settings = self._read(package / "resources" / "settings" / "default.vrsettings")
            try:
                own = settings["driver_utk_wifi_tracker"]
                port = int(own["udp_port"])
            except (KeyError, TypeError, ValueError):
                continue
            if 0 < port < 65536:
                return port, bool(own.get("prediction_enabled", False))
        return None

    def alive(self) -> bool:
        return self._ask(1)

    def _ask(self, op: int) -> bool:
        """op 1: does the relay answer?  3: tell it to end."""
        listen = int(self._read(self.file).get("listen") or self.LISTEN)
        request = struct.pack("<4sBBHB7d", b"UTKC", 1, op, 1, 0, 1.0, 0, 0, 0, 0, 0, 0)
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
                s.settimeout(0.2)
                s.connect(("127.0.0.1", listen))
                s.send(request)
                return s.recv(256)[:4] == b"UTKR"
        except OSError:
            return False

    def start_relay(self) -> bool:
        exe = self.exe()
        if exe is None:
            return False
        try:
            subprocess.Popen(
                [str(exe)], cwd=str(exe.parent), creationflags=_NO_WINDOW,
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            )
        except OSError:
            return False
        for _ in range(15):
            if self.alive():
                return True
            time.sleep(0.1)
        return False

    def stop_relay(self) -> None:
        self._write(enabled=False)      # so that neither watch() nor the VR overlay starts it again
        self._ask(3)

    def prepare(self) -> list[str]:
        """Called right before the service starts; returns extra arguments for StartService."""
        try:
            return self._prepare()
        except (OSError, TypeError, ValueError) as exc:
            self.problem = f"位置转发设置失败：{exc}"
            return []

    def _prepare(self) -> list[str]:
        self.problem = ""
        if self.mode == "driver":
            self.stop_relay()
            return []
        config_dir = self.bridge_dir / "configs"
        config = self._read(config_dir / "server.json")
        route = str(config.get("pose_forward_serial_route", "auto")).strip().lower()
        port, predicts = None, False
        if self.exe() is None:
            self.problem = "找不到 UtkPoseRelay.exe"
        elif route not in ("", "auto"):
            self.problem = "server.json 里自定义了 pose_forward_serial_route"
        else:
            port, predicts = self.driver_settings() or (None, False)
            if port is None:
                self.problem = self.NEW_DRIVER
        if port is not None and port == self.LISTEN:
            port, self.problem = None, f"SteamVR 驱动占用了端口 {self.LISTEN}"
        if port is not None:
            if self._read(self.file).get("forward") != port and self._ask(3):
                time.sleep(0.5)     # a relay that still runs sends to the old port
            # The driver needs the rate of turning as it was measured if it uses it itself
            self._write(enabled=True, listen=self.LISTEN, forward=port, fixTurn=not predicts)
            if not (self.alive() or self.start_relay()):
                port, self.problem = None, "位置转发程序没有启动"
        if port is None:
            self._write(enabled=False)
            return []
        config.update(pose_forward_serial_route=f"127.0.0.1:{self.LISTEN}", pose_forward_format="binary")
        # The bridge's default ("paced") holds some poses back for a timer; when the WiFi jitters, they come out up to 20 ms late and
        # after newer ones (17-27 % of them in our test), and the tracker jumps back and forth. Sent at once they keep their order.
        config.setdefault("forward_burst_mode", "all")
        ours = config_dir / "server.utkhub.json"
        ours.write_text(json.dumps(config, indent=2), encoding="utf-8")
        return ["-Config", str(ours)]

    def waits_for_driver(self) -> bool:
        """The service was started without the relay only because its driver was not registered, and now it is."""
        return self.mode == "relay" and self.problem == self.NEW_DRIVER and self.driver_settings() is not None

    def state(self, bridge_status: dict) -> dict:
        route = str((bridge_status.get("pose_forward") or {}).get("serial_route") or "")
        json_poses = (bridge_status.get("pose_forward") or {}).get("format") == "json"
        active = route.endswith(f":{self.LISTEN}") and not json_poses
        mode = self.mode
        return {"mode": mode, "active": active, "pending": (mode == "relay") != active, "problem": self.problem}

    def watch(self) -> None:
        """Starts the relay again should it ever stop while the bridge is sending to it."""
        while True:
            time.sleep(1.5)
            try:
                if not self._read(self.file).get("enabled") or self.alive() or _service_job["busy"]:
                    continue
                with socket.create_connection(("127.0.0.1", 19006), timeout=0.5):
                    pass
                self.start_relay()
            except OSError:
                pass


pose_output = PoseOutput()


def bridge_takes_map_commands() -> bool:
    """Map transfers and room scans need the /raw interface: our extension (bridge_ext) or a bridge that has its own."""
    return setup_guide.bridge_kind(BRIDGE) in ("extension", "custom")


def service_python() -> str:
    """The Python the bridge will use: its own choice, or ours when it would not find one."""
    bundled = Path.home() / ".cache" / "codex-runtimes" / "codex-primary-runtime" / "dependencies" / "python" / "python.exe"
    if bundled.is_file():
        return str(bundled)
    found = shutil.which("python")
    return found if found and "windowsapps" not in found.lower() else sys.executable


def python_argument() -> list[str]:
    return ["-Python", sys.executable] if service_python() == sys.executable else []


_firewall = {"at": 0.0, "state": (None, False)}


def guide_facts(seen: dict) -> dict:
    """seen: what the desktop program knows about SteamVR (see GuidePanel.cs)."""
    now = devices()
    rows = now["devices"]
    online = [d for d in rows if d["track"] != "nodata"]
    tracking = [d for d in online if d["positionValid"]]
    ips = detect_lan_ips()
    if online:
        setup_memory.note(everOnline=True, pcIp=_detect_bridge_ip_for(online[0]["ip"]))
    if tracking:
        setup_memory.note(everTracked=True)
    memory = setup_memory.read()
    if time.time() - _firewall["at"] > 4:
        try:
            _firewall["state"] = setup_guide.firewall_state(setup_guide.read_firewall_rules(), service_python())
        except OSError:
            _firewall["state"] = (None, False)
        _firewall["at"] = time.time()
    has_bridge, has_adb = APP.is_file(), find_adb() is not None
    zip_bridge = None if has_bridge else setup_guide.find_download(setup_guide.BRIDGE_MARKS, ("*[Uu]ltimate*[Ww]ifi*.zip",))
    zip_adb = None if has_adb else setup_guide.find_download(setup_guide.ADB_MARKS, ("*platform-tools*.zip",))
    return {
        "bridge": has_bridge, "bridgeKind": setup_guide.bridge_kind(BRIDGE), "skipMaps": bool(memory.get("skipMaps")),
        "bridgeSource": str(zip_bridge or ""), "adb": has_adb, "adbSource": str(zip_adb or ""),
        **setup_guide.steamvr_state(pose_output.openvr_paths, BRIDGE / "steamvr_driver" / "build" / "utk_wifi_tracker"),
        "service": now["service"], "serviceBusy": _service_job["busy"], "serviceError": _service_job["error"],
        "firewallAllowed": _firewall["state"][0], "firewallBlocked": _firewall["state"][1], "python": service_python(),
        "ips": ips, "savedIp": memory.get("pcIp", ""), "written": bool(memory.get("written")), "mapped": bool(memory.get("mapped")),
        "everOnline": bool(memory.get("everOnline")), "everTracked": bool(memory.get("everTracked")),
        "online": len(online), "tracking": len(tracking), "maps": bridge_takes_map_commands(),
        "calibratedBefore": (setup_memory.file.parent / "space_cal_profile.json").is_file(),
        "vr": bool(seen.get("vr")), "viveHub": bool(seen.get("viveHub")), "vrTrackers": seen.get("vrTrackers"), "applied": int(seen.get("applied") or 0),
    }


def guide(seen: dict, want_report: bool = False) -> dict:
    facts = guide_facts(seen)
    result = setup_guide.plan(facts)
    if result["current"] < 0:
        setup_memory.note(done=True)
    if want_report:
        win = sys.getwindowsversion() if sys.platform == "win32" else None
        result["report"] = setup_guide.report(facts, result, {
            "UTK Hub": VERSION, "Windows": f"{win.major}.{win.minor}.{win.build}" if win else sys.platform,
            "Python": sys.version.split()[0], "服务": _service_job["last"] or "这次还没有启动过", "校准转发": pose_output.problem or pose_output.mode,
        })
    return {"ok": True, **result}


def guide_action(body: dict) -> dict:
    kind, path = str(body.get("action", "")), str(body.get("path", ""))
    if kind in ("mapped", "written", "skipMaps"):
        setup_memory.note(**{kind: True})
        return {"ok": True}
    if kind == "installBridge":
        source = Path(path) if path else setup_guide.find_download(setup_guide.BRIDGE_MARKS, ("*[Uu]ltimate*[Ww]ifi*.zip",))
        if source is None:
            return {"ok": False, "error": "没有找到下载好的压缩包，请先下载。"}
        result = setup_guide.install_zip(source, setup_guide.BRIDGE_MARKS, BRIDGE, "桥接程序")
        if result["ok"] and setup_guide.bridge_kind(BRIDGE) == "plain":
            setup_guide.add_extension(BRIDGE, EXTENSION)       # if that fails, the next step of the guide says why
        return result
    if kind in ("addExtension", "removeExtension"):
        with _lock:
            if map_sync_active() or pc_map_active() or room_active() or _service_job["busy"]:
                return {"ok": False, "error": "请等待当前的地图、房间或服务操作结束。"}
            result = setup_guide.add_extension(BRIDGE, EXTENSION) if kind == "addExtension" else setup_guide.remove_extension(BRIDGE)
            if result["ok"] and kind == "removeExtension":
                setup_memory.note(skipMaps=True)
            if result["ok"] and bridge("GET", "/status")[0] == 200:
                run_app("StopService", "StartService")
        return result
    if kind == "installAdb":
        source = Path(path) if path else setup_guide.find_download(setup_guide.ADB_MARKS, ("*platform-tools*.zip",))
        if source is None:
            return {"ok": False, "error": "没有找到下载好的压缩包，请先下载。"}
        return setup_guide.install_zip(source, setup_guide.ADB_MARKS, ROOT / "platform-tools", " Windows 版的 SDK Platform-Tools")
    return {"ok": False, "error": "未知操作"}


def run_app(*actions: str) -> None:
    """Run the WiFi solution CLI in the background: StartService, StopService, or both in turn."""
    _service_job["busy"] = True

    def job():
        action = ""
        try:
            env = dict(os.environ)
            queue = list(actions)
            if "StartService" in queue and not (BRIDGE / "steamvr_driver" / "build" / "utk_wifi_tracker" / "bin").is_dir():
                queue.insert(queue.index("StartService"), "BuildDriver")        # first start: put the SteamVR driver in place
            restarted = False
            while queue:
                action = queue.pop(0)
                extra = []
                if action == "StartService":
                    # -DebugLog only for a bridge with its own /raw interface, which needs it. The original one switches to JSON poses,
                    # unpaced, with it, whatever the config says; the pose relay cannot correct those.
                    kind = setup_guide.bridge_kind(BRIDGE)
                    if kind == "extension":
                        setup_guide.add_extension(BRIDGE, EXTENSION)       # up to date with this UTK Hub
                    extra = [*(["-DebugLog"] if kind == "custom" else []), *pose_output.prepare(), *python_argument()]
                began = time.time()
                proc = subprocess.run(
                    ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(APP), "-Action", action, *extra],
                    stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), env=env, timeout=90,
                )
                _service_job["last"] = f"{action}: exit {proc.returncode}"
                if action != "StopService":
                    _service_job["error"] = setup_guide.explain_service_log(setup_guide.newest_start_log(BRIDGE, began)) if proc.returncode else ""
                    if proc.returncode:
                        break
                if action == "StartService" and not restarted and pose_output.waits_for_driver():
                    restarted = True        # the bridge has just registered its driver: now our relay can be used
                    queue = ["StopService", "StartService"]
                if action == "StopService" and not queue and bridge("GET", "/status")[0] != 200:
                    pose_output.stop_relay()
        except Exception as exc:  # noqa: BLE001
            _service_job["last"] = f"{action}: {exc}"
        finally:
            _service_job["busy"] = False

    threading.Thread(target=job, daemon=True).start()


class RoomSetup:
    """Calibrate a room on one tracker, then copy its saved map in sequence."""

    def __init__(self, builder, source, receivers):
        self.builder = builder
        self.source = source
        self.receivers = [
            {"ip": d["ip"], "serial": d["serial"], "state": "waiting", "text": "等待校准完成"}
            for d in receivers
        ]
        self.cancelled = threading.Event()
        self.sync = None
        self.stage = "calibrating"
        self.text = ""
        self.error = ""
        self.active = True

    def snapshot(self):
        result = dict(self.builder.state)
        if self.stage != "calibrating":
            result.update(stage=self.stage, text=self.text, lost=False)
        receivers = [dict(row) for row in self.receivers]
        if self.sync is not None:
            for row in receivers:
                if row["state"] == "copying":
                    row["text"] = self.sync.state["text"]
        return dict(result, active=self.active, ip=self.source["ip"], error=self.error, receivers=receivers)

    def cancel(self):
        self.cancelled.set()
        self.builder.cancelled = True
        if self.sync is not None:
            self.sync.cancelled.set()

    def _calibrate(self):
        builder = self.builder
        try:
            builder.run()
            if builder.state["result"] != "ok":
                self.error = "未确认新地图已保存并加载。"
        except (Exception, SystemExit) as exc:
            self.error = "已取消校准。" if self.cancelled.is_set() else str(exc)
            builder.out.line(f"STOP: {exc}")
        finally:
            try:
                if builder.map_mode_entered:
                    self.stage = "source_ready"
                    self.text = "正在恢复地图源的日常追踪…"
                    failures = []
                    for command in ("FW2", "ATM21"):
                        try:
                            send_tracker(self.source["ip"], command)
                        except (OSError, RuntimeError) as exc:
                            failures.append(str(exc))
                    if failures:
                        raise RuntimeError(" ".join(failures))
                    if not self.error and not self.cancelled.is_set():
                        builder.wait(1.5, max_gap=None)
                        builder.status = None
                        if not builder.wait_until(builder.tracking, 35, max_gap=None):
                            raise RuntimeError("地图源尚未恢复有效追踪。")
            except (OSError, RuntimeError, SystemExit) as exc:
                reason = "已取消校准。" if self.cancelled.is_set() else str(exc)
                self.error = (self.error + " " + reason).strip()
            finally:
                builder.src.fh.close()
                builder.out.close()

    def _copy_maps(self):
        self.stage = "sync"
        total = len(self.receivers)
        for number, receiver in enumerate(self.receivers, 1):
            if self.cancelled.is_set():
                return
            by_serial = {row["serial"]: row for row in devices()["devices"]}
            source = by_serial.get(self.source["serial"], {})
            target = by_serial.get(receiver["serial"], {})
            if not source.get("positionValid"):
                receiver.update(state="failed", text="地图源当前无法定位。")
                continue
            if target.get("track") not in ("tracking", "lost"):
                receiver.update(state="skipped", text="设备不在线，未分发。")
                continue
            receiver.update(ip=target["ip"], state="copying", text="正在建立地图会话…")
            self.text = f"正在分发地图 · {number} / {total}"
            try:
                job = make_map_sync(source["ip"], target["ip"], localize_timeout=12)
                with _lock:
                    if self.cancelled.is_set():
                        job.cancelled.set()
                    self.sync = job
                job.run()
                success = job.state.get("received", False)
                if job.state.get("error"):
                    state = "cancelled" if self.cancelled.is_set() else "failed"
                elif job.state.get("localized"):
                    state = "done"
                else:
                    state = "received"
                receiver.update(state=state, text=job.state["text"], received=success)
            except (OSError, RuntimeError) as exc:
                receiver.update(state="failed", text=str(exc))
            finally:
                self.sync = None

    def run(self):
        try:
            self._calibrate()
            if not self.error and not self.cancelled.is_set() and self.receivers:
                self._copy_maps()
        except Exception as exc:  # noqa: BLE001 - make the final state visible on unexpected errors
            self.error = str(exc)
        finally:
            if self.error or self.cancelled.is_set():
                for row in self.receivers:
                    if row["state"] == "waiting":
                        row.update(state="skipped", text="本次未分发。")
            if self.cancelled.is_set():
                self.stage = "cancelled"
                self.text = self.error or "已取消剩余分发。"
            elif self.error:
                self.stage = "failed"
                self.text = self.error
            else:
                self.stage = "done"
                sent = sum(row.get("received", False) for row in self.receivers)
                pending = sum(row["state"] == "received" for row in self.receivers)
                if self.receivers:
                    self.text = f"地图已保存，已分发 {sent} / {len(self.receivers)} 台。"
                    if pending:
                        self.text += f" {pending} 台待重新定位。"
                else:
                    self.text = "房间校准完成，地图已保存。"
            self.active = False


def mapbuild_state() -> dict:
    with _lock:
        return _room.snapshot() if _room is not None else {"active": False, "ip": "", "receivers": []}


def room_active() -> bool:
    return _room is not None and _room.active


def start_mapbuild(ip: str, resume: bool, receivers: list[str], country: str = "") -> dict:
    global _room
    if ip in receivers or len(set(receivers)) != len(receivers):
        return {"ok": False, "error": "地图源和接收设备不能重复。"}
    cc = (country or os.environ.get("UTK_COUNTRY") or "CN").strip().upper()[:2] or "CN"
    with _lock:
        if room_active() or map_sync_active() or pc_map_active() or _service_job["busy"]:
            return {"ok": False, "error": "请等待当前操作结束。"}
        current = devices()
        if not bridge_takes_map_commands():
            return {"ok": False, "error": NO_MAPS}
        if not current.get("debug"):
            return {"ok": False, "error": "请先启动支持房间校准的桥接服务。"}
        if receivers and not current.get("mapSyncReady"):
            return {"ok": False, "error": "桥接服务暂不支持地图分发。"}
        by_ip = {d["ip"]: d for d in current["devices"]}
        source = by_ip.get(ip)
        if not source or source["track"] not in ("tracking", "lost") or not source["serial"]:
            return {"ok": False, "error": "请唤醒地图源后再试。"}
        targets = [by_ip.get(address) for address in receivers]
        if any(not d or not d["serial"] or d["track"] not in ("tracking", "lost") for d in targets):
            return {"ok": False, "error": "选中的接收设备有离线的，请唤醒后再试。"}
        args = argparse.Namespace(ip=ip, resume=resume, replay=None, no_send=False, mute=False, country=cc)
        try:
            builder = mapbuild_live.Run(args)
        except (OSError, SystemExit) as exc:
            return {"ok": False, "error": str(exc)}
        job = RoomSetup(builder, source, targets)
        _room = job
        threading.Thread(target=job.run, daemon=True).start()
        return {"ok": True}


def pc_map_active() -> bool:
    return _pc_map_job is not None and _pc_map_job.state.get("active", False)


def _classify_map_folder(folder: Path, manifest: dict) -> tuple[str, str, str]:
    """Classify a saved map directory into ('fused' | 'pulled' | 'legacy', cn_label, serial_hint)."""
    rel_parts = [p.lower() for p in folder.relative_to(MAP_BACKUP_ROOT).parts]
    cat = str(manifest.get("category") or "").strip().lower()
    src_merged = int(manifest.get("sources_merged") or 0)
    serial = str(manifest.get("source_serial") or "").strip()
    if not serial and folder.name.upper().startswith("FA") and len(folder.name) >= 10:
        serial = folder.name

    if cat in ("fused", "pulled", "legacy"):
        pass
    elif any("01-融合地图" in p for p in rel_parts) or src_merged >= 2 or "merged" in folder.name.lower():
        cat = "fused"
    elif "fused" in folder.name.lower():
        cat = "fused" if src_merged != 1 else "pulled"
    elif any(p in ("02-单台拉取", "pulled") or p.startswith("wifi-pull-") for p in rel_parts) or serial:
        cat = "pulled"
    else:
        cat = "legacy"

    if cat == "fused":
        n = max(1, src_merged) if src_merged else 2
        return "fused", f"融合({n}台)", serial
    if cat == "pulled":
        return "pulled", f"单台({serial[-4:]})" if serial else "单台拉取", serial
    return "legacy", "历史备份", serial


def list_pc_maps(category_filter: str = "all") -> list[dict]:
    if not MAP_BACKUP_ROOT.is_dir():
        return []
    found: list[dict] = []
    for gen in MAP_BACKUP_ROOT.rglob("general.db"):
        folder = gen.parent
        # Skip hidden staging directories
        if any(part.startswith(".") for part in folder.relative_to(MAP_BACKUP_ROOT).parts):
            continue
        try:
            meta = pc_map_merger.read_map_meta(folder)
        except Exception:
            continue
        manifest = {}
        mf = folder / "manifest.json"
        if mf.is_file():
            try:
                manifest = json.loads(mf.read_text(encoding="utf-8"))
            except Exception:
                manifest = {}

        cat, tag, serial = _classify_map_folder(folder, manifest)
        if category_filter and category_filter != "all" and cat != category_filter:
            continue

        total_bytes = sum(
            p.stat().st_size for p in (meta["general_db"], meta["map_db"], meta["kf_db"]) if p.is_file()
        )
        mtime = max(p.stat().st_mtime for p in (meta["general_db"], meta["map_db"], meta["kf_db"]))
        rel = str(folder.relative_to(MAP_BACKUP_ROOT))
        has_gravity = (folder / "gravity_info.bin").is_file()
        conf = manifest.get("confidence_score")
        conf_str = f" · 评分{conf}" if conf is not None else ""
        src_serials = manifest.get("source_serials") if isinstance(manifest.get("source_serials"), list) else ([serial] if serial else [])
        short_uuid = meta["uuid"][:8] if meta["uuid"] else "无"
        time_short = time.strftime("%m-%d %H:%M", time.localtime(mtime))
        label = f"[{tag}] 地图 {meta['map_id']} · {meta['good_kfs']}帧/{meta['good_mps']}点{conf_str} · {time_short}"
        grav_tag = "重力✓" if has_gravity else "无重力(默认)"
        summary = f"地图 {meta['map_id']} · {tag} · {meta['good_kfs']}帧/{meta['good_mps']}点{conf_str} · {grav_tag} · UUID {short_uuid}…"
        found.append(
            {
                "path": str(folder),
                "rel": rel,
                "label": label,
                "summary": summary,
                "category": cat,
                "categoryLabel": tag,
                "serial": serial,
                "sourceSerials": src_serials,
                "mapId": meta["map_id"],
                "uuid": meta["uuid"],
                "shortUuid": short_uuid,
                "createSysTime": meta.get("create_sys_time", ""),
                "keyframes": meta["good_kfs"],
                "mappoints": meta["good_mps"],
                "confidence": conf,
                "hasGravity": has_gravity,
                "merged": cat == "fused",
                "sourcesMerged": int(manifest.get("sources_merged", 1)),
                "sizeMb": round(total_bytes / (1024 * 1024), 1),
                "updatedAt": time.strftime("%Y-%m-%d %H:%M", time.localtime(mtime)),
                "mtime": mtime,
            }
        )

    # Sort newest first; guarantee fused maps are never crowded out by dozens of single-tracker pulls
    found.sort(key=lambda x: x["mtime"], reverse=True)
    fused_items = [x for x in found if x["category"] == "fused"][:50]
    other_items = [x for x in found if x["category"] != "fused"][:70]
    combined = fused_items + other_items
    combined.sort(key=lambda x: x["mtime"], reverse=True)
    return combined[:120]


class PcMapJob:
    def __init__(self, kind: str, fn):
        self.kind = kind
        self.fn = fn
        self.cancelled = threading.Event()
        self.logs: list[str] = []
        self.state: dict = {
            "active": True,
            "kind": kind,
            "text": "准备中…",
            "percent": 0,
            "error": "",
            "done": False,
            "resultPath": "",
            "resultCategory": "",
            "logs": [],
        }

    def set_result(self, path: Path, category: str):
        st = dict(self.state)
        st["resultPath"] = str(path)
        st["resultCategory"] = category
        self.state = st

    def update(self, text: str, percent: int | None = None, log_line: str | None = None):
        if log_line:
            ts = time.strftime("%H:%M:%S")
            self.logs.append(f"[{ts}] {log_line}")
            if len(self.logs) > 60:
                self.logs = self.logs[-60:]
        st = dict(self.state)
        st["text"] = text
        if percent is not None:
            st["percent"] = max(0, min(100, int(percent)))
        st["logs"] = list(self.logs)
        self.state = st

    def run(self):
        try:
            self.fn(self)
            if self.cancelled.is_set():
                self.state = {**self.state, "active": False, "done": False, "text": "已取消。", "logs": list(self.logs)}
            else:
                self.state = {**self.state, "active": False, "done": True, "percent": 100, "logs": list(self.logs)}
        except Exception as exc:  # noqa: BLE001
            self.update(f"失败：{exc}", log_line=f"错误：{exc}")
            self.state = {**self.state, "active": False, "done": False, "error": str(exc), "logs": list(self.logs)}


def _detect_bridge_ip_for(target_ip: str) -> str:
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as route:
        route.connect((target_ip, 9005))
        return route.getsockname()[0]


def _start_pc_map_job(kind: str, fn) -> dict:
    global _pc_map_job
    with _lock:
        if pc_map_active() or map_sync_active() or room_active() or _service_job["busy"]:
            return {"ok": False, "error": "请等待当前操作结束。"}
        job = PcMapJob(kind, fn)
        _pc_map_job = job
        threading.Thread(target=job.run, daemon=True).start()
        return {"ok": True}


def _pull_many_parallel(
    targets: list[dict],
    base_dir: Path,
    job: PcMapJob,
    pct_start: int,
    pct_end: int,
    max_concurrency: int = 10,
) -> list[dict]:
    """Pull maps from up to max_concurrency trackers in parallel over Wi-Fi.

    Returns a list of {"device": d, "dir": out_dir, "meta": res} for every tracker that succeeded.
    """
    pulled_items: list[dict] = []
    done_cnt = 0
    total = max(1, len(targets))

    async def _runner():
        nonlocal done_cnt
        sem = asyncio.Semaphore(max(1, min(10, max_concurrency)))

        async def _one(d: dict, idx: int):
            nonlocal done_cnt
            if job.cancelled.is_set():
                return
            if idx > 0:
                await asyncio.sleep(idx * 0.25)
            ip = d["ip"]
            sn = d.get("serial") or ip
            out_dir = base_dir / sn
            async with sem:
                if job.cancelled.is_set():
                    return
                job.update(
                    f"正在并发拉取 {len(targets)} 台设备的地图（已完成 {done_cnt}/{total}）…",
                    pct_start + int(done_cnt * (pct_end - pct_start) / total),
                    f"开始拉取 {sn} ({ip})",
                )
                try:
                    res = await pc_map_puller.pull_map_from_tracker(ip, out_dir)
                    # Tag pulled manifest with explicit category & source serial for clean classification
                    mf = out_dir / "manifest.json"
                    if mf.is_file():
                        try:
                            mdata = json.loads(mf.read_text(encoding="utf-8"))
                            mdata["category"] = "pulled"
                            mdata["source_serial"] = sn
                            mdata["source_ip"] = ip
                            mf.write_text(json.dumps(mdata, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
                        except Exception:
                            pass
                    pulled_items.append({"device": d, "dir": out_dir, "meta": res})
                    done_cnt += 1
                    job.update(
                        f"并发拉取中（已完成 {done_cnt}/{total}）：{sn} 地图 {res['map_id']}",
                        pct_start + int(done_cnt * (pct_end - pct_start) / total),
                        f"拉取成功 {sn} -> 地图 {res['map_id']} ({res['keyframes']}帧/{res['mappoints']}点)",
                    )
                except Exception as exc:
                    done_cnt += 1
                    job.update(
                        f"并发拉取中（{done_cnt}/{total}），跳过 {sn}",
                        pct_start + int(done_cnt * (pct_end - pct_start) / total),
                        f"拉取失败跳过 {sn}：{exc}",
                    )

        await asyncio.gather(*(_one(d, i) for i, d in enumerate(targets)))

    asyncio.run(_runner())
    return pulled_items


def _push_many_parallel(
    targets: list[dict],
    map_dir: Path,
    map_id: int,
    job: PcMapJob,
    pct_start: int,
    pct_end: int,
    max_concurrency: int = 10,
) -> int:
    """Push one strictly-verified map to up to max_concurrency trackers simultaneously over Wi-Fi."""
    if not targets:
        return 0

    # Hard pre-push verification: integrity check + map_id match + SHA-256 checksums!
    job.update(f"回灌前校验地图 {map_id} 完整性与哈希…", pct_start, f"回灌前校验 {map_dir.name}")
    ver_id, ver_uuid, _g, _m, _k = pc_map_server.inspect_map_dir(map_dir, verify_integrity=True)
    if ver_id != map_id:
        raise RuntimeError(f"回灌中止：期望地图 {map_id}，实际目录为地图 {ver_id}，防错拦截！")
    has_grav = (map_dir / "gravity_info.bin").is_file()
    if not has_grav:
        job.update(f"提示：该地图缺少 gravity_info.bin，将使用默认重力参数。", pct_start, "警告：缺少 gravity_info.bin，使用默认模板")

    by_ip = {d["ip"]: (d.get("serial") or d["ip"]) for d in targets}
    listen_ip = _detect_bridge_ip_for(targets[0]["ip"])
    ips = [d["ip"] for d in targets]
    done_cnt = 0
    ok_cnt = 0
    total = len(ips)

    job.update(
        f"正在同时向 {total} 台设备灌入地图 {ver_id}（UUID {str(ver_uuid)[:8]}…）",
        pct_start,
        f"校验通过 -> 并发灌图 {ver_id} (UUID {str(ver_uuid)[:8]}…) -> {total} 台 ({', '.join(by_ip.values())})",
    )

    def _on_done(res: dict):
        nonlocal done_cnt, ok_cnt
        done_cnt += 1
        ip = res["receiver"]
        sn = by_ip.get(ip, ip)
        pct = pct_start + int(done_cnt * (pct_end - pct_start) / max(1, total))
        err = res.get("error", "")
        if res.get("received") and not err:
            ok_cnt += 1
            if res.get("skipped_same_uuid"):
                st = "设备已是同版地图（免重复传输）"
            else:
                st = "三库已校验并重新定位" if res.get("localized") else "三库已接收，轻晃即可定位"
            job.update(f"并发灌图中（{done_cnt}/{total}）：{sn} {st}", pct, f"完成灌图 -> {sn} ({st})")
        elif res.get("received") and err:
            job.update(f"并发灌图中（{done_cnt}/{total}）：{sn} 恢复异常", pct, f"警告 -> {sn} 已收图但恢复失败: {err}")
        else:
            job.update(f"并发灌图中（{done_cnt}/{total}）：{sn} 失败", pct, f"灌图失败 -> {sn}: {err or '未确认收图'}")

    asyncio.run(
        pc_map_server.push_map_to_trackers(
            listen_ip,
            ips,
            map_dir,
            send_tracker,
            localize_timeout=55,
            max_concurrency=max_concurrency,
            cancelled=job.cancelled,
            on_device_done=_on_done,
        )
    )
    return ok_cnt


def start_pc_evolve(
    fusion: bool = True,
    source_ip: str = "",
    mode: str = "evolve",
    safe_push: bool = True,
) -> dict:
    """Pull, optionally fuse, and safely push maps back to trackers.

    mode:
      - 'evolve':     Pull -> Fuse (if fusion) -> Verified Push-back
      - 'merge_only': Pull -> Fuse -> Save to 01-融合地图 (NO push-back)
      - 'sync':       Pull single source -> Direct push to other trackers (no fusion)
    safe_push:
      - True  (default): Never overwrite trackers whose pull failed or were skipped as different-origin!
      - False: Allow pushing the resulting map to all online trackers.
    """
    if mode == "sync":
        fusion = False
    connected = devices()
    need_push = mode != "merge_only"
    if need_push and not connected.get("mapSyncReady"):
        return {"ok": False, "error": "请停止并重新启动服务，再灌入地图。" if bridge_takes_map_commands() else NO_MAPS}
    online = [d for d in connected["devices"] if d.get("track") in ("tracking", "lost")]
    tracking = [d for d in online if d.get("positionValid")]
    if not tracking:
        return {"ok": False, "error": "至少需要一台正常定位中的追踪器。"}

    def work(job: PcMapJob):
        ts = time.strftime("%Y%m%d-%H%M%S")
        pulled_batch = PULLED_MAP_DIR / ts
        if fusion:
            pull_targets = tracking
        else:
            pull_targets = [d for d in tracking if d["ip"] == source_ip] or [tracking[0]]

        pulled_items = _pull_many_parallel(pull_targets, pulled_batch, job, 0, 42, max_concurrency=10)
        if job.cancelled.is_set():
            return
        if not pulled_items:
            raise RuntimeError("未能从任何追踪器拉取到地图。")

        pulled_dirs = [it["dir"] for it in pulled_items]
        dir_to_dev = {str(it["dir"].resolve()): it["device"] for it in pulled_items}

        if fusion:
            if len(pulled_dirs) < 2 and safe_push and mode == "evolve":
                sn0 = pulled_items[0]["device"].get("serial") or pulled_items[0]["device"]["ip"]
                job.set_result(pulled_dirs[0], "pulled")
                job.update(
                    f"安全拦截：仅 {len(pulled_dirs)}/{len(pull_targets)} 台拉取成功（{sn0}），已归档到「02-单台拉取」，未执行回灌以防误覆盖其他设备。",
                    100,
                    f"安全拦截：仅 1 台拉取成功，未生成伪融合图，未覆盖其他设备",
                )
                return

            job.update(f"正在交叉验证并融合 {len(pulled_dirs)} 台设备的地图…", 45, f"开始融合 {len(pulled_dirs)} 份地图")
            FUSED_MAP_DIR.mkdir(parents=True, exist_ok=True)
            tmp_fused = FUSED_MAP_DIR / f".staging-{ts}"
            mres = pc_map_merger.merge_same_origin_maps(
                pulled_dirs,
                tmp_fused,
                progress=lambda m: job.update(m, 48, m),
            )
            map_id = mres["map_id"]
            src_cnt = int(mres.get("sources_merged", 1))
            skipped_dirs = {str(Path(s["dir"]).resolve()) for s in mres.get("sources_skipped", [])}
            merged_devs = [dev for dstr, dev in dir_to_dev.items() if dstr not in skipped_dirs]
            skipped_devs = [dev for dstr, dev in dir_to_dev.items() if dstr in skipped_dirs]

            for s in mres.get("sources_skipped", []):
                job.update("检测到不同源地图已自动跳过", 49, f"跳过不同源：{Path(s['dir']).name} ({s.get('reason', '')})")

            if src_cnt < 2:
                # Don't pollute 01-融合地图 with a 1-tracker non-fused copy!
                shutil.rmtree(tmp_fused, ignore_errors=True)
                base_dir_path = Path(mres["base_dir"])
                job.set_result(base_dir_path, "pulled")
                if safe_push:
                    job.update(
                        f"安全拦截：有效同源地图仅 {src_cnt} 份，单台备份已保存在「02-单台拉取」，未执行回灌。",
                        100,
                        "安全拦截：不足 2 份同源地图，取消回灌以防误覆盖",
                    )
                    return
                push_dir = base_dir_path
            else:
                final_name = f"map{map_id}_{ts}_{src_cnt}台_{mres['total_good_keyframes']}帧{mres['total_good_mappoints']}点"
                final_fused = FUSED_MAP_DIR / final_name
                if final_fused.exists():
                    shutil.rmtree(final_fused)
                tmp_fused.rename(final_fused)
                # Enrich manifest with clean category & source serials
                mf = final_fused / "manifest.json"
                if mf.is_file():
                    try:
                        mdata = json.loads(mf.read_text(encoding="utf-8"))
                        mdata["category"] = "fused"
                        mdata["source_serials"] = [d.get("serial") or d["ip"] for d in merged_devs]
                        mf.write_text(json.dumps(mdata, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
                    except Exception:
                        pass
                push_dir = final_fused
                job.set_result(final_fused, "fused")

            conf_score = mres.get("confidence_score")
            conf_txt = f" · 评分 {conf_score}/100" if conf_score is not None else ""
            fused_shared = mres.get("fused_shared_mappoints", 0)
            revived = mres.get("revived_mappoints", 0)
            rev_txt = f"/复活{revived}点" if revived else ""
            arch_label = f"归档至 01-融合地图/{push_dir.name}" if src_cnt >= 2 else f"单源基底 02-单台拉取/{push_dir.name}"
            job.update(
                f"融合完成：地图 {map_id}（{mres['total_good_keyframes']}帧/{mres['total_good_mappoints']}点，{src_cnt} 台{conf_txt}）",
                52,
                f"{arch_label}：+{mres['added_keyframes']}帧/+{mres['added_mappoints']}点/融合{fused_shared}点{rev_txt}{conf_txt}",
            )

            if mode == "merge_only":
                job.update(
                    f"融合并归档完成（未回灌）：01-融合地图/{push_dir.name}",
                    100,
                    "仅融合模式完成，可在下方地图库核对后手动灌入",
                )
                return

            if safe_push:
                # STRICT ANTI-MIXUP: only push back to trackers that succeeded pulling AND were same-origin!
                push_targets = merged_devs
                failed_ips = {d["ip"] for d in pull_targets} - {it["device"]["ip"] for it in pulled_items}
                if failed_ips or skipped_devs:
                    job.update(
                        "安全回灌：跳过未拉取或不同源设备",
                        53,
                        f"安全回灌生效：仅回灌 {len(push_targets)} 台同源已拉取设备（跳过拉取失败 {len(failed_ips)} 台、不同源 {len(skipped_devs)} 台）",
                    )
            else:
                push_targets = online
        else:
            push_dir = pulled_dirs[0]
            map_id = pc_map_merger.read_map_meta(push_dir)["map_id"]
            if mode == "merge_only":
                job.update(f"单台拉取完成：已归档至 02-单台拉取/{ts}", 100, "拉取完成")
                return
            src_ip = pull_targets[0]["ip"]
            push_targets = [d for d in (tracking if safe_push else online) if d["ip"] != src_ip]

        if not push_targets:
            mode_name = "融合更新" if fusion else "直接同步"
            job.update(f"{mode_name}完成：已归档地图 {map_id}（无其他待灌入设备）。", 100, "无需灌图")
            return
        ok_cnt = _push_many_parallel(push_targets, push_dir, map_id, job, 55, 98, max_concurrency=10)
        if ok_cnt == 0:
            raise RuntimeError(f"灌图失败：0 / {len(push_targets)} 台设备成功。")

        mode_name = "融合更新" if fusion else "直接同步"
        job.update(f"{mode_name}完成：成功灌入 {ok_cnt} / {len(push_targets)} 台设备。", 100, f"全部完成 ({ok_cnt}/{len(push_targets)})")

    return _start_pc_map_job("evolve", work)


def start_pc_pull(target: str = "all") -> dict:
    connected = devices()
    tracking = [d for d in connected["devices"] if d.get("positionValid")]
    if target and target != "all":
        tracking = [d for d in tracking if d["ip"] == target]
    if not tracking:
        return {"ok": False, "error": "没有符合条件的正常定位追踪器可供拉取。"}

    def work(job: PcMapJob):
        ts = time.strftime("%Y%m%d-%H%M%S")
        batch = PULLED_MAP_DIR / ts
        pulled = _pull_many_parallel(tracking, batch, job, 0, 98, max_concurrency=10)
        if not pulled:
            raise RuntimeError(f"Wi-Fi 备份失败：0 / {len(tracking)} 台拉取成功。")
        job.set_result(pulled[0]["dir"], "pulled")
        job.update(
            f"拉取备份完成：成功 {len(pulled)} / {len(tracking)} 台（已归档至 02-单台拉取）",
            100,
            f"备份结束 ({len(pulled)}/{len(tracking)}) -> 02-单台拉取/{ts}",
        )

    return _start_pc_map_job("pull", work)


def open_map_folder(path_str: str = "", category: str = "all") -> dict:
    """Safely open a map directory or category root in Windows Explorer."""
    MAP_BACKUP_ROOT.mkdir(parents=True, exist_ok=True)
    target = MAP_BACKUP_ROOT
    if path_str:
        cand = Path(path_str).resolve()
        root_res = MAP_BACKUP_ROOT.resolve()
        if cand == root_res or root_res in cand.parents:
            target = cand if cand.is_dir() else cand.parent
    elif category == "fused":
        FUSED_MAP_DIR.mkdir(parents=True, exist_ok=True)
        target = FUSED_MAP_DIR
    elif category == "pulled":
        PULLED_MAP_DIR.mkdir(parents=True, exist_ok=True)
        target = PULLED_MAP_DIR
    try:
        os.startfile(str(target))  # type: ignore[attr-defined]
        return {"ok": True, "path": str(target)}
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "error": str(exc)}


def start_pc_push(map_dir_str: str, target: str) -> dict:
    connected = devices()
    if not connected.get("mapSyncReady"):
        return {"ok": False, "error": "请停止并重新启动服务，再灌入地图。" if bridge_takes_map_commands() else NO_MAPS}
    map_dir = Path(map_dir_str)
    try:
        meta = pc_map_merger.read_map_meta(map_dir)
    except Exception as exc:
        return {"ok": False, "error": f"所选地图无效：{exc}"}
    online = [d for d in connected["devices"] if d.get("track") in ("tracking", "lost")]
    targets = online if target in ("", "all") else [d for d in online if d["ip"] == target]
    if not targets:
        return {"ok": False, "error": "没有可用的在线接收设备。"}

    def work(job: PcMapJob):
        ok = _push_many_parallel(targets, map_dir, meta["map_id"], job, 5, 98, max_concurrency=10)
        if ok == 0:
            raise RuntimeError(f"Wi-Fi 灌图失败：0 / {len(targets)} 台设备成功。")
        job.update(f"Wi-Fi 并发灌图完成：成功 {ok} / {len(targets)} 台。", 100, f"灌图结束 ({ok}/{len(targets)})")

    return _start_pc_map_job("push", work)


def map_sync_active() -> bool:
    return _map_sync is not None and _map_sync.state["active"]


def send_tracker(ip, command):
    # Retry briefly: a tracker may hold a stale half-open port-9005 socket that RSTs right after FW2
    # and takes a few milliseconds for the bridge to prune before the live socket answers cleanly.
    delays = (0.15, 0.25, 0.4, 0.6, 1.0)
    last_code, last_reply = 0, {}
    for attempt in range(len(delays) + 1):
        code, reply = bridge("POST", f"/trackers/{ip}/raw", {"command": command})
        if code == 200 and reply.get("ok") and ip in reply.get("sent", []):
            return
        last_code, last_reply = code, reply if isinstance(reply, dict) else {}
        if attempt < len(delays):
            time.sleep(delays[attempt])
    detail = last_reply.get("error") or (f"HTTP {last_code}" if last_code else "桥接无响应")
    raise RuntimeError(f"追踪器 {ip} 未收到命令 {command}（{detail}）。")


def make_map_sync(source, receiver, localize_timeout=90):
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as route:
            route.connect((receiver, 9005))
            bridge_ip = route.getsockname()[0]
    except OSError as exc:
        raise RuntimeError("找不到电脑到接收端的局域网连接。") from exc
    return LanMapSync(source, receiver, bridge_ip, send_tracker, localize_timeout)


def start_map_sync(source: str, receiver: str) -> dict:
    global _map_sync
    try:
        source = str(ipaddress.IPv4Address(source))
        receiver = str(ipaddress.IPv4Address(receiver))
    except ValueError:
        return {"ok": False, "error": "请选择两台已连接的追踪器。"}
    if source == receiver:
        return {"ok": False, "error": "地图源和接收端必须是不同的追踪器。"}

    with _lock:
        if map_sync_active() or pc_map_active() or _service_job["busy"] or room_active():
            return {"ok": False, "error": "请等待当前操作结束。"}
        connected = devices()
        if not connected.get("mapSyncReady"):
            return {"ok": False, "error": "请停止并重新启动服务，再进行地图互传。" if bridge_takes_map_commands() else NO_MAPS}
        by_ip = {d["ip"]: d for d in connected["devices"]}
        if not by_ip.get(source, {}).get("positionValid"):
            return {"ok": False, "error": "请让地图源正常追踪后再试。"}
        if by_ip.get(receiver, {}).get("track") not in ("tracking", "lost"):
            return {"ok": False, "error": "请唤醒接收端后再试。"}
        try:
            job = make_map_sync(source, receiver)
        except RuntimeError as exc:
            return {"ok": False, "error": str(exc)}
        _map_sync = job
        threading.Thread(target=job.run, daemon=True).start()
        return {"ok": True, "id": job.id}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):  # quiet
        pass

    def _json(self, code: int, obj) -> None:
        data = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def _body(self) -> dict:
        n = int(self.headers.get("Content-Length") or 0)
        if n <= 0 or n > 4096:
            return {}
        try:
            return json.loads(self.rfile.read(n).decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError):
            return {}

    def _local_only(self) -> bool:
        # Refuse requests from other sites in a browser (they carry a foreign Origin).
        origin = self.headers.get("Origin")
        return origin in (None, f"http://127.0.0.1:{PORT}", f"http://localhost:{PORT}")

    def do_GET(self):
        if self.path in ("/", "/index.html"):
            index_file = HERE / "index.html"
            if index_file.is_file():
                data = index_file.read_bytes()
            else:
                data = (
                    "<!doctype html><meta charset='utf-8'><title>UTK Hub</title>"
                    "<body style='font-family:sans-serif;background:#0d131c;color:#eaf1fa;padding:24px'>"
                    "<h2>UTK Hub 后台运行中</h2>"
                    "<p>请运行 <code>UTK-Hub.exe</code> 使用图形界面，或访问 <a style='color:#65b7ff' href='/api/devices'>/api/devices</a>。</p>"
                    "</body>"
                ).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
        elif self.path == "/api/devices":
            d = devices()
            d["serviceJob"] = dict(_service_job)
            with _lock:
                d["mapSync"] = dict(_map_sync.state, id=_map_sync.id) if _map_sync is not None else {"active": False}
                d["pcMapJob"] = dict(_pc_map_job.state) if _pc_map_job is not None else {"active": False, "text": "", "percent": 0, "logs": []}
            self._json(200, d)
        elif self.path == "/api/pc-maps":
            with _lock:
                job_state = dict(_pc_map_job.state) if _pc_map_job is not None else {"active": False, "text": "", "percent": 0, "logs": []}
            self._json(200, {"ok": True, "maps": list_pc_maps(), "job": job_state})
        elif self.path == "/api/mapbuild":
            self._json(200, mapbuild_state())
        elif self.path.startswith("/api/guide?"):
            q = urllib.parse.parse_qs(self.path.split("?", 1)[1])
            num = lambda k: int(q[k][0]) if q.get(k, [""])[0].isdigit() else None  # noqa: E731
            self._json(200, guide({k: num(k) for k in ("vr", "viveHub", "vrTrackers", "applied")}, bool(num("report"))))
        elif self.path == "/api/usb/status":
            self._json(200, usb_status())
        else:
            self._json(404, {"ok": False})

    def do_POST(self):
        if not self._local_only():
            self._json(403, {"ok": False, "error": "forbidden"})
            return
        body = self._body()
        if not isinstance(body, dict):
            self._json(400, {"ok": False, "error": "无效的请求内容。"})
            return
        if self.path == "/api/poweroff":
            target = str(body.get("target", "")).strip()
            if not target:
                self._json(400, {"ok": False, "error": "no target"})
                return
            with _lock:
                if map_sync_active() or pc_map_active() or room_active():
                    self._json(200, {"ok": False, "error": "请等待房间校准或地图拉取/灌入结束。"})
                    return
                code, res = bridge("POST", f"/trackers/{target}/power-off")
            self._json(200 if code == 200 else 400, res)
        elif self.path == "/api/identify":
            code, res = bridge("POST", f"/trackers/{body.get('target', '')}/identify", {"repeat": 3})
            self._json(200 if code == 200 else 400, res)
        elif self.path == "/api/service/start":
            if not APP.is_file():
                self._json(200, {"ok": False, "error": "没有找到 WiFi 桥接程序。请打开“新手向导”，按第 1 步安装。"})
                return
            run_app("StartService")
            self._json(200, {"ok": True})
        elif self.path == "/api/service/stop":
            with _lock:
                if map_sync_active() or pc_map_active() or room_active():
                    self._json(200, {"ok": False, "error": "请等待房间校准或地图拉取/灌入结束。"})
                    return
                run_app("StopService")
            self._json(200, {"ok": True})
        elif self.path == "/api/pose-output":
            mode = str(body.get("mode", ""))
            if mode not in ("relay", "driver"):
                self._json(400, {"ok": False, "error": "无效的校准方式。"})
                return
            with _lock:
                if map_sync_active() or pc_map_active() or room_active() or _service_job["busy"]:
                    self._json(200, {"ok": False, "error": "请等待当前的地图、房间或服务操作结束。"})
                    return
                pose_output.set_mode(mode)
                if bridge("GET", "/status")[0] == 200:
                    run_app("StopService", "StartService")
            self._json(200, {"ok": True})
        elif self.path == "/api/map-sync/start":
            if body.get("replace") is not True:
                self._json(200, {"ok": False, "error": "需要确认覆盖接收端的地图。"})
                return
            self._json(200, start_map_sync(str(body.get("source", "")), str(body.get("receiver", ""))))
        elif self.path == "/api/map-sync/cancel":
            with _lock:
                if map_sync_active() and body.get("id") == _map_sync.id:
                    _map_sync.cancelled.set()
            self._json(200, {"ok": True})
        elif self.path == "/api/mapbuild/start":
            ip = str(body.get("ip", "")).strip()
            receivers = body.get("receivers", [])
            if not isinstance(receivers, list) or any(not isinstance(address, str) for address in receivers):
                self._json(400, {"ok": False, "error": "接收设备列表无效。"})
                return
            if receivers and body.get("replace") is not True:
                self._json(200, {"ok": False, "error": "需要确认覆盖接收端的地图。"})
                return
            self._json(200, start_mapbuild(ip, bool(body.get("resume")), receivers, str(body.get("country", ""))) if ip else {"ok": False, "error": "请选择地图源。"})
        elif self.path == "/api/mapbuild/cancel":
            with _lock:
                if room_active():
                    _room.cancel()
            self._json(200, {"ok": True})
        elif self.path == "/api/pc-maps/evolve":
            mode = str(body.get("mode", "")).strip() or ("evolve" if bool(body.get("fusion", True)) else "sync")
            self._json(
                200,
                start_pc_evolve(
                    fusion=bool(body.get("fusion", True)),
                    source_ip=str(body.get("source", "")).strip(),
                    mode=mode,
                    safe_push=bool(body.get("safePush", True)),
                ),
            )
        elif self.path == "/api/pc-maps/pull":
            self._json(200, start_pc_pull(str(body.get("target", "all")).strip()))
        elif self.path == "/api/pc-maps/push":
            self._json(200, start_pc_push(str(body.get("mapDir", "")).strip(), str(body.get("target", "all")).strip()))
        elif self.path == "/api/pc-maps/open-folder":
            self._json(200, open_map_folder(str(body.get("path", "")).strip(), str(body.get("category", "all")).strip()))
        elif self.path == "/api/shutdown":
            self._json(200, {"ok": True})
            threading.Thread(target=lambda: (time.sleep(0.15), os._exit(0)), daemon=True).start()
        elif self.path == "/api/pc-maps/cancel":
            with _lock:
                if pc_map_active():
                    _pc_map_job.cancelled.set()
            self._json(200, {"ok": True})
        elif self.path == "/api/usb/apply-wifi":
            self._json(200, usb_apply_wifi(body))
        elif self.path == "/api/guide":
            self._json(200, guide_action(body))
        elif self.path == "/api/usb/restore-dongle":
            self._json(200, usb_restore_dongle())
        else:
            self._json(404, {"ok": False})


def main() -> int:
    global motion
    motion = MotionWatcher()
    threading.Thread(target=pose_output.watch, daemon=True).start()
    server = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
    print(f"UTK Hub on http://127.0.0.1:{PORT}  (Ctrl+C to quit)", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
