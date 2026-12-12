using System;
using System.Collections.Generic;
using Unity.Entities;

namespace UndoLastAction
{
    internal sealed class BulkDeleteCaptureHost : IBulkDeleteCaptureHost
    {
        private readonly World m_World;
        private readonly ulong m_Sequence;
        private readonly GlobalUndoManager m_History;
        private readonly SnapshotReplay m_Capture = new SnapshotReplay();
        private readonly Func<bool> m_CanRecord;
        private readonly Func<bool> m_ReplayBusy;
        private readonly Func<bool> m_ReplayPaused;
        private readonly HashSet<int> m_Batches = new HashSet<int>();
        private HashSet<Entity> m_PlannedSubmitted;
        private (string operation, int revision, int moving) m_Preflight;
        private string m_Ticket;
        private string m_Operation;
        private int m_Expected, m_Missed;
        private static string GameBuild => Compatibility.DetectedMvid == Compatibility.VerifiedGameMvid
            ? Compatibility.VerifiedGameVersion : "unknown/" + Compatibility.DetectedMvid;
        private Func<World, bool> m_ExternalBusy;
        private bool m_Disposed;
        private int m_LastSubmissionFrame = -1;

        internal BulkDeleteCaptureHost(World world, GlobalUndoManager history,
            Func<bool> canRecord, Func<bool> replayBusy, Func<bool> replayPaused)
        {
            m_World = world;
            m_Sequence = world.SequenceNumber;
            m_History = history;
            m_CanRecord = canRecord;
            m_ReplayBusy = replayBusy;
            m_ReplayPaused = replayPaused;
        }

        private bool IsCurrent(World world) => !m_Disposed && world != null && world.IsCreated &&
                                               ReferenceEquals(world, m_World) && world.SequenceNumber == m_Sequence;

        internal bool RecordFacilities(World world, string group, IReadOnlyDictionary<Entity, Game.Net.Upgraded> edits)
        {
            if (!QueryStatus(world).canRecord || !m_History.RecordFacilities(world.EntityManager, group, edits))
                return false;
            m_LastSubmissionFrame = UnityEngine.Time.frameCount;
            return true;
        }

        internal bool BlocksReplay => m_Ticket != null || ExternalBusy();
        internal bool IsSubmitting => BlocksReplay || m_LastSubmissionFrame == UnityEngine.Time.frameCount;

        public (bool canRecord, bool isBusy, bool isPaused, string unavailableReason) QueryStatus(World world)
        {
            if (!IsCurrent(world)) return (false, false, false, "UndoWrongWorld");
            bool paused = m_ReplayPaused();
            bool busy = m_ReplayBusy() || paused || m_Ticket != null;
            bool available = m_CanRecord() && !busy;
            return (available, busy, paused, available ? string.Empty : busy ? "UndoBusy" : "UndoUnavailable");
        }

        public (bool isPartial, int capturedEst, int uncapturedEst, int[] uncapturedByCat6, string reason) Preflight(
            World world, EntityManager manager, string operation, int revision, IReadOnlyCollection<Entity> selectionRoots,
            IReadOnlyCollection<Entity> plannedSubmitted, IReadOnlyCollection<Entity> plannedAffected, bool underground)
        {
            var status = QueryStatus(world);
            m_Preflight = default;
            if (!status.canRecord) return (false, 0, 0, new int[6], status.unavailableReason);
            if (!world.EntityManager.Equals(manager) || plannedSubmitted == null || plannedSubmitted.Count == 0)
                return (false, 0, 0, new int[6], "UndoInvalidCapture");
            var estimate = new SnapshotReplay();
            var plan = CreatePlan(null, plannedSubmitted, plannedAffected);
            bool partial = estimate.PrepareBatchedCapture(manager, plan, estimateOnly: true);
            var coverage = estimate.GetPreparedCoverage();
            UndoCategoryCounts missed = coverage.uncaptured;
            // Only explicitly selected traffic counts. A depot's incidental vehicles are not extra choices.
            int moving = 0;
            if (selectionRoots != null)
            {
                foreach (Entity root in selectionRoots)
                    if (plan.Submitted.Contains(root) && manager.Exists(root) &&
                        (manager.HasComponent<Game.Vehicles.Vehicle>(root) || manager.HasComponent<Game.Creatures.Creature>(root) ||
                         manager.HasComponent<Game.Objects.Moving>(root))) moving++;
            }
            // v1 only supplies the selected roots here. Carry the count, never the city entities.
            if (coverage.captured == 0 && missed.Total == 0 && moving == 0)
                return (true, 0, plannedSubmitted.Count, new int[6], "no_coverage");
            m_Preflight = (operation, revision, moving);
            return (partial || missed.Total + moving > 0, coverage.captured, missed.Total + moving,
                new[] { missed.Buildings, missed.Networks, missed.Areas, missed.Trees, missed.Props, missed.Decals },
                moving > 0 ? "dynamic_targets" : string.Empty);
        }

