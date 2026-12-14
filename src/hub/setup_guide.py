"""新手向导: finds out how far the set-up has got and says what to do next, in plain words.

plan(facts) holds all the decisions and touches nothing, so every situation can be tested (test_guide.py).
gather() collects the facts; install_*() put downloaded ZIP files in place. Nothing here goes online.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import sys
import time
import zipfile
from pathlib import Path

BRIDGE_PAGE = "https://github.com/citrand/Vive_Ultimate_tracker_Wifi_Solution"
ADB_PAGE = "https://developer.android.com/tools/releases/platform-tools"
BRIDGE_MARKS = ("server/utk_keepalive_server.py", "app/UTK-WiFiOnly-App.ps1")
ADB_MARKS = ("adb.exe", "AdbWinApi.dll")


def act(kind: str, label: str, **more) -> dict:
    return {"id": kind, "label": label, **more}


def plan(f: dict) -> dict:
    """The steps in order; the first one that is not done is what to do now."""
    online, tracking = int(f.get("online") or 0), int(f.get("tracking") or 0)
    seen = bool(f.get("everOnline")) or online > 0
    steps: list[dict] = []

    def step(kind, title, done, lines=(), actions=(), help_=""):
        steps.append({"id": kind, "title": title, "done": bool(done), "lines": list(lines), "actions": list(actions), "help": help_})

    # 1. the bridge
    if f.get("bridgeSource"):
        lines = [f"已经找到你下载的桥接：{f['bridgeSource']}", "点“自动安装”，程序会把它放到正确的位置。"]
        actions = [act("installBridge", "自动安装"), act("pickBridge", "选别的文件")]
    else:
        lines = ["点“打开下载页”。", "在网页上点绿色的 Code 按钮，再点 Download ZIP。", "下载完回到这里，点“自动安装”。不用自己解压。"]
        actions = [act("url", "打开下载页", url=BRIDGE_PAGE), act("pickBridge", "自动安装")]
    step("bridge", "安装 WiFi 桥接程序", f.get("bridge"), lines, actions,
         "桥接程序负责接收 UTK 的数据，由另一位作者制作，许可证不允许我们打包，所以要单独下载一次。")

    kind = f.get("bridgeKind")
    step("maps", "开启传图和房间扫描", f.get("bridge") and (kind != "plain" or f.get("skipMaps")),
         ["原版桥接不能往 UTK 传地图，也不能扫描房间。", "点“自动开启”，程序会在你电脑上的桥接里加一个小扩展。"]
         + (["服务会自动重启一次，UTK 会断开几秒再连上。"] if f.get("service") else []),
         [act("addExtension", "自动开启"), act("skipMaps", "先跳过")],
         "只加载 UTK Hub 自带的扩展文件，不改桥接原有的功能。以后可以在这里一键还原。")

    # 2. SteamVR
    step("steamvr", "安装 SteamVR", f.get("steamvrInstalled"),
         ["点“安装 SteamVR”，在 Steam 里装好。", "装好后启动一次 SteamVR，再关掉它。"],
         [act("url", "安装 SteamVR", url="steam://install/250820")], "启动过一次，SteamVR 才会建立它的设置文件。")

    # 3. paired and scanned with the official program
    step("mapped", "用官方 VIVE Hub 配对并扫描房间", f.get("mapped") or f.get("everTracked") or tracking > 0,
         ["这一步要用 UTK 自带的接收器和官方软件 VIVE Hub。", "在 VIVE Hub 里配对每一台 UTK，并扫描一次你现在用的房间。",
          "完成后完全退出 VIVE Hub（右下角托盘图标也要退出）。", "点“我已经做完了”。"],
         [act("mapped", "我已经做完了")], "UTK 靠这张房间地图知道自己在哪里。换了房间要重新扫描。")

    # 4. the service
    error = str(f.get("serviceError") or "")
    lines, actions = [], [act("service", "启动服务")]
    if f.get("serviceBusy"):
        lines, actions = ["正在启动，请等几秒…"], []
    elif f.get("service"):
        lines, actions = ["服务正在运行。"], []
    else:
        if error:
            lines.append("上次没有启动成功：" + error)
        if f.get("viveHub"):
            lines.append("VIVE Hub 正在运行，它会占用同样的端口。请先完全退出它（右下角托盘图标也要退出）。")
        if f.get("vr") and not f.get("driverRegistered"):
            lines.append("先关掉 SteamVR，第一次启动服务时要给它安装驱动。")
        lines.append("点“启动服务”。以后每次玩之前也要先做这一步。")
    step("service", "启动 WiFi 服务", f.get("service") and not f.get("serviceBusy"), lines, actions,
         "这个按钮和右上角的“启动服务”是同一个。")

    # 5. firewall: nothing to do once a tracker got through
    blocked = bool(f.get("firewallBlocked"))
    step("firewall", "允许通过防火墙", online > 0 or (not blocked and f.get("firewallAllowed") is not False),
         (["Windows 防火墙正在拦截 UTK 的连接（通常是以前弹窗时点了“取消”）。"] if blocked else ["Windows 防火墙还没有允许 UTK 连接这台电脑。"])
         + ["点“允许连接”，在弹出的窗口里点“是”。"],
         [act("firewall", "允许连接", python=str(f.get("python") or ""))],
         "只放行 UTK 用到的端口，并且只允许同一个局域网里的设备。如果装了其他安全软件，还要在那里允许 python.exe。")

    # 6. write the WiFi settings over USB
    if f.get("adb"):
        lines = ["用能传数据的 USB-C 线把一台 UTK 接到电脑（有些线只能充电）。", "点“打开 USB 配置”，取消勾选“保留已存的 WiFi”，填写 WiFi 名称和密码。",
                 "点“写入 WiFi 模式”，看到“写入成功”后拔线。", "有几台 UTK 就重复几次。"]
        actions = [act("usb", "打开 USB 配置"), act("written", "都已经写好了")]
    elif f.get("adbSource"):
        lines = [f"已经找到你下载的 USB 工具：{f['adbSource']}", "点“自动安装”。"]
        actions = [act("installAdb", "自动安装"), act("pickAdb", "选别的文件"), act("written", "以前已经写好了")]
    else:
        lines = ["先装一个 Google 的小工具，用来通过 USB 设置 UTK。", "点“打开下载页”，下载 Windows 版 SDK Platform-Tools。",
                 "下载完回到这里，点“自动安装”。不用自己解压。"]
        actions = [act("url", "打开下载页", url=ADB_PAGE), act("pickAdb", "自动安装"), act("written", "以前已经写好了")]
    step("usb", "把 WiFi 写进 UTK", seen or f.get("written"), lines, actions,
         "每台 UTK 只需要做一次。WiFi 要用 5GHz，并且和电脑连在同一个路由器上。换了 WiFi 或电脑 IP 以后要重写。")

    # 7. connected
    ips, old_ip = list(f.get("ips") or []), str(f.get("savedIp") or "")
    moved = bool(old_ip and ips and old_ip not in ips)
    if not ips:
        lines, actions = ["电脑现在没有连接网络。请先连上 UTK 用的那个路由器。"], []
    elif moved:
        lines = [f"电脑的 IP 变了：UTK 里记的是 {old_ip}，现在是 {'、'.join(ips[:3])}。UTK 还在找旧的地址，所以连不上。",
                 "如果电脑连错了 WiFi 或开着 VPN，先换回来、关掉。",
                 "否则用 USB 线接上 UTK，点“打开 USB 配置”，保留勾选“保留已存的 WiFi”，直接点“写入 WiFi 模式”。每台都要做。"]
        actions = [act("usb", "打开 USB 配置")]
    else:
        lines = ["短按 UTK 的电源键唤醒它，等 20 秒。", "看 UTK 的灯：一直闪蓝灯，说明还没有连上。",
                 "还是连不上时，依次检查：WiFi 名称和密码有没有写错；是不是 5GHz；电脑和 UTK 是不是在同一个路由器上（不要用访客网络）；电脑有没有开 VPN。",
                 "不确定 WiFi 有没有写对，就用 USB 再写一次。"]
        actions = [act("usb", "打开 USB 配置"), act("firewall", "重新允许防火墙", python=str(f.get("python") or ""))]
    step("online", "让 UTK 连上电脑", online > 0, lines, actions,
         "想让电脑的 IP 不再变化，可以在路由器里给电脑绑定固定 IP（也叫“静态地址分配”或“DHCP 保留”）。")

    # 8. knows where it is
    step("tracking", "让 UTK 认出房间", tracking > 0,
         ["把房间的灯打开。", "拿着 UTK 在房间里慢慢走一圈，镜头朝向家具和墙面，不要对着白墙、天花板或镜子，也不要用手挡住镜头。",
          "左边的列表显示“1 台定位中”就成功了。"], [act("mapped", "重新看扫描说明", show="mapped")] if online else [],
         "超过一分钟还是不行，通常是 UTK 里的地图不是这个房间的，或者家具变动很大。需要用 VIVE Hub 重新扫描：先在“USB 配置”里切回接收器模式，扫完再写入 WiFi 模式。")

    # 9. SteamVR shows it
    in_vr = f.get("vrTrackers")
    actions = []
    if f.get("driverBlocked"):
        lines = ["SteamVR 把 UTK 的驱动关掉了。", "打开 SteamVR 的菜单 → 设置 → 启动/关闭 → 管理插件。", "把 utk_wifi_tracker 打开，然后重启 SteamVR。"]
    elif not f.get("vr"):
        lines, actions = ["点“启动 SteamVR”，戴上或连接好头显。"], [act("url", "启动 SteamVR", url="steam://rungameid/250820")]
    elif in_vr == 0:
        lines = ["SteamVR 已经打开，但是还没有看到 UTK。", "关掉 SteamVR，再重新打开一次。驱动要在重启以后才会加载。"]
    else:
        lines = ["SteamVR 正在运行。"]
    step("vr", "在 SteamVR 里看到 UTK", f.get("vr") and not f.get("driverBlocked") and in_vr != 0, lines, actions)

    # 10. calibration
    step("calibrate", "空间校准", f.get("applied") or (f.get("calibratedBefore") and not f.get("vr")),
         ["这一步让 UTK 和头显对齐，不然 UTK 会出现在错误的位置。", "点“去校准”，选“右手柄”，点“开始一次校准”。",
          "把 UTK 紧贴右手柄，一起慢慢画 8 字，直到提示完成。"],
         [act("tab", "去校准", tab=1)], "不需要安装 SpaceCalibrator；如果装了，请不要同时打开它。")

    current = next((i for i, s in enumerate(steps) if not s["done"]), -1)
    done_lines = ["每次玩之前：先点“启动服务”，再按一下 UTK 的电源键，看到“定位中”后打开 SteamVR。",
                  "UTK 的位置偏了：到“空间校准”页重新校准一次。", "玩完以后：点右上角的“全部关机”，UTK 就不会一直耗电。"]
    if not f.get("maps"):
        done_lines.append("传图和房间扫描没有开启。这不影响追踪和校准；需要时点上面的“开启传图和房间扫描”。")
    for s in steps:
        if s["id"] == "maps" and kind == "extension":
            s["lines"] = ["已经开启。如果想恢复成原版桥接，点“还原桥接”。"]
            s["actions"] = [act("removeExtension", "还原桥接")]
        elif s["id"] == "maps" and kind == "custom":
            s["lines"], s["actions"] = ["你的桥接本来就支持传图和扫描。"], []
        elif s["id"] == "maps" and f.get("bridge") and kind == "unknown":
            s["lines"], s["actions"] = ["这个版本的桥接暂时不支持。连接、追踪和校准不受影响。"], []
    return {"steps": steps, "current": current, "doneLines": done_lines}


# ---------------------------------------------------------------- facts
class Memory:
    """What was achieved before, so that a problem today is told apart from a first set-up."""

    def __init__(self, file: Path):
        self.file = file

    def read(self) -> dict:
        try:
            data = json.loads(self.file.read_text(encoding="utf-8"))
            return data if isinstance(data, dict) else {}
        except (OSError, ValueError):
            return {}

    def note(self, **changes) -> dict:
        old = self.read()
        new = {**old, **changes}
        if new != old:
            try:
                self.file.parent.mkdir(parents=True, exist_ok=True)
                tmp = self.file.with_suffix(".tmp")
                tmp.write_text(json.dumps(new), encoding="utf-8")
                os.replace(tmp, self.file)
            except OSError:
                pass
        return new


def read_firewall_rules() -> list[str]:
    if sys.platform != "win32":
        return []
    import winreg

    path = r"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules"
    rules = []
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, path) as key:
        for i in range(winreg.QueryInfoKey(key)[1]):
            rules.append(str(winreg.EnumValue(key, i)[1]))
    return rules


def firewall_state(rules: list[str], python: str, port: int = 9005) -> tuple[bool | None, bool]:
    """(allowed, blocked) for the service's Python and the tracker port. allowed is None when only some networks are covered."""
    python = os.path.normcase(os.path.expandvars(python))
    full, partly, blocked = set(), set(), False
    for rule in rules:
        parts = [p.split("=", 1) for p in rule.split("|") if "=" in p]
        one = {k: v for k, v in parts}
        if one.get("Active") != "TRUE" or one.get("Dir") != "In":
            continue
        protocols = {one["Protocol"]} & {"6", "17"} if "Protocol" in one else {"6", "17"}
        app = os.path.normcase(os.path.expandvars(one.get("App", "")))
        ports = [v for k, v in parts if k in ("LPort", "LPort2_10")]
        hit = any(p == str(port) or re.fullmatch(r"\d+-\d+", p) and int(p.split("-")[0]) <= port <= int(p.split("-")[1]) for p in ports)
        if not protocols or app and app != python or ports and not hit or not app and not ports or "Svc" in one:
            continue
        if one.get("Action") == "Block":
            blocked = True
        elif one.get("Action") == "Allow":
            (partly if "Profile" in one else full).update(protocols)
    allowed = True if full == {"6", "17"} else None if full | partly == {"6", "17"} else False
    return allowed, blocked


