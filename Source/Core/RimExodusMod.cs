using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// RimExodus 主入口。
    /// 继承 Mod 以承载 <see cref="RimExodusSettings"/>（游戏内 Mod 设置菜单），
    /// 并在构造时应用所有 Harmony patch。
    /// </summary>
    /// <remarks>
    /// 不再使用 [StaticConstructorOnStartup]：Mod 子类的构造器由 ModHandler 在加载阶段调用，
    /// 时序早于 StaticConstructorOnStartup 与 Def 加载；此处只做设置与补丁注册，Def 消费延后。
    /// </remarks>
    public class RimExodusMod : Mod
    {
        /// <summary>全局 RimExodus 设置实例（由 GetSettings 提供，自动持久化）。</summary>
        public static RimExodusSettings Settings { get; private set; }

        /// <summary>
        /// 全局 Harmony 实例（同一 owner id "RimExodus.SeamlessWorld"）。延迟注册的兼容层
        /// （GL 河流 patch 经 SeamlessLandformsCompat.EnsureRegisteredForGeneration 生成入口兜底）
        /// 复用它挂 patch——各建新实例会分裂 owner 统计且无必要。
        /// </summary>
        internal static HarmonyLib.Harmony HarmonyInstance { get; private set; }

        public RimExodusMod(ModContentPack content) : base(content)
        {
            Log.Message("[RimExodus] ctor begin.");
            Settings = GetSettings<RimExodusSettings>();
            try
            {
                SeamlessFramework.Initialize(Settings.frameworkBackendEnabled);
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus] SeamlessFramework.Initialize failed (continuing): " + error);
            }

            // 原版 Ocean 是不可进入的背景 biome，缺少地图地形/天气与陆地生成语义。按启动时设置
            // 锁存内置补全；设置中途切换只写下次启动值，避免同一会话半生效。
            try
            {
                SeamlessOceanMapSupport.Initialize(Settings.oceanMapSupportEnabled);
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus] SeamlessOceanMapSupport.Initialize failed (continuing): " + error);
            }

            // 武器射程映射曲线（2026-09，默认关）：延迟到长事件收尾快照全部远程 verb 的原始射程
            // 并按设置应用——此时全部 mod Def（含 CE 经 XML PatchOperation 换装的 VerbPropertiesCE，
            // 继承同一 range 字段）已稳定，早于任何玩家地图生成；CE 的运行时注入不改 range，
            // 先后无冲突。与 Ocean 不同处：快照支持开关/改值即时生效与还原，无需重启。
            LongEventHandler.ExecuteWhenFinished(SeamlessRangeCurve.Initialize);
            LongEventHandler.ExecuteWhenFinished(WarnIfLegacyBorderlessLoaded);

            var harmony = new Harmony("RimExodus.SeamlessWorld");
            HarmonyInstance = harmony;
            // 不要用 `harmony.PatchAll()`：它在某个类绑定失败（歧义重载/目标缺失）时会抛异常或把
            // 后面的类整段跳过，而且构造器就此中断——后面所有兼容补丁、手动绑定、
            // `RimExodusMod instantiated.` 全部不会执行。日志表现是"模组明明在跑（MapComponent 是
            // 反射自动注册的），却一条 [RimExodus] 日志都没有"。
            // 2026-12-04 用户完整 132-mod 配置实测就是这样：接缝补丁从未绑定。
            try
            {
                PatchAllResilient(harmony);
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus] patch registration failed (continuing): " + error);
            }
            LongEventHandler.ExecuteWhenFinished(SeamlessGravTideCompat.Register);
#if RIMWORLD_1_7
            LongEventHandler.ExecuteWhenFinished(SeamlessEndlessHorizonCompat.Register);
