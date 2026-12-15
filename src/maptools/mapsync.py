"""Map-sync experiment over WiFi-only: make one tracker the host, hand its WiFi to a client.

  query  <host_ip>               send FW2 + WH to the host and show the shape of its WH reply
                                 (field count and lengths only: the values are secret)
  watch  <ip> [seconds]          control messages from a tracker (WiFi values redacted)
  client <client_ip> <host_ip>   send FW2, ATM11 to the client; when it asks (WS), send the host's
                                 WiFi (Wf/Ws/Wt/Wp, FW1) taken from the host's latest WH reply

Values never leave this script: they are read from the bridge log and sent straight to the bridge.
"""

from __future__ import annotations

import json
import re
import sys
import threading
import time
import uuid
from collections import deque
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import mapbuild_live as ml  # noqa: E402

SECRET_PREFIXES = ("WH", "Ws", "Wt", "Wp", "WS")


class LanMapSync:
    """Copy the host's map using the trackers' native LAN file session."""

    def __init__(self, source, receiver, bridge_ip, send_command, localize_timeout=90, require_fresh_load=False):
        self.id = uuid.uuid4().hex
        self.source = source
        self.receiver = receiver
        self.bridge_ip = bridge_ip
        self.send_command = send_command
        self.localize_timeout = localize_timeout
        self.require_fresh_load = require_fresh_load
        self.cancelled = threading.Event()
        self.state = {"active": True, "text": "正在让接收端进入同步模式…"}
        self.pending = deque()

    @staticmethod
    def lambda_status(message, status):
        return message.startswith("P61:") and status in message[4:].split(":")

    def wait_for(self, reader, matches, seconds):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            if self.cancelled.is_set():
                raise InterruptedError("已取消传图。")
            if not self.pending:
                self.pending.extend(value for _, kind, value in reader.poll() if kind == "msg")
            while self.pending:
                if matches(self.pending.popleft()):
                    return True
            self.cancelled.wait(0.1)
        return False

    def run(self):
        reader = None
        changed = False
        received = False
        localized = False
        error = ""
        try:
            reader = ml.LogSource(self.receiver, None)
            if self.cancelled.is_set():
                raise InterruptedError("已取消传图。")
            changed = True
            self.send_command(self.receiver, "FW2")
            # Brief settle pause: lets any stale port-9005 socket RST/cleanup and lets tracker process FW2 before ATM11
            if self.cancelled.wait(0.15):
                raise InterruptedError("已取消传图。")
            self.send_command(self.receiver, "ATM11")
            if not self.wait_for(reader, lambda msg: self.lambda_status(msg, "0,1"), 25):
                raise TimeoutError("接收端未进入地图同步模式。")

            self.state = {"active": True, "text": "正在从地图源接收地图…"}
            self.send_command(self.receiver, f"WI{self.source}")
            if self.cancelled.wait(0.1):
                raise InterruptedError("已取消传图。")
            self.send_command(self.receiver, "FW1")

            def map_loaded(message):
                return re.fullmatch(r"MS\d+,6", message) is not None

            def host_map_received(message):
                nonlocal localized
                localized |= map_loaded(message)
                return self.lambda_status(message, "3,1")

            received = self.wait_for(reader, host_map_received, 120)
            if not received:
                localized = False
                raise TimeoutError("未收到地图。请确认地图源仍在线并能正常追踪。")

            if self.require_fresh_load:
                localized = False
            self.state = {"active": True, "received": True, "text": "地图已收到。请缓慢转动接收端，让它重新定位。"}
            localized = localized or self.wait_for(reader, map_loaded, self.localize_timeout)
        except (OSError, RuntimeError, ValueError, SystemExit) as exc:
            error = str(exc)
        finally:
            if reader is not None:
                reader.fh.close()
            restore_failed = False
            if changed:
                self.state = {"active": True, "received": received, "text": "正在恢复接收端的日常追踪…"}
                for idx, command in enumerate((f"WI{self.bridge_ip}", "FW2", "ATM21")):
                    if idx > 0:
                        time.sleep(0.1)
                    try:
                        self.send_command(self.receiver, command)
                    except (OSError, RuntimeError):
                        restore_failed = True
            if restore_failed:
                error = (error + " 接收端追踪模式未能自动恢复，请重启接收端。").strip()
            text = error or ("地图已同步，接收端已重新定位。" if localized else "地图已收到，接收端尚未确认重新定位。")
            self.state = {"active": False, "received": received, "localized": localized, "error": error, "text": text}


def redact(text: str) -> str:
    if text.startswith("WH") and len(text) > 2:
        fields = text[2:].split(",")
        return f"WH<{len(fields)} fields, lengths {[len(f) for f in fields]}>"
    if text[:2] in ("Ws", "Wt", "Wp") and len(text) > 2:
        return f"{text[:2]}<{len(text) - 2} chars>"
    return text