def _json(path: Path) -> dict:
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def steamvr_state(openvr_paths: Path, package: Path) -> dict:
    """Is SteamVR there, is the tracker driver registered, and has SteamVR switched it off?"""
    paths = _json(openvr_paths)
    ours = os.path.normcase(os.path.abspath(package))
    known = [os.path.normcase(os.path.abspath(str(p))) for p in paths.get("external_drivers") or []]
    section = {}
    for folder in paths.get("config") or []:
        section = _json(Path(str(folder)) / "steamvr.vrsettings").get("driver_utk_wifi_tracker") or section
    return {
        "steamvrInstalled": any(Path(str(p)).is_dir() for p in paths.get("runtime") or []),
        "driverRegistered": ours in known,
        "driverBlocked": section.get("enable") is False or section.get("blocked_by_safe_mode") is True,
    }


# ---------------------------------------------------------------- downloaded files
def downloads() -> Path:
    if sys.platform == "win32":
        try:
            import winreg

            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders") as key:
                return Path(os.path.expandvars(str(winreg.QueryValueEx(key, "{374DE290-123F-4565-9164-39C4925E467B}")[0])))
        except OSError:
            pass
    return Path.home() / "Downloads"


def top_folder(names: list[str], marks: tuple[str, ...]) -> str | None:
    """The folder inside a ZIP that holds all marks; "" for the top, None when it is another ZIP."""
    for name in names:
        if name.endswith(marks[0]):
            top = name[: -len(marks[0])]
            if (not top or top.endswith("/")) and all(top + m in names for m in marks):
                return top
    return None


