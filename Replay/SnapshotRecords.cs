using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using NetElevation = Game.Net.Elevation;
using NetNode = Game.Net.Node;
using NetSubLane = Game.Net.SubLane;
using ObjElevation = Game.Objects.Elevation;
using GameObject = Game.Objects.Object;

namespace UndoLastAction
{
    internal sealed partial class SnapshotReplay
    {
        public const int MaxUndoSnapshots = 10;
        public const int MaxEntitiesPerSnapshot = 8000;
        private const int MaxRequestsPerStep = 96;
        private const double StepTimeBudgetMs = 5.0;

        /// <summary>
        /// How far a restored segment's length may drift from the recorded one and still be recognised
        /// as this undo's own work. The game rebuilds the same course, so the drift is rounding; a player's
        /// road between the same junctions with the same prefab is not going to land inside this by chance.
        /// </summary>
        private const float OwnEdgeLengthTolerance = 0.05f;
        private const float ExactEndpointLengthTolerance = 0.5f;
        private const float RecordedNodeDriftTolerance = 4.0f;

        private enum UndoOperationKind { Boundary, Net, Area, Building, Upgrade, Object, BuildingUnit, SubObjectUnit }
        private struct UndoOperation
        {
            public UndoOperationKind Kind;
            public UndoNetRecord Net;
            public UndoAreaRecord Area;
            public UndoBuildingRecord Building;
            public UndoUpgradeRecord Upgrade;
            public UndoObjectRecord Object;
            public UndoSubObjectSubs SubObjectSubs;

            /// <summary>Position of this Net operation among all Net operations, for the verdict cache.</summary>
            public int NetIndex;
            public bool HasOwner;
            public Entity AncestorPrefab;
            public OwnerDefinition Ancestor;
            public OwnerDefinition Owner;
        }

        private struct UndoAttachedRef
        {
            public Entity OriginalEntity;
            public Entity Prefab;
            public float3 Position;
            public bool IsNetEdge;
            public bool IsNetNode;
        }

        private struct UndoSubObjectSubs
        {
            public OwnerDefinition OwnerDef;
            public int Seed;
            public int PrefabSubNetCount;
            public List<UndoAreaRecord> SubAreas;
            public List<UndoNetRecord> SubNets;
        }

        private struct UndoNetRecord
        {
            public Entity Original;
            public Entity Prefab;
            public Entity StartNode;
            public Entity EndNode;
            public float3 StartPos;
            public quaternion StartRot;
            public float2 StartElevation;
            public float3 EndPos;
            public quaternion EndRot;
            public float2 EndElevation;
            public Bezier4x3 Curve;
            public float Length;
            public float2 EdgeElevation;
            public bool HasUpgraded;
            public CompositionFlags UpgradedFlags;
            public bool HasCustomColor;
            public ColorSet CustomColor;
            public int Seed;
            /// <summary>Edges meeting the recorded start node when the segment was captured (-1 unknown).</summary>
            public int StartLinks;
            /// <summary>Edges meeting the recorded end node when the segment was captured (-1 unknown).</summary>
            public int EndLinks;
            /// <summary>
            /// Identities (index+version) of the edges meeting the start node at capture, the segment's
            /// own edge excluded. Null means the junction could not be read, which is not the same as an
            /// empty set: null refuses the rebuild, an empty set says the junction really had nothing.
            /// </summary>
            public Entity[] StartLinkIds;
            /// <summary>Identities of the edges meeting the end node at capture. Null means unreadable.</summary>
            public Entity[] EndLinkIds;
            /// <summary>Lanes the segment carried at capture (-1 when unreadable). See <see cref="LaneOwnershipPolicy"/>.</summary>
            public int LaneCount;
            /// <summary>Lanes of those that named this segment as their owner at capture.</summary>
            public int LaneOwned;
            /// <summary>Lanes of those that named another road as their owner at capture.</summary>
            public int LaneForeign;
            public bool IsNodeOnly;
            public int StartParentMesh;
            public int EndParentMesh;
            public bool StartNodeOwnedByParent;
            public bool EndNodeOwnedByParent;
        }

