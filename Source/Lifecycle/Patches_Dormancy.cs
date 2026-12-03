using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 地图软休眠的运行时拦截（用户定夺 2026-08，与 <see cref="Patches_IncrementalMapGen"/> 同款模式）。
    ///
    /// - Map.MapPreTick / MapPostTick / MapUpdate：休眠图早退（三方法均 public 非虚，原版
    ///   TickManager.DoSingleTick / Game.UpdatePlay 直接遍历 Find.Maps 调用，无其他拦截点）。
    ///   MapPostTick 内含 MapComponentUtility.MapComponentTick、MapUpdate 内含 MapComponentUpdate，
    ///   跳过即停组件模拟/更新；MapUpdate 的渲染部分本就只对 CurrentMap 生效（Map.cs 门控）。
    /// - Game.CurrentMap setter：一切"进入地图"路径（世界地图"查看地图"gizmo、殖民者栏组框点击、
    ///   CameraJumper、跨图选中）都汇聚于此 setter——目标为休眠图则先同步唤醒再放行，
    ///   单点覆盖全部唤醒入口（"唤醒就是下次进入休眠地图时"，用户定夺）。
    /// - Storyteller.AllIncidentTargets：剔除休眠图，防 storyteller 把袭击/事件打到冻结图上
    ///   （pawn 同步 spawn 后不 tick 站着不动，直到玩家回来——语义不可接受）；2026-08 补：同时
    ///   剔除"无玩家阵营 pawn 在场的非玩家家活跃图"（滚动模型下常驻的中立据点图/废墟图会被
    ///   Map_PlayerHome 标签误收为事件目标——原版假设此类图不存在）。
    ///   注意返回的是原版静态缓存列表，调用方即用即弃，Postfix 原地 RemoveAll 安全。
    /// </summary>
    public static class Patches_Dormancy
    {
        [HarmonyPatch(typeof(TimedDetectionRaids), nameof(TimedDetectionRaids.CompTickInterval))]
        static class Patch_TimedDetectionRaids_Dormancy
        {
            static bool Prefix(TimedDetectionRaids __instance)
            {
                var map = (__instance.parent as MapParent)?.Map;
                // Pause before either countdown changes. No-map cleanup and other world components stay native.
                return !SeamlessDormancyManager.IsDormant(map)
                    || !SeamlessTileRegistry.GetMapWorldTile(map).Valid;
            }
        }

        [HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
        static class Patch_Map_MapPreTick_Dormancy
        {
            static bool Prefix(Map __instance)
            {
                SeamlessTickProfiler.BeginPre(__instance);
                // 休眠 → 跳过；降频 → 与 thing tick 同相位放行（Pre/Post/ThingTick 必须同拍，
                // 防 haulables/powerNet 与 thing 状态错位，见 SeamlessTickThrottle 类注释）。
                return !SeamlessDormancyManager.IsDormant(__instance)
                    && SeamlessTickThrottle.MapSimulatesThisTick(__instance);
            }

            static void Postfix(Map __instance)
            {
                SeamlessTickProfiler.EndPre(__instance);
            }
        }

        [HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
        static class Patch_Map_MapPostTick_Dormancy
        {
            static bool Prefix(Map __instance)
            {
                SeamlessTickProfiler.BeginPost(__instance);
                return !SeamlessDormancyManager.IsDormant(__instance)
                    && SeamlessTickThrottle.MapSimulatesThisTick(__instance);
            }

            static void Postfix(Map __instance)
            {
                SeamlessTickProfiler.EndPost(__instance);
            }
        }

        [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
        static class Patch_Map_MapUpdate_Dormancy
        {
            static bool Prefix(Map __instance)
            {
                SeamlessTickProfiler.BeginUpdate(__instance);
                // 休眠 → 跳过每帧更新（含组件 Update）。降频图**照常 Update**：仍作为邻图可见/
                // 可渲染，动画插值冻结属预期（MapSimulatesThisTick 是 tick 相位、不适用于每帧调用，
                // 勿并入——按 tick 取模门控每帧方法会造成渲染抖动）。
                return !SeamlessDormancyManager.IsDormant(__instance);
            }

            static void Postfix(Map __instance)
            {
                SeamlessTickProfiler.EndUpdate(__instance);
            }
        }

        /// <summary>
        /// （已删）全局 tick 总耗时曾尝试 patch <c>TickManager.DoSingleTick</c>——该方法
        /// BurstCompile，离线验证器 ECall 伪迹且 Stance_Warmup 有"伪迹但游戏内真炸"前科，
        /// 撤回。现用 governor GameComponentTick 心跳测每 tick 墙钟（SeamlessTickProfiler.
        /// OnGameComponentTick），零 patch 风险。
        /// </summary>

        [HarmonyPatch(typeof(Game), nameof(Game.CurrentMap), MethodType.Setter)]
        static class Patch_Game_CurrentMap_Setter
        {
            static void Prefix(Map value)
            {
                // 进入休眠图 = 玩家的显式唤醒意图：先同步 Wake（轻量，无生成）再切图。
                if (value != null && SeamlessDormancyManager.IsDormant(value))
                {
                    SeamlessDormancyManager.Wake(value, "entering map (CurrentMap switch)");
                }
                // 进入降频图同理（2026-08 分级休眠）：玩家正看着的图冻结会卡 UI，保活圈含 CurrentMap。
                if (value != null && !SeamlessDormancyManager.IsDormant(value))
                {
                    SeamlessTickThrottle.Unthrottle(value, "entering map (CurrentMap switch)");
                }
                // 新当前图的一圈邻图必须可画：休眠的直接邻图在这里补唤醒（手动休眠的尊重不动）。
                // 只唤醒一次，改档与距离策略仍归 governor（下一轮会把它们按可见邻图降到降频档）。
                if (value != null && !value.Disposed)
                {
                    SeamlessWorldCoverage.WakeVisibleRing(value, "neighbor of current map (CurrentMap switch)");
                }
            }
        }

        [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.AllIncidentTargets), MethodType.Getter)]
        static class Patch_Storyteller_AllIncidentTargets
        {
            static void Postfix(List<IIncidentTarget> __result)
            {
                // 剔除：①休眠图（既定——防袭击打到冻结图）；②无玩家阵营 pawn 在场的**非玩家家**
                // 活跃图（2026-08 Settlement 接入补）。原版假设"没有玩家的图不存在"（人走即删），滚动
                // 模型让这类图常驻活跃圈：中立据点图（IsDefeated 误真被打 Map_PlayerHome 标签——已有
                // IsDefeated patch 修正标签，此处兜底）与废墟图（DestroyedSettlement 无条件 yield
                // Map_PlayerHome——原版给拾荒玩家设计）都会成为 RaidEnemy/疾病等"玩家家"事件的合法
                // 目标。玩家家图（含临时无人的家）保留 = 原版"空家可被袭击"语义。
                // ③影子远行队（2026-08 v2 常驻模型）——据点图玩家 pawn 的世界投影，袭击打到它
                // 无意义（成员真身在图上，图本身已是合法目标）。
                __result.RemoveAll(t => (t is Map m && (SeamlessDormancyManager.IsDormant(m)
                    || (!m.IsPlayerHome && m.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count == 0)))
                    || (t is Caravan c && SeamlessShadowCaravan.IsShadow(c)));
            }
        }

        /// <summary>
        /// 顶部殖民者栏的地图分组框 = 休眠图的"地图访问入口"（用户定夺 2026-08：休眠图不得显示）。
        /// 原版 CheckRecacheEntries 遍历 Find.Maps **每图一组**——即使组内无殖民者 pawn 也会
        /// Add(new Entry(null, map, group)) 画空分组框，点击框切图（HandleGroupFrameClicks →
        /// CurrentMap setter，会被唤醒 patch 接管）。此处 Postfix 从 cachedEntries 移除休眠图
        /// 的全部 entry（含殖民者尸体 entry——休眠图不可访问，点也点不进去），并把 group 重编为
        /// 连续编号。重编必须用构造器重建 entry：Entry 的 reorderAction/extraDraggedItemOnGUI
        /// 闭包捕获构造时的 group，直改字段会使拖动跨组排序写错组。
        /// Sleep/Wake 收尾调 MarkColonistsDirty 触发重算，状态切换立即生效。
        /// </summary>
        [HarmonyPatch(typeof(ColonistBar), "CheckRecacheEntries")]
        static class Patch_ColonistBar_CheckRecacheEntries
        {
            private static readonly FieldInfo CachedEntriesField = AccessTools.Field(typeof(ColonistBar), "cachedEntries");
            private static readonly FieldInfo CachedDrawLocsField = AccessTools.Field(typeof(ColonistBar), "cachedDrawLocs");
            private static readonly FieldInfo CachedReorderableGroupsField = AccessTools.Field(typeof(ColonistBar), "cachedReorderableGroups");
            private static readonly FieldInfo CachedScaleField = AccessTools.Field(typeof(ColonistBar), "cachedScale");
            private static readonly FieldInfo DrawLocsFinderField = AccessTools.Field(typeof(ColonistBar), "drawLocsFinder");

            static void Prefix(bool ___entriesDirty, out bool __state)
            {
                // 只处理入口 entriesDirty=true 的外层调用。原版 CheckRecacheEntries 一进门便清脏，
                // 末尾 CalculateDrawLocs 又读取 Entries，导致嵌套调用本方法；内层虽直接返回，
                // Harmony Postfix 仍会执行。若在内层过滤 cachedEntries，外层手里的组数 num
                // 仍是过滤前的值，随后按过多的空组计算缩放，头像会缩小并挤向左侧。
                // 如果和其他生成大量地图的mod共同使用尤其明显。务必在 Prefix 抓取清脏前的状态，
                // 让内层 Postfix 跳过，等外层完成原版布局后再过滤并重建三项派生缓存。
                __state = ___entriesDirty;
            }

            static void Postfix(ColonistBar __instance, bool __state)
            {
                if (!__state) return;
                if (!(CachedEntriesField?.GetValue(__instance) is List<ColonistBar.Entry> entries)) return;
                if (!TryGetDerivedCaches(__instance, out var groups, out var drawLocs, out var finder)) return;

                // 休眠图过滤（既定设计，常开）+ 空组过滤（hideEmptyColonistBarGroups 开关，默认关 =
                // 原生行为，2026-08 增）：非玩家家且无玩家 pawn 的图整组隐藏。玩家家含空家保留
                // = 原版"空家仍显示可切图"语义。空组口径与 AllIncidentTargets 过滤②一致。
                // 空组过滤有两个来源：
                // ① PlaySettings 小开关（本体 2026-08，默认关）：保留"家园 + 当前地图"（原版语义）。
                // ② 无边世界页的 hideEmptyMapGroups（默认开）：只保留家园。当前正在看的空图也隐藏——
                //    Borderless 的口径是"没有人、不是家园就永远不显示"，点进空邻图时不该冒出一个空框。
                var hideEmptyUpstream = HideEmptyColonistBarGroups.Enabled;
                var hideEmptyEndless = EndlessWorld.Enabled
                    && (RimExodusMod.Settings?.hideEmptyMapGroups ?? true);
                var currentMap = Find.CurrentMap;
                var removed = entries.RemoveAll(e => e.map != null
                    && (SeamlessDormancyManager.IsDormant(e.map)
                        || (hideEmptyUpstream && !e.map.IsPlayerHome && e.map != currentMap
                            && e.map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count == 0)
                        || (hideEmptyEndless && !e.map.IsPlayerHome
                            && e.map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count == 0)));
                if (removed <= 0) return;

                var lastOriginal = int.MinValue;
                var newGroup = -1;
                for (var i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (e.group != lastOriginal)
                    {
                        lastOriginal = e.group;
                        newGroup++;
                    }
                    entries[i] = new ColonistBar.Entry(e.pawn, e.map, newGroup);
                }

                RebuildDerivedCaches(__instance, entries, newGroup + 1, groups, drawLocs, finder);
            }

            private static bool TryGetDerivedCaches(ColonistBar instance, out List<int> groups,
                out List<Vector2> drawLocs, out ColonistBarDrawLocsFinder finder)
            {
                groups = CachedReorderableGroupsField?.GetValue(instance) as List<int>;
                drawLocs = CachedDrawLocsField?.GetValue(instance) as List<Vector2>;
                finder = DrawLocsFinderField?.GetValue(instance) as ColonistBarDrawLocsFinder;
                if (groups != null && drawLocs != null && finder != null && CachedScaleField != null) return true;

                Log.ErrorOnce("[RimExodus] ColonistBar cache fields could not be resolved; map-group filtering was skipped.",
                    0x4D28E91);
                return false;
            }

            /// <summary>
            /// CheckRecacheEntries 原版体已用过滤前 entries 算完三个派生缓存。
            /// 绘制层用同一索引访问它们，因此 entry 列表缩短后必须整体重建。
            /// 所有私有字段反射都缓存在类级别，避免每次 UI recache 重复查找。
            /// </summary>
            private static void RebuildDerivedCaches(ColonistBar instance, List<ColonistBar.Entry> entries,
                int groupCount, List<int> groups, List<Vector2> drawLocs, ColonistBarDrawLocsFinder finder)
            {
                groups.Clear();
                for (var i = 0; i < entries.Count; i++) groups.Add(-1);

                finder.CalculateDrawLocs(drawLocs, out var scale, groupCount);
                CachedScaleField.SetValue(instance, scale);
            }
        }
    }
}
