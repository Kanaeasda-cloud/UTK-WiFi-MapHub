"""Guided room setup (map building) for one VIVE Ultimate Tracker over WiFi, with live mark detection.

Like VIVE Hub: in each of 8 areas (4 low, 4 high; front, right, back, left) the user swings the
tracker up, down, left, right, twice. Each swing that goes far enough counts as a mark: a beep and
the next direction is spoken. After 8 marks the user turns right ~90 degrees, and the next area
starts once the turn is done. Commands are sent at the moments VIVE Hub sends them (OpenUT's captures):

  AHT1,1,1,1 x3, FW2, Wc<CC>, ATM20  -> wait for tracking -> pMS_SC (center)
  pMS_ILA at the first "right" mark of area 1, pMS_IHA at the first "right" mark of area 5
  pMS_ES 2.7 s after the last mark, ALE 3.9 s later -> wait for MSx,6 (map loaded)

Poses and control messages are read live from the bridge's debug log; commands go through the
patched bridge's HTTP API. Camera axis = tracker -Y (checked on our own recording); turning right
lowers the azimuth atan2(x, z).

Usage:
  python -I mapbuild_live.py 192.168.0.139              # full run (overwrites that tracker's map)
  python -I mapbuild_live.py 192.168.0.139 --resume     # ATM20 already sent: start at the center step
  python -I mapbuild_live.py 192.168.0.139 --replay FILE.ndjson   # offline test of the mark logic
"""

from __future__ import annotations

import argparse
import json
import math
import os
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

_ROOT = Path(__file__).resolve().parent.parent
_ENV_BRIDGE = os.environ.get("UTK_BRIDGE_DIR")
_BUNDLED_BRIDGE = _ROOT / "05-Bridge-Driver"
_LOCAL_BRIDGE = _ROOT.parent / "bridge"
BRIDGE = (
    Path(_ENV_BRIDGE)
    if _ENV_BRIDGE and Path(_ENV_BRIDGE).is_dir()
    else _BUNDLED_BRIDGE
    if _BUNDLED_BRIDGE.is_dir()
    else _LOCAL_BRIDGE
    if _LOCAL_BRIDGE.is_dir()
    else _BUNDLED_BRIDGE        # where 新手向导 puts it
)
API = "http://127.0.0.1:19006"
RUNS = Path(__file__).resolve().parent.parent / "runs"

# How long the poses may stay away (s). Trackers stop sending by themselves while they start a new map (3.6-7.1 s in our
# recordings) and while they save it (3.0-3.7 s); in the scan itself only the WiFi can cause a gap.
GAP_SCAN, GAP_MAP = 8.0, 30.0
LOST_MAX = 60.0

# Mark thresholds (degrees from the area's front, camera direction made horizontal).
# VIVE Hub counted marks around 49 (up), 34 (down), 57 (left), 55 (right) degrees in OpenUT's
# recording; ours are a little lower so normal swings count.
THRESH = {"up": 38.0, "down": 28.0, "left": 42.0, "right": 42.0}
HOLD_S = 0.10            # the swing must stay past the threshold this long
ORDER = ["up", "down", "left", "right", "up", "down", "left", "right"]
NAMES = {"up": "向上", "down": "向下", "left": "向左", "right": "向右"}
AREA_DIRS = ["正前方", "右边", "后面", "左边"]
# Turning to the next area. The directions count from the very first front: counted from the last one, somebody who turned a
# little too far once had to turn too far again, and the scan waited for ever.
TURN_NEAR_DEG = 45.0     # this close to the direction wanted ...
TURN_STILL_S = 0.7       # ... and held roughly still this long -> next area starts
TURN_STILL_DEG = 10.0    # "roughly still": the hand moves by less than this in 0.4 s
TURN_ANYWAY_S = 3.0      # clearly turned and held still this long: good enough as well
TURN_HINT_S = 6.0


