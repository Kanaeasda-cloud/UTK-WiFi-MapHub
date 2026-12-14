"""Every way a set-up can get stuck must lead to the right step with the right help. Needs no trackers and no SteamVR."""
import hashlib
import json
import sys
import tempfile
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import setup_guide as g

failed = 0


def check(name, ok, info=""):
    global failed
    failed += not ok
    print("PASS" if ok else "FAIL", name, "" if ok else info)


READY = dict(
    bridge=True, bridgeKind="extension", steamvrInstalled=True, mapped=True, service=True, adb=True, written=True, everOnline=True, everTracked=True,
    firewallAllowed=True, ips=["192.168.1.5"], savedIp="192.168.1.5", online=1, tracking=1, vr=True, vrTrackers=1, applied=1, driverRegistered=True, maps=True,
)


def at(name, step, text="", action="", **changes):
    r = g.plan({**READY, **changes})
    s = r["steps"][r["current"]] if r["current"] >= 0 else {"id": "", "lines": r["doneLines"], "actions": []}
    ids = [a["id"] for a in s["actions"]]
    check(name, s["id"] == step and text in "".join(s["lines"]) and (not action or action in ids), f"-> {s['id']} {s['lines']} {ids}")


NEW = dict(everOnline=False, everTracked=False, written=False, online=0, tracking=0, vr=False, vrTrackers=None, applied=0, savedIp="", mapped=False)
at("nothing installed", "bridge", "Download ZIP", "pickBridge", **NEW, bridge=False, steamvrInstalled=False, service=False)
at("bridge downloaded", "bridge", "已经找到", "installBridge", **NEW, bridge=False, bridgeSource="x.zip", service=False)
at("original bridge", "maps", "自动开启", "addExtension", **NEW, bridgeKind="plain", service=False)
at("maps skipped", "steamvr", **NEW, bridgeKind="plain", skipMaps=True, steamvrInstalled=False, service=False)
at("unknown bridge version goes on", "steamvr", **NEW, bridgeKind="unknown", steamvrInstalled=False, service=False)
at("no SteamVR", "steamvr", "", "url", **NEW, steamvrInstalled=False, service=False)
at("not scanned", "mapped", "VIVE Hub", "mapped", **NEW, service=False)
N2 = {**NEW, "mapped": True}
at("service off", "service", "启动服务", "service", **N2, service=False)
at("service failed", "service", "端口被", "service", **N2, service=False, serviceError="端口被别的程序占用了")
at("VIVE Hub open", "service", "完全退出", **N2, service=False, viveHub=True)
at("service starting", "service", "正在启动", **N2, service=True, serviceBusy=True)
at("first start with SteamVR open", "service", "先关掉 SteamVR", **{**N2, "vr": True}, service=False, driverRegistered=False)
at("firewall closed", "firewall", "还没有允许", "firewall", **N2, firewallAllowed=False)
at("firewall question cancelled", "firewall", "正在拦截", "firewall", **N2, firewallBlocked=True)
at("firewall unclear does not stop", "usb", **N2, firewallAllowed=None)
at("no adb", "usb", "Platform-Tools", "pickAdb", **N2, adb=False)
at("adb downloaded", "usb", "已经找到", "installAdb", **N2, adb=False, adbSource="p.zip")
at("write WiFi", "usb", "USB-C", "usb", **N2)
N3 = {**N2, "written": True}
at("written, offline", "online", "电源键", "usb", **N3)
at("address of the PC changed", "online", "192.168.1.5", "usb", **{**N3, "savedIp": "192.168.1.5", "ips": ["192.168.1.9"]})
at("PC without network", "online", "没有连接网络", **{**N3, "ips": []})
at("trackers asleep, set up long ago", "online", "电源键", online=0, tracking=0)
at("connected, lost", "tracking", "慢慢走一圈", tracking=0, vr=False, vrTrackers=None, applied=0)
at("SteamVR off", "vr", "启动 SteamVR", "url", vr=False, vrTrackers=None, applied=0)
at("driver switched off", "vr", "管理插件", driverBlocked=True)
at("SteamVR needs a restart", "vr", "重新打开", vrTrackers=0, applied=0)
at("not calibrated", "calibrate", "8 字", "tab", applied=0)
at("all done", "", "每次玩之前")
at("all done without maps", "", "没有开启", bridgeKind="plain", skipMaps=True, maps=False)

# firewall rules as Windows stores them
PY = r"C:\Python\python.exe"
TCP = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=3680|LPort=9005|Name=a|"
UDP = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=9005|Name=b|"
APP = r"v2.10|Action={}|Active=TRUE|Dir=In|Protocol={}|{}App=c:\python\python.exe|Name=python.exe|"
for name, rules, want in [
    ("no rules", [], (False, False)),
    ("both ports", [TCP, UDP], (True, False)),
    ("only TCP", [TCP], (False, False)),
    ("program, all networks", [APP.format("Allow", 6, ""), APP.format("Allow", 17, "")], (True, False)),
    ("program, public networks only", [APP.format("Allow", 6, "Profile=Public|"), APP.format("Allow", 17, "Profile=Public|")], (None, False)),
    ("cancelled question", [TCP, UDP, APP.format("Block", 17, "Profile=Public|")], (True, True)),
    ("rule switched off", [TCP, UDP.replace("TRUE", "FALSE")], (False, False)),
    ("other program", [APP.format("Block", 6, "").replace("python.exe", "game.exe"), TCP, UDP], (True, False)),
    ("outgoing", [TCP.replace("Dir=In", "Dir=Out"), UDP], (False, False)),
]:
    got = g.firewall_state(rules, PY)
    check("firewall: " + name, got == want, str(got))

