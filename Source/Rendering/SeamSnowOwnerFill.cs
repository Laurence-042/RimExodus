using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimWorld;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 接缝雪层**数据补写**：与渲染的 A2b 直线裁剪互补，只补“线这一侧没雪、线那一侧有雪”的格。
    ///
    /// 为什么需要：雪按 A2b 共享直线在子格级裁开（亮度连续），但某一侧图在这些格可能是 void /
    /// 雪深 0；另一侧图同格却有实雪。直线把这块判给没雪的一侧 → 邻图实地形露出（露土条），
    /// 或本图雪在 void 边 alpha 淡出（暗线）。
    ///
    /// 做法：在 <c>SectionLayer_Snow.Regenerate</c> 之前只对本图“雪深 0”的格：
    ///   - 实地形格：若是该 display 格的雪权 owner（最上层可积雪实地形），补邻图实际雪深；
    ///   - void 格：A2b footprint 内整条都补（可覆盖 2 格以上露土带），footprint 外再补 1 圈抬边缘顶点 alpha。
    /// Postfix 原值还原；不写水格；不使用 max/常数/渐变。
    ///
    /// 归属/雪源按**活图**（当前图 + 接缝邻居图）实时计算，不依赖渲染 viewInfos——读档时 section
    /// 在首帧渲染计划之前就 Regenerate，依赖 viewInfos 会让补写整轮失效（2026-12-14 实测）。
    /// 默认开启；dev 关闭：%TEMP%\rex-no-snow-owner-fill；命中日志：%TEMP%\rex-snow-owner-fill-log。
    /// </summary>
    [HarmonyPatch(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate))]
    internal static class SeamSnowOwnerFill
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");
        private static readonly AccessTools.FieldRef<SnowGrid, NativeArray<float>> DepthRef =
            AccessTools.FieldRefAccess<SnowGrid, NativeArray<float>>("depthGrid");

        [ThreadStatic] private static List<int> savedCells;
        [ThreadStatic] private static List<float> savedValues;
        [ThreadStatic] private static Map filledMap;
        [ThreadStatic] private static bool active;

        private sealed class LiveView
        {
            internal Map Map;
            internal IntVec3 Offset;
            internal int Order;
        }

        [ThreadStatic] private static List<LiveView> live;

        private static bool? disabled;
        private static bool Disabled
        {
            get
            {
                if (disabled.HasValue) return disabled.Value;
                var off = false;
                try { off = File.Exists(Path.Combine(Path.GetTempPath(), "rex-no-snow-owner-fill")); }
                catch { }
                disabled = off;
                return off;
            }
        }


        /// <summary>活图集合（当前图 + 接缝邻居），offset 是“该图局坐标 → 当前图局坐标”的平移。</summary>
        private static void BuildLive(Map host)
        {
            if (live == null) live = new List<LiveView>();
            live.Clear();
            if (host == null) return;
            live.Add(new LiveView { Map = host, Offset = IntVec3.Zero, Order = Find.Maps.IndexOf(host) });
            List<SeamlessTileGraph.NeighborInfo> neighbors;
            try { neighbors = SeamlessTileGraph.GetAllNeighbors(host); }
            catch { neighbors = null; }
            if (neighbors == null) return;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var n = neighbors[i];
                if (n.map == null || n.map == host || n.map.Disposed) continue;
                var order = Find.Maps.IndexOf(n.map);
                if (order < 0) continue;
                live.Add(new LiveView { Map = n.map, Offset = n.offset, Order = order });
            }
            live.Sort((a, b) => a.Order.CompareTo(b.Order));   // 升序 = 绘制顺序（后面的在上层）
        }

        private static LiveView FindLive(Map map)
        {
            if (live == null) return null;
            for (var i = 0; i < live.Count; i++) if (live[i].Map == map) return live[i];
            return null;
        }

        private static bool ServesAt(LiveView v, IntVec3 display)
            => v != null && SeamlessNativeRendering.ServesSnow(v.Map, display - v.Offset);

        private static bool IsOwnerLive(Map map, IntVec3 display)
        {
            var self = FindLive(map);
            if (self == null || !ServesAt(self, display)) return false;
            for (var i = 0; i < live.Count; i++)
            {
                var other = live[i];
                if (other.Map == map || other.Order <= self.Order) continue;
                if (ServesAt(other, display)) return false;
            }
            return true;
        }

        private static bool TryFindSnowDepthLive(IntVec3 display, Map exclude, out float depth)
        {
            depth = 0f;
            var found = false;
            for (var i = 0; i < live.Count; i++)   // 升序：后画的覆盖先画的
            {
                var v = live[i];
                if (v.Map == exclude || v.Map?.snowGrid == null) continue;
                if (!ServesAt(v, display)) continue;
                var d = v.Map.snowGrid.GetDepth(display - v.Offset);
                if (d <= 0.02f) continue;
                depth = d;
                found = true;
            }
            return found;
        }

        private static bool TraceOn
        {
            get
            {
                try { return File.Exists(Path.Combine(Path.GetTempPath(), "rex-snow-fill-trace")); }
                catch { return false; }
            }
        }

        // ---- 接缝影响域（每图缓存）：只在这个域里补写，避免把雪补到屋顶/远离接缝的格 ----
        private static readonly Dictionary<int, HashSet<IntVec3>> fillRegions = new Dictionary<int, HashSet<IntVec3>>();
        private static readonly Dictionary<int, HashSet<IntVec3>> refreshRegions = new Dictionary<int, HashSet<IntVec3>>();
        private static Game regionGame;

        private static HashSet<IntVec3> Region(Map map, bool expanded)
        {
            if (regionGame != Current.Game)
            {
                fillRegions.Clear();
                refreshRegions.Clear();
                regionGame = Current.Game;
            }
            var dict = expanded ? refreshRegions : fillRegions;
            if (dict.TryGetValue(map.uniqueID, out var cached)) return cached;
            var band = SeamlessPolygonGeometry.BuildSeamBand(map.Tile.tileId, map.Size.x);
            var set = new HashSet<IntVec3>();
            foreach (var c in band.Band) if (c.InBounds(map)) set.Add(c);
            foreach (var kv in band.OuterStripDepth)
                if (kv.Value <= (expanded ? 5 : 4) && kv.Key.InBounds(map)) set.Add(kv.Key);
            foreach (var kv in band.TransitionDepth)
                if (kv.Value <= (expanded ? 2 : 1) && kv.Key.InBounds(map)) set.Add(kv.Key);
            if (expanded)
            {
                var extra = new List<IntVec3>();
                foreach (var c in set)
                {
                    var ring = GenAdj.AdjacentCells;
                    for (var i = 0; i < ring.Length; i++)
                    {
                        var n = new IntVec3(c.x + ring[i].x, 0, c.z + ring[i].z);
                        if (n.InBounds(map) && !set.Contains(n)) extra.Add(n);
                    }
                }
                foreach (var n in extra) set.Add(n);
            }
            dict[map.uniqueID] = set;
            return set;
        }

        /// <summary>接缝影响域内的雪层 section 标脏（读档后一次性重刷用；含 1 圈顶点余量）。</summary>
        internal static void MarkRegionSnowDirty(Map map)
        {
            if (map == null || map.Disposed) return;
            var drawer = map.mapDrawer;
            if (drawer == null) return;
            foreach (var c in Region(map, true))
                drawer.MapMeshDirty(c, MapMeshFlagDefOf.Snow, false, false);
        }

        private static void Prefix(SectionLayer_Snow __instance)
        {
            active = false;
            if (!SeamlessNativeRendering.Enabled || Disabled) return;
            try
            {
                if (DepthRef == null) return;
                var section = SectionRef(__instance);
                var map = section?.map;
                if (map == null || map.Disposed || map.snowGrid == null) return;
                var comp = SeamlessNativeRendering.Instance;
                if (comp == null) return;
                var host = Find.CurrentMap;
                if (host == null) return;
                BuildLive(host);
                var self = FindLive(map);
                if (self == null) return;
                ref var grid = ref DepthRef(map.snowGrid);
                if (!grid.IsCreated) return;

                var rect = section.CellRect;
                var indices = map.cellIndices;
                var offset = self.Offset;
                var inRegion = Region(map, false);

                // 早退：这个 section（含边缘 1 圈）没有雪深 0 的格 → 不需要补写。
                var anyZero = false;
                for (var z = rect.minZ - 1; z <= rect.maxZ + 1 && !anyZero; z++)
                {
                    if (z < 0 || z >= map.Size.z) continue;
                    for (var x = rect.minX - 1; x <= rect.maxX + 1; x++)
                    {
                        if (x < 0 || x >= map.Size.x) continue;
                        if (grid[indices.CellToIndex(x, z)] <= 0.02f) { anyZero = true; break; }
                    }
                }
                if (!anyZero) return;

                if (savedCells == null) savedCells = new List<int>();
                if (savedValues == null) savedValues = new List<float>();
                savedCells.Clear();
                savedValues.Clear();

                // 顶点权重会采样 1 圈邻格；扩 1 圈保证 section 边缘的雪也连续。
                for (var z = rect.minZ - 1; z <= rect.maxZ + 1; z++)
                {
                    for (var x = rect.minX - 1; x <= rect.maxX + 1; x++)
                    {
                        if (x < 0 || z < 0 || x >= map.Size.x || z >= map.Size.z) continue;
                        var local = new IntVec3(x, 0, z);
                        if (!inRegion.Contains(local)) continue;   // 只在接缝影响域内补写
                        var idx = indices.CellToIndex(local);
                        if (grid[idx] > 0.02f) continue;   // 只补“雪深 0”的格

                        var terrain = map.terrainGrid.TerrainAt(local);
                        if (terrain != null && terrain.IsWater) continue;   // 水格永不填雪
                        var isReal = terrain != null && terrain.holdSnowOrSand && !terrain.dontRender;
                        var display = local + offset;

                        var trace = TraceOn && map.uniqueID == 0
                                    && local.x >= 80 && local.x <= 94 && local.z >= 6 && local.z <= 18;
                        if (trace) Log.Message("[fill-trace] t=" + local + " grid=" + grid[idx].ToString("0.##")
                            + " real=" + (isReal ? 1 : 0) + " display=" + display);
                        if (isReal)
                        {
                            // owner 的实地形缺雪格：只在紧邻本图实雪格时补（避免把雪补到屋顶/雪-free 区）。
                            if (!IsOwnerLive(map, display) || !HasSnowNeighbor(map, local, grid, indices))
                            {
                                if (trace) Log.Message("[fill-trace]   skip: not owner/no neighbour");
                                continue;
                            }
                        }
                        else
                        {
                            // void 格：影响域内只要有雪源就补（不再要求 1 圈/在 footprint 内）。
                            // footprint 外的格会被 A2b 裁掉，但它们的雪深会进入顶点权重，抬高裁切线两侧
                            // 的 alpha；只补 1 圈会在多格 void 带边缘留下半透明灰带（针对露土条场景实测）。
                        }

                        if (!TryFindSnowDepthLive(display, map, out var depth))
                        {
                            if (trace) Log.Message("[fill-trace]   skip: no snow source");
                            continue;
                        }
                        if (trace) Log.Message("[fill-trace]   fill depth=" + depth.ToString("0.##"));
                        savedCells.Add(idx);
                        savedValues.Add(grid[idx]);
                        grid[idx] = depth;
                    }
                }

                if (savedCells.Count == 0) return;
                filledMap = map;
                active = true;
                try
                {
                    if (System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-snow-owner-fill-log")))
                        Log.Message("[RimExodus] snow owner fill: map=" + map.uniqueID
                                    + " cells=" + savedCells.Count + " frame=" + Time.frameCount);
                }
                catch { }
            }
            catch
            {
                active = false;
            }
        }

        /// <summary>该格 8 邻里有没有本图“可积雪实地形且有雪”的格（void 环只补这一圈）。</summary>
        private static bool HasSnowNeighbor(Map map, IntVec3 local, NativeArray<float> grid, CellIndices indices)
        {
            var ring = GenAdj.AdjacentCells;
            for (var i = 0; i < ring.Length; i++)
            {
                var n = new IntVec3(local.x + ring[i].x, 0, local.z + ring[i].z);
                if (!n.InBounds(map)) continue;
                if (grid[indices.CellToIndex(n)] <= 0.02f) continue;
                var t = map.terrainGrid.TerrainAt(n);
                if (t != null && t.holdSnowOrSand && !t.IsWater && !t.dontRender) return true;
            }
            return false;
        }

        private static void Postfix()
        {
            if (!active || filledMap == null || savedCells == null || savedValues == null) return;
            active = false;
            try
            {
                ref var grid = ref DepthRef(filledMap.snowGrid);
                if (!grid.IsCreated) return;
                for (var i = 0; i < savedCells.Count; i++) grid[savedCells[i]] = savedValues[i];
            }
            catch
            {
            }
        }
    }
}
