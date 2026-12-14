# Changelog & Project Timeline

完整记录本项目从 2026-12-06 首次立项调研到真机全链路落地与持续修复的演进历程。

---

## 2026-12-14 (v1.4.2) — 修复房间扫描失败

- **修复**：房间扫描刚开始就停止，提示「tracker stopped sending poses」。UTK 新建地图时会自己停发位置约 4–7 秒，程序只等 3 秒就当成掉线。现在等到 UTK 报告新地图建好再继续；保存地图时的停顿也不再误判。用 7 次真实建图的记录重放：旧版 6 次在这里失败，新版 7 次都通过。
- **修复**：UTK 必须先定位才能开始扫描，在新房间里无法开始。现在只要 UTK 在线就可以。
- 扫描中 WiFi 短暂中断（8 秒以内）不再停止；丢失追踪超过 1 分钟会停止并说明怎么做，不再一直等待。
- 第一次蹲下的时间放宽，减少新地图刚建立就丢失追踪。
- 扫描的错误提示全部改为中文。新增 `src/maptools/test_scan.py`。

> 开始阶段用真实记录验证过；修复后的完整扫描和分发还没有用真实的 UTK 走过一遍。

## 2026-12-14 (v1.4.1) — 修复 WiFi 抖动时 UTK 来回抖

- **修复**：原版桥接默认把位置「匀速排队」后再发给 SteamVR。WiFi 一抖，旧的位置会晚最多约 20 毫秒、排到新的后面发出，UTK 就会来回抖。用原版桥接和模拟的网络抖动测试，有 17%–27% 的位置乱序；改为收到立即转发后没有乱序，在桥接里停留不到 1 毫秒。如果你在 `configs\server.json` 里自己设置了 `forward_burst_mode`，以你的设置为准。
- **教程**：增加「UTK 卡顿，或者串流延迟变高」的处理办法。

> 尚未用真实的 UTK 对比过效果。

## 2026-12-14 (v1.4.0) — 新手向导、桥接自动导入，修复原版桥接下内置校准不可用

> **测试情况**：向导的判断、桥接导入和还原、传图接口、房间扫描的数据、内置校准的转发，都用原版桥接和模拟追踪器测试通过。**还没有用真实的 UTK 传图和扫描，也没有在真实 SteamVR 里完整走过一遍向导**；「允许通过防火墙」只检查了会执行的内容。

- **新手向导**（`src/hub/GuidePanel.cs`、`src/hub/setup_guide.py`）：自动检查从 Python 到空间校准的每一步，只显示现在该做的一件事，并提供按钮。能认出防火墙拦截、电脑 IP 变了、VIVE Hub 占用端口、SteamVR 关掉了驱动等情况。
- **桥接自动导入**：从原作者的 GitHub 下载 ZIP 后点「自动安装」，不用自己解压和改名。USB 工具（adb）也一样。
- **传图扩展**（`src/hub/bridge_ext/utkhub_ext.py`）：搭配原版桥接也能灌图、互传和扫描房间。扩展全部是本仓库自己的代码，只在用户自己的桥接里加一行调用，可以一键还原成原来的文件。不认识的桥接版本不会被修改。
- **复制诊断信息**：一键复制，自动去掉 IP、序列号和用户名，方便在 Issues 里提问。新增提问模板和[图文教程](docs/新手教程.md)。
- **修复**：搭配原版桥接时内置校准不起作用，提示「连不上 SpaceCalibrator 驱动」。原因是启动服务时带了调试模式，原版桥接会因此改发 JSON 格式的位置，转发程序无法修正。
- **修复**：服务启动失败时没有任何说明，现在会显示原因。
- **修复**：第一次启动服务后要手动重启一次才能用内置校准，现在自动完成，SteamVR 驱动也会自动装好。
- **修复**：Python 没有加入 PATH 时，桥接服务启动不了。

## 2026-12-14 (v1.3.3) — 启动失败时说明原因