        private struct UndoAreaRecord
        {
            public Entity Original;
            public Entity Prefab;
            public Game.Areas.Node[] Nodes;
            public bool HasSurfaceLayer;
            public SurfaceLayer SurfaceLayer;
            public Entity LiveOwner;
            public int Seed;
        }

        private struct UndoUpgradeRecord
        {
            public Entity Prefab;
            public float3 Position;
            public quaternion Rotation;
            public bool HasElevation;
            public float Elevation;
            public ElevationFlags ElevationFlags;
            public int Seed;
            public bool IsPhysical;
            public bool HasOwnerSubBuffer;
            public int ParentMesh;
            public int PrefabSubNetCount;
            public List<UndoAreaRecord> SubAreas;
            public List<UndoNetRecord> SubNets;
        }

        private struct UndoBuildingRecord
        {
            public Entity Original;
            public Entity Prefab;
            public float3 Position;
            public quaternion Rotation;
            public bool HasElevation;
            public float Elevation;
            public ElevationFlags ElevationFlags;
            public Entity AttachedParent;
            public UndoAttachedRef AttachedInfo;
            public bool HasOwnerSubBuffer;
            public Entity OriginalRoadEdge;
            public Entity RoadPrefab;
            public int Seed;
            public bool HasColorVariation;
            public byte ColorVariationNumber;
            public int PrefabSubNetCount;
            public List<UndoUpgradeRecord> Upgrades;
            public List<UndoAreaRecord> SubAreas;
            public List<UndoNetRecord> SubNets;
            public List<UndoSubObjectSubs> SubObjectSubs;
        }

        private struct UndoObjectRecord
        {
            public Entity Original;
            public Entity Prefab;
            public AssetCategory Category;
            public float3 Position;
            public quaternion Rotation;
            public bool HasElevation;
            public float Elevation;
            public ElevationFlags ElevationFlags;
            public bool IsDecoration;
            public bool IsTree;
            public TreeState TreeState;
            public byte TreeGrowth;
            public bool HasColorVariation;
            public byte ColorVariationNumber;
            public Entity AttachedParent;
            public UndoAttachedRef AttachedInfo;
            public int Seed;
        }

        /// <summary>
        /// What a segment record actually submitted, which is not the same as the junctions it was
        /// recorded against: when the old junction is already gone, <see cref="EmitNetRecord"/> submits
        /// <c>Entity.Null</c> and the game builds a fresh junction there. Recognition of one's own
        /// restored edge has to be made on the submitted endpoints for that reason.
        /// </summary>
        private struct EmittedNet
        {
            public Entity Prefab;
            public float Length;
            public Entity SubmittedStart;
            public Entity SubmittedEnd;

            // Positions identify the ends that the game creates during playback.
            public float3 SubmittedStartPos;
            public float3 SubmittedEndPos;
        }

        internal sealed class DetachedSnapshot
        {
            internal readonly IUndoSnapshotMeta Meta;
            internal readonly object RawSnapshot;

            internal DetachedSnapshot(IUndoSnapshotMeta meta, object rawSnapshot)
            {
                Meta = meta;
                RawSnapshot = rawSnapshot;
            }

            public UndoCategoryCounts Counts => Meta != null ? Meta.Counts : default;
            public UndoCategoryCounts NotCaptured => Meta != null ? Meta.NotCaptured : default;
            public int TotalCount => Meta != null ? Meta.TotalCount : 0;
            public string OperationId
            {
                get => (RawSnapshot as UndoSnapshot)?.OperationId;
                set
                {
                    if (RawSnapshot is UndoSnapshot snapshot) snapshot.OperationId = value;
                }
            }

