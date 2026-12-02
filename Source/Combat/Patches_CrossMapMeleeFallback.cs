using System;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimExodus
{
    /// <summary>
    /// 跨图近战兜底守卫（2026-12，移植自 RimExodus.Borderless；设置项
    /// <see cref="RimExodusSettings.blockCrossMapMeleeFallback"/>）。
    ///
    /// 【为什么】本体的跨图近战 Prefix（<see cref="Patch_JobGiver_AIFightEnemy_TryGiveJob_CrossMap"/>）
    /// 在"跨图近战目标"上先尝试桥接 Goto；当 <see cref="SeamlessCrossMapOrders.CanBridgeTo"/> 为 false
    /// 时它返回 true，把目标交回原版。原版 <c>JobGiver_AIFightEnemy.TryGiveJob</c> 随后仍会为这个跨图
    /// enemyTarget 生成 <c>AttackMelee</c>：JobDriver 不能跨图预约/寻路，job 当 tick 立即失败 →
    /// JobTracker 同 tick 重新选 job，直到原版 "started 10 jobs in one tick" 保护触发（Spelepede 在
    /// map 5 打 map 0 的目标，183 条 error 即此）。
    ///
    /// 【最小修复】只丢弃"非玩家单位 + 最终 job 是 AttackMelee + targetA 的 Thing 在另一张图"。
    /// - 本体自己的桥接 Goto（def = Goto）放行——那是它本来的跨图推进路径；
    /// - 远程跨图 Wait_Combat（无跨图 target）放行——跨图射击链照常工作；
    /// - 玩家阵营（殖民者 / 殖民地动物 / 机械体）的跨图命令原样保留；
    /// - 挂 Priority.Last：等所有 Prefix/Postfix 都跑完，只看最终 job 是不是"跨图近战兜底"，
    ///   不依赖本体具体版本、也不改变任何合法路径。
    /// 任何异常都吞掉（守卫不能把游戏搞崩），只留一次 ErrorOnce。
    /// </summary>
    [HarmonyPatch(typeof(JobGiver_AIFightEnemy), "TryGiveJob")]
    internal static class Patch_JobGiver_AIFightEnemy_CrossMapMeleeFallback
    {
        private static int dropped;
        private static int lastLogTick = -99999;

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Pawn pawn, ref Job __result)
        {
            try
            {
                if (__result == null || pawn?.Map == null) return;
                if (!EndlessWorld.Enabled || RimExodusMod.Settings?.blockCrossMapMeleeFallback != true) return;
                // 玩家阵营（含殖民者、殖民地动物/机械体）的跨图行为原样保留。
                var faction = pawn.Faction;
                if (faction != null && faction.IsPlayer) return;
                // 只处理原版近战兜底；桥接 Goto 与远程 Wait_Combat 都不动。
                if (__result.def != JobDefOf.AttackMelee) return;
                var target = __result.targetA;
                if (!target.HasThing) return;
                var thing = target.Thing;
                if (thing == null || thing.Map == null || thing.Map == pawn.Map) return;

                __result = null;
                dropped++;
                var now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                if (RimExodusLog.Enabled(RimExodusLogModule.Combat) && now - lastLogTick >= 300)
                {
                    lastLogTick = now;
                    Log.Message("[RimExodus] Cross-map melee fallback dropped: " + pawn.LabelShort
                        + " (map " + pawn.Map.uniqueID + ") -> " + thing.LabelShort
                        + " (map " + thing.Map.uniqueID + "), total=" + dropped + ".");
                }
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus] Cross-map melee fallback guard failed: " + ex, 0x52454338);
            }
        }
    }
}