- **修复**：缺少 Python 时真正的原因被「后台启动中…」盖掉，只能看到「后台没有响应：无法连接到远程服务器」。现在会直接说明，并可打开 Python 下载页；装好后点「启动服务」即可重试。
- **修复**：桥接服务没有运行时，后台已经启动，界面却一直显示「后台启动中…」。
- **查找 Python**：没有加入 PATH 的常见安装位置和微软商店版也能找到，并检查版本是否为 3.10 或更新。
- 压缩包没有完整解压、找不到桥接程序、后台意外退出，都会有明确提示。
- README 增加压缩包的安装步骤和常见问题。
- 校准部分与 v1.3.2 相同。

## 2026-12-14 (v1.3.2) — 内置校准（不再依赖 SpaceCalibrator）与新校准算法

> **测试情况**：v1.3.1 的一次校准（画 8）已在真实 SteamVR 里试过。本版的位置转发和新算法、以及持续校准，目前只通过了模拟测试，还没有实机验证。

- **内置校准**（`src/overlay/PoseRelay.cs`）：桥接服务 → `UtkPoseRelay.exe` → SteamVR 驱动，校准在中途加到每个 UTK 的位置上，不再需要 SpaceCalibrator 驱动。由 `hub_server.py` 随服务启动，中断后自动重启并恢复校准；条件不满足时自动退回直连。不改动桥接项目的文件和驱动，用它自带的脚本启动时仍然直连。
- **备用方式**：「空间校准」页可以切换回 SpaceCalibrator 驱动。接收器模式的 UTK 仍然需要它。
- **新校准算法**（`src/overlay/SpaceCalSolver.cs`）：以重力约束倾斜；UTK 的佩戴位置与空间偏移分开估计；按运动速度加权；够准才结束。
- **单独测量延迟**：比较头显和 UTK 转动的快慢，与佩戴位置和偏移无关，并记住供下次使用。修复延迟未知时人在移动，会对偏几厘米、误判「位置变了」的问题（1.3.1 也有）。
- **持续校准更稳**：重新绑过的 UTK 靠重力立即修正大部分偏差；UTK 在头显上被碰歪和头显回中能分开处理；UTK 短暂跳动时先等它回来；记住的 UTK 不在头上时更快重新识别。
- **校准时不再先跳回未校准的位置**（内置方式）：新结果出来之前一直保留原来的校准。
- **修正 UTK 的转动方向**（内置方式）：桥接驱动上报的角速度有两个轴方向相反，SteamVR 会往反方向预测转动，快速转动时更明显。转发时把它改正。
- **不再从 SpaceCalibrator 的目录找 `openvr_api.dll`**，改为读取本机 SteamVR 的安装位置。
- **可选的校准记录**：在 `%LOCALAPPDATA%\UTK Hub\space_cal_settings.json` 里加上 `"record": true`，会把每次校准的设备位置存到同目录的 `cal_records`，用于排查问题。默认关闭，只存在本机。
- 新增 `src/overlay/test_relay.bat`；`test_calibration.bat` 增加到 28 项。

## 2026-12-14 (v1.3.1) — 桌面端空间校准、头显目标、一键持续校准

- **桌面程序新增「空间校准」页**（`src/hub/SpaceCalPanel.cs`）：校准仍由 VR 后台执行，桌面端经本机管道 `UTKHubSpaceCal` 控制，两边状态一致、不会互抢驱动。
- **一次校准可选左手柄、右手柄、头显**；手套类控制器的位置来自 UTK，不再当作目标。
- **持续校准一键开始**（`src/overlay/SpaceCalSession.cs`）：自动识别头显上的 UTK；记住佩戴位置，下次约一秒对齐；头显回中后自动修正；UTK 挪位后自动重新学习；可随 SteamVR 自动开始；有中文语音提示。
- **修复**：从 SpaceCalibrator 接管时没有清除驱动里的旧偏移，会算出并保存「零偏移」，覆盖正确的校准。
- **修复**：偏移只发给 UTK，不再影响其他类型的追踪器。
- 新增模拟测试 `src/overlay/test_calibration.bat`，不需要 SteamVR。

## 2026-12-09 (v1.1.0) — SteamVR Dashboard Overlay + 极致优化持续校准

