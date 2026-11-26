using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace RimExodus
{
    /// <summary>
    /// 远行队进图（带 <see cref="CaravanEnterMode"/> 的重载）。本 Prefix 镜像原版外层方法：选点按原版的
    /// 逐级条件、调用同一批原版函数，<see cref="CaravanEnterMode"/> 与 <c>extraCellValidator</c> 原样参与；
    /// 只替换两处——
    /// ① "地图边缘"的候选池：由根原语 <see cref="Patches_CellFinder"/> 换成六边形传送圈
    ///    （离散边圈 ∪ 带外圈），本类不自行取点；
    /// ② 末位兜底：原版回落 <c>CellFinder.RandomCell</c>——方形上随机，裁切图约三成面积是 void；
    ///    换成六边形内的可站立格。
    ///
    /// 为何接管整条选点而不是"预检后放行"：原版 Center 的 <c>RCellFinder.TryFindRandomCellNearWith</c>
    /// 是随机抽样（每档半径 30 次），图上存在合法格也可能抽空落进 <c>RandomCell</c>，无法预先断定。
    /// 镜像自 1.6/1.7 的 <c>CaravanEnterMapUtility</c>（两版一致）；升级游戏版本时复核下列选点函数。
    ///
    /// 勿回退为按传送点取点（2026-11 教训，@Gargantua 报告）：旧版 Prefix 不分 Center/Edge，一律取列表里
    /// 第一个可站立的传送点并在旁边生成全员，还丢弃 <c>extraCellValidator</c>。Caravan Adventures 的快速
    /// 建营与原版"定居"/"设立营地"都是 Center 模式（营地搭在图心），人和动物却被送到六边形边缘，落进
    /// 岩壁与 void 之间的口袋就只能挖路出来。
    /// </summary>
    [HarmonyPatch(typeof(CaravanEnterMapUtility), nameof(CaravanEnterMapUtility.Enter),
        new[] { typeof(Caravan), typeof(Map), typeof(CaravanEnterMode), typeof(CaravanDropInventoryMode), typeof(bool), typeof(System.Predicate<IntVec3>) })]
    static class Patch_CaravanEnterMap_Enter
    {
        static bool Prefix(Caravan caravan, Map map, CaravanEnterMode enterMode,
            CaravanDropInventoryMode dropInventoryMode, bool draftColonists,
            Predicate<IntVec3> extraCellValidator)
        {
            // 影子远行队兜底守卫（2026-08-26 实测教训）：影子的成员是图上 spawned pawn，任何把它塞进
            // Enter 的路径（SettlementUtility.AttackNow、mod 交互等）都会对成员二次 Spawn =
            // "already spawned" 红字 + 归属簿记混乱。直接跳过整个 Enter（不做任何事，也勿放行原方法）。
            if (SeamlessShadowCaravan.IsShadow(caravan))
            {
                Log.Warning("[RimExodus] CaravanEnterMap: blocked attempt to enter map with shadow caravan (projection of on-map pawns); skipping.");
                return false;
            }

            // 远行队进图 = 源集合变化（caravan 消耗、pawn 落图）→ 统一追踪底座（2026-08-29 收拢架构）：
            // 下一 GameComponentTick 位置刷新段即时同步影子名单 + 重算休眠距离。同时即时恢复落图全速
            // （2026-08 分级休眠——同跨缝传送的 AfterTransfer 口径）。
            SeamlessTickThrottle.Unthrottle(map, "player caravan entering map");
            SeamlessPawnLocationTracker.NotifyChanged();

            // 非 RimExodus 地图放行原方法；None 模式同样交原版（由它报错并按 Edge 处理）。
            if (!SeamlessExitSpotFinder.HasRimExodusEnterSpots(map) || enterMode == CaravanEnterMode.None) return true;

            // 旧档改造的边界预览中途（图上有传送点、但六边形资格未就绪，见 SeamlessMapRetrofit）：
            // 根原语的门没开，原版边缘链会退回方形边——落点在将来的 void 区，之后裁剪会被挡。
            // 此时边缘模式沿用改动前的传送点落点。
            if (enterMode != CaravanEnterMode.Center && !SeamlessTileRegistry.GetMapWorldTile(map).Valid)
            {
                var spotCell = FindEnterSpot(map);
                if (!spotCell.IsValid)
                {
                    Log.Warning($"[RimExodus] CaravanEnterMap: no enter spot found on map {map.uniqueID}, fallback to vanilla.");
                    return true;
                }
                EnterNear(caravan, map, spotCell, dropInventoryMode, draftColonists);
                return false;
            }

            var enterCell = enterMode == CaravanEnterMode.Center
                ? FindCenterCell(map, extraCellValidator)
                : FindNearEdgeCell(map, extraCellValidator);
            EnterNear(caravan, map, enterCell, dropInventoryMode, draftColonists);
            RimExodusLog.Message(RimExodusLogModule.Transfer,
                $"Caravan entered map {map.uniqueID}(wt={SeamlessTileRegistry.GetMapWorldTile(map)}) in {enterMode} mode at {enterCell}.");
            return false; // 跳过原方法
        }

        /// <summary>原版外层方法的落点段：出生点 = enterCell 附近的随机可站立格。</summary>
        private static void EnterNear(Caravan caravan, Map map, IntVec3 enterCell,
            CaravanDropInventoryMode dropInventoryMode, bool draftColonists)
            => CaravanEnterMapUtility.Enter(caravan, map, p => CellFinder.RandomSpawnCellForPawnNear(enterCell, map),
                dropInventoryMode, draftColonists);

        /// <summary>
        /// 镜像原版 <c>FindNearEdgeCell</c>：三级放宽的边缘选点，命中后在边缘格 5 格内的可达格落点。
        /// 候选池来自根原语 <see cref="Patch_CellFinder_TryFindRandomEdgeCellWith"/>（六边形传送圈）。
        /// 仅末位兜底不同（<see cref="FindStandableCellNearEdge"/>）。
        /// </summary>
        private static IntVec3 FindNearEdgeCell(Map map, Predicate<IntVec3> extraCellValidator)
        {
            Predicate<IntVec3> baseValidator = x => x.Standable(map);
            Faction hostFaction = map.ParentFaction;
            if (CellFinder.TryFindRandomEdgeCellWith(x => baseValidator(x) && (extraCellValidator == null || extraCellValidator(x))
                    && ((hostFaction != null && map.reachability.CanReachFactionBase(x, hostFaction))
                        || (hostFaction == null && map.reachability.CanReachBiggestMapEdgeDistrict(x))),
                map, CellFinder.EdgeRoadChance_Neutral, out var result))
            {
                return CellFinder.RandomClosewalkCellNear(result, map, 5);
            }
            if (extraCellValidator != null && CellFinder.TryFindRandomEdgeCellWith(x => baseValidator(x) && extraCellValidator(x),
                    map, CellFinder.EdgeRoadChance_Neutral, out result))
            {
                return CellFinder.RandomClosewalkCellNear(result, map, 5);
            }
            if (CellFinder.TryFindRandomEdgeCellWith(baseValidator, map, CellFinder.EdgeRoadChance_Neutral, out result))
            {
                return CellFinder.RandomClosewalkCellNear(result, map, 5);
            }
            Log.Warning($"[RimExodus] CaravanEnterMap: no standable cell on the hexagon boundary of map {map.uniqueID}" +
                        $"(wt={SeamlessTileRegistry.GetMapWorldTile(map)}); placing the caravan inside the hexagon near the boundary instead.");
            return FindStandableCellNearEdge(map);
        }

        /// <summary>
        /// 镜像原版 <c>FindCenterCell</c>：图心附近"可站立且能到达地图边缘"的格，先带 extra 再放宽。
        /// "能到达地图边缘"经 <see cref="Patch_Reachability_CanReachMapEdge"/> 解析为六边形。
        /// 仅末位兜底不同（<see cref="FindStandableCellNearCenter"/>）。
        /// </summary>
        private static IntVec3 FindCenterCell(Map map, Predicate<IntVec3> extraCellValidator)
        {
            TraverseParms traverseParms = TraverseParms.For(TraverseMode.NoPassClosedDoors).WithFenceblocked(forceFenceblocked: true);
            Predicate<IntVec3> baseValidator = x => x.Standable(map) && map.reachability.CanReachMapEdge(x, traverseParms);
            if (extraCellValidator != null && RCellFinder.TryFindRandomCellNearTheCenterOfTheMapWith(x => baseValidator(x) && extraCellValidator(x), map, out var result))
            {
                return result;
            }
            if (RCellFinder.TryFindRandomCellNearTheCenterOfTheMapWith(baseValidator, map, out result))
            {
                return result;
            }
            Log.Warning($"[RimExodus] CaravanEnterMap: no standable cell near the center that reaches the hexagon boundary on map {map.uniqueID}" +
                        $"(wt={SeamlessTileRegistry.GetMapWorldTile(map)}); placing the caravan near the center without the reachability requirement.");
            return FindStandableCellNearCenter(map);
        }

        /// <summary>
        /// 边缘模式的末位兜底：接缝带全三圈里最贴近边界的可站立格；整圈都不可站立（被岩/水封死）再放宽到全图。
        /// </summary>
        private static IntVec3 FindStandableCellNearEdge(Map map)
        {
            var worldTile = SeamlessTileRegistry.GetMapWorldTile(map);
            if (worldTile.Valid)
            {
                _standableScratch.Clear();
                foreach (var cell in SeamlessPolygonGeometry.BuildSeamBand(worldTile, map.Size.x).Band)
                {
                    if (cell.Standable(map)) _standableScratch.Add(cell);
                }
                if (_standableScratch.Count > 0) return _standableScratch[Rand.Range(0, _standableScratch.Count)];
            }
            return FindStandableCell(map);
        }

        /// <summary>中心模式的末位兜底：图心附近的可站立格；抽不到再放宽到全图。</summary>
        private static IntVec3 FindStandableCellNearCenter(Map map)
            => RCellFinder.TryFindRandomCellNearWith(map.Center, c => c.Standable(map), map, out var cell)
                ? cell : FindStandableCell(map);

        /// <summary>全图任意可站立格（先随机后穷举）。整图没有可站立格时沿用原版的随机格——已无更好的落点。</summary>
        private static IntVec3 FindStandableCell(Map map)
            => CellFinder.TryFindRandomCell(map, c => c.Standable(map), out var cell) ? cell : CellFinder.RandomCell(map);

        private static readonly List<IntVec3> _standableScratch = new();

        /// <summary>
        /// 找一个可站立的传送点作为远行队出生点（仅用于六边形资格未就绪的旧档改造预览中途，见 Prefix）。
        /// </summary>
        private static IntVec3 FindEnterSpot(Map targetMap)
        {
            var enterSpotDef = DefDatabase<ThingDef>.GetNamedSilentFail("RimExodus_SeamlessEnterSpot");
            if (enterSpotDef == null) return IntVec3.Invalid;

            foreach (var spot in targetMap.listerThings.ThingsOfDef(enterSpotDef))
            {
                if (spot.Position.Standable(targetMap)) return spot.Position;
            }
            return IntVec3.Invalid;
        }
    }

    /// <summary>
    /// 远行队组队完成离图（2026-08）：原版在远行队成立时调 parent 的 Notify_CaravanFormed——
    /// 源图可能就此失去全部玩家 pawn，经统一追踪底座（2026-08-29 收拢架构）触发下一 GameComponentTick
    /// 位置刷新段（不在回调里直接睡/删图/拆影子，时序约束见 SeamlessPawnLocationTracker 注释）。
    /// </summary>
    [HarmonyPatch(typeof(MapParent), nameof(MapParent.Notify_CaravanFormed))]
    static class Patch_MapParent_NotifyCaravanFormed
    {
        static void Postfix()
        {
            SeamlessPawnLocationTracker.NotifyChanged();
        }
    }
}