def find_download(marks: tuple[str, ...], patterns: tuple[str, ...], folder: Path | None = None) -> Path | None:
    folder = folder or downloads()
    found = []
    try:
        for pattern in patterns:
            found += [p for p in folder.glob(pattern) if p.is_file()]
        found.sort(key=lambda p: p.stat().st_mtime, reverse=True)
    except OSError:
        return None
    for p in found[:5]:
        try:
            with zipfile.ZipFile(p) as z:
                if top_folder(z.namelist(), marks) is not None:
                    return p
        except (OSError, zipfile.BadZipFile):
            continue
    return None


def install_zip(source: Path, marks: tuple[str, ...], target: Path, what: str) -> dict:
    """Unpacks the right folder of the ZIP as target. An existing target is never overwritten."""
    if all((target / m).is_file() for m in marks):
        return {"ok": True}
    if target.exists():
        return {"ok": False, "error": f"{target} 已经存在，但是里面的文件不完整。请把这个文件夹改名或删除，再试一次。"}
    tmp = target.with_name(target.name + ".tmp")
    try:
        with zipfile.ZipFile(source) as z:
            top = top_folder(z.namelist(), marks)
            if top is None:
                return {"ok": False, "error": f"这个压缩包不是{what}。请按上面的步骤重新下载。"}
            if tmp.exists():
                shutil.rmtree(tmp)
            root = tmp.resolve()
            for info in z.infolist():
                name = info.filename[len(top):]
                if not info.filename.startswith(top) or not name or info.is_dir():
                    continue
                out = (tmp / name).resolve()
                if root not in out.parents:
                    raise ValueError("压缩包里有不正常的路径")
                out.parent.mkdir(parents=True, exist_ok=True)
                with z.open(info) as src, out.open("wb") as dst:
                    shutil.copyfileobj(src, dst)
        for attempt in range(10):
            try:
                tmp.rename(target)
                break
            except PermissionError:     # a virus scanner still looks at the new files
                if attempt == 9:
                    raise
                time.sleep(0.3)
        return {"ok": True}
    except zipfile.BadZipFile:
        return {"ok": False, "error": "压缩包打不开，可能没有下载完整。请重新下载。"}
    except (OSError, ValueError, RuntimeError) as exc:
        shutil.rmtree(tmp, ignore_errors=True)
        return {"ok": False, "error": f"安装失败：{exc}。请确认 UTK Hub 放在 C:\\UTK 这样的普通文件夹里。"}