- **新增 SteamVR Dashboard Overlay**（`src/overlay/UtkVrOverlay.cs`）：
  - 在 SteamVR 仪表盘底部显示专属「UTK 无线图枢」图标，支持激光指针交互，内含「持续校准」「无线图枢」「房间扫描」三个标签页；
  - 支持 `.vrmanifest` 一键注册与 `SetApplicationAutoLaunch` 随 SteamVR 自动启停。
- **新增高精度持续校准引擎**（`src/overlay/SpaceCalEngine.cs`）：
  - Hand-Eye $SE(3) \times SE(3)$ 联合求解：Horn 4×4 闭式初解 + 6×6 线性平移初解 + 12 自由度 Levenberg-Marquardt 非线性优化 + Cauchy IRLS 抗离群 + 速度门限去无线延迟 + 64 视角多样性池 + 双速自适应 SLERP 平滑 + 丢追瞬时冻结 + 自动保存加载配置；
  - 直连 `OpenVR-SpaceCalibratorDriver` 命名管道（`\\.\pipe\OpenVRSpaceCalibratorDriver`）实时同步全部 UTK 坐标系；
  - 自测基准（64 样本含 15% 严重 25 cm 离群点）：世界平移误差 **1.24 mm**、旋转误差 **0.046°**、单次求解 **< 0.8 ms**。

---

## 2026-12-09 (v1.0.1) — 交叉代码复核与 8 项 Bug 修复

- **修复多机并发同步 IP 前缀串台**（`mapbuild_live.py`、`mapsync.py`）：解析 JSON 后精确比对 `peer` 的 IP 字段，防止 `192.168.0.7` 误吃 `192.168.0.77` 的消息。
- **修复融合输出目录误删源地图**（`pc_map_merger.py`）：禁止 `--out` 与任意源目录相同或存在父子包含关系，并改为先在临时目录完成构建与校验后再原子替换。
- **收紧同源融合判定与键去重**（`pc_map_merger.py`）：优先严格比对 `create_sys_time_`，避免两次独立扫描均从帧 0 起步被误合并；去重与词袋倒排索引查询纳入 `(deviceId, mnId)`。
- **修复一键更新覆盖未就绪设备**（`hub_server.py`）：`start_pc_evolve` 仅对就绪（`positionValid`）设备灌图，与 UI 提示「未就绪设备本次不参与」严格一致。
- **修复失败任务被误报成功**（`hub_server.py`）：设备收图但恢复追踪失败时不再吞掉 `error`；`0/N` 成功时正确置为失败态（`done=False`）。
- **修复拉图早期握手异常变 `UnboundLocalError`**（`pc_map_puller.py`）：在 `try` 前初始化 `keepalive_stop` / `keepalive_task`，并使 `timeout` 参数实际生效。
- **补全拉图三库 SQLite 完整性校验**（`pc_map_puller.py`）：拉取后对 `general.db`、`map_<id>.db`、`kf_<id>.db` 全部执行 `PRAGMA integrity_check`。
- **补齐并发任务互斥保护与缺失 `index.html` 兜底**（`hub_server.py`、`UtkHub.cs`）：`start_mapbuild`、`start_map_sync`、`/api/poweroff`、`/api/service/stop` 及前端单行「关机」按钮全部拦截进行中的 PC 地图任务；无 `index.html` 时 `GET /` 返回简洁提示页不再报错；建图国家码支持 `UTK_COUNTRY` / 请求参数配置。

---

## 2026-12-06 — 立项调研与 Wi-Fi 单机建图验证

### 1. 社区方案调研与基线搭建
- 梳理社区相关项目：`citrand/Vive_Ultimate_tracker_Wifi_Solution`、`zihaodream/Vive_Ultimate_tracker_Wifi_Solution`、`Rytaryu/OpenUT`、`uzugu/vive-ultimate-linux`、`shinyquagsire23/vive_ultimate_tracker_re`、`nijkah/pyvut`。
- 实测固件 `1.0.999.169` 与 `1.0.999.178` 的 ADB 权限：两版均可通过 `setprop` 切换 Wi-Fi-only 模式，但 `uid=2000(shell)` 无法读取 `/data/mapdata`，排除了通过 `adb pull/push` 直接拷贝地图的路线。
- 5 台 UTK（2 台 169 + 3 台 178）全部切入 Wi-Fi-only 模式并稳定输出 120 Hz 紧凑姿态包。