            public bool Truncated => Meta != null && Meta.Truncated;
            public bool HasOwnerTimeout => Meta != null && Meta.HasOwnerTimeout;
            public int OccupiedSkippedCount => RawSnapshot is UndoSnapshot snapshot ? snapshot.OccupiedSkippedCount : 0;
        }

        private sealed class UndoSnapshot : IUndoSnapshotMeta
        {
            public readonly List<UndoNetRecord> Nets = new List<UndoNetRecord>();
            public readonly List<UndoAreaRecord> Areas = new List<UndoAreaRecord>();
            public readonly List<UndoBuildingRecord> Buildings = new List<UndoBuildingRecord>();
            public readonly List<UndoObjectRecord> Objects = new List<UndoObjectRecord>();
            public string OperationId;
            public readonly List<UndoBuildingRefreshTarget> SubmittedBuildings = new List<UndoBuildingRefreshTarget>();
            public readonly List<UndoNetRefreshTarget> SubmittedNets = new List<UndoNetRefreshTarget>();
            public readonly List<CreatedEntityRecord> EmittedRootRecords = new List<CreatedEntityRecord>();

            public UndoCategoryCounts Counts;
            public UndoCategoryCounts NotCaptured;
            public int TotalCount;
            public int SkippedCount;
            public int OccupiedSkippedCount;
            public bool HasOwnerTimeout;
            public bool DirectBuildings;
            public IEnumerator<UndoOperation> Operations;

            /// <summary>
            /// Junction verdicts decided before a resumed snapshot emits anything. Null on every batch
            /// that is not a resume. Live connectivity is checked at emission. A resume sets
            /// <see cref="IdentityGate"/> and the next Step decides again against the city as it is
            /// then, tolerating only the segments this snapshot emitted itself.
            /// </summary>
            public NetVerdictCache Verdicts;

            /// <summary>
            /// True when this snapshot needs the history-wide resume preflight.
            /// </summary>
            public bool IdentityGate;

            /// <summary>The mask this undo is running with: the verdict pass must walk the same operations.</summary>
            public UndoAssetMask ActiveMask;

            /// <summary>
            /// One segment this snapshot actually emitted. A pause lets the city change, so a resumed
            /// snapshot predicts its junction verdicts again; these records are how the undo tells its
            /// own restored edges apart from roads the player added meanwhile.
            /// </summary>
            public readonly List<EmittedNet> EmittedNets = new List<EmittedNet>();

            /// <summary>
            /// The <c>NetIndex</c> of every segment this snapshot emitted. The verdict pass skips them:
            /// they were already accepted, and re-judging a segment against a junction that now holds
            /// its own rebuilt edge would only ask the recognition heuristic again.
            /// </summary>
            public readonly HashSet<int> EmittedNetIndices = new HashSet<int>();

            /// <summary>
            /// The edge entity each submitted record holds, indexed like <see cref="EmittedNets"/>, or
            /// <c>Entity.Null</c> while the record has excused nothing. It lives on the snapshot rather
            /// than in the verdict pass so that pausing and resuming again cannot hand the record back
            /// its allowance: a splice refused before a pause stays refused after it. A fresh start
            /// clears the list because the history slot is reused and those claims belong to the run
            /// that made them.
            /// </summary>
            public Entity[] EmittedNetClaims;
            public bool Truncated;

            public int RestoredCount;

            UndoCategoryCounts IUndoSnapshotMeta.Counts => Counts;
            UndoCategoryCounts IUndoSnapshotMeta.NotCaptured => NotCaptured;
            int IUndoSnapshotMeta.TotalCount => TotalCount;
            bool IUndoSnapshotMeta.Truncated => Truncated;
            bool IUndoSnapshotMeta.HasOwnerTimeout => HasOwnerTimeout;
            int IUndoSnapshotMeta.RestoredCount => RestoredCount;
            int IUndoSnapshotMeta.SkippedCount => SkippedCount;
        }

        private UndoSnapshot m_DeletionCapture;
        private FrozenBatchCapture m_FrozenBatchCapture;
    }

}
