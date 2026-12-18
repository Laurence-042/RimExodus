using System;
using System.Collections.Generic;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 稳定全局原点的拟合与生成期落盘。
    ///
    /// 新图生成时，用它与**所有已存在相邻图**的未取整连续边中点偏移（
    /// <see cref="SeamlessMapTopology.TryIdealOffset"/>，显式 provider offset 时即显式值）构造约束
    /// `O(new) ≈ O(existing) + ideal(existing → new)`，在约束平均/范围中心附近按 L∞ 主判据、
    /// 平方和次序、坐标确定性决胜拟合整数原点。无已存在邻居时取 (0,0)；幂等且与加载集合顺序无关。
    ///
    /// 原生 parent 图在 Map 组件创建后、第一个 genStep（含 392 接缝混合）之前把待定原点写入
    /// <see cref="SeamlessTileManager.tileOrigin"/>（<see cref="MapGenerator.GenerateContentsIntoMap"/>
    /// 前缀与 <see cref="IncrementalMapGenerator.Start"/> 构造组件后各调用一次）；同步原生 POI 在
    /// 调用 GetOrGenerateMap 前经 <see cref="RegisterPending"/> 先登记待定原点。地块图的
    /// <see cref="MapParent_SeamlessTile.tileOrigin"/> 在 parent 创建后、Map 生成前直接写入。
    /// 一旦写入即成为稳定原点，之后不再重算。
    /// </summary>
    internal static class SeamlessMapOrigin
    {
        // 预登记待定原点：仅同一线程内的同步生成消费（MapPreview 后台预览线程与主线程隔离）。
        [ThreadStatic] private static Dictionary<PlanetTile, Vector2> pending;

        private sealed class Constraint
        {
            public PlanetTile tile;
            public int mapUid;
            public Vector2 value;
        }

        internal static void RegisterPending(PlanetTile tile, Vector2 origin)
        {
            if (!tile.Valid) return;
            pending ??= new Dictionary<PlanetTile, Vector2>();
            pending[tile] = new Vector2(Mathf.RoundToInt(origin.x), Mathf.RoundToInt(origin.y));
        }

        internal static bool TryTakePending(PlanetTile tile, out Vector2 origin)
        {
            origin = Vector2.zero;
            if (!tile.Valid || pending == null) return false;
            if (!pending.TryGetValue(tile, out origin)) return false;
            pending.Remove(tile);
            return true;
        }

        internal static void ClearPending(PlanetTile tile)
        {
            if (!tile.Valid || pending == null) return;
            pending.Remove(tile);
        }

        /// <summary>
        /// 用目标 tile 与所有实际存在于 Find.Maps 的相邻图约束拟合整数原点。
        /// 无已存在邻居（如家园首图）返回 (0,0)。确定性：约束按 (tile, map uniqueID) 排序后汇总。
        /// </summary>
        internal static Vector2 ComputeNewMapOrigin(PlanetTile tile, int mapSize, Map excludeMap = null)
        {
            if (!tile.Valid || mapSize <= 0) return Vector2.zero;
            var constraints = new List<Constraint>();
            var neighborTiles = SeamlessMapTopology.NeighborTiles(tile, mapSize);
            for (var i = 0; i < neighborTiles.Count; i++)
            {
                var neighborTile = neighborTiles[i];
                if (!neighborTile.Valid || neighborTile == tile) continue;
                Map neighborMap = null;
                var bestUid = int.MaxValue;
                var maps = Find.Maps;
                if (maps == null) continue;
                for (var k = 0; k < maps.Count; k++)
                {
                    var candidate = maps[k];
                    if (candidate == null || candidate.Disposed || candidate == excludeMap) continue;
                    if (SeamlessTileRegistry.GetMapWorldTile(candidate) != neighborTile) continue;
                    if (candidate.uniqueID >= bestUid) continue;
                    bestUid = candidate.uniqueID;
                    neighborMap = candidate;
                }
                if (neighborMap == null) continue;
                if (!SeamlessMapTopology.TryIdealOffset(neighborTile, neighborMap.Size.x, tile, mapSize, out var ideal))
                    continue;
                var origin = SeamlessMapData.TileOrigin(neighborMap);
                constraints.Add(new Constraint
                {
                    tile = neighborTile,
                    mapUid = neighborMap.uniqueID,
                    value = new Vector2(origin.x + ideal.x, origin.y + ideal.y)
                });
            }
            if (constraints.Count == 0) return Vector2.zero;
            constraints.Sort((a, b) =>
            {
                var cmp = a.tile.tileId.CompareTo(b.tile.tileId);
                if (cmp != 0) return cmp;
                cmp = a.mapUid.CompareTo(b.mapUid);
                if (cmp != 0) return cmp;
                cmp = a.value.x.CompareTo(b.value.x);
                return cmp != 0 ? cmp : a.value.y.CompareTo(b.value.y);
            });
            var values = new List<Vector2>(constraints.Count);
            for (var i = 0; i < constraints.Count; i++) values.Add(constraints[i].value);
            return FitIntegerOrigin(values);
        }

        /// <summary>
        /// 整数原点拟合：取约束平均作为主参考，同时覆盖约束包围盒中心，在 ±2 格窗口内最小化
        /// 最大分量偏差（L∞ over constraints/components），再以平方和、坐标 (x, z) 升序决胜。
        /// 纯函数、与约束顺序无关。
        /// </summary>
        internal static Vector2 FitIntegerOrigin(IReadOnlyList<Vector2> constraints)
        {
            if (constraints == null || constraints.Count == 0) return Vector2.zero;
            // 复制并按值排序保证与输入顺序无关（double 求和顺序稳定）。
            var sorted = new List<Vector2>(constraints.Count);
            for (var i = 0; i < constraints.Count; i++) sorted.Add(constraints[i]);
            sorted.Sort((a, b) =>
            {
                var cmp = a.x.CompareTo(b.x);
                return cmp != 0 ? cmp : a.y.CompareTo(b.y);
            });

            double sumX = 0, sumZ = 0;
            double minX = double.MaxValue, maxX = double.MinValue;
            double minZ = double.MaxValue, maxZ = double.MinValue;
            for (var i = 0; i < sorted.Count; i++)
            {
                double x = sorted[i].x, z = sorted[i].y;
                sumX += x; sumZ += z;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
            }
            var avgX = sumX / sorted.Count;
            var avgZ = sumZ / sorted.Count;
            var centerX = (minX + maxX) * 0.5;
            var centerZ = (minZ + maxZ) * 0.5;
            var searchXMin = (int)Math.Floor(Math.Min(avgX, centerX)) - 2;
            var searchXMax = (int)Math.Ceiling(Math.Max(avgX, centerX)) + 2;
            var searchZMin = (int)Math.Floor(Math.Min(avgZ, centerZ)) - 2;
            var searchZMax = (int)Math.Ceiling(Math.Max(avgZ, centerZ)) + 2;

            var bestX = (int)Math.Round(avgX, MidpointRounding.AwayFromZero);
            var bestZ = (int)Math.Round(avgZ, MidpointRounding.AwayFromZero);
            var bestMax = double.MaxValue;
            var bestSumSq = double.MaxValue;
            for (var x = searchXMin; x <= searchXMax; x++)
            {
                for (var z = searchZMin; z <= searchZMax; z++)
                {
                    double maxDev = 0, sumSq = 0;
                    for (var i = 0; i < sorted.Count; i++)
                    {
                        double dx = x - sorted[i].x;
                        double dz = z - sorted[i].y;
                        var dxAbs = Math.Abs(dx);
                        var dzAbs = Math.Abs(dz);
                        var dev = dxAbs > dzAbs ? dxAbs : dzAbs;
                        if (dev > maxDev) maxDev = dev;
                        sumSq += dx * dx + dz * dz;
                    }
                    if (maxDev < bestMax - 1e-12
                        || (Math.Abs(maxDev - bestMax) <= 1e-12 && sumSq < bestSumSq - 1e-12))
                    {
                        bestMax = maxDev;
                        bestSumSq = sumSq;
                        bestX = x;
                        bestZ = z;
                    }
                }
            }
            return new Vector2(bestX, bestZ);
        }

        /// <summary>
        /// 原生同步/增量新图在第一个 genStep 之前落盘稳定原点：
        /// 地块 parent 只在有待定原点时写入（正常已在 parent 创建时写入；封存恢复保留原值）；
        /// 原生 parent 写入 <see cref="SeamlessTileManager.tileOrigin"/>（待定优先，否则现拟合）。
        /// </summary>
        internal static void ApplyGeneratedMapOrigin(Map map, int mapSize)
        {
            if (map == null || map.Parent == null || map.IsPocketMap) return;
            var tile = SeamlessTileRegistry.GetMapWorldTile(map);
            if (!tile.Valid) return;
            if (map.Parent is MapParent_SeamlessTile)
            {
                if (TryTakePending(tile, out var pendingOrigin))
                    SeamlessMapData.SetTileOrigin(map, pendingOrigin);
                return;
            }
            var manager = map.GetComponent<SeamlessTileManager>();
            if (manager == null) return;
            if (!TryTakePending(tile, out var origin))
            {
                var size = mapSize > 0 ? mapSize : map.Size.x;
                origin = ComputeNewMapOrigin(tile, size, map);
            }
            SeamlessMapData.SetTileOrigin(map, origin);
            if (RimExodusLog.Enabled(RimExodusLogModule.Generation))
                Log.Message($"[RimExodus] Stable origin assigned: map={map.uniqueID} wt={tile} origin=({origin.x},{origin.y}) (native parent {map.Parent.def.defName}).");
        }
    }
}
