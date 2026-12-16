using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Render-only cross-map artificial lighting for native neighbor rendering.
    ///
    /// Native rendering draws each map with its own vanilla SectionLayer_LightingOverlay, and
    /// that layer samples only this map's GlowGrid.VisualGlowAt. A glower's light radius extends
    /// over the square map grid across the shared hex edge, so the focused map already has glow
    /// values at world cells on the neighbour's side, while the neighbour's own GlowGrid has none.
    /// The result is a hard light/dark step along the seam.
    ///
    /// While a lighting overlay section regenerates, its VisualGlowAt samples add the raw glow of
    /// direct, loaded, active neighbours at the same world cell (projected through
    /// SeamlessViewProjection). Only light overlay mesh vertex colors change:
    /// - persistent GlowGrid data, GroundGlowAt/PsychGlowAt, gameplay, tooltips and saves are
    ///   untouched;
    /// - VisualGlowAt outside an overlay regeneration returns the vanilla value;
    /// - native neighbour rendering off, EH active, non-surface/pocket/space maps and legacy/
    ///   missing-framework paths keep vanilla behaviour.
    ///
    /// Refresh:
    /// - neighbour/offset tables are rebuilt only when the map/neighbour set signature changes;
    ///   affected maps get GroundGlow dirty once;
    /// - GlowGrid.DirtyCell records cells while the grid is live; when GlowGridUpdate_First has
    ///   recomputed them, the same world cells are propagated to direct neighbours' GroundGlow
    ///   sections (no full-map rebuild for ordinary lamp changes);
    /// - a neighbour's first glow-grid update marks its direct neighbours dirty once.
    /// All hot paths are allocation-free.
    /// </summary>
    internal static class SeamlessCrossMapGlow
    {
        private const string EndlessHorizonPackageId = "jongsh.endlesshorizon";
        private const int MapCheckFrames = 15;

        internal sealed class NeighborRef
        {
            internal Map Map;
            internal GlowGrid Grid;
            internal int Dx;
            internal int Dz;
            internal int SizeX;
            internal int SizeZ;
        }

        internal sealed class MapEntry
        {
            internal Map Map;
            internal GlowGrid Grid;
            internal NeighborRef[] Neighbors;
            internal int NeighborCount;
            internal ulong NeighborSignature;
            internal bool SignatureValid;
            internal bool GlowReady;
            internal bool[] PendingMask;
            internal List<int> PendingCells;
            internal int SeenTag;
        }

        private static readonly List<MapEntry> entries = new List<MapEntry>(8);
        private static readonly Dictionary<Map, MapEntry> byMap = new Dictionary<Map, MapEntry>(8);
        private static readonly Dictionary<GlowGrid, MapEntry> byGrid = new Dictionary<GlowGrid, MapEntry>(8);
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighborScratch =
            new List<SeamlessTileGraph.NeighborInfo>(8);
        private static readonly AccessTools.FieldRef<MapDrawer, Section[,]> drawerSections =
            AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");

        [ThreadStatic] private static MapEntry activeEntry;
        [ThreadStatic] private static bool combiningNeighbor;

        private static Game builtGame;
        private static int mainThreadId;
        private static int lastMapCheckFrame = -1000;
        private static int refreshTag;
        private static bool built;
        private static bool loggedFailure;
        private static bool disabled;
        private static bool failureCleanupDone;
        private static bool ehChecked;
        private static bool ehActive;

        internal static MapEntry EnterOverlay(Map map)
        {
            var previous = activeEntry;
            activeEntry = null;
            try
            {
                if (disabled || map == null || combiningNeighbor) return previous;
                if (Thread.CurrentThread.ManagedThreadId != mainThreadId) return previous;
                if (!SeamlessNativeRendering.Enabled || !WorldRendererUtility.DrawingMap) return previous;
                if (Current.ProgramState != ProgramState.Playing || Current.Game == null) return previous;
                if (EndlessHorizonActive) return previous;
                if (!byMap.TryGetValue(map, out var entry) || entry == null) return previous;
                if (entry.NeighborCount == 0 || entry.Neighbors == null) return previous;
                if (entry.Map != map || map.Disposed || map.glowGrid == null) return previous;
                activeEntry = entry;
            }
            catch (Exception ex)
            {
                activeEntry = null;
                ReportFailure(ex);
            }
            return previous;
        }

        internal static void ExitOverlay(MapEntry previous) => activeEntry = previous;

        internal static Color32 Combine(GlowGrid grid, IntVec3 cell, Color32 own)
        {
            var entry = activeEntry;
            if (entry == null || combiningNeighbor || !ReferenceEquals(grid, entry.Grid)) return own;
            var neighbors = entry.Neighbors;
            if (neighbors == null || entry.NeighborCount == 0) return own;
            combiningNeighbor = true;
            try
            {
                var r = (int)own.r;
                var g = (int)own.g;
                var b = (int)own.b;
                var a = (int)own.a;
                var any = false;
                for (var i = 0; i < entry.NeighborCount; i++)
                {
                    var n = neighbors[i];
                    var lx = cell.x + n.Dx;
                    var lz = cell.z + n.Dz;
                    if ((uint)lx >= (uint)n.SizeX || (uint)lz >= (uint)n.SizeZ) continue;
                    var ng = n.Grid.VisualGlowAt(lz * n.SizeX + lx);
                    if ((ng.r | ng.g | ng.b | ng.a) == 0) continue;
                    r += ng.r;
                    g += ng.g;
                    b += ng.b;
                    if (ng.a > a) a = ng.a;
                    any = true;
                }
                if (!any) return own;
                var combined = new ColorInt(r, g, b, a);
                combined.ProjectToColor32Fast(out var result);
                return result;
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
                return own;
            }
            finally
            {
                combiningNeighbor = false;
            }
        }

        internal static void Poll()
        {
            if (disabled)
            {
                if (!failureCleanupDone)
                {
                    failureCleanupDone = true;
                    MarkAllDirty();
                    ClearState();
                }
                return;
            }
            try
            {
                if (mainThreadId == 0) mainThreadId = Thread.CurrentThread.ManagedThreadId;
                if (Thread.CurrentThread.ManagedThreadId != mainThreadId) return;
                if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
                {
                    if (entries.Count > 0 || built) ClearState();
                    lastMapCheckFrame = -1000;
                    return;
                }
                var game = Current.Game;
                if (!ReferenceEquals(game, builtGame))
                {
                    ClearState();
                    builtGame = game;
                    lastMapCheckFrame = -1000;
                }
                if (!SeamlessNativeRendering.Enabled || EndlessHorizonActive)
                {
                    if (built || entries.Count > 0)
                    {
                        MarkAllDirty();
                        ClearState();
                    }
                    return;
                }
                var frame = Time.frameCount;
                if (built && lastMapCheckFrame >= 0 && frame - lastMapCheckFrame < MapCheckFrames) return;
                lastMapCheckFrame = frame;
                Refresh();
                built = true;
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        internal static void OnGlowCellDirty(GlowGrid grid, IntVec3 cell)
        {
            try
            {
                if (byGrid.Count == 0) return;
                if (!byGrid.TryGetValue(grid, out var entry) || entry == null) return;
                if (!entry.GlowReady || entry.NeighborCount == 0) return;
                var map = entry.Map;
                if (map == null || map.Disposed || !cell.InBounds(map)) return;
                var idx = map.cellIndices.CellToIndex(cell);
                var mask = entry.PendingMask;
                if (mask == null)
                {
                    mask = new bool[map.cellIndices.NumGridCells];
                    entry.PendingMask = mask;
                    entry.PendingCells = new List<int>(256);
                }
                if ((uint)idx >= (uint)mask.Length || mask[idx]) return;
                mask[idx] = true;
                entry.PendingCells.Add(idx);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        internal static void AfterGlowGridUpdate(GlowGrid grid)
        {
            try
            {
                if (byGrid.Count == 0) return;
                if (!byGrid.TryGetValue(grid, out var entry) || entry == null) return;
                if (!entry.GlowReady)
                {
                    entry.GlowReady = true;
                    if (entry.NeighborCount > 0) MarkNeighborMapsWhole(entry);
                }
                var pending = entry.PendingCells;
                if (pending == null || pending.Count == 0) return;
                PropagatePending(entry);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        private static void PropagatePending(MapEntry entry)
        {
            var cells = entry.PendingCells;
            var mask = entry.PendingMask;
            var neighbors = entry.Neighbors;
            var count = entry.NeighborCount;
            var map = entry.Map;
            if (neighbors == null || count == 0 || map == null || map.Disposed)
            {
                ClearPending(entry);
                return;
            }
            var indices = map.cellIndices;
            for (var p = 0; p < cells.Count; p++)
            {
                var idx = cells[p];
                if (mask != null) mask[idx] = false;
                var cell = indices.IndexToCell(idx);
                for (var i = 0; i < count; i++)
                {
                    var n = neighbors[i];
                    var lx = cell.x + n.Dx;
                    var lz = cell.z + n.Dz;
                    if ((uint)lx >= (uint)n.SizeX || (uint)lz >= (uint)n.SizeZ) continue;
                    var neighborMap = n.Map;
                    if (neighborMap == null || neighborMap.Disposed) continue;
                    var drawer = neighborMap.mapDrawer;
                    if (drawer == null) continue;
                    // Match vanilla DirtyCell's 3x3 section coverage: a lighting overlay section
                    // samples its rect+1 cells, so border cells belong to adjacent sections too.
                    drawer.MapMeshDirty(new IntVec3(lx, 0, lz), MapMeshFlagDefOf.GroundGlow, true, false);
                }
            }
            cells.Clear();
        }

        private static void ClearPending(MapEntry entry)
        {
            if (entry.PendingCells != null) entry.PendingCells.Clear();
            if (entry.PendingMask != null) Array.Clear(entry.PendingMask, 0, entry.PendingMask.Length);
        }

        private static void ClearState()
        {
            entries.Clear();
            byMap.Clear();
            byGrid.Clear();
            built = false;
            lastMapCheckFrame = -1000;
        }

        private static void Refresh()
        {
            refreshTag++;
            var maps = Find.Maps;
            if (maps != null)
            {
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null || map.Disposed) continue;
                    if (!byMap.TryGetValue(map, out var entry) || entry == null)
                    {
                        entry = new MapEntry { Map = map, Grid = map.glowGrid };
                        entries.Add(entry);
                        byMap[map] = entry;
                        if (map.glowGrid != null) byGrid[map.glowGrid] = entry;
                        entry.SeenTag = refreshTag;
                        RefreshNeighbors(entry);
                        continue;
                    }
                    entry.SeenTag = refreshTag;
                    if (!ReferenceEquals(entry.Grid, map.glowGrid))
                    {
                        if (entry.Grid != null) byGrid.Remove(entry.Grid);
                        entry.Grid = map.glowGrid;
                        if (entry.Grid != null) byGrid[entry.Grid] = entry;
                    }
                    RefreshNeighbors(entry);
                }
            }
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                if (entry.SeenTag == refreshTag && entry.Map != null && !entry.Map.Disposed) continue;
                if (entry.Map != null)
                {
                    byMap.Remove(entry.Map);
                    if (entry.Grid != null) byGrid.Remove(entry.Grid);
                }
                entries.RemoveAt(i);
            }
        }

        private static void RefreshNeighbors(MapEntry entry)
        {
            var map = entry.Map;
            var signature = ComputeNeighborSignature(map, out var count);
            if (entry.SignatureValid && signature == entry.NeighborSignature) return;
            var changed = entry.SignatureValid;
            var hadNeighbors = entry.NeighborCount > 0;
            entry.NeighborSignature = signature;
            entry.SignatureValid = true;
            if (!IsEligibleMap(map))
            {
                entry.Neighbors = null;
                entry.NeighborCount = 0;
                if (changed && hadNeighbors) MarkWholeMapDirty(map);
                return;
            }
            neighborScratch.Clear();
            try
            {
                SeamlessTileGraph.PopulateNeighbors(map, neighborScratch);
            }
            catch
            {
                neighborScratch.Clear();
            }
            var refs = new List<NeighborRef>(count);
            for (var i = 0; i < neighborScratch.Count; i++)
            {
                var info = neighborScratch[i];
                var neighbor = info.map;
                if (neighbor == null || ReferenceEquals(neighbor, map) || !IsEligibleMap(neighbor)) continue;
                if (!SeamlessViewProjection.TryProject(map, IntVec3.Zero, neighbor, out var offset)) continue;
                var grid = neighbor.glowGrid;
                if (grid == null) continue;
                refs.Add(new NeighborRef
                {
                    Map = neighbor,
                    Grid = grid,
                    Dx = offset.x,
                    Dz = offset.z,
                    SizeX = neighbor.Size.x,
                    SizeZ = neighbor.Size.z
                });
            }
            entry.Neighbors = refs.Count == 0 ? null : refs.ToArray();
            entry.NeighborCount = refs.Count;
            if (entry.NeighborCount > 0 || (changed && hadNeighbors)) MarkWholeMapDirty(map);
        }

        private static ulong ComputeNeighborSignature(Map map, out int count)
        {
            neighborScratch.Clear();
            try
            {
                SeamlessTileGraph.PopulateNeighbors(map, neighborScratch);
            }
            catch
            {
                neighborScratch.Clear();
            }
            var hash = 14695981039346656037UL;
            count = 0;
            for (var i = 0; i < neighborScratch.Count; i++)
            {
                var info = neighborScratch[i];
                var neighbor = info.map;
                if (neighbor == null || ReferenceEquals(neighbor, map) || !IsEligibleMap(neighbor)) continue;
                if (!SeamlessViewProjection.TryProject(map, IntVec3.Zero, neighbor, out var offset)) continue;
                count++;
                hash = Mix(hash, neighbor.uniqueID);
                hash = Mix(hash, offset.x);
                hash = Mix(hash, offset.z);
                hash = Mix(hash, neighbor.Size.x);
                hash = Mix(hash, neighbor.Size.z);
            }
            hash = Mix(hash, count);
            return hash;
        }

        private static ulong Mix(ulong hash, int value)
        {
            hash ^= (uint)value;
            return hash * 1099511628211UL;
        }

        private static bool IsEligibleMap(Map map)
        {
            try
            {
                if (map == null || map.Disposed || map.glowGrid == null) return false;
                if (map.IsPocketMap) return false;
                if (map.Parent is SpaceMapParent) return false;
                if (!SeamlessTileRegistry.GetMapWorldTile(map).Valid) return false;
#if RIMWORLD_1_7
                var layer = map.Tile.Layer;
                if (layer == null || !layer.IsRootSurface) return false;
#endif
                if (SeamlessDormancyManager.IsDormant(map)) return false;
                if (IncrementalMapGenerator.IsGenerating(map)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void MarkWholeMapDirty(Map map)
        {
            if (map == null || map.Disposed) return;
            var drawer = map.mapDrawer;
            if (drawer == null) return;
            try
            {
                if (drawerSections(drawer) == null) return;
                drawer.WholeMapChanged(MapMeshFlagDefOf.GroundGlow);
            }
            catch
            {
                // Map drawer not initialized yet: sections will be built from current glow later.
            }
        }

        private static void MarkNeighborMapsWhole(MapEntry entry)
        {
            var neighbors = entry.Neighbors;
            if (neighbors == null) return;
            for (var i = 0; i < entry.NeighborCount; i++)
            {
                var neighborMap = neighbors[i].Map;
                if (neighborMap != null && !neighborMap.Disposed) MarkWholeMapDirty(neighborMap);
            }
        }

        private static void MarkAllDirty()
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var map = entries[i].Map;
                if (map != null && !map.Disposed) MarkWholeMapDirty(map);
            }
        }

        private static bool EndlessHorizonActive
        {
            get
            {
                if (ehChecked) return ehActive;
                ehChecked = true;
                try
                {
                    if (ModsConfig.IsActive(EndlessHorizonPackageId))
                    {
                        ehActive = true;
                        return true;
                    }
                }
                catch
                {
                    ehActive = true;
                    return true;
                }
#if RIMWORLD_1_7
                ehActive = SeamlessEndlessHorizonCompat.Ready;
#else
                ehActive = false;
#endif
                return ehActive;
            }
        }

        private static void ReportFailure(Exception ex)
        {
            disabled = true;
            activeEntry = null;
            if (loggedFailure) return;
            loggedFailure = true;
            try { Log.Warning("[RimExodus] cross-map glow disabled after error; using per-map glow: " + ex); }
            catch { }
        }

        [HarmonyPatch]
        private static class LightingOverlayScopePatch
        {
            private static MethodBase TargetMethod() =>
                AccessTools.Method(typeof(SectionLayer_LightingOverlay), "GenerateLightingOverlay");

            private static void Prefix(Map __0, out MapEntry __state) =>
                __state = SeamlessCrossMapGlow.EnterOverlay(__0);

            private static Exception Finalizer(Exception __exception, MapEntry __state)
            {
                SeamlessCrossMapGlow.ExitOverlay(__state);
                return __exception;
            }
        }

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.VisualGlowAt), new[] { typeof(int) })]
        private static class VisualGlowIntPatch
        {
            private static void Postfix(GlowGrid __instance, int index, ref Color32 __result)
            {
                var entry = activeEntry;
                if (entry == null || combiningNeighbor || !ReferenceEquals(__instance, entry.Grid)) return;
                var cell = CellIndicesUtility.IndexToCell(index, entry.Map.Size.x);
                __result = Combine(__instance, cell, __result);
            }
        }

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.VisualGlowAt), new[] { typeof(IntVec3) })]
        private static class VisualGlowCellPatch
        {
            private static void Postfix(GlowGrid __instance, IntVec3 c, ref Color32 __result)
            {
                var entry = activeEntry;
                if (entry == null || combiningNeighbor || !ReferenceEquals(__instance, entry.Grid)) return;
                __result = Combine(__instance, c, __result);
            }
        }

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.DirtyCell))]
        private static class DirtyCellPatch
        {
            private static void Postfix(GlowGrid __instance, IntVec3 cell) =>
                OnGlowCellDirty(__instance, cell);
        }

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First))]
        private static class GlowGridUpdatePatch
        {
            private static void Postfix(GlowGrid __instance) => AfterGlowGridUpdate(__instance);
        }

        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class PollPatch
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix() => Poll();
        }
    }
}
