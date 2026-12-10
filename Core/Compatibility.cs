using System;
using System.Collections.Generic;
using System.Reflection;

namespace UndoLastAction
{
    internal enum CompatibilityTier { Unavailable, PreviewOnly, Verified }

    internal enum CompatibilityGroup { ActionCapture, ReverseDelete, UndoRebuild, UIAccess }

    internal static class Compatibility
    {
        internal const string VerifiedGameVersion = "1.7.0f1";
        internal const string VerifiedGameMvid = "A60B64069C4247A2B6FEFC4CB2D36E3D";

        // Maintained in the same order as CompatibilityGroup. The Cecil check reads these lists.
        private static readonly string[][] s_RequiredTypes =
        {
            new[]
            {
                "Game.SystemUpdatePhase", "Game.Tools.Temp", "Game.Common.Created", "Game.Common.Applied",
                "Game.Common.Updated", "Game.Zones.Cell", "Game.Zones.Block",
                "Game.Tools.ApplyObjectsSystem", "Game.Tools.ApplyNetSystem", "Game.Tools.ApplyAreasSystem",
                "Game.Tools.ApplyZonesSystem", "Game.Tools.ApplyBrushesSystem", "Game.Tools.ApplyRoutesSystem",
                "Game.Tools.Brush",
                "Game.Prefabs.TerraformingData", "Game.Simulation.TerrainSystem",
                "Game.Areas.District", "Game.Areas.OverlayDistrict", "Game.Areas.Surface",
                "Game.Areas.Lot", "Game.Areas.Extractor", "Game.Areas.Space",
                "Game.Areas.Node", "Game.Policies.Policy",
                "Game.Routes.Route", "Game.Routes.RouteWaypoint", "Game.Routes.Position",
                "Game.Routes.Connected", "Game.Routes.Color", "Game.Routes.VehicleModel",
                "Game.Routes.RouteModifier",
            },
            new[]
            {
                "Game.Common.Deleted", "Game.Common.Updated", "Game.Common.Owner", "Game.Net.ConnectedEdge",
                "Game.Buildings.Signature", "Game.Objects.UniqueObject", "Game.Objects.UnderConstruction",
                "Unity.Entities.EntityCommandBuffer", "Unity.Entities.EntityManager",
            },
            new[]
            {
                "Game.Tools.CreationDefinition", "Game.Tools.NetCourse", "Game.Tools.ObjectDefinition",
                "Game.Tools.ToolOutputBarrier", "Game.Tools.ToolOutputSystem", "Game.Tools.ToolBaseSystem",
                "Game.Tools.CourseSplitSystem", "Game.Tools.Warning", "Game.Tools.Error",
                "Game.Tools.GenerateRoutesSystem", "Game.Tools.ColorDefinition",
                "Game.Routes.WaypointDefinition", "Game.Prefabs.RouteData",
                "Game.Prefabs.PrefabRef", "Game.Net.SubNet",
                "Game.Net.LocalConnect", "Game.Net.ConnectedNode", "Game.Net.SubReplacement", "Game.Net.Roundabout",
                "Game.Areas.SurfaceLayerData", "Game.Net.NetCustomColorVariation", "Game.Rendering.MeshColorVariation",
                "Game.Tools.LocalNodeCache", "Game.Tools.Hidden",
            },
            new[]
            {
                "Game.UI.UISystemBase", "Game.UI.NameSystem", "Game.Input.InputManager", "Game.Input.ProxyAction",
                "Game.Prefabs.PrefabSystem",
                "Game.Rendering.OverlayRenderSystem", "Game.Rendering.CameraUpdateSystem", "Game.CameraController",
                "Colossal.Localization.LocalizationManager", "Colossal.UI.Binding.ValueBinding`1",
                "Colossal.UI.Binding.TriggerBinding",
            },
        };

        private static readonly CompatibilityTier[] s_Tiers = new CompatibilityTier[s_RequiredTypes.Length];
        internal static string DetectedMvid { get; private set; } = string.Empty;
        internal static bool CanCapture => GetTier(CompatibilityGroup.ActionCapture) != CompatibilityTier.Unavailable;
        internal static bool CanAccessUi => GetTier(CompatibilityGroup.UIAccess) != CompatibilityTier.Unavailable;
        internal static bool CanReplay => GetTier(CompatibilityGroup.ReverseDelete) == CompatibilityTier.Verified &&
                                          GetTier(CompatibilityGroup.UndoRebuild) == CompatibilityTier.Verified;
        internal static CompatibilityTier GetTier(CompatibilityGroup group) => s_Tiers[(int)group];

        internal static CompatibilityTier Classify(bool hasSymbols, bool matched)
        {
            if (!hasSymbols) return CompatibilityTier.Unavailable;
            return matched ? CompatibilityTier.Verified : CompatibilityTier.PreviewOnly;
        }

        internal static void Initialize()
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            Assembly game = Array.Find(assemblies, a => a.GetName().Name == "Game");
            DetectedMvid = game?.ManifestModule.ModuleVersionId.ToString("N").ToUpperInvariant() ?? string.Empty;
            bool matched = DetectedMvid == VerifiedGameMvid;
            for (int i = 0; i < s_RequiredTypes.Length; i++)
            {
                var missing = new List<string>();
                foreach (string name in s_RequiredTypes[i])
                {
                    if (!Array.Exists(assemblies, a => HasType(a, name))) missing.Add(name);
                }
                var group = (CompatibilityGroup)i;
                s_Tiers[i] = Classify(missing.Count == 0, matched);
                StatusLogger.Write($"[Compatibility: {group}, Tier: {s_Tiers[i]}, MVID: {DetectedMvid}, Missing: {string.Join(", ", missing)}]");
            }
        }

        private static bool HasType(Assembly assembly, string name)
        {
            try { return assembly.GetType(name, false) != null; }
            catch (Exception) { return false; }
        }
    }
}
