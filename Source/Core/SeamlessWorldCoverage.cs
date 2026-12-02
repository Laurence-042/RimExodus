using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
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

        private static int lastEnsureFrame = -1000;
        private static int lastPrewarmTick = -1000;

        /// <summary>
        /// 相机每帧移动时周期性确认`当前图的休眠邻圈`是醒着的（Borderless 的 EnsureRingAwake 口径）。
        /// 进图那一下已经唤醒过一次；但玩家在空图里把镜头推到边缘、或休眠守卫之后又把邻圈睡下时，
        /// 只靠"休眠拦截"不够（它只拦新的休眠，叫不醒已经睡下的）。这里每秒最多补唤醒一次。
        /// </summary>
        internal static void EnsureVisibleRingAwake()
        {
            if (!EndlessWorld.Enabled) return;
            if (RimExodusMod.Settings?.keepVisibleRingAwake != true) return;
            var frame = Time.frameCount;
            if (frame - lastEnsureFrame < 60) return;
            lastEnsureFrame = frame;
            WakeVisibleRing(Find.CurrentMap, "visible ring of current map (periodic)");
        }

        /// <summary>
        /// 靠近接缝时提前预热对端（Borderless 的 PrewarmApproach）：玩家 pawn 走到距边界 ≤12 格时，
        /// 把那一方向的邻图从降频冻结里解出来，并补唤醒它自己的休眠邻圈。这样跨图那一 tick 只剩切图本身，
        /// 不会把整表恢复的活压到过缝帧上（"到空图才闪、回有 pawn 的图不闪"的不对称来源）。
        /// 休眠图不在这里处理——它们由 <see cref="WakeVisibleRing"/> 的邻圈唤醒负责。
        /// </summary>
        internal static void PrewarmApproach()
        {
            if (!EndlessWorld.Enabled) return;
            if (RimExodusMod.Settings?.keepVisibleRingAwake != true) return;
            if (Current.Game == null || Find.TickManager == null) return;
            var now = Find.TickManager.TicksGame;
            if (now - lastPrewarmTick < 10) return;
            lastPrewarmTick = now;
            var player = Faction.OfPlayerSilentFail;
            if (player == null) return;
            const int Edge = 12;
            var maps = Find.Maps;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.mapPawns == null) continue;
                var pawns = map.mapPawns.SpawnedPawnsInFaction(player);
                if (pawns == null || pawns.Count == 0) continue;

                float nx = 0f, nz = 0f;
                var near = false;
                for (var p = 0; p < pawns.Count && !near; p++)
                {
                    var cell = pawns[p].Position;
                    nx = 0f; nz = 0f;
                    if (cell.x <= Edge) { nx = -1f; near = true; }
                    else if (cell.x >= map.Size.x - 1 - Edge) { nx = 1f; near = true; }
                    if (cell.z <= Edge) { nz = -1f; near = true; }
                    else if (cell.z >= map.Size.z - 1 - Edge) { nz = 1f; near = true; }
                }
                if (!near) continue;

                List<SeamlessTileGraph.NeighborInfo> neighbors;
                try { neighbors = SeamlessTileGraph.GetAllNeighbors(map); }
                catch { continue; }
                if (neighbors == null) continue;
                for (var n = 0; n < neighbors.Count; n++)
                {
                    var target = neighbors[n].map;
                    if (target == null || target.Disposed) continue;
                    if (SeamlessDormancyManager.IsDormant(target)) continue; // 休眠走邻圈唤醒
                    var ox = neighbors[n].offset.x;
                    var oz = neighbors[n].offset.z;
                    var towardX = nx != 0f && Mathf.Abs(ox) >= Mathf.Abs(oz) * 0.6f && Mathf.Sign(ox) == nx;
                    var towardZ = nz != 0f && Mathf.Abs(oz) >= Mathf.Abs(ox) * 0.6f && Mathf.Sign(oz) == nz;
                    if (!towardX && !towardZ) continue;
                    // 先把"过缝之后才会醒来"的那一圈提前唤醒：合成在 tick 之前建，晚了就黑一帧。
                    WakeVisibleRing(target, "neighbor ring of approach target (prewarm)");
                    try { SeamlessTickThrottle.Unthrottle(target, "pawn approaching seam (prewarm)"); }
                    catch (Exception ex)
                    {
                        Log.WarningOnce("[RimExodus] Approach prewarm failed: " + ex.Message, 0x52454338);
                    }
                }
            }
        }
    }
}
