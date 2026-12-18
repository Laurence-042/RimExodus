using System.Collections.Generic;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 地图数据存储访问层（2026-08 归一）。「地块图数据挂 <see cref="MapParent_SeamlessTile"/>
    /// 字段（随 WorldObject 序列化、卸图后存活），原生 parent 图（家园/原生家族 Settlement 等——
    /// 原生 MapParent 挂不了我们的字段）挂 <see cref="SeamlessTileManager"/> 组件」的载体分支
    /// 只在本类出现，上层读写邻居表 / 基础三层快照 / tileOrigin 一律经此，
    /// 不再各处手写 is 分支（历史：16 处散落分支，读写路径漂移风险）。
    /// 查询类入口见 <see cref="SeamlessTileGraph"/>（邻接/休眠口径过滤在其上）。
    /// </summary>
    internal static class SeamlessMapData
    {
        /// <summary>
        /// 直接邻居表（活引用；图无表或组件缺失返回 null）。调用方可读可写（含 RemoveAll/Clear），
        /// 对列表结构的修改即时反映到存储——与旧"各处拿裸分支读写"语义一致。
        /// </summary>
        internal static List<NeighborLink> Neighbors(Map map)
        {
            if (map == null) return null;
            if (map.Parent is MapParent_SeamlessTile tileParent) return tileParent.neighbors;
            return map.GetComponent<SeamlessTileManager>()?.neighbors;
        }

        /// <summary>
        /// 每张无缝地图持久化的整数全局原点 O(map)（世界坐标 = 本地坐标 + O(map)）。
        /// 地块图存 <see cref="MapParent_SeamlessTile.tileOrigin"/>，原生 parent 图（家园/POI 等）
        /// 存 <see cref="SeamlessTileManager.tileOrigin"/>。原点在新图生成 genStep 之前拟合写入，
        /// 一旦确定不再随加载/休眠/换焦/新图生成改变；所有跨图数据、视图帧与覆盖层统一使用该原点的差。
        /// 保留本方法名供 Waves 反射（<see cref="RawTileOrigin"/> 返回同一稳定原点）。
        /// </summary>
        internal static Vector2 TileOrigin(Map map)
        {
            if (map == null) return Vector2.zero;
            if (map.Parent is MapParent_SeamlessTile tileParent) return tileParent.tileOrigin;
            return map.GetComponent<SeamlessTileManager>()?.tileOrigin ?? Vector2.zero;
        }

        /// <summary>与 <see cref="TileOrigin"/> 相同的稳定原点（历史名保留，供调用方/测试核对一致）。</summary>
        internal static Vector2 RawTileOrigin(Map map) => TileOrigin(map);

        /// <summary>写入稳定原点（地块 parent 或原生图组件）并使 placement 版本递增。</summary>
        internal static bool SetTileOrigin(Map map, Vector2 origin)
        {
            if (map == null) return false;
            if (map.Parent is MapParent_SeamlessTile tileParent)
            {
                tileParent.tileOrigin = origin;
            }
            else
            {
                var manager = map.GetComponent<SeamlessTileManager>();
                if (manager == null) return false;
                manager.tileOrigin = origin;
            }
            SeamlessMapPlacement.Invalidate();
            return true;
        }

        /// <summary>
        /// 稳定原点差：邻居局部坐标 → 本图局部坐标的平移（契约 neighborLocal + offset = myLocal），
        /// 即 round(O(neighbor) − O(my))。所有 link 写入、接缝数据复制与渲染投影共用此口径。
        /// </summary>
        internal static IntVec3 NeighborOffset(Map neighbor, Map my)
        {
            var no = TileOrigin(neighbor);
            var mo = TileOrigin(my);
            return new IntVec3(Mathf.RoundToInt(no.x - mo.x), 0, Mathf.RoundToInt(no.y - mo.y));
        }

        /// <summary>
        /// 写入基础三层快照（void 裁切前的原生 terrain/building/roof，同点位平行三层，
        /// 地块图中仅驻内存、缺失时由 <see cref="SeamlessSnapshotRegenerator"/> 按需重建；
        /// 原生图可经 <see cref="SeamlessBaseSnapshotData"/> 持久化以服务卸载恢复）。
        /// </summary>
        internal static void SetBaseSnapshots(Map map, TerrainDef[] terrain, ThingDef[] building, RoofDef[] roof)
        {
            if (map == null) return;
            if (map.Parent is MapParent_SeamlessTile tileParent)
            {
                tileParent.baseTerrainSnapshot = terrain;
                tileParent.baseBuildingSnapshot = building;
                tileParent.baseRoofSnapshot = roof;
            }
            else
            {
                var manager = map.GetComponent<SeamlessTileManager>();
                if (manager == null) return;
                manager.baseTerrainSnapshot = terrain;
                manager.baseBuildingSnapshot = building;
                manager.baseRoofSnapshot = roof;
            }
        }

        /// <summary>基础地形快照（无则 null）。建筑/屋顶层同点位同生命周期，消费方按需配对读取。</summary>
        internal static TerrainDef[] GetBaseTerrainSnapshot(Map map)
        {
            if (map == null) return null;
            return map.Parent is MapParent_SeamlessTile tileParent
                ? tileParent.baseTerrainSnapshot
                : map.GetComponent<SeamlessTileManager>()?.baseTerrainSnapshot;
        }

        /// <summary>基础建筑快照（岩石体 BuildingDef，无则 null）。</summary>
        internal static ThingDef[] GetBaseBuildingSnapshot(Map map)
        {
            if (map == null) return null;
            return map.Parent is MapParent_SeamlessTile tileParent
                ? tileParent.baseBuildingSnapshot
                : map.GetComponent<SeamlessTileManager>()?.baseBuildingSnapshot;
        }

        /// <summary>基础屋顶快照（无则 null）。</summary>
        internal static RoofDef[] GetBaseRoofSnapshot(Map map)
        {
            if (map == null) return null;
            return map.Parent is MapParent_SeamlessTile tileParent
                ? tileParent.baseRoofSnapshot
                : map.GetComponent<SeamlessTileManager>()?.baseRoofSnapshot;
        }
    }
}