def rot(q, v):
    x, y, z, w = q
    vx, vy, vz = v
    tx = 2 * (y * vz - z * vy)
    ty = 2 * (z * vx - x * vz)
    tz = 2 * (x * vy - y * vx)
    return (vx + w * tx + (y * tz - z * ty), vy + w * ty + (z * tx - x * tz), vz + w * tz + (x * ty - y * tx))


def wrap(deg: float) -> float:
    return (deg + 180.0) % 360.0 - 180.0


def camera_angles(q):
    cx, cy, cz = rot(q, (0.0, -1.0, 0.0))
    az = math.degrees(math.atan2(cx, cz))
    el = math.degrees(math.asin(max(-1.0, min(1.0, cy))))
    return az, el


# ---------------------------------------------------------------- output (voice, beep, log)
class Output:
    def __init__(self, mute: bool, log_path: Path | None):
        self.mute = mute
        self.log = log_path.open("a", encoding="utf-8") if log_path else None
        self.tts = None
        if not mute:
            ps = (
                "[Console]::InputEncoding=[Text.Encoding]::UTF8;"
                "Add-Type -AssemblyName System.Speech;"
                "$s=New-Object System.Speech.Synthesis.SpeechSynthesizer;"
                "try{$s.SelectVoice('Microsoft Huihui Desktop')}catch{};"
                "while(($l=[Console]::In.ReadLine()) -ne $null){"
                "if($l -eq '!cancel'){$s.SpeakAsyncCancelAll()}else{[void]$s.SpeakAsync($l)}}"
            )
            self.tts = subprocess.Popen(
                ["powershell", "-NoProfile", "-Command", ps],
                stdin=subprocess.PIPE,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )

    def line(self, text: str) -> None:
        stamp = time.strftime("%H:%M:%S")
        print(f"{stamp}  {text}", flush=True)
        if self.log:
            self.log.write(f"{stamp}  {text}\n")
            self.log.flush()

    on_say = None

    def say(self, text: str, interrupt: bool = False) -> None:
        self.line(f"SAY  {text}")
        if self.on_say:
            self.on_say(text)
        if self.tts and self.tts.stdin:
            if interrupt:
                self.tts.stdin.write(b"!cancel\n")
            self.tts.stdin.write(text.encode("utf-8") + b"\n")
            self.tts.stdin.flush()

    def beep(self, freq: int = 1400, ms: int = 120) -> None:
        if self.mute:
            return
        try:
            import winsound

            winsound.Beep(freq, ms)
        except Exception:
            pass

    def close(self) -> None:
        if self.tts and self.tts.stdin:
            time.sleep(0.2)
            self.tts.stdin.close()