#endif
            SeamlessWaylithMapRenderCompat.Register(harmony);

            // Achtung 的自定义站位把复合视图参考系格直接配给 CurrentMap 网格；邻图地面若与宿主
            // void 重叠，会在队形移动前被误分流到 Alien 等 Mod 的非 Goto 菜单。软反射把 MouseDown
            // 的 Standable/Walkable/Fogged 统一接到 REF MapCellSpace，先解析真实 MapCellAddress 再查询。
            SeamlessAchtungCompat.Register(harmony);

            // GL 白名单注册（2026-08）：无派系的 RimExodus_SeamlessTileMap parent 会被 GL 的
            // CheckWorldObject 当外来 site 过滤掉该 tile 全部 landform（营地图生成时缺失且被
            // CommitDirectly 毒化永久失效；地块图存在期间 MapPreview 预览丢 GL）。必须在任何
            // GL 判定/预览线程之前注册。本构造器是首次尝试；GL 1.7.13 起主程序集经 LunarLoader
            // 懒加载入域，此时可能尚未完成——最终兜底在生成入口
            // （SeamlessLandformsCompat.EnsureRegisteredForGeneration，经 EnsureNeighborSnapshots
            // 漏斗，原生/分帧两路径全覆盖）。成功标志（日志）= "GL compat: registered
            // RimExodus_SeamlessTileMap in IgnoredWorldObjects (verified...)"。
            SeamlessLandformsCompat.RegisterIgnoredWorldObject();

            // PerspectiveShift 兼容（2026-08）：PS 的 WASD 自由移动绕过 job/pather，挂
            // Avatar.ProcessMovement Postfix 把"边界带预加载 + 踩传送点跨缝传送"补回 avatar。
            // 软检测未装短路；手动绑定全程 try/catch（签名变更降级 Warning，绝不杀死 mod）。
            SeamlessPerspectiveShiftCompat.Register(harmony);

            // Vehicle Framework 兼容（2026-08）：VF 载具的移动被 vehiclePather 整体接管，
            // 挂在 Pawn_PathFollower 上的传送/跨图桥接触发器对载具失明——补绑 VF 侧四个 patch
            // （逐格传送 / StartPath 桥接 / 右键 GoHere 桥接 / 可达性灰显放行）。
            // 软检测未装短路；手动绑定全程 try/catch（签名变更降级 Warning，绝不杀死 mod）。
            SeamlessVehiclesCompat.Register(harmony);
            SeamlessVMFTargetingCompat.Register(harmony);
            SeamlessVMFDisembarkDiagnostics.Register(harmony);
            SeamlessVMFTransitCompat.Register();

            // GL 河流接缝适配（2026-09 v9）：GL 的河流地貌替换原版河流 mutator 后，原版河四 patch
            // 全部失效（河在接缝处各 tile 种子随机错位 + 河水污染 void 侧基础快照）。补绑三个 GL 侧
            // patch（GetOrCreateTileLinkData 穿越点对齐 + GeneratePostTerrain void 还原/河格登记 +
            // PathTracer.Trace Prefix/Postfix Path 树钉位与偏差诊断——河路本体层，水/岸/biome/海拔
            // 全层自动一致）。软检测未装短路；手动绑定全程 try/catch；成功标志 =
            // "GL river compat: bound" 三行。此调用是首次尝试（GL 经 LunarLoader 懒加载，ctor 时点
            // 可能未入域）；生成入口由 EnsureRegisteredForGeneration 幂等兜底重试（内部防双挂）。
            SeamlessGLRiverCompat.Register(harmony);

            // VEF ObjectSpawns 位置过滤（2026-09）：VEF 的地图物体刷出（VVE 载具残骸等）逐格判据
            // 不知道六边形裁切，系统性落进方形边缘 void（不可达不可修）。Postfix 挂其格级
            // CanSpawnAt，把 void ∪ 接缝带判为不可刷。软检测未装短路；手动绑定全程 try/catch；
            // 成功标志 = "VEF compat: bound ObjectSpawns cell filter"（增量分帧路径的覆盖由
            // GenerateMapPostfixReplay 复放机制提供，见 IncrementalMapGenerator.FinishGeneration）。
            SeamlessVEFCompat.Register(harmony);

            // DMS / FFF 站点结构选点：散布建筑、卫星与主建筑完整足迹均须
            // 避开 void 和接缝带。两者未装时零行为；绑定失败只降级并告警。
            SeamlessDMSCompat.Register(harmony);

            // Combat Extended replaces both the firing verb and projectile implementation.  Its adapter is
            // entirely reflection-bound so CE remains optional; individual signature drift only disables the
            // affected CE hook and is reported without aborting RimExodus startup.
            SeamlessCombatExtendedCompat.Register(harmony);

            // Melee Animation 兼容：影子远行队成员 ParentHolder 是影子 Caravan，被其
            // IsPawnValid 判无效导致动画启动即销毁；放行"持有者为影子且宿主图 == 动画图"。
            // 成功标志 = "Melee Animation compat: bound IsPawnValid shadow-caravan allowance"。
            SeamlessMeleeAnimationCompat.Register(harmony);
            SeamlessSurveillanceCompat.Register(harmony);

            // Colony Groups replaces the visible bar with its own cache; filter that cache as well.
            SeamlessColonyGroupsCompat.Register(harmony);

            // Giddy-Up 2 compatibility: mounted riders and animals are separate spawned pawns. Move active
            // pairs through the normal state-preserving transfer path, include mounts in direct caravan
            // departures, and ask Giddy-Up to rebuild its relationship/job after seamless arrival.
            SeamlessGiddyUpCompat.Register();

            RegisterManualPatches(harmony);
            // Run after all immediate and queued CE bindings; GL's later generation retry logs itself.
            LongEventHandler.ExecuteWhenFinished(() => ReportBindings(harmony));
            Log.Message("[RimExodus] RimExodusMod instantiated.");
        }

        /// <summary>
        /// 逐类绑定 <c>[HarmonyPatch]</c> 类，单个类失败只记 Warning，不影响其余类与构造器后续步骤。
        /// 成功/失败的数量与失败类名会打一行日志，便于实机核对"补丁到底有没有挂上"。
        /// </summary>
        private static void PatchAllResilient(Harmony harmony)
        {
            var bound = 0;
            var failed = new List<string>();
            Type[] types;
            try
            {
                types = typeof(RimExodusMod).Assembly.GetTypes();
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus] could not enumerate patch classes: " + error);
                return;
            }

            foreach (var type in types)
            {
                try
                {
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) continue;
                    harmony.CreateClassProcessor(type).Patch();
                    bound++;
                }
                catch (Exception error)
                {
                    failed.Add(type.Name + " (" + error.GetType().Name + ": " + error.Message + ")");
                }
            }

            Log.Warning("[RimExodus] harmony patches: " + bound + " classes bound, " + failed.Count + " failed"
                        + (failed.Count > 0 ? "; first failures: " + string.Join(" | ", failed.GetRange(0, Math.Min(5, failed.Count))) : string.Empty));
        }

        internal static void RegisterManualPatches(Harmony harmony)
        {
            SeamlessPatchBinding.TryBind(harmony, "CellFinder.TryFindRandomEdgeCellWith/4",
                () => AccessTools.Method(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
                    new[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(float), typeof(IntVec3).MakeByRefType() }),
                typeof(Patch_CellFinder_TryFindRandomEdgeCellWith), "Prefix");
            SeamlessPatchBinding.TryBind(harmony, "CellFinder.TryFindRandomEdgeCellWith/5",
                () => AccessTools.Method(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
                    new[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(Rot4), typeof(float), typeof(IntVec3).MakeByRefType() }),
                typeof(Patch_CellFinder_TryFindRandomEdgeCellWithRot4), "Prefix");
            SeamlessPatchBinding.TryBind(harmony, "GenStep_Roads.FindRoadExitCell",
                () => AccessTools.Method(typeof(GenStep_Roads), "FindRoadExitCell",
                    new[] { typeof(Map), typeof(float), typeof(IntVec3), typeof(RoadPathingDef).MakeByRefType() }),
                typeof(Patch_GenStep_Roads_FindRoadExitCell), "Prefix");
            SeamlessPatchBinding.TryBind(harmony, "GenStep_Roads.ApplyDistanceField",
                () => AccessTools.Method(typeof(GenStep_Roads), "ApplyDistanceField", new[] {
                    AccessTools.Inner(typeof(GenStep_Roads), "DistanceElement").MakeArrayType(2),
                    typeof(Map), typeof(TerrainDef), typeof(RoadDef), typeof(RoadPathingDef) }),
                typeof(Patch_GenStep_Roads_ApplyDistanceField), "Postfix", postfix: true);
            SeamlessPatchBinding.TryBind(harmony, "GenStep_Roads.RefinePath",
                () => AccessTools.Method(typeof(GenStep_Roads), "RefinePath", new[] { typeof(List<IntVec3>), typeof(Map) }),
                typeof(Patch_GenStep_Roads_RefinePath), "Postfix", postfix: true);
            // void 暗影 quad 熄灭：dontRender 地形原版会提交 MatBases.ShadowMask 暗影，压在接缝空洞上就是黑带。
            SeamlessPatchBinding.TryBind(harmony, "SectionLayer_Terrain.Regenerate (hide void shadow)",
                () => AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate)),
                typeof(Patch_SectionLayerTerrain_HideHoleShadow), "Postfix", postfix: true);
            // 接缝 void 垫底（2026-12-03 修复接缝黑带）。必须手动绑定：见该类的注释。
            SeamlessPatchBinding.TryBind(harmony, "SectionLayer_Terrain.Regenerate",
                () => AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate)),
                typeof(Patch_SectionLayerTerrain_BakeSeamGap), "Prefix");
            SeamlessPatchBinding.TryBind(harmony, "SectionLayer_Terrain.Regenerate",
                () => AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate)),
                typeof(Patch_SectionLayerTerrain_BakeSeamGap), "Postfix", postfix: true);
            SeamlessPatchBinding.TryBind(harmony, "TileMutatorWorker_River.GetMapEdgeNodes",
                () => AccessTools.Method(typeof(TileMutatorWorker_River), "GetMapEdgeNodes", new[] { typeof(Map), typeof(float) }),
                typeof(Patch_TileMutatorWorker_River_GetMapEdgeNodes), "Prefix");
        }

        /// <summary>
        /// 旧附属包 RimExodusBorderless 的兼容告警（2026-12-03）。Borderless 的能力已全部并入本体；
        /// 两者同时启用会重复打同一批补丁（相机范围/焦点、休眠、帧修复、殖民者栏、Label），
        /// 表现为接缝/地图边缘露虚空、镜头被两只手来回拽。这里只报一条明确日志，不强行禁用。
        /// </summary>
        private static void WarnIfLegacyBorderlessLoaded()
        {
            try
            {
                if (AccessTools.TypeByName("RimExodusBorderless.BorderlessMod") == null) return;
                Log.ErrorOnce("[RimExodus] RimExodusBorderless is still enabled. Its features are now part of "
                    + "RimExodus itself; loading both double-applies the camera/dormancy/frame patches and can "
                    + "show void at seams or map edges. Disable RimExodusBorderless and restart.", 0x52454339);
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus] Legacy companion check failed: " + ex.Message, 0x5245433A);
            }
        }

        private static void ReportBindings(Harmony harmony)
        {
            int count = 0;
            bool verbose = RimExodusLog.Enabled(RimExodusLogModule.Core);
            foreach (var method in harmony.GetPatchedMethods())
            {
                count++;
                if (verbose) Log.Message("[RimExodus]   patched: " + method.DeclaringType?.FullName + "::" + method.Name);
            }
            Log.Message($"[RimExodus] GetPatchedMethods: {count} methods"
                + (verbose ? " (list above)." : " (enable the Core log module for the list)."));
        }
        /// <summary>在 Mod 设置菜单中暴露可调节字段。</summary>
        public override string SettingsCategory()
        {
            return "RimExodus";
        }

        /// <summary>设置窗口当前 tab（2026-08 分割线改 tab，GL 同款 TabDrawer——分割线不够醒目）。</summary>
        private SettingsTab settingsTab = SettingsTab.Generation;

        private enum SettingsTab { Generation, Dormancy, Combat, Borderless, Advanced }

        /// <summary>设置窗口滚动位置（个别 tab 内容超出窗口时兜底，2026-08）。</summary>
        private Vector2 settingsScrollPosition = Vector2.zero;

        /// <summary>
        /// 设置内容实测高度缓存。GUI.BeginScrollView 在 Begin 时即用传入 viewRect 定死滚动范围，
        /// 事后改高度对滚动条无效——用上一帧实测高度喂本帧（1 帧滞后，不可感知；切 tab 时同理）。
        /// </summary>
        private float settingsContentHeight = 400f;

        /// <summary>
        /// 绘制 Mod 设置窗口内容（2026-08 重构：tab 分页（地图生成/滚动休眠/跨图战斗/高级诊断）+ 滚动兜底，
        /// 全部条目经 Keyed 翻译键（1.6/Languages/{English,ChineseSimplified}/Keyed/RimExodus.xml），
        /// 带面向零基础玩家的 tooltip）。
        /// </summary>
        public override void DoSettingsWindowContents(Rect inRect)
        {
            // tab 行画在内容区上沿（TabDrawer 约定：baseRect = 内容区，tab 贴其 yMin 之上占 30px）。
            var tabs = new List<TabRecord>
            {
                new TabRecord("RimExodus_SettingsGroupGeneration".Translate(),
                    () => settingsTab = SettingsTab.Generation, settingsTab == SettingsTab.Generation),
                new TabRecord("RimExodus_SettingsGroupDormancy".Translate(),
                    () => settingsTab = SettingsTab.Dormancy, settingsTab == SettingsTab.Dormancy),
                new TabRecord("RimExodus_SettingsGroupCombat".Translate(),
                    () => settingsTab = SettingsTab.Combat, settingsTab == SettingsTab.Combat),
                new TabRecord("RimExodus_SettingsGroupBorderless".Translate(),
                    () => settingsTab = SettingsTab.Borderless, settingsTab == SettingsTab.Borderless),
                new TabRecord("RimExodus_SettingsGroupAdvanced".Translate(),
                    () => settingsTab = SettingsTab.Advanced, settingsTab == SettingsTab.Advanced),
            };
            // tab 行画进内容区顶部（2026-08-27 修复标题被挡）：TabDrawer 会把 tab 画在传入 rect 的
            // yMin **之上**（占 32px）——原样传 inRect 时 tab 行侵入 Dialog_ModSettings 顶部 40px 的
            // 标题区把"RimExodus"盖住。传下移 32px 的 rect，tab 占内容区顶行，标题让位不删
            // （SettingsCategory 不能返回空：Dialog_Options 用它过滤"有设置的 mod"，空串会让整个
            // 设置入口从列表消失）。
            TabDrawer.DrawTabs(new Rect(inRect.x, inRect.y + 32f, inRect.width, inRect.height - 32f), tabs);
            inRect.yMin += 32f;

            var viewRect = new Rect(0f, 0f, inRect.width - 16f, settingsContentHeight);
            Widgets.BeginScrollView(inRect, ref settingsScrollPosition, viewRect);
            // 设置页只有纵向滚动条；Listing 默认在高度不足时自动换到右侧新列，新增末行后会把
            // “卸载恢复”挪到不可横向滚动的屏外，看起来像按钮消失。强制单列，超高统一纵向滚动。
            var listing = new Listing_Standard { maxOneColumn = true };
            listing.Begin(viewRect);

            var s = Settings;

            switch (settingsTab)
            {
                case SettingsTab.Generation:
                    CheckRow(listing, "RimExodus_SettingsFrameworkLabel", "RimExodus_SettingsFrameworkTip",
                        v => s.frameworkBackendEnabled = v, s.frameworkBackendEnabled);
                    listing.Label("RimExodus_SettingsFrameworkRecommendation".Translate());
                    CheckRow(listing, "RimExodus_SettingsNativeRenderingLabel", "RimExodus_SettingsNativeRenderingTip",
                        v => s.nativeNeighborRendering = v, s.nativeNeighborRendering);
                    // ===== tab：地图生成 =====
                    SliderRow(listing, "RimExodus_SettingsBorderPreloadLabel", "RimExodus_SettingsBorderPreloadTip",
                        s.borderPreloadDistance, 0, 50, v => s.borderPreloadDistance = (int)v);
                    SliderRow(listing, "RimExodus_SettingsBorderNoBuildLabel", "RimExodus_SettingsBorderNoBuildTip",
                        s.borderNoBuildDistance, 0, 10, v => s.borderNoBuildDistance = (int)v);
                    CheckRow(listing, "RimExodus_SettingsIncrementalLabel", "RimExodus_SettingsIncrementalTip",
                        v => s.incrementalGenerationEnabled = v, s.incrementalGenerationEnabled);
                    CheckRow(listing, "RimExodus_SettingsOceanSupportLabel", "RimExodus_SettingsOceanSupportTip",
                        v => s.oceanMapSupportEnabled = v, s.oceanMapSupportEnabled);
                    if (ModsConfig.IsActive("gravtide.mod"))
                        CheckRow(listing, "RimExodus_SettingsGravTideLabel", "RimExodus_SettingsGravTideTip",
                            v => s.gravTideSeamlessEnabled = v, s.gravTideSeamlessEnabled);
                    SliderRow(listing, "RimExodus_SettingsBatchSizeLabel", "RimExodus_SettingsBatchSizeTip",
                        s.generationBatchSize, 16, 512, v => s.generationBatchSize = (int)v);
                    break;

                case SettingsTab.Dormancy:
                    // ===== tab：地图滚动休眠（性能） =====
                    // 总开关 tooltip 明确机制目的与效果（休眠=保留但不模拟 / 删除=彻底删除）+ 建议保持开启；
                    // 两个距离滑条 tooltip 首句注明"需总开关开启才生效"+ 备注默认值；两者取值范围一致（2-8，
                    // 同值滑块位置相同，避免 UX 错位感）。
                    CheckRow(listing, "RimExodus_SettingsDormancyLabel", "RimExodus_SettingsDormancyTip",
                        v => s.dormancyEnabled = v, s.dormancyEnabled);
                    SliderRow(listing, "RimExodus_SettingsSleepLabel", "RimExodus_SettingsSleepTip",
                        s.dormancySleepHops, 2, 8, v => s.dormancySleepHops = (int)v);
                    SliderRow(listing, "RimExodus_SettingsDeleteLabel", "RimExodus_SettingsDeleteTip",
                        s.dormancyDeleteHops, 2, 8, v => s.dormancyDeleteHops = (int)v);
                    // 间隔滑条以秒为单位展示（存储为 ticks）；每轮现读设置，拖动即时生效。
                    SliderRow(listing, "RimExodus_SettingsSweepIntervalLabel", "RimExodus_SettingsSweepIntervalTip",
                        s.dormancySweepIntervalTicks / 60f, 1f, 60f,
                        v => s.dormancySweepIntervalTicks = Mathf.Max((int)(v * 60f), 60), "{0:F0}");
                    CheckRow(listing, "RimExodus_SettingsThreatKeepaliveLabel", "RimExodus_SettingsThreatKeepaliveTip",
                        v => s.threatKeepaliveEnabled = v, s.threatKeepaliveEnabled);
                    // 威胁保活复查（2026-09，与扫描间隔相邻摆放——同族"间隔"设置；机制刻意独立：
                    // 复查平时名单空零成本、有敌人时较高频执行以保证敌人行为正常，与"平时一直
                    // 低频跑"的休眠扫描节奏本质不同，勿合并——2026-09 曾误合并被用户撤销）。
                    if (s.threatKeepaliveEnabled)
                        SliderRow(listing, "RimExodus_SettingsThreatPollLabel", "RimExodus_SettingsThreatPollTip",
                            s.threatKeepalivePollIntervalTicks / 60f, 1f, 30f,
                            v => s.threatKeepalivePollIntervalTicks = Mathf.Max((int)(v * 60f), 60), "{0:F0}");
                    // 分级休眠中间档（2026-08）：百分比/快速区半径每 tick 现读（SeamlessTickThrottle），
                    // 拖动即时生效；百分比变更后快速区在下一轮 Sweep 幂等重入时按新值重建。
                    SliderRow(listing, "RimExodus_SettingsThrottlePercentLabel", "RimExodus_SettingsThrottlePercentTip",
                        s.dormancyThrottlePercent, 0, 100, v => s.dormancyThrottlePercent = (int)v);
                    SliderRow(listing, "RimExodus_SettingsThrottleRadiusLabel", "RimExodus_SettingsThrottleRadiusTip",
                        s.throttleSeamFastRadius, 0, 50, v => s.throttleSeamFastRadius = (int)v);
                    // 前哨保留（2026-09 封存/重放）：数值输入行（不用滑条——阈值/权重跨越数量级，
                    // 且允许负值权重）；弹窗开关。语义唯一出处 = SeamlessMapModificationTracker。
                    listing.Gap(6f);
                    listing.Label("RimExodus_SettingsPreserveHeader".Translate(),
                        -1f, new TipSignal("RimExodus_SettingsPreserveHeaderTip".Translate()));
                    NumericRow(listing, "RimExodus_SettingsPreserveThresholdLabel", "RimExodus_SettingsPreserveThresholdTip",
                        s.dormancyPreserveHomeAreaThreshold, 0, 500,
                        v => s.dormancyPreserveHomeAreaThreshold = v, ref preserveThresholdBuf, "RimExodus_FieldPreserveThreshold");
                    NumericRow(listing, "RimExodus_SettingsPreserveCountLabel", "RimExodus_SettingsPreserveCountTip",
                        s.dormancyPreserveCount, 0, 999,
                        v => s.dormancyPreserveCount = v, ref preserveCountBuf, "RimExodus_FieldPreserveCount");
                    NumericRow(listing, "RimExodus_SettingsPreserveWeightHomeLabel", "RimExodus_SettingsPreserveWeightHomeTip",
                        s.dormancyPreserveWeightHome, -100, 100,
                        v => s.dormancyPreserveWeightHome = v, ref preserveWeightHomeBuf, "RimExodus_FieldPreserveWeightHome");
                    NumericRow(listing, "RimExodus_SettingsPreserveWeightAgeLabel", "RimExodus_SettingsPreserveWeightAgeTip",
                        s.dormancyPreserveWeightAge, -100, 100,
                        v => s.dormancyPreserveWeightAge = v, ref preserveWeightAgeBuf, "RimExodus_FieldPreserveWeightAge");
                    // 极性勿再接反（2026-09-04 首轮回归 bug）：标签语义是"询问"，字段语义是"禁用询问"
                    // ——显示与写入都必须取反；首版直连导致默认显示未勾选、勾选反而关闭询问。
                    CheckRow(listing, "RimExodus_SettingsPreservePromptLabel", "RimExodus_SettingsPreservePromptTip",
                        v => s.dormancyPreservePromptDisabled = !v, !s.dormancyPreservePromptDisabled);
                    break;

                case SettingsTab.Combat:
                    // ===== tab：跨图战斗 =====
                    CheckRow(listing, "RimExodus_SettingsCombatLabel", "RimExodus_SettingsCombatTip",
                        v =>
                        {
                            s.crossMapCombatEnabled = v;
                            if (SeamlessFramework.Enabled) Current.Game?.GetComponent<SeamlessFrameworkState>()?.SynchronizeCombatSetting();
                        }, s.crossMapCombatEnabled);
                    // 袭击外缘生成（2026-09）：步行袭击从外侧（对侧未被看见的）接缝进场。
                    CheckRow(listing, "RimExodus_SettingsRaidOuterSpawnLabel", "RimExodus_SettingsRaidOuterSpawnTip",
                        v => s.raidOuterSpawnEnabled = v, s.raidOuterSpawnEnabled);
                    if (listing.ButtonText("RimExodus_RaidOuterSpawnOpenIncidents".Translate()))
                    {
                        Find.WindowStack.Add(new RaidOuterSpawnIncidentDialog());
                    }
                    // 武器射程映射曲线（2026-09，默认关）：切换即时应用/还原（启动快照支撑）。
                    CheckRow(listing, "RimExodus_SettingsRangeCurveLabel", "RimExodus_SettingsRangeCurveTip",
                        v => { s.weaponRangeCurveEnabled = v; SeamlessRangeCurve.SetEnabled(v); },
                        s.weaponRangeCurveEnabled);
                    if (listing.ButtonText("RimExodus_RangeCurveOpenEditor".Translate()))
                    {
                        Find.WindowStack.Add(new RangeCurveEditorDialog());
                    }
                    break;

                case SettingsTab.Borderless:
                    // ===== tab：无边世界 =====
                    // 本页收拢"视野里永远不露虚空"相关能力（移植自 RimExodus.Borderless，MIT）。
                    // 原则：总开关一键回到原版；关掉时子选项保留原值、整页变灰不生效，重开即恢复。
                    listing.Label("RimExodus_SettingsBorderlessIntro".Translate(),
                        -1f, new TipSignal("RimExodus_SettingsBorderlessIntroTip".Translate()));
                    listing.Gap(6f);
                    // 总开关（2026-12）：门控整页；消费方统一读 EndlessWorld.Enabled。
                    CheckRow(listing, "RimExodus_SettingsEndlessMasterLabel",
                        "RimExodus_SettingsEndlessMasterTip",
                        v => s.endlessWorldEnabled = v, s.endlessWorldEnabled);
                    if (!s.endlessWorldEnabled)
                    {
                        listing.Label("RimExodus_SettingsEndlessMasterOff".Translate());
                        listing.Gap(2f);
                    }
                    // 关掉时：子控件不可点，并整体降透明度（RimWorld 的 checkbox/slider 不会因为
                    // GUI.enabled 自动变灰，必须自己给 GUI.color，否则玩家看不出这些是禁用的）。
                    var disabledTop = listing.CurHeight;
                    var previousEnabled = GUI.enabled;
                    var previousColor = GUI.color;
                    GUI.enabled = s.endlessWorldEnabled;
                    GUI.color = s.endlessWorldEnabled ? Color.white : new Color(1f, 1f, 1f, 0.45f);
                    // 连续摄像头：并集夹取 + 焦点跟随（有 A/B 需要可单独关掉）。
                    CheckRow(listing, "RimExodus_SettingsContinuousCameraLabel",
                        "RimExodus_SettingsContinuousCameraTip",
                        v => s.continuousCamera = v, s.continuousCamera);
                    // 视野覆盖守卫：只在视野四角真的越出已画区域时动手。
                    CheckRow(listing, "RimExodus_SettingsCameraCoverageLabel",
                        "RimExodus_SettingsCameraCoverageTip",
                        v => s.cameraCoverageGuard = v, s.cameraCoverageGuard);
                    // 可见邻图不休眠：把"这一帧正在画的邻图"从休眠档提到降频档。
                    CheckRow(listing, "RimExodus_SettingsVisibleRingLabel",
                        "RimExodus_SettingsVisibleRingTip",
                        v => s.keepVisibleRingAwake = v, s.keepVisibleRingAwake);
                    // 家园一圈保活：唯一 pawn 死后，家园周围那圈遮虚空的地块图不被滚动删除。
                    CheckRow(listing, "RimExodus_SettingsHomeRingLabel",
                        "RimExodus_SettingsHomeRingTip",
                        v => s.keepHomeRingAlive = v, s.keepHomeRingAlive);
                    // 隐藏没有人的地图分组：殖民者栏不再为每张无人图留一个空框。
                    CheckRow(listing, "RimExodus_SettingsHideEmptyMapsLabel",
                        "RimExodus_SettingsHideEmptyMapsTip",
                        v => s.hideEmptyMapGroups = v, s.hideEmptyMapGroups);
                    // 自动铺周边地图：0 = 交回本体按需预加载；调大能覆盖更远的拉远视野。
                    SliderRow(listing, "RimExodus_SettingsAutoRingLabel", "RimExodus_SettingsAutoRingTip",
                        s.autoLoadRing, 0, 5, v => s.autoLoadRing = (int)v, "{0:F0}");
                    // 接缝扣留：对端没生成时，走到接缝不再被原版送进远行队。
                    CheckRow(listing, "RimExodus_SettingsHoldSeamLabel",
                        "RimExodus_SettingsHoldSeamTip",
                        v => s.holdPawnAtSeam = v, s.holdPawnAtSeam);
                    // 跨图近战兜底拦截：修 "started 10 jobs in one tick"。
                    CheckRow(listing, "RimExodus_SettingsMeleeFallbackLabel",
                        "RimExodus_SettingsMeleeFallbackTip",
                        v => s.blockCrossMapMeleeFallback = v, s.blockCrossMapMeleeFallback);
                    // 无缝图特殊树生成守卫：修 "Accessing player start spot" 红字刷屏。
                    CheckRow(listing, "RimExodus_SettingsSpecialTreesLabel",
                        "RimExodus_SettingsSpecialTreesTip",
                        v => s.skipSpecialTreesOnSeamlessMaps = v, s.skipSpecialTreesOnSeamlessMaps);
                    GUI.color = previousColor;
                    GUI.enabled = previousEnabled;
                    // 整页变灰：文字已按 GUI.color 淡化，这里再蒙一层薄暗，让勾选/滑条也统一成"禁用"观感
                    // （RimWorld 的 checkbox 勾选贴图不跟随 GUI.color，只淡化文字仍然显得像可用）。
                    if (!s.endlessWorldEnabled)
                    {
                        Widgets.DrawBoxSolid(new Rect(0f, disabledTop, viewRect.width,
                            listing.CurHeight - disabledTop), new Color(0f, 0f, 0f, 0.35f));
                    }
                    break;

                case SettingsTab.Advanced:
                    // ===== tab：高级 / 诊断 =====
                    if (listing.ButtonText("RimExodus_AnnouncementsOpenHistory".Translate(),
                            "RimExodus_AnnouncementsOpenHistoryTip".Translate()))
                    {
                        Find.WindowStack.Add(new AnnouncementHistoryDialog());
                    }
                    SliderRow(listing, "RimExodus_SettingsNoiseLabel", "RimExodus_SettingsNoiseTip",
                        s.seamOverrideNoiseAmplitude, 0f, 0.5f, v => s.seamOverrideNoiseAmplitude = v, "{0:F2}");
                    // 分模块诊断日志（2026-09，取代单一 verbose 总开关）：总控 + 模块逐项。
                    // 默认全关；开启后对应模块输出详细日志（Warn/Error 与常开心跳不受控）。
                    listing.Gap(6f);
                    listing.Label("RimExodus_SettingsLogModulesLabel".Translate(),
                        -1f, new TipSignal("RimExodus_SettingsLogModulesTip".Translate()));
                    var allLogsOn = s.logGeneration && s.logTransfer && s.logCaravanExit && s.logWeather &&
                                    s.logDormancy && s.logCombat && s.logCombatExtended && s.logCompat && s.logSettlement && s.logCore;
                    var tmpAll = allLogsOn;
                    listing.CheckboxLabeled("RimExodus_SettingsLogAllLabel".Translate(), ref tmpAll,
                        "RimExodus_SettingsLogAllTip".Translate());
                    if (tmpAll != allLogsOn)
                    {
                        s.logGeneration = s.logTransfer = s.logCaravanExit = s.logWeather = s.logDormancy =
                            s.logCombat = s.logCombatExtended = s.logCompat = s.logSettlement = s.logCore = tmpAll;
                    }
                    CheckRow(listing, "RimExodus_SettingsLogGenerationLabel", "RimExodus_SettingsLogGenerationTip",
                        v => s.logGeneration = v, s.logGeneration);
                    CheckRow(listing, "RimExodus_SettingsLogTransferLabel", "RimExodus_SettingsLogTransferTip",
                        v => s.logTransfer = v, s.logTransfer);
                    CheckRow(listing, "RimExodus_SettingsLogCaravanExitLabel", "RimExodus_SettingsLogCaravanExitTip",
                        v => s.logCaravanExit = v, s.logCaravanExit);
                    CheckRow(listing, "RimExodus_SettingsLogWeatherLabel", "RimExodus_SettingsLogWeatherTip",
                        v => s.logWeather = v, s.logWeather);
                    CheckRow(listing, "RimExodus_SettingsLogDormancyLabel", "RimExodus_SettingsLogDormancyTip",
                        v => s.logDormancy = v, s.logDormancy);
                    CheckRow(listing, "RimExodus_SettingsLogCombatLabel", "RimExodus_SettingsLogCombatTip",
                        v => s.logCombat = v, s.logCombat);
                    CheckRow(listing, "RimExodus_SettingsLogCombatExtendedLabel", "RimExodus_SettingsLogCombatExtendedTip",
                        v => s.logCombatExtended = v, s.logCombatExtended);
                    CheckRow(listing, "RimExodus_SettingsLogCompatLabel", "RimExodus_SettingsLogCompatTip",
                        v => s.logCompat = v, s.logCompat);
                    CheckRow(listing, "RimExodus_SettingsLogSettlementLabel", "RimExodus_SettingsLogSettlementTip",
                        v => s.logSettlement = v, s.logSettlement);
                    CheckRow(listing, "RimExodus_SettingsLogCoreLabel", "RimExodus_SettingsLogCoreTip",
                        v => s.logCore = v, s.logCore);
                    CheckRow(listing, "RimExodus_SettingsTickProfileLabel", "RimExodus_SettingsTickProfileTip",
                        v => s.tickProfilingEnabled = v, s.tickProfilingEnabled);
                    // 汇报间隔以游戏秒展示（存储为 ticks，60-3000）；每轮现读，拖动即时生效。
                    SliderRow(listing, "RimExodus_SettingsTickProfileIntervalLabel", "RimExodus_SettingsTickProfileIntervalTip",
                        s.tickProfileIntervalTicks / 60f, 1f, 50f,
                        v => s.tickProfileIntervalTicks = System.Math.Max((int)(v * 60f), 60), "{0:F0}");
                    // 三层快照序列化开关（2026-08 卸载恢复支撑）：关闭只影响"新数据不入档"，
                    // 内存快照总保留、不再弹"删除已有快照"提示（2026-08-31 语义收拢）。
                    SnapshotToggleRow(listing, s);
                    // 精简快照重生成：正式生成前为目标周围所有已加载参考图补缺失基础快照。
                    CheckRow(listing, "RimExodus_SettingsRegenSnapshotLabel", "RimExodus_SettingsRegenSnapshotTip",
                        v => s.regenerateMissingSnapshots = v, s.regenerateMissingSnapshots);
                    // 旧档改造与卸载恢复同属高风险存档工具，同一行并列，避免新增入口把卸载挤走。
                    DrawMapMigrationButtons(listing);
                    break;
            }

            listing.End();
            Widgets.EndScrollView();
            // 实测高度存缓存，下一帧的 BeginScrollView 用它定滚动范围（见字段注释）。
            settingsContentHeight = Mathf.Max(listing.CurHeight, inRect.height);
        }

        /// <summary>带 tooltip 的滑条行：标签行显示当前值（格式化串支持 {0:F2} 等），下一行是滑条。</summary>
        private static void SliderRow(Listing_Standard listing, string labelKey, string tipKey,
            float value, float min, float max, Action<float> set, string valueFormat = "{0}")
        {
            listing.Label(string.Format(labelKey.Translate(), string.Format(valueFormat, value)),
                -1f, new TipSignal(tipKey.Translate()));
            set(listing.Slider(value, min, max));
            listing.Gap(2f);
        }

        /// <summary>带 tooltip 的开关行。</summary>
        private static void CheckRow(Listing_Standard listing, string labelKey, string tipKey,
            Action<bool> set, bool current)
        {
            var tmp = current;
            listing.CheckboxLabeled(labelKey.Translate(), ref tmp, tipKey.Translate());
            if (tmp != current) set(tmp);
        }

        private static void DrawMapMigrationButtons(Listing_Standard listing)
        {
            var row = listing.GetRect(44f);
            const float gap = 8f;
            var width = (row.width - gap) * 0.5f;
            var retrofitRect = new Rect(row.x, row.y, width, row.height);
            var uninstallRect = new Rect(retrofitRect.xMax + gap, row.y, width, row.height);

            if (Widgets.ButtonText(retrofitRect, "RimExodus_MapRetrofitButton".Translate()))
                SeamlessMapRetrofit.OpenDialog();
            TooltipHandler.TipRegion(retrofitRect, "RimExodus_MapRetrofitButtonTip".Translate());

            if (Widgets.ButtonText(uninstallRect, "RimExodus_UninstallRestoreButton".Translate()))
            {
                if (Current.ProgramState != ProgramState.Playing)
                {
                    Messages.Message("RimExodus_UninstallRestoreNoGame".Translate(),
                        MessageTypeDefOf.RejectInput, false);
                }
                else
                {
                    Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                        "RimExodus_UninstallRestoreConfirm".Translate(), SeamlessUninstallRestore.RunRestore,
                        destructive: true));
                }
            }
            TooltipHandler.TipRegion(uninstallRect, "RimExodus_UninstallRestoreButtonTip".Translate());
            listing.Gap(listing.verticalSpacing);
        }

        // TextFieldNumeric 的输入缓冲（跨帧持久——字段为空时 Widgets 自初始化为当前值）。
        private static string preserveThresholdBuf;
        private static string preserveCountBuf;
        private static string preserveWeightHomeBuf;
        private static string preserveWeightAgeBuf;

        /// <summary>
        /// 带 tooltip 的数值输入行（2026-09 前哨保留设置）：标签行显示当前值，下一行是数字输入框。
        /// 输入缓冲必须跨帧持久（否则每帧丢中间输入）；**未聚焦时强制镜像当前值**——静态 buffer
        /// 跨存档存活，读新档后残留上一档的文本会误显并被当作编辑基线写回（2026-09-04 首轮回归
        /// bug）；聚焦中不干预（保住输入过程，失焦后下一帧自然归一）。
        /// </summary>
        private static void NumericRow(Listing_Standard listing, string labelKey, string tipKey,
            int value, int min, int max, Action<int> set, ref string buffer, string controlName)
        {
            listing.Label(string.Format(labelKey.Translate(), value), -1f, new TipSignal(tipKey.Translate()));
            var rect = listing.GetRect(30f);
            GUI.SetNextControlName(controlName);
            var tmp = value;
            Widgets.TextFieldNumeric(rect, ref tmp, ref buffer, min, max);
            if (GUI.GetNameOfFocusedControl() != controlName && buffer != tmp.ToString())
            {
                buffer = null; // 下帧由 TextFieldNumeric 按当前值重建显示
            }
            set(tmp);
            listing.Gap(2f);
        }

        /// <summary>
        /// 三层快照序列化开关行（2026-08；2026-08-31 语义收拢）：开→关需一次确认（警告关闭后
        /// 卸载恢复只能依赖读档时精简重生成/就地复制降级）；关闭后**不再弹"删除已有快照"提示**——
        /// 已捕获数据照存、内存快照总保留，读档后缺失由 <see cref="RimExodusSettings.regenerateMissingSnapshots"/>
        /// 自动精简重生成补齐（显式清除只剩卸载恢复流程）。CheckboxLabeled 直接写 ref 本地变量——
        /// 不落 Settings 即可拦截（取消确认时下帧重绘回勾选态）。
        /// </summary>
        private static void SnapshotToggleRow(Listing_Standard listing, RimExodusSettings s)
        {
            var tmp = s.serializeBaseSnapshots;
            listing.CheckboxLabeled("RimExodus_SettingsSnapshotLabel".Translate(), ref tmp,
                "RimExodus_SettingsSnapshotTip".Translate());
            if (tmp == s.serializeBaseSnapshots) return; // 无变化。
            if (tmp)
            {
                s.serializeBaseSnapshots = true; // 关→开无风险，直接生效。
                return;
            }
            // 开→关：一次确认，取消 = 保持开（不写 s，下帧重绘回勾选态）。
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                "RimExodus_SettingsSnapshotDisableConfirm".Translate(), delegate
                {
                    s.serializeBaseSnapshots = false;
                }, destructive: true));
        }
    }

    // Play-data callbacks can run before Root creates its UIRoot. The entry UI is ready here.
    [HarmonyPatch(typeof(UIRoot_Entry), nameof(UIRoot_Entry.Init))]
    internal static class Patch_UIRootEntry_Announcements
    {
        private static void Postfix()
            => RimExodusAnnouncements.ShowOnStartup();
    }
}
