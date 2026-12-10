# UndoLastAction

A standalone global Undo & Redo mod for *Cities: Skylines II*.  
Built on a **pure ECS, zero-Harmony architecture**, using native `ToolOutputBarrier`, `CreationDefinition`, and in-place ECS transaction replay for safe `Ctrl+Z` Undo and symmetric `Ctrl+Y` Redo.

> 简体中文说明：[README.md](README.md)

---

## Feature Matrix

| Category | Supported Operations | Implementation Highlights | Setting (Default) |
| :--- | :--- | :--- | :---: |
| **Build** | Buildings, roads, trees, props, decals | Safely deletes newly created entities and refreshes adjacent intersections & road connections | `UndoTrackBuild` (`true`) |
| **Bulldoze** | Buildings, roads, attached assets | Whole-building 2-frame native `Temp -> ApplyTool` pipeline preserving sidewalks, vehicle access & sub-nets | `UndoTrackBulldoze` (`true`) |
| **Upgrade & Traffic Rules (`Upgrade` / `ServiceUpgrade`)** | Road upgrades/replacements, trees/wide sidewalks/sound barriers, traffic lights/crosswalks/stop signs/turn bans/roundabouts/one-way reversal, physical & non-physical building upgrades | Zero-flicker in-place node/edge restore; deleting a building upgrade refreshes parent `InstalledUpgrade` | `UndoTrackUpgrade` (`true`) |
| **Zoning (`Zone`)** | Continuous zone painting & erasing | First-Write-Wins stroke coalescing for single-step Undo/Redo | `UndoTrackZone` (`true`) |
| **Terrain** | Shift/level/soften/slope height brushes | Compact per-tile dirty sub-rect differential storage (First-Write-Wins), increasing capacity 2–3× within the 32 MB budget | `UndoTrackTerrain` (`true`) |
| **Relocate** | In-place relocation of buildings, upgrades & standalone objects | Rigid-body transforms the full sub-object/sub-net/sub-area hierarchy without ghost duplicates | `UndoTrackRelocate` (`true`) |
| **Districts & Park Areas (`District`)** | `District` / `OverlayDistrict` create, reshape & delete | Preserves polygon nodes, `LocalNodeCache`, and district `Policy` buffers | `UndoTrackAreaDistrict` (`true`) |
| **Surfaces, Lots & Spaces (`SurfaceArea`)** | `Surface` / `Lot` / `Extractor` / `Space` create, reshape & delete | Preserves `SurfaceLayerData`; owned industry lots only track vertex `Modify` so parent buildings are never double-recorded | `UndoTrackSurfacesAndLots` (`true`) |
| **Transport Routes (`Route`)** | Bus, tram, metro, train & cargo route create, edit & delete | Replays through native `GenerateRoutesSystem -> ApplyRoutesSystem`, gracefully degrading if intermediate stops were demolished | `UndoTrackRoutes` (`true`) |
| **Style / Policy / Name (`Metadata`)** | Route color, vehicle models, route modifiers, district policies & custom renames | Watches only `ToolSystem.selected` with 15-frame debounce (zero full-map scans; zero cost when off) | `UndoTrackRouteStyle` (`false`) / `UndoTrackPoliciesAndNames` (`false`) |
| **Spatial Parallel Building Batching** | High-throughput bulk restore for ≥6 buildings | Groups buildings >64m apart on distinct road edges up to 8 per `Temp -> ApplyTool` wave (5–8× faster) | `EnableSpatialBuildingBatching` (`false`) |
| **Bulk Delete Bridge (`BulkDelete`)** | Compatible bulk-deletion mods | Supports selective category restore (Buildings, Networks, Areas, Trees, Props, Decals) | Always enabled |

---

## Shortcuts & HUD Features

- **`Ctrl+Z`**: Undo last action (or resume paused replay)
- **`Ctrl+Y`**: Redo most recently undone action (cleared on any new action)
- **Top-Left Button**: Left-click opens the history popover; right-click triggers immediate Undo
- **Localized Asset Labels**: History entries resolve localized asset names once on finalize (e.g., `Build · Elementary School`)
- **Camera Jump & Optional Preview Overlay**: Double-click any row or click the target button to focus the camera; enabling `EnableHistoryPreviewOverlay` (off by default, zero overlay cost when off) highlights affected bounds on hover
- **Jump-to-Step Multi-Step Undo**: Entries #2–#20 include an inline-confirmed rewind button to undo sequentially back through a chosen step, pushing symmetric Redo entries and hard-braking immediately on any road conflict or Pause/Stop
- **Non-Blocking Top Toast**: Shows a 1.8s `pointer-events: none` pill toast after `Ctrl+Z` / `Ctrl+Y` when the panel is closed (`EnableUndoToast`, on by default)
- **Readable Skip Reasons**: Clearly surfaces missing transit stops, road network conflicts, moved targets, and occupied lots

---

## Third-Party Mod Compatibility

| Mod | Policy | Notes |
| :--- | :--- | :--- |
| **Move It** | Auto-yield `Ctrl+Z` | Yields shortcut and pauses capture while Move It is active so Move It's own undo stack stays clean |
| **Anarchy** | Compatible | 2-frame rebuild pipeline strips `Warning` / `Error` components so overlapping placements undo cleanly |
| **Line Tool** | Compatible + Coalescing | Recognized for continuous brush coalescing when `CoalesceBrushStrokes` is enabled |
| **Road Builder** | Compatible | Preserves custom road prefabs and in-place composition flags |
| **Find It / Plop the Growables** | Compatible | Tracks placement, bulldozing, and relocation normally |

---

## Build & Release Verification

Requires PowerShell 7 (`pwsh`), .NET SDK, Node.js (for React HUD), and a local *Cities: Skylines II* install:

```powershell
# Full release gate: C# build -> React UI build -> Cecil symbol & zero-Harmony check -> Offline tests -> Hash check
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\release_check.ps1 -GameInstallDir "D:\Steam\steamapps\common\Cities Skylines II"

# Deploy locally (with game closed)
pwsh -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```
