using System;
using System.Collections.Generic;
using Unity.Entities;

namespace UndoLastAction
{
    internal static class UndoBridgePublisher
    {
        internal const string Key = "City2.UndoBridge.v1";
        internal const string FacilityKey = "City2.UndoBridge.Facilities.v1";
        private static Func<World, string, IReadOnlyDictionary<Entity, Game.Net.Upgraded>, bool> s_Facilities;
        private static readonly object s_Sync = new object();
        private static Dictionary<string, Delegate> s_Table;
        private static BulkDeleteCaptureHost s_Host;

        internal static void Publish(BulkDeleteCaptureHost host)
        {
            lock (s_Sync)
            {
                if (ReferenceEquals(host, s_Host)) return;
                Unpublish();
                s_Table = new Dictionary<string, Delegate>(StringComparer.Ordinal)
                {
                    ["version"] = (Func<int>)(() => 1),
                    ["queryStatus"] = (Func<World, (bool, bool, bool, string)>)host.QueryStatus,
                    ["preflight"] = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>,
                        IReadOnlyCollection<Entity>, IReadOnlyCollection<Entity>, bool, (bool, int, int, int[], string)>)host.Preflight,
                    ["beginCapture"] = (Func<World, EntityManager, string, int, IReadOnlyCollection<Entity>,
                        IReadOnlyCollection<Entity>, bool, (bool, string, bool, int, int, string)>)host.BeginCapture,
                    ["recordBatch"] = (Action<World, string, int, IReadOnlyCollection<Entity>>)host.RecordBatch,
                    ["finalizeCapture"] = (Func<World, string, int, string, (bool, int, int)>)host.FinalizeCapture,
                    ["notifyReset"] = (Action<World, string, string>)host.NotifyReset,
                    ["setExternalBusyQuery"] = (Action<Func<World, bool>>)host.SetExternalBusyQuery,
                };
                s_Host = host;
                AppDomain.CurrentDomain.SetData(Key, s_Table);
                s_Facilities = host.RecordFacilities;
                AppDomain.CurrentDomain.SetData(FacilityKey, s_Facilities);
            }
        }

        internal static void Unpublish(BulkDeleteCaptureHost owner = null)
        {
            lock (s_Sync)
            {
                if (owner != null && !ReferenceEquals(s_Host, owner)) return;
                if (ReferenceEquals(AppDomain.CurrentDomain.GetData(Key), s_Table))
                    AppDomain.CurrentDomain.SetData(Key, null);
                if (ReferenceEquals(AppDomain.CurrentDomain.GetData(FacilityKey), s_Facilities))
                    AppDomain.CurrentDomain.SetData(FacilityKey, null);
                s_Facilities = null;
                s_Host?.Dispose();
                s_Host = null;
                s_Table = null;
            }
        }
    }
}
