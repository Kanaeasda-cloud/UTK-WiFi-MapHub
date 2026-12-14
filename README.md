# UTK Wi-Fi MapHub（UTK 无线图枢）

**在纯 Wi-Fi-only 模式下管理 VIVE Ultimate Tracker（UTK）地图：免接收器、免 USB、免 VIVE Business+ 账号的局域网 Wi-Fi 拉图、多台地图融合、并发灌图与房间校准工具。**

> ⚠️ **合规与许可声明**
> - 本仓库**仅包含原创的控制面板、协议工具与文档**（MIT 许可），**不包含、也不再分发**任何 HTC 官方程序/固件、Android platform-tools，以及任何非开源许可的第三方桥接程序。
> - Wi-Fi-only 底层桥接服务与 OpenVR 驱动请从上游作者仓库自行获取（详见文末 [致谢与引用项目](#致谢与引用项目)）。
> - 本工具仅通过 UTK 自身的局域网点对点同步协议（TCP 8053/8054）在用户个人局域网内备份、融合与同步个人房间地图，**不绕过、不修改任何 HTC 云端或 VIVE Business+ 企业授权校验**。

> 👉 **第一次用？看 [新手教程](docs/%E6%96%B0%E6%89%8B%E6%95%99%E7%A8%8B.md)**，打开程序后跟着「新手向导」一步一步点就行，不需要懂电脑。

---

## 核心功能

1. **Wi-Fi 并发拉图（免 USB、不打断追踪）** — [`src/maptools/pc_map_puller.py`](src/maptools/pc_map_puller.py)
   - 电脑作为原生客户端连接任意在线 UTK 的 `8053/8054` 端口，带 1 秒 8054 心跳保活，支持最多 10 台并发拉取明文 SQLite 地图（`general.db`、`map_<id>.db`、`kf_<id>.db`）并做完整 CRC-32 与 SQLite 完整性校验。
   - 实测 5 台 × 121 MB（共 605 MB）在 5GHz 局域网并发拉取仅需 **~21 秒**。
2. **多台同源地图融合（越用越准，几乎无需重扫）** — [`src/maptools/pc_map_merger.py`](src/maptools/pc_map_merger.py)
   - 当多台 UTK 在同一基础坐标系下日常使用后，各自会从不同高度与视角补充新的关键帧与高置信度地图点。
   - 电脑端自动合并同源地图的新增关键帧、地图点、金字塔图像（`kf_<id>.db`）与 BoW 倒排索引（`general.db`），控制容量上限并生成全新 64 位 `uuid_`，让所有 UTK 识别为新版地图。
3. **电脑直连 Wi-Fi 并发灌图（最多 10 台同时灌入）** — [`src/maptools/pc_map_server.py`](src/maptools/pc_map_server.py)
   - 电脑作为独立 `8053/8054` 服务端，直接把本地备份或融合后的明文 SQLite 地图按原生协议推送给单台或最多 10 台 UTK（无需第二台源设备在线，无需 USB）。
4. **空间校准：内置，不需要 SpaceCalibrator** — [`src/overlay/SpaceCalSolver.cs`](src/overlay/SpaceCalSolver.cs) + [`src/overlay/SpaceCalEngine.cs`](src/overlay/SpaceCalEngine.cs) + [`src/overlay/PoseRelay.cs`](src/overlay/PoseRelay.cs)
   - **持续校准**：在头显上固定一台 UTK，点一下开始。自动识别是哪台，记住佩戴位置；头显回中、UTK 被碰歪或重新绑过之后自动修正。
   - **一次校准**：把 UTK 贴紧左手柄、右手柄或头显一起动几秒，完成后取下即可。
   - **在哪里操作**：桌面程序的「空间校准」页，或 SteamVR 仪表盘底部的图标（[`src/overlay/UtkVrOverlay.cs`](src/overlay/UtkVrOverlay.cs)，可随 SteamVR 自启），两边是同一个状态，有中文语音提示。
   - **位置转发**：`UtkPoseRelay.exe` 在桥接服务和 SteamVR 驱动之间把校准加到每个 UTK 的位置上（本机 UDP，约 0.06 ms）。它不可用时自动退回直连，也可以在「空间校准」页切换到 SpaceCalibrator 驱动作为备用。
   - **算法**：以重力约束两个空间的倾斜；单独测量 UTK 相对头显的延迟；佩戴位置（长期不变）与空间偏移（会漂移、会回中）分开估计；按运动速度给样本加权；一次校准采满 250 点结束（约 6 秒），动作太单一时自动多采一些。
   - ⚠️ **测试情况**：位置转发和新算法已在真实 SteamVR 里完成过两次一次校准（头显作目标）；改为 250 点后的版本用那两次的记录重放过；**持续校准只通过了模拟测试，还没有实机验证**。
5. **简洁易懂的 Windows 桌面原生控制面板（UTK Hub）** — [`src/hub/UtkHub.cs`](src/hub/UtkHub.cs) + [`src/hub/hub_server.py`](src/hub/hub_server.py)
   - 左侧实时显示在线设备、追踪状态、电量、**轻晃图标摇晃高亮定位**、单台闪灯/关机。
   - 右侧 4 个标签页：
     - **新手向导**：自动检查做到了哪一步，用大白话说明下一步，并提供一键按钮（[`src/hub/GuidePanel.cs`](src/hub/GuidePanel.cs) + [`src/hub/setup_guide.py`](src/hub/setup_guide.py)）。
     - **空间校准（设置完成后的默认页）**：在桌面上操作与 VR 内相同的持续校准和一次校准（[`src/hub/SpaceCalPanel.cs`](src/hub/SpaceCalPanel.cs)），校准时 SteamVR 要开着。
     - **地图管理与融合**：一键拉取 → 融合 → 并发灌回（融合默认勾选并保留明确「关闭融合」按钮、未全就绪防呆拦截）、电脑地图库随时 Wi-Fi 灌图/备份、实时日志。
     - **重新扫描房间（次要页）**：换新房间时使用的 8 区语音引导建图（[`src/maptools/mapbuild_live.py`](src/maptools/mapbuild_live.py)）与点对点互传（[`src/maptools/mapsync.py`](src/maptools/mapsync.py)）。

---

## 工作原理速览

```text
[多台 UTK (Wi-Fi-only)]
   │  ▲
   │  │  TCP 8053/8054 (原生局域网地图同步协议：128B帧头 + 单字节XOR混淆 + 明文CRC-32)
   ▼  │
[PC: UTK Hub (hub_server.py + UtkHub.exe)]
   ├── pc_map_puller.py  : 并发拉取各台最新地图 (general.db / map_<id>.db / kf_<id>.db)
   ├── pc_map_merger.py  : 同源地图融合 + 置信度筛选 + 生成新 UUID
   ├── pc_map_server.py  : 独立 8053/8054 服务端，并发灌回全部在线 UTK (最多 10 台)
   └── 桥接 API (127.0.0.1:19006) ──> 上游 Wi-Fi 桥接服务 (9005 控制/姿态)
                                              └──> UtkPoseRelay.exe (加上空间校准) ──> SteamVR 驱动
```

更深入的协议逆向与融合设计见：
- [`docs/protocol-8053-8054.md`](docs/protocol-8053-8054.md) — TCP 8053/8054 原生地图传输协议完整解析
- [`docs/map-fusion-design.md`](docs/map-fusion-design.md) — 多台同源 SQLite 地图融合设计
- [`CHANGELOG.md`](CHANGELOG.md) — 从立项（2026-12-06）到真机全链路跑通（2026-12-07）的完整演进记录

---

## 用压缩包安装（不用编译）

1. 从 [Releases](https://github.com/Kanaeasda-cloud/UTK-WiFi-MapHub/releases) 下载压缩包，**完整解压**到 `C:\UTK` 这样的短路径。
2. 双击 `01-UTK-Hub\UTK-Hub.exe`，打开「新手向导」，照着做到全部打勾。

向导（v1.4.0 起）会自动检查 Python、桥接程序、SteamVR、防火墙、USB 工具、WiFi 写入、电脑 IP 变化、定位和校准，每次只告诉你下一步做什么；桥接程序和 USB 工具下载后可以自动安装，不用自己解压、改名或配置 PATH。

图文说明和常见问题见 **[新手教程](docs/%E6%96%B0%E6%89%8B%E6%95%99%E7%A8%8B.md)**。

---

## 环境要求与快速开始

### 前置依赖（请自行从官方/上游获取）
1. **Windows 10/11** + **Python 3.10+**（测试环境：Python 3.14，仅使用标准库，零第三方 pip 依赖）。
2. **Wi-Fi 桥接服务与 OpenVR 驱动**：请前往 [`citrand/Vive_Ultimate_tracker_Wifi_Solution`](https://github.com/citrand/Vive_Ultimate_tracker_Wifi_Solution) 自行下载安装，并将环境变量 `UTK_BRIDGE_DIR` 指向该目录（或将其放在本仓库根目录的 `bridge/` 下）。
   - 房间扫描和灌图需要的控制接口（`POST /trackers/<ip>/raw`）由本仓库自己的扩展 [`src/hub/bridge_ext/utkhub_ext.py`](src/hub/bridge_ext/utkhub_ext.py) 提供。「新手向导」会在**你自己电脑上**的桥接里加一行调用来加载它，可以一键还原；本仓库不包含、也不分发桥接项目的代码。
3. **OpenVR-SpaceCalibrator**（可选）：内置校准不需要它。只有选择备用方式，或 UTK 用接收器连接时才需要它的驱动。使用内置校准时请不要同时打开 SpaceCalibrator，否则两边的校准会叠加。
4. **Android Platform Tools (`adb`)**（可选）：仅在首次通过 USB 将 UTK 切到 Wi-Fi-only 模式时需要。

### 编译并启动 UTK Hub
无需安装 Visual Studio，直接用 Windows 自带的 `.NET Framework 4 csc.exe` 编译：
```bat
cd src\hub
run.bat
```
`run.bat` 会自动编译 `UtkHub.cs`、`SpaceCalPanel.cs` 和 `GuidePanel.cs` 生成 `UTK-Hub.exe` 并启动本地面板（后台监听 `127.0.0.1:19010`，仅限本机访问）。

`python src\hub\test_guide.py` 会模拟新手可能卡住的各种情况，检查向导给出的下一步（不需要追踪器）。

### 编译并注册 SteamVR Dashboard Overlay（底部小图标 + 自启动）
```bat
cd src\overlay
build_overlay.bat              :: 生成 UtkVrOverlay.exe 和 UtkPoseRelay.exe
UtkVrOverlay.exe --selftest    :: 校准算法自测
test_calibration.bat           :: 用模拟数据测试完整校准流程（不需要 SteamVR）
test_relay.bat                 :: 测试位置转发程序 UtkPoseRelay.exe（不需要 SteamVR 和追踪器）
register_steamvr.bat           :: 注册到 SteamVR 仪表盘并开启随 SteamVR 自启动
```

### 命令行单独使用示例
```powershell
# 1. 从单台 UTK 通过 Wi-Fi 拉取地图（免 USB）
python src\maptools\pc_map_puller.py --source 192.168.0.77 --out .\my_maps\tracker1

# 2. 融合多台同源地图
python src\maptools\pc_map_merger.py --sources .\my_maps\tracker1 .\my_maps\tracker2 --out .\my_maps\fused

# 3. 从电脑并发灌图到多台 UTK（最多 10 台）
python src\maptools\pc_map_server.py --listen 192.168.0.123 --receiver 192.168.0.77 --receiver 192.168.0.251 --map-dir .\my_maps\fused
```

---

## 实测兼容性与注意事项

- **已实测固件**：ROM `1.0.999.169` 与 `1.0.999.178` 混用（5 台真机实测：2 台 169 + 3 台 178，全部成功并发拉图、融合、并发灌图并统一坐标系）。
- **网络建议**：建议使用独立 5GHz 路由器/信道，与无线串流（ALVR / Virtual Desktop）错开信道以降低抖动。
- **隐私提醒**：UTK 地图数据库（`kf_<id>.db`）包含室内关键帧图像，**切勿将个人地图备份上传到公开仓库**（已在 `.gitignore` 中默认排除）。

---

## 致谢与引用项目

本项目站在多位开源/社区研究者的肩膀上完成，特此明确列出所有参考与引用的上游项目并严格尊重各自许可：

| 项目 | 作者 / 仓库 | 在本方案中的作用 | 许可与处理方式 |
|---|---|---|---|
| **Vive_Ultimate_tracker_Wifi_Solution**（现行维护版） | [citrand/Vive_Ultimate_tracker_Wifi_Solution](https://github.com/citrand/Vive_Ultimate_tracker_Wifi_Solution) | 提供 Wi-Fi-only 模式配置方法、PC 端 9005 姿态/心跳桥接服务、SteamVR OpenVR 驱动（突破 5 台上限至 16 台）与本地 HTTP API | 源码可见、仅限个人非商业使用（**非开源许可**）。**本仓库不包含其代码或二进制文件**，请用户从上游仓库自行获取；位置转发只是按其本机 UDP 数据格式独立实现 |
| **Vive_Ultimate_tracker_Wifi_Solution**（原始版） | [zihaodream/Vive_Ultimate_tracker_Wifi_Solution](https://github.com/zihaodream/Vive_Ultimate_tracker_Wifi_Solution) | 原始 Wi-Fi-only 桥接方案与固件隐藏属性发掘的开创者 | 同上，**本仓库不包含其代码** |
| **OpenUT** | [Rytaryu/OpenUT](https://github.com/Rytaryu/OpenUT) | 参考其抓包与协议文档（`m2-dongle-protocol.md`、`findings-2026-12-05-hub-setup.md`）中的 8 区建图命令序列（`ATM20`、`pMS_SC/ILA/IHA/ES`、`ALE`）与 `MS<id>,<status>` 状态码定义 | MIT License；仅参考协议事实，本项目代码均为独立重写 |
| **vive-ultimate-linux** | [uzugu/vive-ultimate-linux](https://github.com/uzugu/vive-ultimate-linux) | 参考其对 VIVE Hub 地图导出（`UTLogRetriever.exe -getmap`）、SQLite 地图三文件结构及文件传输帧魔数（`0xB9D7`、消息类型 11–15 / 21–24、CRC-32）的静态分析笔记 | 仅参考分析笔记；本项目的 8053/8054 完整抓包解码（128B 帧头、`hdr[108]^hdr[109]` 单字节 XOR、8054 ASCII 递增文件编号、`P82:1:<uuid_>`、8054 保活）与代码均为独立实现 |
| **vive_ultimate_tracker_re** | [shinyquagsire23/vive_ultimate_tracker_re](https://github.com/shinyquagsire23/vive_ultimate_tracker_re) | 早期 UTK/接收器 HID & RF 握手命令（`ATM`、`ATS`、`Wc`、`WH`/`WE` 等）逆向参考 | 仅参考协议文档 |
| **pyvut** | [nijkah/pyvut](https://github.com/nijkah/pyvut) | 无头显 6DoF 姿态解包与追踪模式编号参考 | 仅参考协议文档 |
| **OpenVR SDK** | [ValveSoftware/openvr](https://github.com/ValveSoftware/openvr) | `src/overlay/openvr_api.cs` 官方 C# 接口绑定（Dashboard Overlay、Applications 自启清单、TrackedDevice 位姿读取） | BSD-3-Clause License |
| **OpenVR-SpaceCalibrator** | [pushrax/OpenVR-SpaceCalibrator](https://github.com/pushrax/OpenVR-SpaceCalibrator) / [hyblocker/OpenVR-SpaceCalibrator](https://github.com/hyblocker/OpenVR-SpaceCalibrator) | 备用校准方式所用的 SteamVR 坐标系变换驱动（`01spacecalibrator`）与命名管道 IPC 协议（`\\.\pipe\OpenVRSpaceCalibratorDriver`）参考 | MIT License；驱动本体请从 Steam / 上游仓库安装 |

---

## 开源许可

本仓库内所有原创代码与文档采用 [MIT License](LICENSE) 开源。
