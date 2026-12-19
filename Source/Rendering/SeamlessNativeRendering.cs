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
        private int plansFrame = -1;
#if RIMWORLD_1_7
        private readonly Dictionary<Map, CellRect> endlessHorizonViews = new Dictionary<Map, CellRect>();
        private readonly HashSet<Map> separatedSkyMaps = new HashSet<Map>();
#endif
        private static Color focusedSkyTint = Color.white;
        private static int focusedSkyTintFrame = int.MinValue;
        private bool registered;
        private bool wasEnabled;
        public static bool Enabled => RimExodusMod.Settings?.nativeNeighborRendering == true;
        [System.ThreadStatic] private static bool drawingLightingSection;
        private static readonly System.Func<MapDrawCommand, bool?> SelectOverlayClip = _ =>
        {
#if RIMWORLD_1_7
            if (SeamlessEndlessHorizonCompat.Drawing) return false;
#endif
            // The last row/column can be smaller than REF's automatic 17 × 17 threshold.
            if (drawingLightingSection) return true;
            return null;
        };

        // LightOverlay is shared with other passes. Scope the opt-in to the layer itself.
        [HarmonyPatch(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer))]
        private static class LightingSectionPatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(MapDrawLayer __instance, out bool __state)
            {
                __state = drawingLightingSection;
                drawingLightingSection = __instance is SectionLayer_LightingOverlay;
            }

            private static void Finalizer(bool __state) => drawingLightingSection = __state;
        }
        public SeamlessNativeRendering(Game game) { }

        private void PrepareFrame()
        {
#if RIMWORLD_1_7
            separatedSkyMaps.Clear();
#endif
            var rendering = MapRuntime.Current.Rendering;
            if (!registered)
            {
                rendering.SetProvider(SeamlessFramework.Owner, CollectViews);
                registered = true;
            }
            if (wasEnabled != Enabled)
            {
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
            if (!hostTile.Valid) return;
            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(host, neighbors);
            var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
#if RIMWORLD_1_7
            // REF clips LocalView to the source rectangle. EH's public external-draw API needs
            // the uncut source-local camera rect so its ring remains visible beyond that rectangle.
            endlessHorizonViews[host] = view;
#endif
            framePlans.Add(CreateView(host, hostTile, Matrix4x4.identity, view, 0));
            foreach (var neighbor in neighbors)
            {
                if (!SeamlessSpatialQueries.Available(neighbor.map)
                    || !SeamlessViewProjection.TryProject(neighbor.map, Vector3.zero, host, out var offset)) continue;
                framePlans.Add(CreateView(neighbor.map, neighbor.map.Tile, Matrix4x4.Translate(offset),
                    view, framePlans.Count));
            }
#if RIMWORLD_1_7
            // Every EH domain must be derived from the same frozen host-space plan set. Pairwise
            // source offsets are not transitive under the world projection, so independently
            // calculated neighbor regions can overlap or leave cracks between two outer maps.
            SeamlessEndlessHorizonCompat.PrepareCompositeRegions(host, framePlans);
#endif
            // Keep only submitted views, in draw order. REF reuses its output buffer.
            for (int i = framePlans.Count - 1; i > 0; --i)
            {
                var plan = framePlans[i];
                var localView = plan.Transform.LocalView(view);
                var visibleBounds = CellRect.WholeMap(plan.Source);
#if RIMWORLD_1_7
                visibleBounds = visibleBounds.ExpandedBy(SeamlessEndlessHorizonCompat.VisibilityPadding(plan.Source));
#endif
                if (!localView.Overlaps(visibleBounds) || MapRuntime.Current.StoppedByPolicy(plan.Source))
                {
                    framePlans.RemoveAt(i);
                    continue;
                }
#if RIMWORLD_1_7
                endlessHorizonViews[plan.Source] = localView;
#endif
            }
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

        internal static bool TryGetSeparatedSkyTint(Map map, out Color tint)
        {
#if RIMWORLD_1_7
            tint = Color.white;
            if (!Enabled || map == null || !WorldRendererUtility.DrawingMap) return false;
            var component = Current.Game?.GetComponent<SeamlessNativeRendering>();
            if (component == null || !component.separatedSkyMaps.Contains(map)) return false;
            tint = map.Biome != null && map.Biome.disableSkyLighting
                ? new Color(1f, 1f, 1f, 0f)
                : map.skyManager.CurSky.colors.sky;
            return true;
#else
            tint = Color.white;
            return false;
#endif
        }

        internal static bool TryGetFocusedSkyTint(out Color color)
        {
            color = focusedSkyTint;
            return focusedSkyTintFrame >= Time.frameCount - 1;
        }

        private static MapRenderPlan CreateView(Map map, PlanetTile tile, Matrix4x4 transform, CellRect view, int order)
            => new MapRenderPlan(map, transform, view, new MapRenderOptions
            {
                BackgroundOrder = order,
                OverlayFootprint = SeamlessPolygonGeometry.GetCachedPolygonVertices(tile, map.Size.x),
                OverlayClipSelector = SelectOverlayClip
            });
        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class PreparePatch
        {
            [HarmonyPriority(Priority.First)]
            [HarmonyBefore("RimExodus.Maps")]
            private static void Prefix() => Current.Game.GetComponent<SeamlessNativeRendering>().PrepareFrame();
        }

        [HarmonyPatch(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate))]
        private static class NeighborSkyPatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Postfix()
            {
                if (!Enabled || Current.Game == null) return;
                var view = MapRenderPlan.CurrentNativeView;
                if (view == null) return;

                var sourceTint = MatBases.LightOverlay.color;

                // CurrentNativeView includes the focused identity plan as well as neighbor plans.
                // Capture the source map's own tint before either the EH split path removes the sky
                // channel or the ordinary native path normalizes neighbors to the focused tint.
                if (view.Source == Current.Game.CurrentMap)
                {
                    focusedSkyTint = sourceTint;
                    focusedSkyTintFrame = Time.frameCount;
                }
#if RIMWORLD_1_7
                // EH and the map both submit LightOverlay meshes. Keep those meshes as the
                // glow/roof channel only, then draw one sky plane over their shared DrawArea.
                // This also neutralizes EH's rectangular far-light frame without identifying
                // or patching any internal EH type.
                if (SeamlessEndlessHorizonCompat.TryPrepareSeparatedLighting(view.Source))
                {
                    Current.Game.GetComponent<SeamlessNativeRendering>().separatedSkyMaps.Add(view.Source);
                    MatBases.LightOverlay.color = new Color(1f, 1f, 1f, 0f);
                    return;
                }
#endif
                else MatBases.LightOverlay.color = TryGetFocusedSkyTint(out var tint)
                    ? tint
                    : new Color(1f, 1f, 1f, 0f);
            }
        }
    }
}