# ---------------------------------------------------------------- our extension in the user's bridge
HOOK_BEGIN = "# >>> UTK Hub extension: added on this PC by UTK Hub, removed by it as well\n"
HOOK_END = "# <<< UTK Hub extension\n"
HOOK = HOOK_BEGIN + """try:
    import utkhub_ext

    utkhub_ext.install(globals())
except Exception as _utkhub_error:
    print(f"UTK Hub extension: {_utkhub_error}", flush=True)
""" + HOOK_END
MAIN_GUARD = 'if __name__ == "__main__":\n'
NEEDED = ("class ServerControl", "class PoseUdpProtocol", "async def handle_client(", "async def route_http_request(",
          "CONTROL_API_COMMANDS", "def classify_pose_packet(", "class EventLog")


def _server(bridge: Path) -> tuple[Path, str, bool]:
    path = bridge / "server" / "utk_keepalive_server.py"
    raw = path.read_bytes().decode("utf-8")
    return path, raw.replace("\r\n", "\n"), "\r\n" in raw


def _save(path: Path, text: str, crlf: bool) -> None:
    tmp = path.with_name(path.name + ".utkhub-new")
    tmp.write_bytes((text.replace("\n", "\r\n") if crlf else text).encode("utf-8"))
    os.replace(tmp, path)


