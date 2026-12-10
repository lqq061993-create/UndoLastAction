# UndoLastAction · 撤回上一步

《城市：天际线 II》（*Cities: Skylines II*）独立全局撤回与重做模组。  
**纯 ECS 架构，零 Harmony 注入**，通过官方 `ToolOutputBarrier` / `CreationDefinition` / 原地 ECS 事务管线完成安全撤回与对称重做（`Ctrl+Z` / `Ctrl+Y`）。

> English documentation: [README.en.md](README.en.md)

---

## 核心功能矩阵

| 类别 | 支持操作 | 机制说明 | 设置开关（默认值） |
| :--- | :--- | :--- | :---: |
| **新建建造 (`Build`)** | 建筑、道路、树木、摆件、贴花 | 逆向安全拆除新建实体，自动刷新相邻路口与路网连接 | `UndoTrackBuild` (`true`) |
| **推土机拆除 (`Bulldoze`)** | 建筑、道路、附属资产 | 整栋建筑走 2 帧原生 `Temp -> ApplyTool` 管线，完整保留人行道、车辆通行与子网 | `UndoTrackBulldoze` (`true`) |
| **升级与路口规则 (`Upgrade` / `ServiceUpgrade`)** | 道路升级/替换、路边树/宽人行道/隔音墙、红绿灯/斑马线/停车牌/禁转/环岛/单行反转、建筑物理与非物理升级 | 路口与路段原地无闪烁恢复；拆除建筑升级自动刷新主建筑 `InstalledUpgrade` | `UndoTrackUpgrade` (`true`) |
| **分区涂刷 (`Zone`)** | 连续绘制/擦除分区 | First-Write-Wins 笔刷合并，整笔单步撤回与重做 | `UndoTrackZone` (`true`) |
| **地形修改 (`Terrain`)** | 抬升/压低/整平/平滑/斜坡笔刷 | 瓦片内紧致子矩形差分存储（First-Write-Wins），同 32MB 内存预算容量提升 2~3× | `UndoTrackTerrain` (`true`) |
| **建筑搬迁 (`Relocate`)** | 建筑、升级件与独立对象原地搬迁 | 刚体原地变换整棵子对象/子网/子区域树，不复制残影 | `UndoTrackRelocate` (`true`) |
| **行政区与公园区 (`District`)** | `District` / `OverlayDistrict` 新建、改边界、删除 | 完整保留区划多边形顶点、本地节点缓存与政策 (`Policy`) | `UndoTrackAreaDistrict` (`true`) |
| **地表、产业区与空间 (`SurfaceArea`)** | `Surface` / `Lot` / `Extractor` / `Space` 新建、改顶点、删除 | 保留 `SurfaceLayerData` 图层；隶属于主建筑的产业区仅记录顶点修改，避免重复拆除 | `UndoTrackSurfacesAndLots` (`true`) |
| **交通线路 (`Route`)** | 公交、电车、地铁、火车、货运线路新建、改站点、删除 | 经原生 `GenerateRoutesSystem -> ApplyRoutesSystem` 重建，缺失站点自动优雅降级 | `UndoTrackRoutes` (`true`) |
| **线路样式 / 政策 / 名称 (`Metadata`)** | 线路颜色、车型、运营配额、行政区政策与自定义改名 | 仅观察当前 `ToolSystem.selected`（15 帧防抖、零全图扫描），关闭时零开销 | `UndoTrackRouteStyle` (`false`) / `UndoTrackPoliciesAndNames` (`false`) |
| **批量建筑空间并行恢复** | 批量拆除 ≥6 栋建筑的大规模撤回加速 | 将间距 >64m 且不共街的建筑最多 8 栋合入同波 `Temp -> ApplyTool`，吞吐提速 5~8× | `EnableSpatialBuildingBatching` (`false`) |
| **批量删除联动 (`BulkDelete`)** | 支持撤回桥接的批量拆除模组 | 支持按建筑/路网/地表/树木/摆件/贴花分类筛选恢复 | 始终可用 |

---

## 快捷键与 HUD 体验

- **`Ctrl+Z`**：撤回上一步（或继续已暂停的回放）
- **`Ctrl+Y`**：重做最近被撤回的一步（产生新操作自动清空重做栈）
- **左上角图标**：左键展开历史面板 / 右键直接撤回上一步
- **真实本地化资产名称**：历史条目自动解析本地化资产名（如 `新建建造 · 小学`）
- **镜头快速定位 & 可选范围预览**：双击历史条目或点击定位按钮将镜头移至操作位置；开启 `EnableHistoryPreviewOverlay`（默认关闭，关闭时零渲染开销）可在悬停时高亮影响范围
- **多步直达撤回（Jump-to-Step）**：历史列表第 2~20 条支持点击回溯按钮（带行内二次确认）连续撤回到目标步，每步对称压入 Redo 栈，遇路网冲突或暂停/停止自动刹车停机
- **轻量顶部 Toast 提示**：面板关闭时执行 `Ctrl+Z` / `Ctrl+Y` 显示 1.8 秒不抢焦点的胶囊提示（`EnableUndoToast`，默认开启）
- **可读跳过原因**：当站点缺失、路网冲突、目标变动或地块被占用时，明确提示跳过类别与数量

---

## 第三方城建模组兼容矩阵

| 模组 | 兼容策略 | 说明 |
| :--- | :--- | :--- |
| **Move It** | 自动让出 `Ctrl+Z` | 激活 Move It 时顶部提示让出快捷键，不与 Move It 内置撤回栈冲突 |
| **Anarchy** | 原生兼容 | 2 帧重建管线自动剥离 `Warning` / `Error`，支持重叠建造与拆除撤回 |
| **Line Tool** | 原生兼容 + 笔刷合并 | 识别 Line Tool 连续摆树/摆件，配合 `CoalesceBrushStrokes` 合并为单步 |
| **Road Builder** | 原生兼容 | 通过 `PrefabRef` + 原地路段恢复支持自定义路面与车道布局 |
| **Find It / Plop the Growables** | 原生兼容 | 正常捕获放置、拆除与搬迁操作 |

---

## 构建与发布校验

依赖 PowerShell 7 (`pwsh`)、.NET SDK、Node.js（编译 React HUD）与本机 CS2 游戏目录：

```powershell
# 一键执行：C# 编译 -> React UI 编译 -> Cecil 符号与零 Harmony 校验 -> 离线全量测试 -> 哈希一致性检查
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\release_check.ps1 -GameInstallDir "D:\Steam\steamapps\common\Cities Skylines II"

# 安装到本地 Mods 目录（需关闭游戏）
pwsh -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```
