<div align="center">

<img src="Properties/Thumbnail.png" alt="Undo Last Action (Beta) Preview" width="320" />

# Undo Last Action (Beta) · 撤回上一步（测试版）

**Standalone Global Undo & Redo Mod for *Cities: Skylines II* · v0.2.1**<br>
**Pure ECS Architecture · Zero Harmony Patching · Native Pipeline Replay**

[Paradox Mods (ID: 171545)](https://mods.paradoxplaza.com/mods/171545/Windows) · [Forum Feedback](https://forum.paradoxplaza.com/forum/threads/undo-last-action-beta-0-1-feedback.1954926/) · [简体中文说明](README.md)

</div>

## 0.2.1 source update

[Previous 0.2.0 test build (excludes this fix)](https://github.com/lqq061993-create/UndoLastAction/releases/tag/v0.2.0) · [Test checklist and roadmap in Chinese](NEXT.md)

**Restore checks and location are off by default.** Enable this option under Settings → Undo Last Action → General → Undo history. It takes effect on the next undo or redo. Undo, redo, history focus and ordinary submission notices remain available when checks are off.

- A late building can match for up to eight frames. Road access can settle through frame twelve. Unconfirmed targets no longer stop multi-step undo. With checks enabled, you can manually focus on the first unconfirmed target if its position is available.
- With BulkDelete 0.2.0, undo or redo a confirmed traffic light or crosswalk removal in one step. Changed road connections block replay.
- The panel warns about duplicate loaded copies and the legacy MarqueeDelete assembly.

The offline simulations and UI build passed. A build against the game assemblies and in-game verification are pending.

Finish other tool previews before restoring buildings or transport lines. If a preview cannot be attributed to this restore, replay stops. Check the city and history before retrying. Earlier batches may already have taken effect. Use a copy of your save.

---

## ⚠️ Important Notes & AI Disclosure

> **1. Split Sub-Mod Notice (Do NOT Double-Subscribe)**  
> This mod is the standalone **Beta sub-mod** split out from **Bulk Delete**, rebuilt with an upgraded replay core and major new Undo/Redo features.  
> **Do NOT subscribe to both the legacy Bulk Delete mod (with built-in undo) and this mod at the same time**, as their hotkeys and replay pipelines will conflict. Compatible split versions of Bulk Delete integrate automatically via the bridge interface.
>
> **2. AI-Assisted Creation & Beta Risk Notice**  
> All C# code, React/Cohtml UI, automated tests, preview artwork, and documentation in this mod were created with **AI collaboration (Gemini / GPT)**.  
> This is a **v0.2.1 development version**. Please **back up important saves** before testing. Static asset undo submits native rebuild requests and **does not restore simulation state** (households, jobs, economy, vehicles, or citizens). Always rely on save games for critical rollbacks.

---

## 1. Feature Matrix

| Category | Supported Operations | Implementation Highlights | Setting (Default) |
| :--- | :--- | :--- | :---: |
| **Build** | Buildings, roads, trees, props, decals | Safely deletes newly created entities while road lineage reconciliation preserves adjacent junctions without flicker | `UndoTrackBuild` (`true`) |
| **Bulldoze** | Single/multiple buildings, roads, attached assets | **Whole-building 2-frame native `Temp -> ApplyTool` pipeline** so CS2 natively wires sub-nets, sub-areas, sidewalks & vehicle access | `UndoTrackBulldoze` (`true`) |
| **Upgrade & Intersection Rules (`Upgrade` / `ServiceUpgrade`)** | Road upgrades/replacements, roadside trees/wide sidewalks/sound barriers (`SubReplacement`), traffic lights/crosswalks/stop signs/turn bans/**roundabouts (`Roundabout`)**/one-way reversal, physical & non-physical building upgrades | Zero-flicker in-place node/edge restore with immediate `ConnectedEdge` refresh; deleting a building upgrade refreshes parent `InstalledUpgrade` | `UndoTrackUpgrade` (`true`) |
| **Zoning (`Zone`)** | Continuous zone painting & erasing | First-Write-Wins stroke coalescing for single-step Undo & symmetric Redo | `UndoTrackZone` (`true`) |
| **Terrain** | Shift, level, soften & slope height brushes | **Compact per-tile dirty sub-rect differential storage** (auto-promotes >75% dirty tiles to full 64×64) with 32 MB budget & partial GPU sync (2–3× history capacity) | `UndoTrackTerrain` (`true`) |
| **Relocate** | In-place relocation of buildings, upgrades & standalone objects | Rigid-body transforms the full sub-object / sub-net / sub-area hierarchy with zero ghost clones and external-move conflict guard | `UndoTrackRelocate` (`true`) |
| **Districts & Park Areas (`District`)** | `District` / `OverlayDistrict` create, reshape & delete | Preserves polygon nodes, `LocalNodeCache`, and `Policy` buffers | `UndoTrackAreaDistrict` (`true`) |
| **Surfaces, Lots & Spaces (`SurfaceArea`)** | `Surface` / `Lot` / `Extractor` / `Space` create, reshape & delete | Preserves `SurfaceLayerData`; owned industry lots only track vertex `Modify` so parent building demolition never double-records them; coalesces `Area Tool` vertex drags | `UndoTrackSurfacesAndLots` (`true`) |
| **Transport Routes (`Route`)** | Bus, tram, metro, train & cargo route create, edit & delete | Replays through native `GenerateRoutesSystem -> ApplyRoutesSystem`, preserving route color and degrading gracefully if intermediate stops were demolished | `UndoTrackRoutes` (`true`) |
| **Bulk Delete Bridge (`BulkDelete`)** | Compatible bulk-deletion mods | Selective 6-category restore (Buildings, Networks, Areas, Trees, Props, Decals) with Pause/Resume/Stop | Always enabled |
| **Route Style, Policies & Custom Names (`Metadata`)** | Route color, vehicle models, route modifiers, district policies & custom renames | **Zero-cost opt-in watcher**: observes only `ToolSystem.selected` with 15-frame debounce and instant selection-switch flush (zero cost when off) | `UndoTrackRouteStyle` (`false`) / `UndoTrackPoliciesAndNames` (`false`) |
| **Spatial Parallel Building Batching** | High-throughput bulk restore for ≥6 buildings | Groups buildings **>64m** apart on distinct streets up to **8 per `Temp -> ApplyTool` wave** | `EnableSpatialBuildingBatching` (`false`) |

---

## 2. Shortcuts & HUD

| Action | Shortcut / Trigger | Notes |
| :--- | :--- | :--- |
| **Undo** | `Ctrl+Z` / Right-click top-left button | Undoes the latest step or resumes a paused undo. Use Ctrl+Y to resume redo |
| **Redo** | `Ctrl+Y` / Redo button in popover | Re-applies the most recently undone step (cleared on any new action) |
| **History Popover** | Left-click top-left button (`Esc` to close) | Shows 1–20 steps with localized asset names, counts, and quick category toggles |
| **Camera Focus** | Double-click row / click `⌖` | Smoothly focuses the gameplay camera on that step's affected location |
| **Jump-to-Step Undo** | Click `↩` on entries #2–#20 + inline confirm | Sequentially undoes back through the selected step, pushing symmetric Redo entries and hard-braking immediately on any road conflict or Pause/Stop |
| **Bounds Preview (Opt-in)** | `EnableHistoryPreviewOverlay` (off by default) | Zero overlay cost when off; draws projected dashed bounds when hovering history entries |
| **Compact Top Toast** | `EnableUndoToast` (on by default) | Non-blocking (`pointer-events: none`) 1.8s pill toast on `Ctrl+Z` / `Ctrl+Y` when the panel is closed, including readable skip reasons |

---

## 3. Third-Party Mod Compatibility

| Mod | Policy | Notes |
| :--- | :--- | :--- |
| **Move It** | Auto-yield `Ctrl+Z` | Yields shortcut and pauses capture while Move It is active |
| **Anarchy** | In-game verification pending | Mixed previews stop replay. Other tools retain their previews, costs and warnings. |
| **Line Tool** | Compatible + Coalescing | Recognized for multi-frame brush coalescing when `CoalesceBrushStrokes` is enabled |
| **Road Builder** | Compatible | Preserves custom road prefabs and in-place composition flags |
| **Find It / Plop the Growables** | Compatible | Tracks placement, bulldozing, and relocation normally |

---

## 4. Build & Verification

Requires Windows, PowerShell 7 (`pwsh`), .NET SDK, Node.js, and a local *Cities: Skylines II* (`1.7.0f1`) installation:

```powershell
# Full release gate: C# build -> React HUD bundle -> Cecil symbol & zero-Harmony verification -> PolicyTests + 107 ECS scenarios -> Hash check
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\release_check.ps1 -GameInstallDir "D:\Steam\steamapps\common\Cities Skylines II"

# Deploy locally (close the game first)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\install.ps1

# Publish to Paradox Mods
pwsh -NoProfile -ExecutionPolicy Bypass -File .\publish.ps1 -Mode Publish
```
