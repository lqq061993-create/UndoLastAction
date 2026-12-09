using System;
using System.Collections.Generic;
using Colossal.Collections;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Game.Zones;
using ZoneCell = Game.Zones.Cell;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    public enum UndoReplayDirection
    {
        Undo = 0,
        Redo = 1,
    }

    public struct GlobalUndoUiState : IEquatable<GlobalUndoUiState>
    {
        public bool GlobalUndoEnabled;
        public bool RedoEnabled;
        public bool CoalesceBrushStrokes;
        public bool CanRedo;
        public bool ActiveIsRedo;
        public bool TrackBuild;
        public bool TrackBulldoze;
        public bool TrackUpgrade;
        public bool TrackZone;
        public bool TrackTerrain;
        public bool ExternalToolYielding;
        public string ExternalToolName;
        public string ActiveStepKind;
        public string TopStepKind;
        public int TopStepCount;
        public int HistoryDepth;
        public int RedoHistoryDepth;
        public string RedoTopStepKind;
        public int RedoTopStepCount;
        public int TerrainMemoryKB;
        public int HistoryRevision;
        public string HistoryJson;

        public bool Equals(GlobalUndoUiState other) =>
            GlobalUndoEnabled == other.GlobalUndoEnabled &&
            RedoEnabled == other.RedoEnabled &&
            CoalesceBrushStrokes == other.CoalesceBrushStrokes &&
            CanRedo == other.CanRedo &&
            ActiveIsRedo == other.ActiveIsRedo &&
            TrackBuild == other.TrackBuild &&
            TrackBulldoze == other.TrackBulldoze &&
            TrackUpgrade == other.TrackUpgrade &&
            TrackZone == other.TrackZone &&
            TrackTerrain == other.TrackTerrain &&
            ExternalToolYielding == other.ExternalToolYielding &&
            string.Equals(ExternalToolName, other.ExternalToolName, StringComparison.Ordinal) &&
            string.Equals(ActiveStepKind, other.ActiveStepKind, StringComparison.Ordinal) &&
            string.Equals(TopStepKind, other.TopStepKind, StringComparison.Ordinal) &&
            TopStepCount == other.TopStepCount &&
            HistoryDepth == other.HistoryDepth &&
            RedoHistoryDepth == other.RedoHistoryDepth &&
            string.Equals(RedoTopStepKind, other.RedoTopStepKind, StringComparison.Ordinal) &&
            RedoTopStepCount == other.RedoTopStepCount &&
            TerrainMemoryKB == other.TerrainMemoryKB &&
            HistoryRevision == other.HistoryRevision &&
            string.Equals(HistoryJson, other.HistoryJson, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is GlobalUndoUiState other && Equals(other);
        public override int GetHashCode() => unchecked((HistoryRevision * 397) ^ HistoryDepth ^ (RedoHistoryDepth * 31) ^ (TerrainMemoryKB * 17));
        public static bool operator ==(GlobalUndoUiState left, GlobalUndoUiState right) => left.Equals(right);
        public static bool operator !=(GlobalUndoUiState left, GlobalUndoUiState right) => !left.Equals(right);
    }

    internal struct CreatedEntityRecord
    {
        public Entity Entity;
        public Entity Prefab;
        public bool HasOwner;
        public Entity OwnerEntity;
    }

    internal struct InPlaceNetRecord
    {
        public Entity Entity;
        public Entity Prefab;
        public bool HasOwner;
        public Entity OwnerEntity;
        public bool HasUpgraded;
        public CompositionFlags UpgradedFlags;
        public bool HasCustomColor;
        public ColorSet CustomColor;
        public bool HasElevation;
        public float2 Elevation;
        public bool HasCurve;
        public Bezier4x3 Curve;
        public float CurveLength;
        public bool HasEdge;
        public Entity EdgeStart;
        public Entity EdgeEnd;
        public bool HasSubReplacements;
        public SubReplacement[] SubReplacements;
        public bool IsNode;
        public float3 NodePosition;
        public quaternion NodeRotation;

        // Combine-shrink support: relocate newly created far-end node back to old endpoint pose
        public Entity MoveNodeEntity;
        public float3 TargetNodePosition;
        public quaternion TargetNodeRotation;
        public bool TargetNodeHasElevation;
        public float2 TargetNodeElevation;
        public bool TargetNodeHasUpgraded;
        public CompositionFlags TargetNodeUpgradedFlags;
        public Entity TargetNodePrefab;
        public bool RequireSingleConnectedEdge;

        // Distinguishes incidental adjacent-road adjustment during Build from explicit Upgrade/Replace
        public bool IsIncidentalBuildAdjustment;
    }

    internal struct InPlaceNetExpectedState
    {
        public InPlaceNetRecord EntityState;
        public InPlaceNetRecord MovedNodeState;
        public Entity[] Neighbors;
    }

    internal struct TempNetLineage
    {
        public Entity TempEntity;
        public Entity Original;
        public TempFlags Flags;
        public bool IsNode;
        public bool IsEdge;
    }

    internal struct ZoneCellChange
    {
        public ZoneCell Before;
        public ZoneCell After;
    }

    internal sealed class ZoneBlockSnapshot
    {
        public int2 Size;
        public readonly Dictionary<int, ZoneCellChange> Cells = new Dictionary<int, ZoneCellChange>();
    }

    internal sealed class GlobalUndoTransaction : IGlobalUndoHistoryItem
    {
        public int StepId;
        public GlobalUndoActionKind Kind;
        public string SourceToolId = string.Empty;
        public long CreatedUnixSeconds;

        public readonly List<CreatedEntityRecord> CreatedEntities = new List<CreatedEntityRecord>();
        public readonly HashSet<Entity> CreatedEntitySet = new HashSet<Entity>();

        public SnapshotReplay.DetachedSnapshot DeletedSnapshot;
        public readonly HashSet<Entity> CapturedDeletedOriginals = new HashSet<Entity>();

        public readonly Dictionary<Entity, InPlaceNetRecord> InPlaceNetPatches = new Dictionary<Entity, InPlaceNetRecord>();
        public readonly Dictionary<Entity, InPlaceNetExpectedState> InPlaceNetExpected = new Dictionary<Entity, InPlaceNetExpectedState>();
        public readonly List<Entity> PreservedSplitRefreshTargets = new List<Entity>();
        public readonly Dictionary<Entity, ZoneBlockSnapshot> ZoneChanges = new Dictionary<Entity, ZoneBlockSnapshot>();
        internal readonly Dictionary<Entity, ZoneBlockSnapshot> PendingZoneChanges = new Dictionary<Entity, ZoneBlockSnapshot>();
        public TerrainPatchData TerrainPatch;
        public bool TerrainEvicted;
        public bool HasRoadBuildReconciliation;
        public bool HasSemanticUpgradeOrReplace;

        // Per-frame transient maps while the stroke is open; cleared on Finalize().
        internal Dictionary<Entity, InPlaceNetRecord> PendingModifiedInPlace;
        internal Dictionary<Entity, SnapshotReplay.DetachedSnapshot> PendingModifiedDeleteFallbacks;
        internal Dictionary<Entity, TempNetLineage> PendingTempLineage;
        internal HashSet<Entity> PendingNewTempNodes;
        internal Dictionary<Entity, InPlaceNetRecord> PendingOriginalNetMeta;
        internal Dictionary<Entity, SnapshotReplay.DetachedSnapshot> PendingDeletedNetFallbacks;

        public bool IsBulkDelete => Kind == GlobalUndoActionKind.BulkDelete;

        public int DeletedCount => DeletedSnapshot != null ? DeletedSnapshot.TotalCount : 0;
        public int CreatedCount => CreatedEntities.Count;
        public int InPlaceNetCount => InPlaceNetPatches.Count;
        public int ZoneBlockCount => ZoneChanges.Count;
        public int TerrainTileCount => TerrainPatch != null ? TerrainPatch.TileCount : 0;

        public int TotalItemCount
        {
            get
            {
                int sum = CreatedEntities.Count + DeletedCount + InPlaceNetPatches.Count + ZoneChanges.Count;
                if (TerrainTileCount > 0) sum += TerrainTileCount;
                return sum;
            }
        }

        public bool HasAnyPayload =>
            CreatedEntities.Count > 0 ||
            (DeletedSnapshot != null && DeletedSnapshot.TotalCount > 0) ||
            InPlaceNetPatches.Count > 0 ||
            ZoneChanges.Count > 0 ||
            (TerrainPatch != null && TerrainPatch.TileCount > 0);

        public long TerrainBytes => TerrainPatch != null ? TerrainPatch.EstimatedBytes : 0L;

        public bool HasNonTerrainPayload =>
            CreatedEntities.Count > 0 ||
            (DeletedSnapshot != null && DeletedSnapshot.TotalCount > 0) ||
            InPlaceNetPatches.Count > 0 ||
            ZoneChanges.Count > 0;

        public void EvictTerrain()
        {
            if (TerrainPatch != null && TerrainPatch.TileCount > 0)
            {
                TerrainPatch = null;
                TerrainEvicted = true;
            }
        }

        public void ClearTransientState()
        {
            PendingZoneChanges.Clear();
            PendingModifiedInPlace = null;
            PendingModifiedDeleteFallbacks = null;
            PendingTempLineage = null;
            PendingNewTempNodes = null;
            PendingOriginalNetMeta = null;
            PendingDeletedNetFallbacks = null;
            CreatedEntitySet.Clear();
            CapturedDeletedOriginals.Clear();
        }

        public GlobalUndoStepSummary ToSummary()
        {
            return new GlobalUndoStepSummary
            {
                StepId = StepId,
                Kind = Kind,
                ToolId = SourceToolId ?? string.Empty,
                ItemCount = TotalItemCount,
                CreatedCount = CreatedEntities.Count,
                DeletedCount = DeletedCount,
                InPlaceNetCount = InPlaceNetPatches.Count,
                ZoneBlockCount = ZoneChanges.Count,
                TerrainTileCount = TerrainTileCount,
                TerrainEvicted = TerrainEvicted,
                CreatedUnixSeconds = CreatedUnixSeconds,
            };
        }
    }

}
