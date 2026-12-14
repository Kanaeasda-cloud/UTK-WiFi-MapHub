"""Plays room scans with a made-up tracker and clock: the pauses real trackers make must not end a scan, real failures must."""
import argparse
import contextlib
import io
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import mapbuild_live as m

failed = 0


class Clock:
    def __init__(self):
        self.t = 1_000_000.0

    def time(self):
        return self.t

    def sleep(self, s):
        self.t += s

    def __getattr__(self, name):       # strftime and the like
        import time
        return getattr(time, name)


class Tracker:
    """Follows the instructions; gaps: {command: (seconds without poses, seconds until it tracks again)}."""

    def __init__(self, clock, gaps, located=True, hiccup=0.0, off_after="", lost_in_scan=False, says_created=True, overshoot=0.0, needs_hint=False):
        self.c, self.gaps, self.hiccup, self.off_after, self.lost_in_scan, self.says = clock, gaps, hiccup, off_after, lost_in_scan, says_created
        self.status, self.silent_until, self.good_at, self.msgs, self.next = 2 if located else 3, 0.0, None, [], clock.t
        self.base, self.sent, self.off, self.run = 0.0, [], False, None
        self.fh = self
        self.overshoot, self.needs_hint = overshoot, needs_hint

    def close(self):
        pass

    def send(self, ip, command, out, dry):
        self.sent.append(command)
        if command == self.off_after:
            self.off = True
        if command in self.gaps:
            pause, after = self.gaps[command]
            # real trackers go on in the old map for up to two seconds
            self.silent_from, self.silent_until = self.c.t + .5, self.c.t + .5 + pause
            if command == "ATM20":
                self.good_at = self.silent_until + after
        if command == "ALE":
            self.msgs.append((self.c.t + 5, "MS0,6"))

    def poll(self):
        out, now = [], self.c.t
        for item in [x for x in self.msgs if x[0] <= now]:
            self.msgs.remove(item)
            out.append((item[0], "msg", item[1]))
        st = self.run.state
        if self.good_at and now >= self.good_at:
            self.good_at, self.status = None, 2
            if self.says:
                out.append((now, "msg", "MS0,3"))
        elif self.good_at and now >= self.silent_until:
            self.status = 3
        if st["stage"] == "scan" and self.lost_in_scan and self.status == 2:
            self.status = 4
            out.append((now, "msg", "p83:0:0"))
        if st["stage"] == "scan" and st["area"] == 2 and self.hiccup:
            self.silent_from, self.silent_until, self.hiccup = now, now + self.hiccup, 0
        if self.off or getattr(self, "silent_from", now + 1) <= now < self.silent_until or now < self.next:
            return out
        self.next = now + .0625
        # To the right the angle gets smaller. The turn is too far (overshoot), or ends short until the scan says so (needs_hint)
        base = -90.0 * max(st["area"], 0) - (self.overshoot if st["area"] % 4 == 2 else 0)
        if self.needs_hint and st["stage"] == "turn" and "再向右转一点" not in st["text"]:
            base += 60.0
        az, el = {"up": (0, 60), "down": (0, -60), "left": (75, 0), "right": (-75, 0)}.get(st["want"] if st["stage"] == "scan" else "", (0, 0))
        out.append((now, "pose", (self.status, (m.wrap(base + az), el, 0, 0), (0.0, 0.0, 0.0))))
        return out


def play(name, want, gaps=None, **kw):
    global failed
    clock = Clock()
    tracker = Tracker(clock, {"ATM20": (3.7, 1), "pMS_ES": (3.7, 0)} | (gaps or {}), **kw)
    m.time, m.send, m.camera_angles = clock, tracker.send, lambda q: q[:2]
    m.LogSource = lambda *a, **k: tracker
    m.RUNS = Path(tempfile.mkdtemp())
    run = m.Run(argparse.Namespace(ip="10.0.0.1", resume=False, replay=None, no_send=False, mute=True, country="CN"))
    tracker.run, run.out.beep = run, lambda *a, **k: None
    begin = clock.t
    try:
        with contextlib.redirect_stdout(io.StringIO()):
            run.run()
        got = run.state["result"]
    except SystemExit as e:
        got = str(e)
    run.out.close()
    ok = want in got and (want != "ok" or got == "ok" and tracker.sent[-5:] == ["pMS_SC", "pMS_ILA", "pMS_IHA", "pMS_ES", "ALE"])
    failed += not ok
    print("PASS" if ok else "FAIL", name, f"[{clock.t - begin:.0f} s, {got}]", "" if ok else tracker.sent)


play("usual pauses (3.7 s)", "ok")
play("longest pause of a recording (7.1 s), then 8 s unlocated", "ok", {"ATM20": (7.1, 8)})
play("slow tracker (20 s)", "ok", {"ATM20": (20, 10)})
play("new room: not located at the start", "ok", located=False)
play("no message about the new map", "ok", says_created=False)
play("WiFi away for 5 s in the scan", "ok", hiccup=5.0)
play("turned too far to the back (the left side then never came)", "ok", overshoot=35.0)
play("turns too little until told", "ok", needs_hint=True)
play("switched off in the scan", "掉线", off_after="pMS_ILA")
play("switched off when the map starts", "掉线", off_after="ATM20")
play("never tracks again", "2 分钟内没有建立新地图", {"ATM20": (3, 500)})
play("lost in the scan", "丢失追踪超过 1 分钟", lost_in_scan=True)
print("ALL PASS" if not failed else f"{failed} FAILED")
sys.exit(bool(failed))