# ---------------------------------------------------------------- input (bridge log)
class LogSource:
    """Yields (time_s, kind, data) for one tracker IP: ("pose", (status, q, xyz)) and ("msg", text)."""

    def __init__(self, ip: str, replay: Path | None):
        self.ip = ip
        self.replay = replay
        self.stream = bytearray()
        self.peer = None
        self.fh = None
        self.pos = 0
        if replay:
            self.fh = replay.open("r", encoding="utf-8-sig", errors="replace")
        else:
            self.path = self._newest()
            self.fh = self.path.open("r", encoding="utf-8", errors="replace")
            self.fh.seek(0, os.SEEK_END)

    @staticmethod
    def _newest() -> Path:
        logs = sorted((BRIDGE / "logs").glob("utk_keepalive_*.ndjson"), key=lambda p: p.stat().st_mtime)
        if not logs:
            raise SystemExit("没有找到桥接服务的记录。请停止服务，再重新启动。")
        return logs[-1]

    def _lines(self):
        while True:
            where = self.fh.tell()
            line = self.fh.readline()
            if not line:
                if self.replay:
                    return
                # The service rotates its log: the same name starts again from 0 bytes.
                try:
                    if self.path.stat().st_size < where:
                        self.fh.close()
                        self.fh = self.path.open("r", encoding="utf-8", errors="replace")
                        continue
                except OSError:
                    pass
                return
            if not line.endswith("\n") and not self.replay:
                self.fh.seek(where)
                return
            yield line

    def poll(self):
        out = []
        for line in self._lines():
            if self.ip not in line:
                continue
            try:
                e = json.loads(line.lstrip("\ufeff"))
            except json.JSONDecodeError:
                continue
            peer_ip = str(e.get("peer", "")).split(":")[0]
            t = e.get("time_ns", 0) / 1e9
            kind = e.get("event")
            if kind == "udp_recv" and e.get("packet_class") == "compact_udp25":
                if peer_ip != self.ip:
                    continue
                p = bytes.fromhex(e.get("preview_hex", ""))
                if len(p) != 43:
                    continue
                fr = b"\x02" + p[5:43]
                if not fr[3] & 0x80:
                    continue
                q = struct.unpack("<4e", fr[16:24])
                n = math.sqrt(sum(c * c for c in q)) or 1.0
                out.append((t, "pose", (fr[38] & 0x0F, tuple(c / n for c in q), struct.unpack("<fff", fr[4:16]))))
            elif kind == "recv" and e.get("port") == 9005 and e.get("payload_hex"):
                if peer_ip != self.ip:
                    continue
                if e.get("peer") != self.peer:
                    self.peer = e.get("peer")
                    self.stream = bytearray()
                self.stream.extend(bytes.fromhex(e["payload_hex"]))
                for text in self._slots():
                    out.append((t, "msg", text))
            elif kind == "send_ui_control" and self.replay:
                if peer_ip and peer_ip != self.ip:
                    continue
                out.append((t, "sent", e.get("payload")))
        return out

    def _slots(self):
        s = self.stream
        cursor = 0
        while cursor + 2 <= len(s):
            if s[cursor] == 0x01:
                length = s[cursor + 1]
                end = cursor + 2 + length
                if 0 < length <= 0x7E:
                    if end > len(s):
                        break
                    raw = bytes(s[cursor + 2 : end])
                    if all(0x20 <= b <= 0x7E for b in raw):
                        yield raw.decode("ascii")
                        cursor = cursor + 0x80 if cursor + 0x80 <= len(s) else end
                        continue
            cursor += 1
        del s[:cursor]


# ---------------------------------------------------------------- commands
def send(ip: str, command: str, out: Output, dry: bool) -> None:
    if dry:
        out.line(f"SEND (dry) {command}")
        return
    key = (BRIDGE / "configs" / "http_api_key.txt").read_text(encoding="utf-8").strip()
    req = urllib.request.Request(
        f"{API}/trackers/{ip}/raw",
        data=json.dumps({"command": command}).encode("utf-8"),
        method="POST",
        headers={"Authorization": f"Bearer {key}", "Content-Type": "application/json"},
    )
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            body = json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        raise SystemExit(f"命令没有发送成功（{command}，{exc.code} {exc.read().decode('utf-8', 'replace')}）。请确认追踪器在线后再试。")
    if not body.get("ok"):
        raise SystemExit(f"命令没有发送成功（{command}，{body.get('error')}）。请确认追踪器在线后再试。")
    out.line(f"SEND {command}")


