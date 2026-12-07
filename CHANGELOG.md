# Changelog & Project Timeline

完整记录本项目从 2026-12-06 首次立项调研到 2026-12-07 全链路真机落地的演进历程。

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
