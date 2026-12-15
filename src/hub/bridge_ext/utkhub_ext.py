"""UTK Hub extension for the WiFi bridge service (our own code, MIT; nothing here comes from the bridge project).

UTK Hub copies this file next to the user's own bridge server and adds one call to it (setup_guide.add_extension).
It runs inside the service and adds what map transfers and room scans need:

  POST /trackers/<ip>/raw   one of the commands VIVE Hub uses for maps and room set-up, to one tracker (API key as usual)
  GET  /status              "map_sync_host_override" and "utkhub_ext", so that UTK Hub knows it is there
  log                       control messages of the trackers, and about 16 poses a second each, written after the pose was sent

Every change wraps a function that exists; if one is missing (another bridge version), nothing is changed at all.
"""

from __future__ import annotations

import asyncio
import inspect
import ipaddress
import itertools
import re
import time
import urllib.parse

VERSION = 1
SAMPLE_NS = 60_000_000
ALLOWED = re.compile(
    r"(AHT1,1,1,1|FW[012]|Wc[A-Z]{2}|ATM(20|21|11)|pMS_(SC|ILA|IHA|ES)|ALE|WH|WS"
    r"|WI\d{1,3}(\.\d{1,3}){3}|Wf\d{1,5}|W[stp][\x21-\x7e]{1,13})"
)


def allowed(command: str) -> bool:
    if not ALLOWED.fullmatch(command):
        return False
    if command.startswith("WI"):
        try:
            ipaddress.IPv4Address(command[2:])
        except ValueError:
            return False
    return True


class _Log:
    """The service's log; messages received from trackers keep their bytes and reach the disk at once."""

    def __init__(self, log) -> None:
        self._log = log

    def __getattr__(self, name):
        return getattr(self._log, name)

    def write(self, event) -> None:
        if event.get("event") == "recv":
            write_raw(self._log, event)
        else:
            self._log.write(event)


def write_raw(log, event) -> None:
    before = log.debug_enabled
    log.debug_enabled = True        # otherwise the log leaves the bytes out
    try:
        log.write(event)
    finally:
        log.debug_enabled = before
    file = getattr(log, "_file", None)
    if file:
        file.flush()


def install(g: dict) -> bool:
    """g: the globals of the running server."""
    try:
        control, udp, client, route = g["ServerControl"], g["PoseUdpProtocol"], g["handle_client"], g["route_http_request"]
        commands, classify = g["CONTROL_API_COMMANDS"], g["classify_pose_packet"]
        send, status, received = control.send_command, control.status, udp.datagram_received
        client_args = inspect.signature(client)
        ok = (
            {"log", "full_payload_hex", "log_recv_events", "writer"} <= set(client_args.parameters)
            and list(inspect.signature(route).parameters) == ["method", "path", "headers", "body", "control"]
            and {"action", "ip", "serial", "options"} <= set(inspect.signature(send).parameters)
            and hasattr(g["EventLog"], "write")
        )
    except (KeyError, AttributeError, TypeError, ValueError):
        ok = False
    if not ok:
        print("UTK Hub extension: this bridge version is not supported; map transfers stay off", flush=True)
        return False

    numbers = itertools.count(1)

    async def send_raw(self, command: str, target: str):
        if not allowed(command):
            return 400, {"ok": False, "error": "bad_raw_command"}
        if not target or target.lower() == "all":
            return 400, {"ok": False, "error": "raw_needs_one_target"}
        key = f"utkhub_raw_{next(numbers)}"
        commands[key] = command
        try:
            by = {"ip": target} if re.fullmatch(r"\d{1,3}(\.\d{1,3}){3}", target) else {"serial": target}
            result = None
            last_exc = None
            for attempt in range(3):
                # Prune already-closing stale sockets for this IP so one dead writer doesn't abort live writers
                writers_map = getattr(self, "_active_control_writers", None)
                if isinstance(writers_map, dict) and "ip" in by:
                    per_ip = writers_map.get(by["ip"])
                    if isinstance(per_ip, dict):
                        for w in [w for w in list(per_ip) if getattr(w, "is_closing", lambda: False)()]:
                            per_ip.pop(w, None)
                try:
                    result = dict(await send(self, key, **by))
                    break
                except OSError as exc:
                    last_exc = exc
                    if attempt < 2:
                        await asyncio.sleep(0.08)
            if result is None:
                return 503, {"ok": False, "error": f"control_send_failed: {last_exc}"}
        finally:
            commands.pop(key, None)
        if result.get("ok") and command[:2] in ("Ws", "Wt", "Wp"):
            result["command"] = command[:2] + "…"       # parts of a WiFi name or password
        error = {"unknown_serial": 404, "no_connected_target": 409}
        return (200 if result.get("ok") else error.get(str(result.get("error")), 400)), result

    async def route_with_raw(method, path, headers, body, control):
        parts = [p for p in path.split("/") if p]
        if len(parts) == 3 and parts[0] == "trackers" and parts[2] == "raw":
            if method != "POST":
                return 405, {"ok": False, "error": "method_not_allowed", "allow": "POST"}
            command = str(body.get("command", "")).strip() if isinstance(body, dict) else ""
            return await send_raw(control, command, urllib.parse.unquote(parts[1]).strip())
        return await route(method, path, headers, body, control)

    def status_with_maps(self):
        return {**status(self), "map_sync_host_override": True, "utkhub_ext": VERSION}

    async def client_with_log(*args, **kwargs):
        bound = client_args.bind(*args, **kwargs)
        try:
            local = bound.arguments["writer"].get_extra_info("sockname")
            if int(local[1]) == 9005:
                bound.arguments.update(log=_Log(bound.arguments["log"]), full_payload_hex=True, log_recv_events=True)
        except (TypeError, ValueError, IndexError):
            pass
        return await client(*bound.args, **bound.kwargs)

    last: dict[str, int] = {}

    def received_and_sampled(self, data, addr):
        received(self, data, addr)      # first of all the pose goes out
        try:
            now = time.monotonic_ns()
            if getattr(self, "_log_recv_events", False) or len(data) != 43 or now - last.get(addr[0], 0) < SAMPLE_NS:
                return
            last[addr[0]] = now
            write_raw(self._log, {
                "event": "udp_recv", "peer": f"{addr[0]}:{addr[1]}", "bytes": len(data),
                "packet_class": classify(data), "preview_hex": data.hex(" "),
            })
        except Exception:  # noqa: BLE001 - a log entry must never disturb the tracking
            pass

    control.status = status_with_maps
    udp.datagram_received = received_and_sampled
    g["route_http_request"] = route_with_raw
    g["handle_client"] = client_with_log
    return True
