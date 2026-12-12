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
using Game.Policies;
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
        public bool TrackRelocate;
        public bool TrackAreaDistrict;
        public bool TrackSurfacesAndLots;
        public bool TrackRoutes;
        public bool TrackRouteStyle;
        public bool TrackPoliciesAndNames;
        public bool SpatialBuildingBatchingEnabled;
        public bool UndoToastEnabled;
        public bool PreviewOverlayEnabled;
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
        public int ToastSeq;
        public bool ToastIsRedo;
        public string ToastKind;
        public string ToastLabel;
        public string ToastSkipReason;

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
            TrackRelocate == other.TrackRelocate &&
            TrackAreaDistrict == other.TrackAreaDistrict &&
            TrackSurfacesAndLots == other.TrackSurfacesAndLots &&
            TrackRoutes == other.TrackRoutes &&
            TrackRouteStyle == other.TrackRouteStyle &&
            TrackPoliciesAndNames == other.TrackPoliciesAndNames &&
            SpatialBuildingBatchingEnabled == other.SpatialBuildingBatchingEnabled &&
            UndoToastEnabled == other.UndoToastEnabled &&
            PreviewOverlayEnabled == other.PreviewOverlayEnabled &&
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
            string.Equals(HistoryJson, other.HistoryJson, StringComparison.Ordinal) &&
            ToastSeq == other.ToastSeq &&
            ToastIsRedo == other.ToastIsRedo &&
            string.Equals(ToastKind, other.ToastKind, StringComparison.Ordinal) &&
            string.Equals(ToastLabel, other.ToastLabel, StringComparison.Ordinal) &&
            string.Equals(ToastSkipReason, other.ToastSkipReason, StringComparison.Ordinal);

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
        public bool IsServiceUpgrade;
    }

    internal struct InPlaceNetRecord
    {
        public Entity Entity;
        public Entity Prefab;
        public bool HasOwner;
        public Entity OwnerEntity;
        public bool HasUpgraded;
        public CompositionFlags UpgradedFlags;
        public bool HasRoundabout;
        public float RoundaboutRadius;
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
        public bool TargetNodeHasRoundabout;
        public float TargetNodeRoundaboutRadius;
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
        public FacilityLayout Facility;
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

    internal struct InPlaceObjectRelocateRecord
    {
        public Entity Entity;
        public Entity Prefab;
        public bool HasOwner;
        public Entity OwnerEntity;
        public bool HasBuilding;
        public Entity OriginalRoadEdge;
        public int Seed;
        public bool HasColorVariation;
        public byte ColorVariationNumber;

        public float3 TargetPosition;
        public quaternion TargetRotation;
        public bool TargetHasElevation;
        public float TargetElevation;
        public ElevationFlags TargetElevationFlags;
        public bool TargetHasAttached;
        public Entity TargetAttachedParent;

        public float3 ExpectedPosition;
        public quaternion ExpectedRotation;
        public bool ExpectedHasElevation;
        public float ExpectedElevation;
        public ElevationFlags ExpectedElevationFlags;
        public bool ExpectedHasAttached;
        public Entity ExpectedAttachedParent;
    }

    internal enum AreaDistrictChangeMode
    {
        Create = 0,
        Modify = 1,
        Delete = 2,
    }

    internal struct AreaDistrictChangeRecord
    {
        public AreaDistrictChangeMode Mode;
        public Entity Entity;
        public Entity Prefab;
        public int Seed;
        public bool IsOverlayDistrict;
        public bool IsSurfaceOrLot;
        public bool HasSurfaceLayer;
        public SurfaceLayer SurfaceLayer;
        public bool HasOwner;
        public Entity OwnerEntity;

        public Game.Areas.Node[] TargetNodes;
        public Game.Areas.Node[] ExpectedNodes;
        public bool HasTargetLocalCache;
        public LocalNodeCache[] TargetLocalCache;
        public bool HasExpectedLocalCache;
        public LocalNodeCache[] ExpectedLocalCache;

        public Game.Policies.Policy[] Policies;
    }

    internal enum RouteChangeMode
    {
        Create = 0,
        Modify = 1,
        Delete = 2,
    }

    internal struct RouteWaypointSnapshot
    {
        public float3 Position;
        public Entity ConnectedEntity;
        public Entity ConnectedPrefab;
        public float3 ConnectedPosition;
        public Entity OriginalWaypoint;
    }

    internal struct RouteChangeRecord
    {
        public RouteChangeMode Mode;
        public Entity RouteEntity;
        public Entity Prefab;
        public bool HasColor;
        public Color32 Color;
        public RouteWaypointSnapshot[] TargetWaypoints;
        public RouteWaypointSnapshot[] ExpectedWaypoints;
    }

    [Flags]
    internal enum MetadataChangeFlags : byte
    {
        None = 0,
        RouteColor = 1 << 0,
        RouteVehicleModel = 1 << 1,
        RouteModifiers = 1 << 2,
        Policies = 1 << 3,
        CustomName = 1 << 4,
    }

    internal struct MetadataChangeRecord
    {
        public Entity Entity;
        public Entity Prefab;
        public MetadataChangeFlags Flags;
        public Color32 TargetRouteColor;
        public Color32 ExpectedRouteColor;
        public Game.Routes.VehicleModel[] TargetVehicleModels;
        public Game.Routes.VehicleModel[] ExpectedVehicleModels;
        public Game.Routes.RouteModifier[] TargetRouteModifiers;
        public Game.Routes.RouteModifier[] ExpectedRouteModifiers;
        public Game.Policies.Policy[] TargetPolicies;
        public Game.Policies.Policy[] ExpectedPolicies;
        public bool TargetHasCustomName;
        public string TargetCustomName;
        public bool ExpectedHasCustomName;
        public string ExpectedCustomName;
    }

    internal struct ActionBounds
    {
        public const int MaxSamplePoints = 32;

        public bool HasBounds;
        public float3 Min;
        public float3 Max;
        public float3 FocusPoint;
        public float3[] SamplePoints;

        public float HorizontalSpan =>
            HasBounds ? math.max(Max.x - Min.x, Max.z - Min.z) : 0f;
    }

    internal sealed class GlobalUndoTransaction : IGlobalUndoHistoryItem
    {
        public int StepId;
        public GlobalUndoActionKind Kind;
        public string FacilityGroup;
        public string SourceToolId = string.Empty;
        public long CreatedUnixSeconds;

        public readonly List<CreatedEntityRecord> CreatedEntities = new List<CreatedEntityRecord>();
        public readonly HashSet<Entity> CreatedEntitySet = new HashSet<Entity>();

        public SnapshotReplay.DetachedSnapshot DeletedSnapshot;
        public readonly HashSet<Entity> CapturedDeletedOriginals = new HashSet<Entity>();

        public readonly Dictionary<Entity, InPlaceNetRecord> InPlaceNetPatches = new Dictionary<Entity, InPlaceNetRecord>();
        public readonly Dictionary<Entity, InPlaceNetExpectedState> InPlaceNetExpected = new Dictionary<Entity, InPlaceNetExpectedState>();
        public readonly Dictionary<Entity, InPlaceObjectRelocateRecord> RelocatePatches = new Dictionary<Entity, InPlaceObjectRelocateRecord>();
        public readonly List<AreaDistrictChangeRecord> AreaDistrictChanges = new List<AreaDistrictChangeRecord>();
        public readonly List<RouteChangeRecord> RouteChanges = new List<RouteChangeRecord>();
        public readonly List<MetadataChangeRecord> MetadataChanges = new List<MetadataChangeRecord>();
        public readonly List<Entity> PreservedSplitRefreshTargets = new List<Entity>();
        public readonly Dictionary<Entity, ZoneBlockSnapshot> ZoneChanges = new Dictionary<Entity, ZoneBlockSnapshot>();
        internal readonly Dictionary<Entity, ZoneBlockSnapshot> PendingZoneChanges = new Dictionary<Entity, ZoneBlockSnapshot>();
        public TerrainPatchData TerrainPatch;
        public bool TerrainEvicted;
        public bool HasRoadBuildReconciliation;
        public bool HasSemanticUpgradeOrReplace;
        public string PrimaryLabel = string.Empty;
        public ActionBounds Bounds;

        // Per-frame transient maps while the stroke is open; cleared on Finalize().
        internal Dictionary<Entity, InPlaceNetRecord> PendingModifiedInPlace;
        internal Dictionary<Entity, SnapshotReplay.DetachedSnapshot> PendingModifiedDeleteFallbacks;
        internal Dictionary<Entity, TempNetLineage> PendingTempLineage;
        internal HashSet<Entity> PendingNewTempNodes;
        internal Dictionary<Entity, InPlaceNetRecord> PendingOriginalNetMeta;
        internal Dictionary<Entity, SnapshotReplay.DetachedSnapshot> PendingDeletedNetFallbacks;
        internal Dictionary<Entity, InPlaceObjectRelocateRecord> PendingRelocateCandidates;
        internal Dictionary<Entity, AreaDistrictChangeRecord> PendingAreaModifyCandidates;
        internal Dictionary<Entity, AreaDistrictChangeRecord> PendingAreaDeleteCandidates;
        internal HashSet<Entity> RecordedAreaDistrictEntities;
        internal Dictionary<Entity, RouteChangeRecord> PendingRouteModifyCandidates;
        internal Dictionary<Entity, RouteChangeRecord> PendingRouteDeleteCandidates;
        internal HashSet<Entity> RecordedRouteEntities;
        internal List<float3> PendingCapturedPositions;

        public bool IsBulkDelete => Kind == GlobalUndoActionKind.BulkDelete;

        public int DeletedCount => DeletedSnapshot != null ? DeletedSnapshot.TotalCount : 0;
        public int CreatedCount => CreatedEntities.Count;
        public int InPlaceNetCount => InPlaceNetPatches.Count;
        public int RelocateCount => RelocatePatches.Count;
        public int AreaDistrictCount => AreaDistrictChanges.Count;
        public int DistrictOnlyCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < AreaDistrictChanges.Count; i++)
                {
                    if (!AreaDistrictChanges[i].IsSurfaceOrLot) count++;
                }
                return count;
            }
        }
        public int SurfaceAreaCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < AreaDistrictChanges.Count; i++)
                {
                    if (AreaDistrictChanges[i].IsSurfaceOrLot) count++;
                }
                return count;
            }
        }
        public bool HasOnlyServiceUpgradeCreated
        {
            get
            {
                if (CreatedEntities.Count == 0) return false;
                for (int i = 0; i < CreatedEntities.Count; i++)
                {
                    if (!CreatedEntities[i].IsServiceUpgrade) return false;
                }
                return true;
            }
        }
        public int RouteCount => RouteChanges.Count;
        public int MetadataCount => MetadataChanges.Count;
        public int ZoneBlockCount => ZoneChanges.Count;
        public int TerrainTileCount => TerrainPatch != null ? TerrainPatch.TileCount : 0;

        public int TotalItemCount
        {
            get
            {
                int sum = CreatedEntities.Count + DeletedCount + InPlaceNetPatches.Count +
                          RelocatePatches.Count + AreaDistrictChanges.Count + RouteChanges.Count +
                          MetadataChanges.Count + ZoneChanges.Count;
                if (TerrainTileCount > 0) sum += TerrainTileCount;
                return sum;
            }
        }

        public bool HasAnyPayload =>
            CreatedEntities.Count > 0 ||
            (DeletedSnapshot != null && DeletedSnapshot.TotalCount > 0) ||
            InPlaceNetPatches.Count > 0 ||
            RelocatePatches.Count > 0 ||
            AreaDistrictChanges.Count > 0 ||
            RouteChanges.Count > 0 ||
            MetadataChanges.Count > 0 ||
            ZoneChanges.Count > 0 ||
            (TerrainPatch != null && TerrainPatch.TileCount > 0);

        public long TerrainBytes => TerrainPatch != null ? TerrainPatch.EstimatedBytes : 0L;

        public bool HasNonTerrainPayload =>
            CreatedEntities.Count > 0 ||
            (DeletedSnapshot != null && DeletedSnapshot.TotalCount > 0) ||
            InPlaceNetPatches.Count > 0 ||
            RelocatePatches.Count > 0 ||
            AreaDistrictChanges.Count > 0 ||
            RouteChanges.Count > 0 ||
            MetadataChanges.Count > 0 ||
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
            PendingRelocateCandidates = null;
            PendingAreaModifyCandidates = null;
            PendingAreaDeleteCandidates = null;
            RecordedAreaDistrictEntities = null;
            PendingRouteModifyCandidates = null;
            PendingRouteDeleteCandidates = null;
            RecordedRouteEntities = null;
            PendingCapturedPositions = null;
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
                RelocateCount = RelocatePatches.Count,
                AreaDistrictCount = DistrictOnlyCount,
                SurfaceAreaCount = SurfaceAreaCount,
                RouteCount = RouteChanges.Count,
                ZoneBlockCount = ZoneChanges.Count,
                TerrainTileCount = TerrainTileCount,
                TerrainEvicted = TerrainEvicted,
                HasBounds = Bounds.HasBounds,
                PrimaryLabel = PrimaryLabel ?? string.Empty,
                CreatedUnixSeconds = CreatedUnixSeconds,
            };
        }
    }

}
