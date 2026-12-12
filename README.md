<div align="center">

<img src="Properties/Thumbnail.png" alt="撤回上一步（测试版）预览图" width="320" />

# 撤回上一步（测试版） · Undo Last Action (Beta)

**《城市：天际线 II》（*Cities: Skylines II*）独立全局撤回与重做模组 · v0.2.2**<br>
**纯 ECS 架构 · 零 Harmony 注入 · 原生工具回放**

[Paradox Mods 页面 (ID: 171545)](https://mods.paradoxplaza.com/mods/171545/Windows) · [论坛讨论与反馈](https://forum.paradoxplaza.com/forum/threads/undo-last-action-beta-0-1-feedback.1954926/) · [English Documentation](README.en.md)

</div>

## 0.2.2 源码更新

[旧版 0.2.0 测试包（不含本次修复）](https://github.com/lqq061993-create/UndoLastAction/releases/tag/v0.2.0) · [更新说明、实机验收清单和下一步计划](NEXT.md)

相交道路撤回会核对分段后的主路，减少既有路段先消失再重建的情况。详见[修复与实机验收方案](NEXT.md)。

**恢复核对与异常定位默认关闭。** 在「设置 → 撤回上一步 → 常规 → 撤回历史」中开启后，从下一次撤回或重做开始显示核对结果。关闭时保留撤回、重做、历史定位和正常的提交提示。

- 单栋建筑生成较慢时，最多等待 8 帧匹配建筑，入口道路仍可等待至第 12 帧。暂未确认的对象不会中断连续撤回。开启核对后，可点击「定位首个待核对对象」查看有坐标的目标。
- 搭配 0.2.0 版一次删除多个资产，可按一次确认撤回或重做红绿灯和过街斑马线的清理。道路连接发生变化时会停止回放。
- 检测到同名程序集重复加载或旧版 MarqueeDelete 时会提示。请自行核对本地版和订阅版。

0.2.2 已通过离线模拟和界面构建，仍需使用游戏程序集编译并在城市副本中验证。

出现其他工具的预览时，建筑自动改用直接重建。公交等线路需要游戏的预览通道，空闲后会自动继续。真实路网冲突仍会拦截写入。请用存档副本测试。

---

## ⚠️ 重要说明与 AI 制作声明

> **1. 子模组拆分关系（请勿重复订阅）**  
> 本模组是从「**批量删除（Bulk Delete）**」拆出的**独立撤回子模组（测试版）**，并在此基础上重写了建筑/路网回放核心、新增了重做（Redo）、建筑搬迁、行政区/地表/产业区、交通线路、历史定位与多步直达撤回等多项新功能。  
> **请勿同时订阅「旧版自带撤回功能的批量删除模组」与本模组**，以免快捷键与撤回管线互相冲突。如果使用拆出后的新版批量删除模组，本模组可通过原生桥接接口与其无缝联动。
>
> **2. AI 协作制作声明与测试版风险提示**  
> 本模组的 C# 逻辑、React/Cohtml 界面、自动化测试脚本、封面预览图与文档均由 **AI（Gemini / GPT）协作制作**。  
> 当前为 **v0.2.2 开发版**，使用前请务必**备份重要城市存档**。静态资产撤回以向游戏原生管线提交重建请求为准，**不还原住户、就业、资金、车辆与市民等动态模拟状态**；关键节点回溯请以游戏读档为准。

---

## 一、核心功能矩阵

| 类别 | 支持操作 | 技术机制亮点 | 设置开关（默认值） |
| :--- | :--- | :--- | :---: |
| **新建建造 (`Build`)** | 建筑、道路、树木、摆件、贴花 | 逆向安全拆除新建实体，核对原路被分割后的各段，只拆除已识别的新建支路 | `UndoTrackBuild` (`true`) |
| **推土机拆除 (`Bulldoze`)** | 单栋/多栋建筑、道路、附属资产 | 由游戏重建建筑及附属连接。预览冲突时自动切换到直接重建，完成后请核对出入口及道路连接 | `UndoTrackBulldoze` (`true`) |
| **道路升级与路口规则 (`Upgrade` / `ServiceUpgrade`)** | 道路升级/替换、路边树/宽人行道/隔音墙（`SubReplacement`）、路口红绿灯/斑马线/停止牌/禁转/**环岛（`Roundabout`）**/单行反转、建筑物理与非物理升级 | 路段与节点原地恢复并同步刷新相邻 `ConnectedEdge`；拆除建筑升级自动刷新主建筑 `InstalledUpgrade` 且保留主建筑 | `UndoTrackUpgrade` (`true`) |
| **分区涂刷 (`Zone`)** | 连续绘制与擦除分区 | First-Write-Wins 笔刷合并，整笔单步撤回与对称重做 | `UndoTrackZone` (`true`) |
| **地形修改 (`Terrain`)** | 抬升、压低、整平、平滑、斜坡笔刷 | **瓦片内紧致子矩形差分存储**（>75% 自动升级为整块 64×64 瓦片），带 32 MB 内存预算与 GPU 局部同步，同预算可容纳 2~3× 历史步数 | `UndoTrackTerrain` (`true`) |
| **建筑搬迁 (`Relocate`)** | 建筑、附属升级与独立对象原地搬迁 | 刚体原地变换整棵子对象 / 子网 / 子区域树，避免复制半透明残影，附外部移动冲突保护 | `UndoTrackRelocate` (`true`) |
| **行政区与公园区 (`District`)** | `District` / `OverlayDistrict` 新建、改顶点、删除 | 完整保留多边形顶点、`LocalNodeCache` 与政策缓冲 (`Policy`) | `UndoTrackAreaDistrict` (`true`) |
| **地表、产业区与开放空间 (`SurfaceArea`)** | `Surface` / `Lot` / `Extractor` / `Space` 新建、改顶点、删除 | 保留 `SurfaceLayerData` 图层；隶属于主建筑的农田/矿业区仅追踪顶点 `Modify`，拆除主建筑时不重复捕获；支持 `Area Tool` 连续顶点拖动合并 | `UndoTrackSurfacesAndLots` (`true`) |
| **交通线路 (`Route`)** | 公交、电车、地铁、火车、货运线路新建、改站点、删除 | 经原生 `GenerateRoutesSystem -> ApplyRoutesSystem` 闭环重建并保留线路颜色；若中途拆除部分站点则优雅降级跳过缺失站点 | `UndoTrackRoutes` (`true`) |
| **批量删除联动 (`BulkDelete`)** | 支持撤回桥接接口的批量拆除模组 | 支持按建筑 / 路网 / 地表 / 树木 / 摆件 / 贴花六大类勾选恢复，支持暂停/继续/停止与剩余类别保留 | 始终可用 |
| **线路样式、政策与改名 (`Metadata`)** | 线路颜色、车型、配额/票价参数、行政区政策、实体自定义名称 | **按需零开销监听**：仅观察当前选中实体（`ToolSystem.selected`），15 帧防抖防滑块刷屏，切选立即提交，默认关闭零开销 | `UndoTrackRouteStyle` (`false`) / `UndoTrackPoliciesAndNames` (`false`) |
| **批量建筑空间并行恢复** | 一次性批量拆除 ≥6 栋建筑的大规模撤回提速 | 将间距 **>64m** 且不共享临街路段的建筑最多 **8 栋** 合入同波 `Temp -> ApplyTool` 周期。实际耗时取决于城市和建筑类型 | `EnableSpatialBuildingBatching` (`false`) |

---

## 二、快捷键与 HUD 交互体验

| 操作 | 快捷键 / 入口 | 说明 |
| :--- | :--- | :--- |
| **撤回上一步** | `Ctrl+Z` / 右键左上角图标 | 撤回最近一步操作，或继续已暂停的撤回。已暂停的重做用 Ctrl+Y 继续 |
| **重做上一步** | `Ctrl+Y` / 面板「重做」按钮 | 对称重做最近被撤回的操作（产生新操作自动清空重做栈） |
| **历史面板** | 左键左上角图标（`Esc` 关闭） | 查看 1～20 步历史栈、真实本地化资产名称、数量统计与记录范围快捷开关 |
| **镜头快速定位** | 双击历史条目 / 点击 `⌖` | 将游戏镜头平滑聚焦到该步操作对应的世界坐标中心 |
| **多步直达撤回（Jump-to-Step）** | 点击第 2～20 条的 `↩` 并二次确认 | 依次连续撤回到目标步，每步对称压入 Redo 栈；遇路网冲突、暂停或停止自动硬刹车停机 |
| **历史范围预览（可选）** | 面板「范围预览」或选项开启 | 默认关闭（关闭时零渲染开销）；开启后悬停条目在地图上绘制虚线影响范围 |
| **轻量顶部 Toast 提示** | `EnableUndoToast`（默认开启） | 历史面板关闭时按下 `Ctrl+Z` / `Ctrl+Y`，顶部显示 1.8 秒不抢焦点的胶囊提示与跳过原因 |
| **暂停 / 停止回放** | 可在快捷键页自定义绑定 | 长批量恢复过程中随时暂停或中止回放 |

---

## 三、第三方城建模组兼容矩阵

| 模组 | 兼容策略 | 说明 |
| :--- | :--- | :--- |
| **Move It** | 自动让出 `Ctrl+Z` | 激活 Move It 时 HUD 提示让出快捷键并暂停捕获，不与 Move It 自身撤回栈冲突 |
| **Anarchy** | 需实机复测 | 仅在能确认预览归属时提交。其他工具的预览、费用和警告均保留 |
| **Line Tool** | 原生兼容 + 笔刷合并 | 识别 Line Tool 连续摆树/摆件，配合 `CoalesceBrushStrokes` 合并为单步 |
| **Road Builder** | 原生兼容 | 保留自定义道路 Prefab 与原地路段属性 |
| **Find It / Plop the Growables** | 原生兼容 | 正常捕获放置、拆除与搬迁操作 |

---

## 四、默认开关与性能哲学

- **零 Harmony 注入**：全部交互走 CS2 官方 `ToolOutputBarrier`、`CreationDefinition`、`ApplyTool` 与原地 ECS 组件写回，构建时通过 `Mono.Cecil` 对目标游戏 `Game.dll` 进行四组符号与零 Harmony 静态校验。
- **高频能力开箱即用，重型/监听能力默认关闭**：
  - 默认开启：全局撤回、Redo 重做、笔刷合并、建造/推土机/升级/分区/地形/搬迁/行政区/地表产业区/交通线路追踪、顶部轻量 Toast。
  - 默认关闭（关闭时零每帧开销）：`EnableSpatialBuildingBatching`（空间并行恢复）、`EnableHistoryPreviewOverlay`（悬停地图范围预览）、`UndoTrackRouteStyle`（线路颜色/车型/参数监听）、`UndoTrackPoliciesAndNames`（政策/改名监听）、`EnableUndoProgressFx`（进度条动效）。

---

## 五、从源码构建与验证

环境要求：Windows、PowerShell 7 (`pwsh`)、.NET SDK、Node.js（编译 React/Cohtml HUD）与本机 *Cities: Skylines II*（`1.7.0f1`）安装目录。

```powershell
# 一键全量发布门禁：C# 编译 -> React HUD 打包 -> Cecil 四组符号与零 Harmony 校验 -> 策略断言 + 107 个离线 ECS 仿真场景 -> 哈希一致性校验
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\release_check.ps1 -GameInstallDir "D:\Steam\steamapps\common\Cities Skylines II"

# 部署到本地 Mods 目录（运行前请关闭游戏）
pwsh -NoProfile -ExecutionPolicy Bypass -File .\install.ps1

# 发布或更新至 Paradox Mods
pwsh -NoProfile -ExecutionPolicy Bypass -File .\publish.ps1 -Mode Publish
```