class Out:
    def line(self, text: str) -> None:
        print(time.strftime("%H:%M:%S"), redact(text) if not text.startswith(("SEND", "SAY")) else text, flush=True)


def send(ip: str, cmd: str) -> None:
    ml.send(ip, cmd, Out(), dry=False) if cmd[:2] not in ("Ws", "Wt", "Wp") else _send_quiet(ip, cmd)


def _send_quiet(ip: str, cmd: str) -> None:
    class Quiet:
        def line(self, text: str) -> None:
            print(time.strftime("%H:%M:%S"), f"SEND {cmd[:2]}<{len(cmd) - 2} chars>", flush=True)
    ml.send(ip, cmd, Quiet(), dry=False)


def messages(ip: str, seconds: float):
    """Live messages from the tracker for `seconds` (generator of (t, text))."""
    src = ml.LogSource(ip, None)
    end = time.time() + seconds
    while time.time() < end:
        for t, kind, data in src.poll():
            if kind == "msg":
                yield t, data
        time.sleep(0.05)


def latest_wh(ip: str) -> str | None:
    """The newest WH reply of `ip` found in the current bridge log."""
    path = ml.LogSource._newest()
    stream = bytearray()
    found = None
    peer = None
    with path.open("r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            if ip not in line or '"recv"' not in line:
                continue
            try:
                e = json.loads(line)
            except json.JSONDecodeError:
                continue
            if e.get("port") != 9005 or not e.get("payload_hex"):
                continue
            if str(e.get("peer", "")).split(":")[0] != ip:
                continue
            if e.get("peer") != peer:
                peer, stream = e.get("peer"), bytearray()
            stream.extend(bytes.fromhex(e["payload_hex"]))
    src = ml.LogSource.__new__(ml.LogSource)
    src.stream = stream
    for text in src._slots():
        if text.startswith("WH") and len(text) > 2:
            found = text
    return found


def cmd_query(host: str) -> int:
    send(host, "FW2")
    send(host, "WH")
    for t, text in messages(host, 8):
        print(time.strftime("%H:%M:%S"), "<-", redact(text), flush=True)
    wh = latest_wh(host)
    print("latest WH:", redact(wh) if wh else "none")
    return 0


def cmd_watch(ip: str, seconds: float) -> int:
    for t, text in messages(ip, seconds):
        print(time.strftime("%H:%M:%S"), "<-", redact(text), flush=True)
    return 0


def split_wh(wh: str):
    # WH<ssid>,<password>,<freq> (3 fields per OpenUT's notes; the order is checked by the caller)
    fields = wh[2:].split(",")
    return fields


def cmd_client(client: str, host: str, country: str = "CN") -> int:
    wh = latest_wh(host)
    if not wh:
        print("no WH from the host yet: run query first")
        return 1
    fields = split_wh(wh)
    if len(fields) != 3 or not fields[2].isdigit():
        print("unexpected WH shape:", redact(wh))
        return 1
    ssid, pw, freq = fields
    if len(ssid) > 26 or len(pw) > 13:
        print("SSID/password too long for the 13-char slots")
        return 1
    send(client, "FW2")
    send(client, "ATM11")
    print("waiting for the client to ask for WiFi (WS) ...", flush=True)
    asked = False
    handed = 0
    deadline = time.time() + 90
    src = ml.LogSource(client, None)
    while time.time() < deadline:
        for t, kind, data in src.poll():
            if kind != "msg":
                continue
            print(time.strftime("%H:%M:%S"), "<-", redact(data), flush=True)
            if data.startswith("WS") and handed < 3:
                asked = True
                handed += 1
                send(client, "FW2")
                send(client, f"Wc{country}")
                send(client, f"Wf{freq}")
                send(client, "Ws" + ssid[:13])
                if len(ssid) > 13:
                    send(client, "Wt" + ssid[13:])
                send(client, "Wp" + pw)
                send(client, "FW1")
            if data.startswith("WC1"):
                print("client joined the host's WiFi (WC1): map sync should start now")
                return 0
        time.sleep(0.05)
    print("no WC1 within 90 s" + ("" if asked else " (and no WS: the client did not ask for WiFi)"))
    return 2


def main(argv: list[str]) -> int:
    if len(argv) >= 2 and argv[0] == "query":
        return cmd_query(argv[1])
    if len(argv) >= 2 and argv[0] == "watch":
        return cmd_watch(argv[1], float(argv[2]) if len(argv) > 2 else 30)
    if len(argv) >= 3 and argv[0] == "client":
        return cmd_client(argv[1], argv[2])
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
