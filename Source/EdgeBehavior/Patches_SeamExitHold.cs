using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 接缝扣留（2026-12，移植自 RimExodus.Borderless；设置项 <see cref="RimExodusSettings.holdPawnAtSeam"/>）。
    ///
    /// 原版语义：pawn 走出地图 = 进/组远行队（<c>Pawn.ExitMap(allowedToJoinOrCreateCaravan: true)</c>）。
    /// 无缝世界里地图边界就是接缝，玩家预期是继续走进邻图；但对端地块还没生成时，本体也没有可
    /// 传送的对端，pawn 就会被原版踢进大地图远行队——用户实测的"站在边缘被送到世界图"。
    ///
    /// 本补丁只在"这一格通向的世界地块**还没有任何地图**"时介入：取消这次离场、排队生成对端、
    /// 让 pawn 停在原地（`StopDead` + `StopAll`）。对端已经有图（含休眠图）时放行原版——
    /// 那是本体自己的跨缝/撤离链，尤其不能拦"经接缝撤离带主动组远行队"这条既定功能。
    /// 任务传送门、运输舱、被俘等其它离场路径本来就不满足本补丁的接缝条件，保持原版。
    ///
    /// 只扣住、**不自动续走**：过缝继续走仍由本体的跨缝行走 / 跨图下令接管。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
    internal static class Patch_SeamExitHold
    {
        /// <summary>接缝传送点与 pawn 位置的最大水平距离（格）：超出视为普通离场，不接管。</summary>
        private const int SpotSearchRadius = 6;

        private static bool Prefix(Pawn __instance, bool allowedToJoinOrCreateCaravan)
        {
            if (!allowedToJoinOrCreateCaravan) return true;
            if (!EndlessWorld.Enabled || RimExodusMod.Settings?.holdPawnAtSeam != true) return true;

            var pawn = __instance;
            var map = pawn?.Map;
            if (map == null || map.Disposed) return true;
            var player = Faction.OfPlayerSilentFail;
            if (player == null || pawn.Faction != player) return true;

            var sourceTile = SeamlessTileRegistry.GetMapWorldTile(map);
            if (!sourceTile.Valid) return true; // 不在无缝网里（口袋图/未接入层）

            var target = SeamTargetTile(map, pawn.Position);
            if (!target.Valid) return true;

            // 对端已经有图（哪怕休眠）：交给正常的跨缝/撤离逻辑，不拦。
            if (Find.WorldObjects.MapParentAt(target)?.Map != null) return true;

            SeamlessTilePreloader.QueuePreload(map, target.tileId);
            try
            {
                pawn.pather?.StopDead();
                pawn.jobs?.StopAll();
            }
            catch
            {
                // 停不下来也不影响"取消离场"这个主目的。
            }
            if (RimExodusLog.Enabled(RimExodusLogModule.CaravanExit))
            {
                Log.Message("[RimExodus] Seam exit held: " + pawn.LabelShort + " wt=" + target.tileId
                    + " (neighbor map not generated yet; queued).");
            }
            return false; // 取消原版离场
        }

        /// <summary>用最近的接缝传送点反查"这个位置通向哪个世界地块"（传送点的 targetWorldTile 就是它）。</summary>
        private static PlanetTile SeamTargetTile(Map map, IntVec3 cell)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail("RimExodus_SeamlessEnterSpot");
            if (def == null || map.listerThings == null) return PlanetTile.Invalid;
            var spots = map.listerThings.ThingsOfDef(def);
            if (spots == null) return PlanetTile.Invalid;

            var bestDistance = int.MaxValue;
            var bestTile = -1;
            for (var i = 0; i < spots.Count; i++)
            {
                var spot = spots[i];
                if (spot == null || !spot.Spawned) continue;
                var comp = spot.TryGetComp<CompSeamlessTileEnterSpot>();
                if (comp == null || comp.targetWorldTile < 0) continue;
                var distance = (spot.Position - cell).LengthHorizontalSquared;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                bestTile = comp.targetWorldTile;
            }
            if (bestTile < 0 || bestDistance > SpotSearchRadius * SpotSearchRadius) return PlanetTile.Invalid;
            return SeamlessTileRegistry.InMapLayer(map, bestTile);
        }
    }
}