# why the service did not start
for name, log, want in [
    ("port in use", "Service output:\nlisten failed: [Errno 10048] error while attempting to bind", "VIVE Hub"),
    ("no Python", "This command cannot be run due to the error: The system cannot find the file specified.", "没有找到 Python"),
    ("other", "20:17:45.208   Error  Something failed: xyz", "xyz"), ("empty", "", "没有留下说明"),
]:
    got = g.explain_service_log(log)
    check("start error: " + name, want in got, got)

# downloaded files
tmp = Path(tempfile.mkdtemp())


def make(name, files):
    with zipfile.ZipFile(tmp / name, "w") as z:
        for k, v in files.items():
            z.writestr(k, v)
    return tmp / name


GUARD = 'if __name__ == "__main__":\n    main()\n'
SERVER = "class ServerControl: pass\nclass PoseUdpProtocol: pass\nasync def handle_client(): pass\nasync def route_http_request(): pass\nCONTROL_API_COMMANDS = {}\n" \
         "def classify_pose_packet(): pass\nclass EventLog: pass\ndef main(): pass\n\n\n" + GUARD
good = make("Vive_Ultimate_tracker_Wifi_Solution-main.zip", {"a-main/server/utk_keepalive_server.py": SERVER.replace("\n", "\r\n"), "a-main/app/UTK-WiFiOnly-App.ps1": "x"})
other = make("Vive_Ultimate_tracker_Wifi-firmware.zip", {"rom.img": "x"})
found = g.find_download(g.BRIDGE_MARKS, ("*[Uu]ltimate*[Ww]ifi*.zip",), tmp)
check("finds the right download", found == good, str(found))
check("refuses another ZIP", not g.install_zip(other, g.BRIDGE_MARKS, tmp / "t1", "桥接程序")["ok"] and not (tmp / "t1").exists())
(tmp / "broken.zip").write_bytes(b"PK\x03\x04 half")
check("broken download", "重新下载" in g.install_zip(tmp / "broken.zip", g.BRIDGE_MARKS, tmp / "t2", "桥接程序").get("error", ""))
evil = make("evil.zip", {"server/utk_keepalive_server.py": "x", "app/UTK-WiFiOnly-App.ps1": "x", "../../out.txt": "x"})
check("no file outside the folder", not g.install_zip(evil, g.BRIDGE_MARKS, tmp / "t3", "桥接程序")["ok"] and not (tmp.parent / "out.txt").exists() and not (tmp / "t3").exists())
(tmp / "half").mkdir()
check("keeps an existing folder", not g.install_zip(good, g.BRIDGE_MARKS, tmp / "half", "桥接程序")["ok"] and (tmp / "half").is_dir())
b = tmp / "05-Bridge-Driver"
check("installs the bridge", g.install_zip(good, g.BRIDGE_MARKS, b, "桥接程序")["ok"] and g.bridge_kind(b) == "plain")


def state():
    return {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in b.rglob("*") if p.is_file()}


ext, before = Path(__file__).resolve().parent / "bridge_ext" / "utkhub_ext.py", state()
check("adds the extension", g.add_extension(b, ext)["ok"] and g.bridge_kind(b) == "extension")
once = state()
check("adds it only once", g.add_extension(b, ext)["ok"] and state() == once)
check("takes it out again", g.remove_extension(b)["ok"] and state() == before, str(state()))
server = b / "server" / "utk_keepalive_server.py"
server.write_text("something = 1\n" + GUARD, encoding="utf-8")
before = state()
check("leaves an unknown bridge alone", not g.add_extension(b, ext)["ok"] and state() == before)
server.write_text(SERVER + "# map_sync_host_override\n", encoding="utf-8")
check("a bridge with its own interface", g.bridge_kind(b) == "custom" and g.add_extension(b, ext)["ok"])

# nothing personal in the report
facts = {**READY, "python": str(Path.home() / "python.exe"), "serviceError": f"{Path.home()}\\x 192.168.1.5 SN FA12B3C45678 C:\\Users\\tom\\y"}
text = g.report(facts, g.plan(facts), {"UTK Hub": "1.4.0", "Windows": "10.0.26300", "Python": "3.14.10"})
check("report without personal data", not any(w in text for w in ("192.168.1.5", "FA12B3C45678", "tom", Path.home().name)) and "10.0.26300" in text, text)
check("memory survives nonsense", g.Memory(other).read() == {} and g.Memory(tmp / "m.json").note(written=True) == json.loads((tmp / "m.json").read_text()))

print("ALL PASS" if not failed else f"{failed} FAILED")
sys.exit(bool(failed))