def bridge_kind(bridge: Path) -> str:
    """extension: with ours; custom: its own /raw interface; plain: can take the extension; unknown: cannot."""
    try:
        text = _server(bridge)[1]
    except (OSError, UnicodeDecodeError):
        return "unknown"
    if HOOK_BEGIN in text:
        return "extension" if (bridge / "server" / "utkhub_ext.py").is_file() else "plain"
    if "map_sync_host_override" in text:
        return "custom"
    return "plain" if text.count("\n" + MAIN_GUARD) == 1 and all(n in text for n in NEEDED) else "unknown"


def add_extension(bridge: Path, extension: Path) -> dict:
    """Copies our extension next to the bridge server and adds the call to it. Also brings an older one up to date."""
    kind = bridge_kind(bridge)
    if kind == "custom":
        return {"ok": True}
    if kind == "unknown":
        return {"ok": False, "error": "这个版本的桥接暂时不支持传图和扫描，没有修改任何文件。连接、追踪和校准不受影响。"}
    try:
        data, copy = extension.read_bytes(), bridge / "server" / "utkhub_ext.py"
        if not copy.is_file() or copy.read_bytes() != data:
            copy.write_bytes(data)
        path, text, crlf = _server(bridge)
        if HOOK_BEGIN not in text:
            new = text.replace("\n" + MAIN_GUARD, "\n" + HOOK + "\n\n" + MAIN_GUARD)
            compile(new, str(path), "exec")
            _save(path, new, crlf)
        return {"ok": True}
    except (OSError, SyntaxError) as exc:
        return {"ok": False, "error": f"修改桥接失败：{exc}"}


