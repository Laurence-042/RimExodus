using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>Consumer selection only; the native update/draw scopes belong to REF.</summary>
    public sealed class SeamlessNativeRendering : GameComponent
    {
        private readonly List<SeamlessTileGraph.NeighborInfo> neighbors = new List<SeamlessTileGraph.NeighborInfo>();
        private readonly List<MapRenderPlan> framePlans = new List<MapRenderPlan>();
        private readonly MapSurfaceLayout layout = new MapSurfaceLayout();
        private int plansFrame = -1;
#if RIMWORLD_1_7
        private readonly Dictionary<Map, CellRect> endlessHorizonViews = new Dictionary<Map, CellRect>();
        internal SnowMeshProbe SnowProbe { get; private set; }
        internal ShadowMeshProbe ShadowProbe { get; private set; }
#endif
        private bool registered;
        private bool wasEnabled;
        public static bool Enabled => RimExodusMod.Settings?.nativeNeighborRendering == true;

        public SeamlessNativeRendering(Game game) { }

        private void PrepareFrame()
        {
            var rendering = MapRuntime.Current.Rendering;
#if RIMWORLD_1_7
            if (Enabled && RimExodusPerfProbe.Enabled)
            {
                SnowProbe ??= new SnowMeshProbe();
                ShadowProbe ??= new ShadowMeshProbe();
            }
            else { SnowProbe = null; ShadowProbe = null; }
#endif
            if (!registered)
            {
                rendering.SetProvider(SeamlessFramework.Owner, CollectViews);
                registered = true;
            }
            if (wasEnabled != Enabled)
            {
                foreach (var map in Find.Maps)
                    if (map.GetComponent<SeamlessTileManager>() is { } manager)
                        manager.dirtyEdgeLayers |= SeamlessEdgeLayers.DepthFlags;
                layout.Clear();
                rendering.Clear();
                SeamlessTileRenderer.ReleaseForRenderPathChange();
                wasEnabled = Enabled;
            }
        }
        private void CollectViews(Map host, List<MapRenderPlan> output)
        {
            framePlans.Clear();
            plansFrame = -1;
#if RIMWORLD_1_7
            endlessHorizonViews.Clear();
#endif
            if (!Enabled) return;
            var hostTile = SeamlessTileRegistry.GetMapWorldTile(host);
            if (!hostTile.Valid) { layout.Clear(); return; }
            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(host, neighbors);
            var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
#if RIMWORLD_1_7
            // REF clips LocalView to the source rectangle. EH's public external-draw API needs
            // the uncut source-local camera rect so its ring remains visible beyond that rectangle.
            endlessHorizonViews[host] = view;
#endif
            framePlans.Add(CreateView(host, Matrix4x4.identity, view, 0));
            foreach (var neighbor in neighbors)
            {
                if (!SeamlessSpatialQueries.Available(neighbor.map) || MapRuntime.Current.StoppedByPolicy(neighbor.map)
                    || !SeamlessViewProjection.TryProject(neighbor.map, Vector3.zero, host, out var offset)) continue;
                framePlans.Add(CreateView(neighbor.map, Matrix4x4.Translate(offset),
                    view, framePlans.Count));
            }
            // Use all candidates, including off-screen neighbors, to keep bisectors stable while panning.
            layout.Prepare(framePlans, SeamlessMapUtility.HasTerrain);
            // Keep only submitted views, in draw order. REF reuses its output buffer.
            for (int i = framePlans.Count - 1; i > 0; --i)
            {
                var plan = framePlans[i];
                var localView = plan.Transform.LocalView(view);
                var visibleBounds = CellRect.WholeMap(plan.Source);
#if RIMWORLD_1_7
                visibleBounds = visibleBounds.ExpandedBy(SeamlessEndlessHorizonCompat.VisibilityPadding(plan));
#endif
                if (!localView.Overlaps(visibleBounds))
                {
                    framePlans.RemoveAt(i);
                    continue;
                }
#if RIMWORLD_1_7
                endlessHorizonViews[plan.Source] = localView;
#endif
            }
#if RIMWORLD_1_7
            if (SnowProbe != null)
                foreach (var plan in framePlans)
                {
                    plan.SnowProbe = SnowProbe;
                    plan.ShadowProbe = ShadowProbe;
                }
#endif
            output.AddRange(framePlans);
            plansFrame = Time.frameCount;
        }

        internal static IReadOnlyList<MapRenderPlan> FramePlans(Map host)
        {
            if (!Enabled) return null;
            var component = Current.Game?.GetComponent<SeamlessNativeRendering>();
            // Input can run before BeginFrame. Only the immediately preceding display
            // is still relevant then, and only in the same host coordinate system.
            if (component == null || component.plansFrame < 0 || component.plansFrame < Time.frameCount - 1)
                return null;
            var plans = component.framePlans;
            return plans.Count > 0 && plans[0].Source == host ? plans : null;
        }

#if RIMWORLD_1_7
        internal static bool TryGetEndlessHorizonView(Map map, out CellRect view)
        {
            view = default;
            var component = Current.Game?.GetComponent<SeamlessNativeRendering>();
            return component != null && component.plansFrame == Time.frameCount
                && component.endlessHorizonViews.TryGetValue(map, out view);
        }

#endif

        private static MapRenderPlan CreateView(Map map, Matrix4x4 transform, CellRect view, int order)
            => new MapRenderPlan(map, transform, view, new MapRenderOptions
            {
                BackgroundOrder = order,
                Lighting = MapLightingMode.Continuous,
#if RIMWORLD_1_7
                SeparateSky = SeamlessEndlessHorizonCompat.TryPrepareSeparatedLighting,
                IsolateSurfaceShadows = true,
#endif
            });
        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class PreparePatch
        {
            [HarmonyPriority(Priority.First)]
            [HarmonyBefore("RimExodus.Maps")]
            private static void Prefix() => Current.Game.GetComponent<SeamlessNativeRendering>().PrepareFrame();
        }
    }
}
