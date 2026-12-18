using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 无缝地块邻居表登记工具（静态，无状态）。
    /// 封装"双向登记邻居关系 + offset 计算 + 卸载清理"，供 <see cref="SeamlessTileManager"/> 生成流程调用。
    ///
    /// 邻居表存储载体由 <see cref="SeamlessMapData"/> 统一屏蔽：
    /// 地块图（<see cref="MapParent_SeamlessTile"/>）存自身字段，
    /// 原生 parent 图（家园/原生家族 Settlement 等）存 <see cref="SeamlessTileManager"/> 组件。
    /// </summary>
    internal static class SeamlessNeighborRegistry
    {
        /// <summary>
        /// 双向登记两个地块的邻居关系（支持任意组合：原生图-地块、地块-地块、地块-原生图）。
        /// 新档 link 偏移一律 = O(neighbor) - O(my)（稳定原点差；契约 neighborLocal + offset = myLocal），
        /// 双向严格互为相反数；<paramref name="offset"/> 仅在邻居 Map 尚不存在时作为兼容回退，不再用
        /// 逐对中点取整值写 link。存储载体由 <see cref="SeamlessMapData"/> 统一屏蔽。
        /// </summary>
        public static void RegisterNeighborBidirectional(Map originMap, MapParent newParent,
            PlanetTile sourceWorldTile, PlanetTile newWorldTile, IntVec3 offset)
        {
            var sourceParent = originMap.info.parent;
            var newMap = newParent.Map;
            var linkOffset = newMap != null
                ? SeamlessMapData.NeighborOffset(newMap, originMap)
                : offset;

            SetNeighborOnMap(originMap, newWorldTile, newParent, linkOffset);
            if (newMap != null)
            {
                SetNeighborOnMap(newMap, sourceWorldTile, sourceParent, -linkOffset);
            }
            SeamlessMapPlacement.Invalidate();

            // offset 在此确定且不再变：刷新两端所有传送点的对端坐标缓存，供传送/寻路 O(1) 读取。
            SeamlessEnterSpotPlacer.RefreshEnterSpotArrivals(originMap);
            if (newMap != null)
            {
                SeamlessEnterSpotPlacer.RefreshEnterSpotArrivals(newMap);
            }
        }

        /// <summary>在 map 上登记一条邻居连接（存储载体由 <see cref="SeamlessMapData"/> 屏蔽：地块图存自身字段，原生图存组件）。</summary>
        public static void SetNeighborOnMap(Map map, PlanetTile worldTile, MapParent neighbor, IntVec3 offset)
        {
            if (map == null || neighbor == null) return;
            if (map.Parent is MapParent_SeamlessTile tileParent)
            {
                tileParent.SetNeighbor(worldTile.tileId, neighbor, offset);
            }
            else
            {
                map.GetComponent<SeamlessTileManager>()?.SetNeighbor(worldTile.tileId, neighbor, offset);
            }
        }

        /// <summary>
        /// 【历史兼容/几何查询】逐对连续边中点取整偏移（新档 link 不再使用本方法；link 写入统一走
        /// <see cref="RegisterNeighborBidirectional"/> 的稳定原点差 O(neighbor) - O(my)）。
        /// 保留给外部/旧测试与几何诊断：显式 provider offset 规则与多边形通用性由
        /// <see cref="SeamlessMapTopology.TryIdealOffset"/> 负责。
        /// </summary>
        /// <param name="sourceWorldTile">本地图（originMap）的世界 tile。</param>
        /// <param name="newWorldTile">邻居的世界 tile。</param>
        /// <param name="originMap">本地图（提供本端尺寸）。</param>
        /// <param name="newMap">邻居地图（提供对端尺寸；null 时假设与本端同尺寸）。</param>
        public static IntVec3 ComputeNeighborOffset(PlanetTile sourceWorldTile, PlanetTile newWorldTile, Map originMap, Map newMap = null)
        {
            return SeamlessMapTopology.TryIdealOffset(sourceWorldTile, originMap.Size.x, newWorldTile,
                newMap?.Size.x ?? originMap.Size.x, out var ideal)
                ? new IntVec3(Mathf.RoundToInt(ideal.x), 0, Mathf.RoundToInt(ideal.y))
                : IntVec3.Zero;
        }

        /// <summary>
        /// 移除 parent 与其所有邻居之间的双向邻居表引用，并刷新受影响剩余邻居的传送点缓存。
        /// 支持任意 parent（2026-08 泛化）：地块图链表读自身字段，原生家族图（Settlement/Site 等）
        /// 链表读组件——载体差异经 <see cref="SeamlessMapData.Neighbors"/> 屏蔽。
        /// </summary>
        public static void CleanupNeighborLinks(MapParent parent)
        {
            if (parent == null) return;
            var ownLinks = SeamlessMapData.Neighbors(parent.Map);
            if (ownLinks == null) return;

            var linksToRemove = new List<NeighborLink>(ownLinks);
            ownLinks.Clear();

            // 收集受影响的剩余邻居 Map（去重），清理后需刷新其传送点缓存，
            // 否则指向被卸载地块的 spot 仍保留陈旧的 hasArrival/cachedArrivalCell。
            var affectedMaps = new HashSet<Map>();

            foreach (var link in linksToRemove)
            {
                if (link?.neighbor == null) continue;
                var counterLinks = SeamlessMapData.Neighbors(link.neighbor.Map);
                counterLinks?.RemoveAll(n => n != null && n.neighbor == parent);

                // 记录受影响的邻居 Map（neighbor.Map 在对端图已卸载的场景下可能为 null，跳过）。
                if (link.neighbor.Map != null)
                {
                    affectedMaps.Add(link.neighbor.Map);
                }
            }

            // 刷新剩余邻居的传送点缓存：指向已卸载地块的 spot 会重算 hasArrival=false，缓存自然失效。
            foreach (var affectedMap in affectedMaps)
            {
                SeamlessEnterSpotPlacer.RefreshEnterSpotArrivals(affectedMap);
            }
            SeamlessMapPlacement.Invalidate();
        }
    }
}