# ---------------------------------------------------------------- guided run
class Run:
    def __init__(self, args):
        self.args = args
        RUNS.mkdir(parents=True, exist_ok=True)
        log_path = None if args.replay else RUNS / f"mapbuild_live_{args.ip.replace('.', '-')}_{time.strftime('%Y%m%d_%H%M%S')}.log"
        self.out = Output(mute=args.mute or bool(args.replay), log_path=log_path)
        self.src = LogSource(args.ip, Path(args.replay) if args.replay else None)
        self.dry = bool(args.replay) or args.no_send
        self.now = 0.0
        self.status = None
        self.q = None
        self.xyz = None
        self.last_msg = ""
        self.map_loads = 0
        self.map_created_t = 0.0
        self.lost_t = 0.0
        self.first_front = 0.0
        self.map_mode_entered = bool(args.resume and not args.replay)
        self.pose_t = 0.0
        self.lost = False
        self.events = []        # replay: pending items
        self.seen_sc = False
        self.cancelled = False
        # Progress for a GUI: stage key, area index (0-7), marks done in the area, the direction wanted.
        self.state = {"stage": "start", "area": -1, "marks": 0, "want": "", "lost": False, "result": "", "text": ""}
        self.out.on_say = lambda text: self.state.__setitem__("text", text)

    # One step of input. Live: read the log tail and sleep a little. Replay: next chunk of the file.
    # max_gap: stop when no pose came for that long; None: wait on.
    def step(self, *, max_gap: float | None = GAP_SCAN) -> bool:
        if self.cancelled:
            raise SystemExit("cancelled")
        items = self.src.poll() if not self.events else []
        if self.args.replay:
            if not self.events:
                self.events = items
                if not self.events:
                    return False
            # One pose per step, so every frame goes through the mark check.
            n = 1
            while n < len(self.events) and self.events[n - 1][1] != "pose":
                n += 1
            batch, self.events = self.events[:n], self.events[n:]
        else:
            batch = items
            time.sleep(0.02)
        self._apply(batch)
        if not self.args.replay:
            self.now = max(self.now, time.time())
            if max_gap is not None and self.pose_t and self.now - self.pose_t > max_gap:
                self.out.say("追踪器掉线了，扫描停止。请短按电源键唤醒它。", interrupt=True)
                raise SystemExit("追踪器掉线了，扫描没有完成。请短按它的电源键，等列表里显示在线后再点“开始扫描”。")
        return True

    def _apply(self, batch) -> None:
        for t, kind, data in batch:
            self.now = max(self.now, t)
            if kind == "pose":
                self.status, self.q, self.xyz = data
                self.pose_t = t
            elif kind == "msg":
                if data.startswith("MS") and data.endswith(",3"):
                    self.map_created_t = t
                self.on_msg(data)
            elif kind == "sent":
                self.out.line(f"(replay) PC sent {data}")
                if data == "pMS_SC":
                    self.seen_sc = True

    def on_msg(self, text: str) -> None:
        if text.startswith("MS") and text.endswith(",6"):
            self.map_loads += 1
        if text.startswith(("MS", "p83", "LS", "p94", "p82", "AL")):
            self.out.line(f"     <- {text}")
        if text == "p83:0:0" and not self.lost:
            self.lost = True
            self.lost_t = self.now
            self.state["lost"] = True
            self.out.say("丢失追踪了。请把追踪器慢慢转回刚才的方向，不要对着天花板。", interrupt=True)
        elif text == "p83:0:8" and self.lost:
            self.lost = False
            self.state["lost"] = False
            self.out.say("追踪恢复了，继续。")
        self.last_msg = text

    def _sync_clock(self) -> None:
        # Before the first event "now" is 0: read once so deadlines start from a real time.
        if self.now == 0.0:
            self.step()
            if not self.args.replay:
                self.now = max(self.now, time.time())

    def wait(self, seconds: float, *, max_gap: float | None = GAP_SCAN) -> None:
        self._sync_clock()
        end = self.now + seconds
        while self.now < end:
            if not self.step(max_gap=max_gap):
                return

    def wait_until(self, cond, timeout: float, *, max_gap: float | None = GAP_SCAN) -> bool:
        self._sync_clock()
        end = self.now + timeout
        while self.now < end:
            if cond():
                return True
            if not self.step(max_gap=max_gap):
                return False
        return cond()

    def tracking(self) -> bool:
        return self.status == 2 and self.q is not None

    def sending(self) -> bool:
        return self.pose_t > 0 and self.now - self.pose_t <= 1.0

    def new_map_ready(self, requested_at: float) -> bool:
        """Tracks in the NEW map: right after the command the tracker still reports the old one for a moment."""
        if not (self.tracking() and self.sending()):
            return False
        return self.pose_t >= self.map_created_t >= requested_at or self.now - requested_at >= 20.0

    def check_lost(self) -> None:
        """A map that has only just begun often cannot be found again: do not wait for ever."""
        if self.lost and not self.args.replay and self.now - self.lost_t > LOST_MAX:
            self.out.say("一直没有恢复追踪，扫描停止。", interrupt=True)
            raise SystemExit("丢失追踪超过 1 分钟，扫描没有完成。请把灯打开，从房间中间重新扫描，动作慢一点，镜头不要对着白墙或天花板。")

    def wait_turn(self, index: int, prev_front: float) -> bool:
        """Until the tracker points at area index and is held still. False at the end of a replay."""
        target = wrap(self.first_front - 90.0 * index)      # to the right the angle gets smaller
        recent: list[tuple[float, float]] = []
        still_since = None
        last_hint = self.now
        while True:
            if not self.step():
                return False
            self.check_lost()
            if not self.tracking() or self.lost:
                recent, still_since = [], None
                continue
            az, el = camera_angles(self.q)
            if abs(el) > 50.0:          # pointing up or down there is no direction to speak of
                recent, still_since = [], None
            elif not recent or self.pose_t > recent[-1][0]:
                recent = [(t, a) for t, a in recent if self.pose_t - t <= 0.4] + [(self.pose_t, az)]
                swing = [wrap(a - az) for _, a in recent]
                if max(swing) - min(swing) > TURN_STILL_DEG:
                    still_since = None
                elif still_since is None:
                    still_since = self.pose_t
            off = wrap(az - target)     # > 0: further to the right
            if still_since is not None:
                held = self.pose_t - still_since
                if abs(off) <= TURN_NEAR_DEG and held >= TURN_STILL_S:
                    return True
                if abs(wrap(az - prev_front)) >= 35.0 and held >= TURN_ANYWAY_S:
                    return True
            if self.now - last_hint > TURN_HINT_S:
                last_hint = self.now
                name = AREA_DIRS[index % 4]
                self.out.say(f"再向右转一点，面向{name}，然后停住。" if off > TURN_NEAR_DEG else f"转多了，往左回一点，面向{name}，然后停住。" if off < -TURN_NEAR_DEG
                             else "方向对了，拿稳不要动。", interrupt=True)

    def scan_area(self, index: int, first_low: bool, first_high: bool, prev_front: float | None) -> float:
        """Run one area; returns its front azimuth."""
        name = AREA_DIRS[index % 4]
        self.state.update(area=index, marks=0, want="")
        if prev_front is not None:
            self.state["stage"] = "turn"
            self.out.say(f"这个方向完成。请向右转，面向{name}。", interrupt=True)
            if not self.wait_turn(index, prev_front):
                return prev_front
        az0 = camera_angles(self.q)[0] if self.q else 0.0
        if prev_front is None:
            self.first_front = az0
        self.out.say(f"第{index + 1}区，面向{name}。先{NAMES[ORDER[0]]}摆。", interrupt=True)
        marks = 0
        self.state.update(stage="scan", marks=0, want=ORDER[0])
        past_since = None
        area_start = self.now
        last_hint = self.now
        while marks < len(ORDER):
            if not self.step():
                break
            self.check_lost()
            if not self.tracking() or self.lost:
                past_since = None
                continue
            az, el = camera_angles(self.q)
            daz = wrap(az - az0)
            want = ORDER[marks]
            value = {"up": el, "down": -el, "left": daz, "right": -daz}[want]
            if value >= THRESH[want]:
                past_since = past_since or self.now
                if self.now - past_since >= HOLD_S:
                    marks += 1
                    self.state.update(marks=marks, want=ORDER[marks] if marks < len(ORDER) else "")
                    past_since = None
                    last_hint = self.now
                    self.out.beep(1500 if marks < len(ORDER) else 1900, 120)
                    self.out.line(f"     mark {marks}/8 {want}  (az {daz:+.0f}, el {el:+.0f})")
                    if marks == 4 and (first_low or first_high):
                        send(self.args.ip, "pMS_ILA" if first_low else "pMS_IHA", self.out, self.dry)
                    if marks < len(ORDER):
                        self.out.say(NAMES[ORDER[marks]], interrupt=True)
            else:
                past_since = None
            if self.now - last_hint > 15:
                self.out.say(f"请{NAMES[want]}摆大一点，大约四十五度。", interrupt=True)
                last_hint = self.now
        self.out.line(f"     area {index + 1} done in {self.now - area_start:.0f}s")
        return az0

    def run(self) -> None:
        a = self.args
        out = self.out
        out.line(f"== live map building on {a.ip}  resume={a.resume} replay={a.replay}")
        self.state["stage"] = "prepare"
        if not a.resume and not a.replay:
            # It need not know where it is: in a new room it cannot
            if not self.wait_until(self.sending, 5):
                raise SystemExit("没有收到追踪器的数据。请短按它的电源键，等列表里显示在线后再试。")
            out.say("建图开始。请把追踪器拿在胸前，镜头朝向房间。")
            for _ in range(3):
                send(a.ip, "AHT1,1,1,1", out, self.dry)
                self.wait(3)
            for c in ("FW2", f"Wc{a.country}"):
                send(a.ip, c, out, self.dry)
            self.map_mode_entered = not self.dry
            requested_at = time.time()
            send(a.ip, "ATM20", out, self.dry)
            self.status = None
            self.state["stage"] = "enter"
            out.say("请慢慢左右移动追踪器，让它开始新地图。")
            if not self.wait_until(lambda: self.new_map_ready(requested_at), 120, max_gap=GAP_MAP):
                raise SystemExit("2 分钟内没有建立新地图。请把灯打开，拿着追踪器慢慢转向房间的不同方向，再试一次。")
            self.lost = self.state["lost"] = False
        elif not a.replay:
            if not self.wait_until(self.tracking, 10):
                raise SystemExit("追踪器还没有定位。请拿着它在房间里慢慢走动，定位后再试。")
        self.state["stage"] = "center"
        out.say("已就绪。请走到游玩区域的中心，面向正前方，站好不动。")
        if a.replay:
            # Replay: jump to the moment the recording sent pMS_SC.
            self.wait_until(lambda: self.seen_sc, 1e9)
        else:
            self.wait(6)
        send(a.ip, "pMS_SC", out, self.dry)
        self.state["stage"] = "crouch"
        out.say("中心已确定。请慢慢蹲下，把追踪器放到膝盖高度，镜头继续朝前。")
        self.wait(3 if a.replay else 5)
        front = None
        for i in range(4):
            front = self.scan_area(i, first_low=(i == 0), first_high=False, prev_front=front)
        self.state["stage"] = "stand"
        out.say("低处完成。请站起来，把追踪器举到胸口高度，然后向右转，面向正前方。", interrupt=True)
        for i in range(4, 8):
            front = self.scan_area(i, first_low=False, first_high=(i == 4), prev_front=front)
        out.beep(1900, 300)
        self.state.update(stage="saving", area=8, want="")
        out.say("扫描完成，请保持不动。", interrupt=True)
        self.wait(2.7)
        send(a.ip, "pMS_ES", out, self.dry)
        self.wait(3.9, max_gap=GAP_MAP)
        previous_loads = self.map_loads
        send(a.ip, "ALE", out, self.dry)
        if not a.replay:
            ok = self.wait_until(lambda: self.map_loads > previous_loads, 40, max_gap=None)
            out.say("地图保存并加载成功。" if ok else "没有收到地图加载成功的消息。")
            self.state["result"] = "ok" if ok else "no_ms6"
        self.state["stage"] = "done"
        out.line("== done")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("ip")
    ap.add_argument("--resume", action="store_true")
    ap.add_argument("--replay")
    ap.add_argument("--no-send", action="store_true")
    ap.add_argument("--mute", action="store_true")
    ap.add_argument("--country", default="CN")
    args = ap.parse_args()
    run = Run(args)
    try:
        run.run()
    except SystemExit as exc:
        run.out.line(f"STOP: {exc}")
        run.out.close()
        return 1
    run.out.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