        public (bool ok, string ticketId, bool isPartial, int captured, int uncaptured, string error) BeginCapture(
            World world, EntityManager manager, string operation, int revision, IReadOnlyCollection<Entity> plannedSubmitted,
            IReadOnlyCollection<Entity> plannedAffected, bool underground)
        {
            var status = QueryStatus(world);
            if (!status.canRecord) return (false, null, false, 0, 0, status.unavailableReason);
            if (!world.EntityManager.Equals(manager) || plannedSubmitted == null || plannedSubmitted.Count == 0)
                return (false, null, false, 0, 0, "UndoInvalidCapture");

            // City2.UndoBridge.v1 carries the view in its last argument. BulkDelete decides
            // whether to submit or release this frozen ticket after seeing partial coverage.
            DeletionPlan plan = CreatePlan(null, plannedSubmitted, plannedAffected);
            bool partial = m_Capture.PrepareBatchedCapture(manager, plan);
            var coverage = m_Capture.GetPreparedCoverage();
            int missed = coverage.uncaptured.Total;
            if (m_Preflight.operation == operation && m_Preflight.revision == revision) missed += m_Preflight.moving;
            m_Preflight = default;
            partial |= missed > 0;

            m_History.FlushOpenStroke();
            m_PlannedSubmitted = plan.Submitted;
            m_Operation = string.IsNullOrEmpty(operation) ? "Bulk Delete" : operation;
            m_Expected = coverage.captured;
            m_Missed = missed;
            m_Ticket = Guid.NewGuid().ToString("N");
            return (true, m_Ticket, partial, coverage.captured, missed, string.Empty);
        }

        public void RecordBatch(World world, string ticketId, int batchSequence, IReadOnlyCollection<Entity> submitted)
        {
            if (!Matches(world, ticketId) || submitted == null || submitted.Count == 0 ||
                batchSequence < 0 || m_Batches.Contains(batchSequence)) return;

            m_LastSubmissionFrame = UnityEngine.Time.frameCount;
            var confirmed = new HashSet<Entity>(submitted);
            var roots = new HashSet<Entity>(confirmed);
            roots.IntersectWith(m_PlannedSubmitted);
            m_Capture.RecordSubmittedBatch(world.EntityManager, CreatePlan(roots, confirmed, null), frozenOnly: true);
            m_Batches.Add(batchSequence);
        }

        public (bool pushedHistory, int capturedTotal, int uncapturedTotal) FinalizeCapture(
            World world, string ticketId, int batchCount, string reason)
        {
            if (!Matches(world, ticketId)) return default;
            SnapshotReplay.DetachedSnapshot snapshot = m_Capture.FinalizeDeferredCaptureDetached();
            string operation = m_Operation;
            int received = m_Batches.Count;
            ClearTicket();
            bool pushed = false;
            try
            {
                if (snapshot == null) return default;
                snapshot.OperationId = operation;
                m_History.PushBulkDelete(snapshot, operation);
                pushed = snapshot.TotalCount > 0 && ReferenceEquals(m_History.PeekTopTransaction()?.DeletedSnapshot, snapshot);
                return (pushed, pushed ? snapshot.TotalCount : 0, snapshot.NotCaptured.Total);
            }
            finally
            {
                StatusLogger.Write($"[State: capture-end, Operation: {operation}, Game: {GameBuild}, " +
                    $"Batches: {received}/{batchCount}, Expected: {m_Expected}, Uncovered: {m_Missed}, " +
                    $"Recorded: {(pushed ? snapshot.TotalCount : 0)}, Pushed: {pushed}, Reason: {reason}]");
            }
        }

        public void NotifyReset(World world, string ticketId, string reason)
        {
            if (IsCurrent(world) && (string.IsNullOrEmpty(ticketId) || Matches(world, ticketId))) ClearTicket();
        }

        public void SetExternalBusyQuery(Func<World, bool> query)
        {
            if (!m_Disposed) m_ExternalBusy = query;
        }

        internal void Reset()
        {
            ClearTicket();
            m_LastSubmissionFrame = -1;
        }

        internal void Dispose()
        {
            Reset();
            m_ExternalBusy = null;
            m_Disposed = true;
        }

        private bool Matches(World world, string ticketId) =>
            IsCurrent(world) && m_Ticket != null && string.Equals(ticketId, m_Ticket, StringComparison.Ordinal);

        private bool ExternalBusy()
        {
            try { return m_ExternalBusy?.Invoke(m_World) == true; }
            catch (Exception) { return true; }
        }

        private void ClearTicket()
        {
            m_Preflight = default;
            m_Ticket = null;
            m_Operation = null;
            m_PlannedSubmitted = null;
            m_Batches.Clear();
            m_Capture.DiscardPreparedCapture();
        }

        private static DeletionPlan CreatePlan(IEnumerable<Entity> roots, IEnumerable<Entity> submitted, IEnumerable<Entity> affected)
        {
            var confirmed = submitted == null ? new HashSet<Entity>() : new HashSet<Entity>(submitted);
            var approvedRoots = roots == null ? new HashSet<Entity>(confirmed) : new HashSet<Entity>(roots);
            var touched = affected == null ? confirmed : new HashSet<Entity>(affected);
            return new DeletionPlan(approvedRoots, confirmed, new HashSet<Entity>(), touched, touched);
        }
    }
}