### 2. Wi-Fi 模式下首次单机 8 区建图
- 依据 OpenUT 记录的 VIVE Hub 命令序列（`AHT1,1,1,1` → `FW2` → `Wc` → `ATM20` → `pMS_SC` → `pMS_ILA` → `pMS_IHA` → `pMS_ES` → `ALE`），在纯 Wi-Fi 模式下成功完成单台 UTK 的 8 区扫描并收到 `MS0,6`（地图保存并加载成功）。
- 编写实时语音引导建图脚本 `mapbuild_live.py` 与本地控制面板 `UTK Hub`（`hub_server.py` + `UtkHub.cs`）。
- 确认 Wi-Fi-only 模式下主 tracker 不开热点（`WH` 返回 `WE`），且 VIVE Hub 原生 Wi-Fi 地图管理属于企业授权功能（VBP），决定不触碰企业授权路线，转而研究 tracker 之间原生的局域网地图同步协议。

---

## 2026-12-07 — 攻克 8053/8054 协议、实现电脑直灌与多台地图融合

### 3. 局域网原生传图与转接抓包
- 验证通过控制指令 `FW2` → `ATM11` → `WI<source_ip>` → `FW1` 可让接收端 UTK 在局域网内直接连接源 UTK 的 `8053/8054` 端口完成地图同步（无需 VIVE Business+ 账号、无需接收器）。
- 通过本机中继抓包并验证：接收端同步完地图后，即使源设备关机离线，接收端冷启动重启后仍能独立加载并定位。

### 4. 完整解码 8053/8054 协议（核心突破）
- 发现 8053 端口采用 **128 字节固定帧头**（魔数 `0xB9D7` / `0xA8C6`），并非加密容器，而是**每文件单字节 XOR 混淆**：
  - 下行 `kind=22` 帧头 `hdr[108] ^ hdr[109]` 即为该文件的单字节 XOR 密钥；
  - 尾包 `kind=23` 的 CRC-32 为**明文数据的标准 CRC-32**；
  - 还原后的三份 `.db` 负载均为通过 `PRAGMA integrity_check` 的标准明文 SQLite 数据库（`general.db`、`map_<id>.db`、`kf_<id>.db`）。
- 发现 8054 端口：
  - `P82:1:<8字节>` 为 `Map_main.uuid_` 的 64 位小端整数（接收端据此判断是否已有同图）；
  - `P61:4,<map_id>` 下发地图 ID；
  - `resp[4:20]` 为持续自增的 ASCII 十进制文件编号（`"1"~"8"`、`"15"~"22"`、`"39"~"44"`…）。

### 5. 电脑独立 Wi-Fi 灌图、并发拉图与多台地图融合
- **`pc_map_server.py`**：实现电脑独立 8053/8054 服务端，实测直接把电脑本地明文 SQLite 地图推入 UTK 并立即重定位；随后升级为按 IP 隔离会话，支持**最多 10 台并发同时灌图**。
- **`pc_map_puller.py`**：实现电脑主动通过 Wi-Fi 从在线 UTK 拉取地图（免 USB、不打断追踪），加入 8054 后台 1 秒心跳保活后，实测 **5 台 × 121 MB（605 MB）并发拉取 21.4 秒全部通过**。
- **`pc_map_merger.py`**：实现同源多台地图融合（合并新增高置信度关键帧、地图点、金字塔图像与 BoW 倒排索引，刷新 `Map_container` 与 `uuid_`），真机实测将 3 台同源 Map 133 融合为 171 帧 / 1153 点并成功灌回全部 5 台统一坐标系。
- **UTK Hub UI 精简升级**：重构为「地图管理与融合（默认页）+ 重新扫描房间（次要页）」双标签页；地图融合默认勾选并保留「关闭融合」按钮；新增未全就绪防呆拦截；修复 `MotionWatcher` 晃动图标高亮定位。
