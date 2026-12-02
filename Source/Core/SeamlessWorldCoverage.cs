using System;
using System.Collections.Generic;
using RimWorld.Planet;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// "视野里有什么"的共享判定（2026-12，无边世界）。
    ///
    /// 渲染只画**当前地图 + 非休眠的直接邻图**（<see cref="SeamlessTileGraph.GetAllNeighbors"/> 的
    /// 休眠过滤口径）。多个系统需要同一份"这一帧正在被画的邻圈"：连续摄像头的焦点跟随、
    /// 休眠守卫、进图时的邻圈唤醒。这里只做判定，不持有状态；任何"谁该醒着"的最终决定仍在
    /// <see cref="SeamlessDormancyManager"/> 与 governor。
    /// </summary>
    internal static class SeamlessWorldCoverage
    {
        /// <summary>map 是否属于当前地图这一帧会画的邻圈（非休眠的直接邻图）。</summary>
        internal static bool IsVisibleNeighbor(Map map)
        {
            if (map == null || map.Disposed) return false;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed || current == map) return false;
            if (!EndlessWorld.Enabled || !(RimExodusMod.Settings?.keepVisibleRingAwake ?? false)) return false;
            try
            {
                var neighbors = SeamlessTileGraph.GetAllNeighbors(current);
                if (neighbors == null) return false;
                for (var i = 0; i < neighbors.Count; i++)
                    if (neighbors[i].map == map) return true;
            }
            catch (Exception ex)
            {
                // 邻居表读不出来时保守放行主 mod 的休眠，不留半截状态。
                Log.WarningOnce("[RimExodus] Visible-ring check failed; dormancy keeps vanilla behavior: " + ex,
                    0x52454335);
            }
            return false;
        }

        /// <summary>
        /// 休眠升档前的拦截：正在被画的邻图改为降频冻结（画面留得住、模拟照样省 CPU）。
        /// 返回 true = 已改档，调用方不得继续休眠。
        /// </summary>
        internal static bool TryHoldVisibleRing(Map map, string reason)
        {
            if (!IsVisibleNeighbor(map)) return false;
            try
            {
                SeamlessTickThrottle.Throttle(map, "visible neighbor of current map (dormancy hold)");
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus] Visible-ring hold failed; the map sleeps as before: " + ex,
                    0x52454336);
                return false;
            }
            if (RimExodusLog.Enabled(RimExodusLogModule.Dormancy))
            {
                var current = Find.CurrentMap;
                Log.Message("[RimExodus] Dormancy hold: map " + map.uniqueID
                    + " stays visible (neighbor of current map "
                    + (current != null ? current.uniqueID.ToString() : "-") + ") — " + reason);
            }
            return true;
        }

        /// <summary>
        /// 进图时把新当前图的休眠邻圈唤醒（跳过手动休眠）。只唤醒、不改距离策略：
        /// 邻图醒来后若仍满足休眠距离，下一轮 sweep 会重新评估——但那时它已是"可见邻图"，
        /// 由 <see cref="TryHoldVisibleRing"/> 改走降频档，不会再整图休眠。
        /// </summary>
        internal static void WakeVisibleRing(Map current, string reason)
        {
            if (!EndlessWorld.Enabled) return;
            if (RimExodusMod.Settings?.keepVisibleRingAwake != true) return;
            if (current == null || current.Disposed || Find.World == null || Find.WorldGrid == null) return;
            var tile = current.Tile;
            if (!tile.Valid) return;
            try
            {
                var around = new List<PlanetTile>();
                Find.WorldGrid.GetTileNeighbors(tile, around);
                for (var i = 0; i < around.Count; i++)
                {
                    if (!around[i].Valid) continue;
                    var parent = Find.World.worldObjects.MapParentAt(around[i]);
                    var map = parent?.Map;
                    if (map == null || map.Disposed || map == current) continue;
                    if (!SeamlessDormancyManager.IsDormant(map)) continue;
                    if (SeamlessDormancyManager.IsManuallyDormant(map)) continue;
                    SeamlessDormancyManager.Wake(map, reason);
                }
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus] Ring wake failed; dormant neighbors stay dormant: " + ex,
                    0x52454337);
            }
        }
    }
}
