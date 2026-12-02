using HarmonyLib;
using RimWorld;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 无缝图特殊树生成守卫（2026-12，移植自 RimExodus.Borderless；设置项
    /// <see cref="RimExodusSettings.skipSpecialTreesOnSeamlessMaps"/>）。
    ///
    /// 【为什么】分帧增量生成（<see cref="IncrementalMapGenerator"/>）每开始一张无缝图，都会把
    /// 进程级静态 `MapGenerator.PlayerStartSpot` 置为 <c>IntVec3.Invalid</c>（防上一张图的坐标残留）。
    /// 随后原版 <c>GenStep_SpecialTrees.Generate</c> 仍会跑，并在 CanSpawnAt 里经
    /// <c>Reachability.CanReachFactionBase</c> 读这个值；getter 发现 Invalid 就为每个候选格打一条
    /// <c>Accessing player start spot before setting it.</c>（新殖民地 1210 条的根因，栈：
    /// GenStep_SpecialTrees.Generate ← IncrementalMapGenerator.RunOneGenStep）。
    ///
    /// 【最小修复】只对"无缝地块图 + 起始点未设置"的生成跳过这个 genStep：
    /// - 起始点有效时不拦（此时原版不会报错，特殊树照常长）；
    /// - 玩家起始图不是地块图，不受影响；
    /// - 原生 parent 图（派系基地/任务地点）走原版同步管线，出生点由原版步骤写入，也不受影响。
    /// 目标方法找不到只 Warning 降级；Prefix 全 try/catch。
    /// </summary>
    [HarmonyPatch(typeof(GenStep_SpecialTrees), nameof(GenStep_SpecialTrees.Generate),
        new[] { typeof(Map), typeof(GenStepParams) })]
    internal static class Patch_GenStep_SpecialTrees_SeamlessGuard
    {
        private static int lastLogTick = -99999;
        private static int skipped;

        private static bool Prefix(Map map)
        {
            try
            {
                if (RimExodusMod.Settings?.skipSpecialTreesOnSeamlessMaps != true) return true;
                if (!EndlessWorld.Enabled) return true;
                // 只有地块图会走分帧增量生成；这些图在生成时没有玩家起始点。
                if (!(map?.Parent is MapParent_SeamlessTile)) return true;
#if RIMWORLD_1_7
                // 起始点已有效 = 原版不会刷 "Accessing player start spot"；特殊树照常生成。
                if (MapGenerator.PlayerStartSpotValid) return true;
#endif
                skipped++;
                var now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                if (RimExodusLog.Enabled(RimExodusLogModule.Generation) && now - lastLogTick >= 300)
                {
                    lastLogTick = now;
                    Log.Message("[RimExodus] Special-tree genStep skipped on seamless map "
                        + (map != null ? map.uniqueID.ToString() : "-")
                        + " (no player start spot yet), total=" + skipped + ".");
                }
                return false;
            }
            catch (System.Exception ex)
            {
                // 生成步骤守卫绝不能把地图生成搞崩：异常时放行原版。
                Log.WarningOnce("[RimExodus] Special-tree guard failed; vanilla generation kept: " + ex,
                    0x52454339);
                return true;
            }
        }
    }
}
