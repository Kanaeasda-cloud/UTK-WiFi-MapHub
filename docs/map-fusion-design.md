# 多台 UTK 同源地图融合设计（`pc_map_merger.py`）

## 1. 背景与思路

每台 UTK 内部的地图由三个明文 SQLite 数据库组成（Lambda / ORB-SLAM 结构）：
- `general.db`：全局配置（`multimap_main`、`multimap_file`）以及词袋倒排索引（`database` 表：`cam_i, keyframe_device_id, keyframe_id, map_id, word_id`）。
- `map_<id>.db`：地图主表（`Map_main`、`Map_container`、`Map_mat`）、关键帧（`KeyFrame_main`、`KeyFrame_container`、`KeyFrame_mat`）、地图点（`MapPoint_main`、`MapPoint_container`、`MapPoint_mat`）。
- `kf_<id>.db`：关键帧图像金字塔（`KeyFrame_pyramid`）。

因为每台 UTK 在建图与追踪过程中已经用自带词袋计算好了特征描述子、`BowVec`、`FeatVec`、`word_id` 和金字塔图像，**电脑端不需要 HTC 私有词袋文件即可直接合并同源地图**。

---

## 2. 融合步骤

1. **同源性校验**：
   - 仅融合与基底地图具有相同 `map_id` 且相同 `create_sys_time_`（或相同 `mnInitKeyframeId`）的地图，确保所有参与融合的快照处于**完全一致的世界坐标系**。
   - 若混入不同次独立扫描的地图（坐标系不同），会自动跳过并在报告中记录，绝不污染基底地图。
2. **挑选基底**：
   - 自动选择有效关键帧（`mbBad=0`）最多、其次有效地图点最多的快照作为融合基底。
3. **关键帧合入**：
   - 从其余同源设备中筛选 `mbBad=0` 且 `mnId` 不冲突的新增关键帧（优先成熟帧 `bIsAlreadyMature=1`），同步复制：
     - `map_<id>.db`：`KeyFrame_main`、`KeyFrame_container`、`KeyFrame_mat`
     - `kf_<id>.db`：`KeyFrame_pyramid`
     - `general.db`：`database` 倒排索引记录
   - 受容量上限 `DEFAULT_MAX_KEYFRAMES = 220` 约束，防止数据库无限膨胀。
4. **高置信度地图点合入**：
   - 筛选 `mbBad=0`、无 ID 冲突且参考关键帧 `mpRefKF` 存在于合并后地图的新增地图点。
   - 按置信度排序：
     $$\text{score} = 10 \times \frac{\text{mnFound}}{\max(\text{mnVisible}, 1)} + \text{nObs}$$
   - 在容量上限 `DEFAULT_MAX_MAPPOINTS = 2500` 内合入 `MapPoint_main`、`MapPoint_container`、`MapPoint_mat`。
5. **容器重建与版本更新**：
   - 按 16 字节 `(int64 deviceId, int64 mnId)` 格式重建 `Map_container` 中的 `mspKeyFrames`、`mlpBadKeyFrames`、`mspMapPoints`、`mlpBadMapPoints`。
   - 为 `Map_main.uuid_` 生成全新随机 64 位无符号整数，使所有 UTK 在 8054 握手比对 `P82:1:<uuid_>` 时识别为新版地图并触发接收。
6. **完整性校验**：
   - 对三个输出 SQLite 文件执行 `PRAGMA integrity_check`，全部返回 `ok` 后才写出 `manifest.json`。
