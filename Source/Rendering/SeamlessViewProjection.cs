using UnityEngine;
using RimWorld;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Single coordinate contract between seamless maps. A source-local point is either already in the
    /// destination map or translated from one active direct neighbor. Callers must explicitly choose the
    /// destination coordinate system and apply any view-specific policy themselves.
    /// </summary>
    public static class SeamlessViewProjection
    {
        /// <summary>
        /// Resolves the translation from source-local coordinates into a destination map's coordinates.
        /// Only the same map or an active direct seamless neighbor is accepted.
        /// </summary>
        private static bool TryGetOffset(Map sourceMap, Map destinationMap, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            if (sourceMap == null || destinationMap == null || sourceMap.Disposed || destinationMap.Disposed)
            {
                return false;
            }

            if (sourceMap == destinationMap)
            {
                return true;
            }

            if (!SeamlessTileGraph.TryGetNeighborLink(destinationMap, sourceMap, out var link)) return false;
            offset = link.offset;
            return true;
        }

        /// <summary>
        /// 绘制/相机使用的偏移：优先用两张图的 tileOrigin 差，只有它和 link.offset
        /// 相差超过 6 格时才回退到 link.offset。
        ///
        /// 为什么不能直接用 link.offset：邻居登记时按两端连续边的中点取整，250 格图实测会留
        /// 0~1 格系统误差；直接拿 link.offset 做视图偏移，换图焦点后邻图的绘制/拾取就会正好偏一格。
        /// tileOrigin 是同一张世界网格上的整数原点，逐对比较比 link.offset 稳定；6 格容差只用于
        /// 拒绝真正不相邻或 origin 退化的情况。
        /// </summary>
        private static bool TryGetViewOffset(Map sourceMap, Map destinationMap, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            if (!TryGetOffset(sourceMap, destinationMap, out var link)) return false;
            var delta = SeamlessMapData.TileOrigin(sourceMap) - SeamlessMapData.TileOrigin(destinationMap);
            var view = new IntVec3(Mathf.RoundToInt(delta.x), 0, Mathf.RoundToInt(delta.y));
            offset = (Mathf.Abs(view.x - link.x) > 6 || Mathf.Abs(view.z - link.z) > 6) ? link : view;
            return true;
        }

        public static bool TryProject(Map sourceMap, Vector3 sourceLocal, Map destinationMap, out Vector3 projected)
        {
            projected = sourceLocal;
            if (!TryGetViewOffset(sourceMap, destinationMap, out var offset)) return false;
            projected = SeamlessFramework.Enabled
                ? RimExodus.Maps.MapTransform.Translate(sourceLocal, offset)
                : sourceLocal + new Vector3(offset.x, 0f, offset.z);
            return true;
        }

        public static bool TryProject(Map sourceMap, IntVec3 sourceLocal, Map destinationMap, out IntVec3 projected)
        {
            if (TryGetViewOffset(sourceMap, destinationMap, out var offset))
            {
                projected = SeamlessFramework.Enabled ? RimExodus.Maps.MapTransform.Translate(sourceLocal, offset) : sourceLocal + offset;
                return true;
            }

            projected = IntVec3.Invalid;
            return false;
        }
    }
}
