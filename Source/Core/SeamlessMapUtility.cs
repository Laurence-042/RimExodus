using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 无缝地块地图的鼠标拾取入口。优先使用当前图的实地形。
    /// 先把连续点逆投影到邻图，再在该图取格。宿主格本身不足以确定鼠标命中。
    /// </summary>
    public static class SeamlessMapUtility
    {
        /// <summary>
        /// 点击当前图界内的实地形时保留本地操作，包括多边形外的接缝格。
        /// 只有点击 void 或界外时才查邻图，成功解析到邻图则返回 true。
        /// </summary>
        public static bool TryResolveMapPosition(Vector3 mouseMapPosition, Map currentMap, out Map targetMap, out IntVec3 targetLocalCell)
            => TryResolveMouse(mouseMapPosition, currentMap, out targetMap, out targetLocalCell, out _);

        // 格子覆盖 [i, i+1)。原版 FromVector3 向零截断，会把 -0.5 误判成本图第 0 格。
        internal static IntVec3 MouseCell(Vector3 position)
            => new IntVec3(Mathf.FloorToInt(position.x), 0, Mathf.FloorToInt(position.z));

        internal static bool TryResolveNeighborCell(IntVec3 currentCell, Map currentMap, out Map targetMap, out IntVec3 targetLocalCell)
            => TryResolveMapPosition(currentCell.ToVector3Shifted(), currentMap, out targetMap, out targetLocalCell);

        internal static bool HasTerrain(Map map, IntVec3 cell)
            => map.terrainGrid?.TerrainAt(cell) is TerrainDef terrain && terrain.defName != "RimExodus_Void";

        internal static bool TryResolveMouse(Vector3 position, Map currentMap, out Map targetMap,
            out IntVec3 targetLocalCell, out Vector3 localPosition)
        {
            var currentCell = MouseCell(position);
            localPosition = position;
            targetMap = currentMap;
            targetLocalCell = currentCell;
            if (currentMap == null || currentMap.Disposed) return false;

            if (currentCell.InBounds(currentMap) && HasTerrain(currentMap, currentCell))
                return false;

            return SeamlessViewProjection.TryPickNeighbor(currentMap, position,
                out targetMap, out targetLocalCell, out localPosition);
        }
    }
}