def remove_extension(bridge: Path) -> dict:
    """Back to the very same files as before."""
    try:
        path, text, crlf = _server(bridge)
        if HOOK in text:
            _save(path, text.replace(HOOK + "\n\n", ""), crlf)
        elif HOOK_BEGIN in text:
            return {"ok": False, "error": "桥接文件在别处被改过，请重新下载桥接。"}
        (bridge / "server" / "utkhub_ext.py").unlink(missing_ok=True)
        return {"ok": True}
    except (OSError, UnicodeDecodeError) as exc:
        return {"ok": False, "error": f"还原桥接失败：{exc}"}


# ---------------------------------------------------------------- why the service did not start
def explain_service_log(text: str) -> str:
    low = text.lower()
    if "10048" in low or "address already in use" in low or "only one usage of each socket" in low:
        return "端口被别的程序占用了。请完全退出 VIVE Hub（右下角托盘图标也要退出），还不行就重启电脑。"
    if "10013" in low:
        return "Windows 不允许使用需要的端口。请重启电脑再试一次。"
    if "json" in low and ("config" in low or "server.json" in low) and ("expecting" in low or "invalid" in low):
        return "桥接的设置文件 configs\\server.json 写坏了。把它删掉再启动，程序会建一份新的。"
    if "cannot find the file specified" in low or "系统找不到指定的文件" in text:
        return "桥接没有找到 Python。请重新安装 Python，并勾选“Add python.exe to PATH”。"
    lines = [ln.strip() for ln in text.splitlines() if ln.strip()]
    marked = [ln for ln in lines if re.search(r"error|exception|failed|exited early|missing", ln, re.I)]
    last = (marked or lines or ["没有留下说明"])[-1]
    return re.sub(r"^\d\d:\d\d:\d\d\.\d+\s*(\[?\w+\]?\s{2,})?", "", last)[:200]


def newest_start_log(bridge: Path, since: float) -> str:
    try:
        logs = sorted((bridge / "logs" / "app").glob("app_*.log"), key=lambda p: p.stat().st_mtime)
        if logs and logs[-1].stat().st_mtime >= since - 1:
            return logs[-1].read_text(encoding="utf-8-sig", errors="replace")
    except OSError:
        pass
    return ""


# ---------------------------------------------------------------- report for a question on GitHub
def mask(text: str) -> str:
    """No addresses, serial numbers or user names in something that gets posted in public."""
    home = str(Path.home())
    text = re.sub(re.escape(home), "%USERPROFILE%", text, flags=re.I)
    text = re.sub(r"([A-Za-z]:\\+Users\\+)[^\\\s]+", r"\1***", text)
    text = re.sub(r"\b(?!127\.0\.0\.1\b)(\d{1,3})\.\d{1,3}\.\d{1,3}\.\d{1,3}\b(?!\.\d)", r"\1.x.x.x", text)
    return re.sub(r"\b[A-Z0-9]{2}\d[A-Z0-9]{6,}\b", "(序列号)", text)


def report(facts: dict, result: dict, extra: dict) -> str:
    current = result["current"]
    out = ["UTK Hub 诊断信息（已去掉 IP、序列号和用户名）", ""]
    out += [f"{k}：{v}" for k, v in extra.items()]
    out += ["", "卡在：" + (result["steps"][current]["title"] if current >= 0 else "没有，全部完成"), ""]
    out += [("[完成] " if s["done"] else "[未完成] ") + s["title"] for s in result["steps"]]
    hidden = {"ips", "savedIp", "python", "bridgeSource", "adbSource"}
    out += ["", "细节：" + "，".join(f"{k}={v}" for k, v in sorted(facts.items()) if k not in hidden and v not in ("", None))]
    ips, old = facts.get("ips") or [], facts.get("savedIp")
    out.append(f"电脑网络地址数量：{len(ips)}，和 UTK 里记的一致：{'未知' if not old else '是' if old in ips else '否'}")
    return mask("\n".join(out))
