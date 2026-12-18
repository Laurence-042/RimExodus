# AGENTS.md — RimExodus 开发约束与架构事实

为了验证此文件确实完整读入，你需要在对话开始给出这个文件的目录，如果你觉得内容似乎被截断了，你需要补充读取这个AGENTS.md被截断的部分（这是个mm豆测试）。

它只记录后续开发必须遵守的规则、当前仍有效的架构不变量，以及少量容易复犯且难从代码表面看出的教训。功能介绍、设置、兼容性和已知限制不在这里重复；历史尝试、回归清单和待办也不在这里维护。

开始工作前必须完整阅读本文件和 `README.md`。如果工具输出截断，继续分段读取到文件末尾；首次回复中给出上述目录，以确认读取的是正确仓库。长期信息应写入本文件、对应专题文档或代码注释，不要依赖 agent/harness 的临时记忆。

## 1. 信息归属与维护规则

按以下顺序确定事实归属：

- `README.md`：对外功能、设置项、Mod 兼容性、已知限制、源码目录结构的单一事实源。
- `doc/接缝带定义.md`：接缝几何与圈层。
- `doc/地图生成步骤.md`：genStep 顺序、注入点与生成路径。
- `doc/地图滚动休眠.md`：休眠、降频、删除、封存、天气域和手动管理。
- `doc/边界行为表.md`：不同主体与移动来源的边缘行为。
- `doc/跨图命令适配审计.md`：跨图命令覆盖矩阵。
- [rimexodus-compatibility skill](.agents/skills/rimexodus-compatibility/SKILL.md) 记录世界层接入、REF 渲染排查和兼容验收流程。对外接口直接写在 [README 的开发者接入](README.md#开发者接入)。
- `doc/TODO.md`：未完成工作和待验证项；不得把其中的排期当成发版状态。
- 代码注释：只承载紧贴实现、离开代码就容易误改的局部约束。

维护时遵守以下规则：

- 方案更换时更新当前契约。可复用排查步骤归入对应 skill，已结束的过程和测试流水留在 Git 历史。
- 同一事实只保留一个权威位置，其他地方用链接和一句摘要引用。
- 功能改动必须同步对应专题文档；对外兼容性、设置或已知限制变化还要同步 `README.md`。
- `Changes.txt` 面向玩家，只写可感知的症状与变化，中英逐条对照，禁止内部类名和机制行话。修改既有条目时最小操作单元是"中文行 + 英文行"的条目对（含署名等信息），验收标准是改后两行仍对称——不要只锚定单侧行做替换，"编辑成功"不等于"对照仍成立"（2026-09-25 教训：只给英文行补了报告者署名）。
- 所有玩家可见 UI、消息和对话都使用 Keyed 翻译；英语与简体中文文件必须同步。
- 玩家可见简中术语沿用官方：Settlement = 派系基地，Camp = 营地。Site 按具体显示名翻译；“定居点”不是 Settlement 的通用译名。

## 2. 提交、发版与工作方式

- 未经用户明确指示，不得 `git commit` 或 `git push`。完成实现后只做与风险相称的验证，等待用户实测并明确要求提交。
- 用户要求“提交”时检查 `Changes.txt`。玩家可见的修复、优化、新行为或设置变化应加入当前最新一节。
- 永远不要主动修改 `About.xml` 的 `modVersion`，也不要自行创建新的 `Changes.txt` 版本节。版本 bump 和新版本节均由用户明确发起；不确定归属时询问用户。
- 开工前检查工作树；用户已有改动必须保留，不能为方便而 reset、checkout 或覆盖无关文件。
- 查询优先使用环境提供的 Grep/Glob/Read。若这些工具对已知存在内容静默失败，可用 PowerShell `Select-String` 后备；不要为普通检索混用多层 shell 转义。
- 新源码按 `README.md` 的九个功能目录放置，Harmony patch 与所属功能域同目录，统一使用 `RimExodus` namespace；不要把文件重新平铺到 `Source/` 根。
- 编译沿用 Delta-V：`just build` 默认 1.7 Release，`just build 1.6` 构建 1.6。先构建同级 REF、复制匹配版本编译引用，再用 dotnet build 构建 RE 与不引用 REF 的缺依赖公告引导 DLL；REF 失败即停止，不另设直接调用编译器的备用路径。产物为对应版本的 `Assemblies/RimExodus.dll` 与 `Assemblies/RimExodus.Bootstrap.dll`，不得将 REF DLL 打包进 RE 的 Assemblies。
- 缺 REF 时主 DLL 可能无法类型加载；引导 DLL 不得引用 REF 或 RE 主程序集，文件名须排在主 DLL 之前，才能独立显示同一份 REF 公告。只有 Harmony 也已加载时此公告才有执行条件。
- REF/legacy 后端在启动时锁存，设置默认 legacy。验证期间保留旧执行器；各公共机制只运行所选后端。旧前哨键继续写入，REF 另存公共文档，兼容边界见 `doc/地图滚动休眠.md`。

## 3. 外部源码与兼容性参考

涉及 RimWorld 或外部 Mod 内部行为时，只能以统一参考目录 `C:\Users\Laure\Documents\workspace\rimworld\_references` 中已有源码/反编译内容为施工依据。若缺少目标版本/Mod 的可靠参考，先明确告知用户，不要自行扫描 SteamLibrary、下载或反编译其他内容；也不要用反射枚举程序集签名来替代反编译参考。

RimWorld 核心反编译位于 `C:\Users\Laure\Documents\workspace\rimworld\_references\RimWorldDecompiled\`；使用前核对其中的游戏版本，签名和行为直接查该目录。

建议在进行底层机制调整时，确认统一参考目录 `C:\Users\Laure\Documents\workspace\rimworld\_references` 包含所需的 RimWorld、MapPreview、Geological Landforms、Vehicle Framework、Vehicle Map Framework、Perspective Shift、Giddy-Up、Vanilla Expanded 系列等调查材料；实际使用前先核对目录和版本。兼容性对外结论以 `README.md` 为准。

## 4. 总体架构：表面地图对等

- 已接入层内的合法 `MapParent` 地图共用裁切、接缝与传送链。任务地点、遭遇、派系基地、营地和普通地块适用同一规则。接入资格收口到 `GetMapWorldTile`。
- 原版根地表默认接入。其他 Mod 通过公开的 `SeamlessMapProviders.Register` 注册世界层，每个层 Def 由一个提供者定义地图识别、邻图生成和接缝规则。邻接限同一层的真实世界地块。口袋图、未接入层及未裁切的提供者旧地图返回 `PlanetTile.Invalid`。天气、邻接、边界和 governor 均使用 `GetMapWorldTile` 返回的带层 `Map.Tile`。示例见 [README 的注册无缝世界层](README.md#注册无缝世界层)。
- 普通地块使用 `MapParent_SeamlessTile : MapParent`，其 `Tile` 是真实 `PlanetTile`；没有 `sourceMap`、`IsPocketMap` 或宿主口袋图语义。
- 家园没有生成、天气或邻接特权。仅有两项工程差异：原生 parent 的邻接/基础快照存于 `SeamlessTileManager`，地块 parent 存于自身；家园生命周期受 `SeamlessMapGovernance.IsProtectedHome` 保护，不休眠、不删除。
- 数据载体分支只能经 `SeamlessMapData`；管辖、家园保护和可删除性只能经 `SeamlessMapGovernance`。不要复活 `IsAnchorMap` 或散落的类型判断。

## 5. 邻接与坐标契约

- `NeighborLink` 保存 `neighbor`、`offset` 和来源图所在层内的整数 `worldTile`。同层邻居表可用这个编号，跨层消歧使用原版 `PlanetTile` 或地图实例。
- `offset` 的唯一含义是“邻居局部坐标到本地图局部坐标”的平移：`neighborLocal + offset = myLocal`。反向映射为 `neighborLocal = myLocal - offset`。
- 邻接登记必须通过 `SeamlessNeighborRegistry` 双向维护；查询通过 `SeamlessTileGraph`。休眠图在运行时邻接/显示口径中视为不可用，但其 Map 仍存在。
- 地图间绘制/相机/pick/战斗/传送投影只使用 `SeamlessViewProjection.TryProject(sourceMap, sourceLocal, destinationMap, out projected)`。调用方必须显式给出目标坐标系；不要增加含糊的 `ToCurrent` 包装、手写 `+offset`，或在调用处自行遍历邻居/直读 link。`TryProject` 只接受同图或活跃直接邻图（沿用 `TryGetNeighborLink(destination, source)` 邻接门，非邻居返回 false，禁止扩大到任意同层加载图）；同图偏移为 0，直接邻图统一使用稳定原点差 `round(O(source) − O(destination))`（O(map) 见下条；双向严格互为相反数且 A→B→C 传递）；没有 loaded-map BFS、没有 link fallback，源休眠/非邻图直接返回 false。投影直接读稳定原点（O(1)，不得每对象重扫全部图/邻居表）；`SeamlessNativeRendering.PrepareFrame` 每帧调用 `SeamlessMapPlacement.EnsureFresh()` 仅用于在换档/加载地图数变化时递增版本（供按地图缓存状态的消费者失效缓存），不参与投影计算。
- 每张无缝表面层地图有持久化的稳定整数全局原点 `O(map)`（世界坐标 = 本地坐标 + 原点）：地块图存 `MapParent_SeamlessTile.tileOrigin`，原生 parent 图（家园/POI/Settlement 等）存 `SeamlessTileManager.tileOrigin`（Scribe，旧档缺失默认 (0,0)；家园默认 (0,0)）。新图在 Map 生成前/第一个 genStep（尤其 392 接缝混合、100 中心走廊）之前，按它与**所有已存在于 `Find.Maps` 的相邻图**的未取整连续边中点理想偏移（`SeamlessMapTopology.TryIdealOffset`，显式 provider offset 时返回显式值；5/6 边形通用）拟合整数原点（约束 `O(new) ≈ O(existing) + ideal(existing→new)`；`SeamlessMapOrigin.FitIntegerOrigin` 在约束平均/范围中心附近按 L∞、平方和、坐标升序确定性择优；无已存在邻居为 (0,0)）；地块图在 parent 创建时写入，原生 POI 在 `GenerateNativeNeighbor` 调用 `GetOrGenerateMap` 前登记待定值并由 `MapGenerator.GenerateContentsIntoMap` 前缀/`IncrementalMapGenerator.Start` 组件创建后落盘，营地转换图在 `MapGenerator.GenerateMap` 前写入。原点一旦写入即为稳定值，不因加载/休眠/换焦/新图生成改变（前哨封存恢复保留原值）。`SeamlessMapData.TileOrigin(map)` 与 `RawTileOrigin(map)` 对新档返回同一稳定原点（保留 `TileOrigin(Map)` 供 Waves 反射）；读写/跨图偏移统一经 `SeamlessMapData`。`NeighborLink.offset` 新档一律 = `O(neighbor) − O(my)`（`RegisterNeighborBidirectional`/`EnsureNeighborRegistered` 双向写，不再用逐对中点 round 值）；所有接缝数据/生成路径（392 `SeamlessSeamOverride`、`Patches_TileMutatorRiver`、`SeamlessCenterCorridor`、`SeamlessVoidRockLink`、传送点/进入点）统一用稳定原点差。`SeamlessMapPlacement` 已退化为稳定原点门面（保留 `Origin`/`TryGetOrigin`/`TryGetOrigins`/`TryGetViewFrame`/`Version`/`EnsureFresh`/`Invalidate`），版本在原点写入、地图生成/移除、邻居登记/清理（以及 `EnsureFresh` 发现换档/地图数变化）时递增。换焦/加载集合变化不改变已有原点。
- 已知限制：新档每对直接邻图原点差来自生成期拟合，与未取整理想边中点偏差目标最大 ≤2 格（由 3 圈接缝带吸收；显式 provider offset 时按显式值）；旧档不迁移（原生 parent 图原点缺失按 (0,0)、旧 `tileOrigin` 沿跳累加可能偏大，旧档接缝残差仍可能出现；不要为旧档恢复 BFS/link 回退）。`SeamlessMapPlacement` 不再基于 `Find.Maps` 做 BFS；`CompatRegression` 覆盖新档稳定原点存储、拟合（L∞/顺序无关/范围中心）、pending/ApplyGeneratedMapOrigin、link==原点差双向、EnsureNeighborRegistered、TryProject 同图/直接邻图/双向/三角传递/非邻图拒绝/源休眠拒绝、Find.Maps 顺序与移除后原点稳定、版本递增/O(1) 投影；改动该契约必须同步这些断言与 README 文档。
- 第三方离散格算法的跨图接入统一经 `SeamlessSpatialQueries` 对接 REF `MapCellSpace`。RE 提供已接入层的活跃直接邻图、多边形归属和上述投影入口。渲染可见性、战斗开关与格子可用性不得混用。结果回写真实地图，先完成各图本地重算再合并跨图贡献，避免更新顺序抹掉视野。方法论见同级 REF `doc/跨图空间查询.md`，SS 接入见 [Surveillance Shift 跨图视野](doc/SurveillanceShift跨图视野.md)。
- 8 邻环使用 `GenAdj.AdjacentCells`，含中心 9 格使用 `GenAdj.AdjacentCellsAndInside`，切比雪夫距离使用 `SeamlessGridMath.ChebyshevDistance`。半径大于 1 的方窗若需显式循环，注释应指明同一口径。

## 6. 接缝几何、地形与生成

几何细节以 `doc/接缝带定义.md` 为准，当前不变量如下：

- 圈层由核心区向外依次为：带内圈、离散边圈、带外圈、void；三圈合称接缝带 B。传送圈是离散边圈与带外圈，void 位于接缝带外。
- `SeamlessPolygonGeometry.BuildSeamBand` 是 void、传送点、混合范围和边界查询的唯一几何实现。不要在消费方复制边界算法。
- 等边投影模型同时支持五边形与六边形；不要回退到外接圆半径固定为 `0.5 * mapSize` 的旧模型。
- 道路/河流穿越点必须由世界边和固定 FNV-1a 对称哈希确定，不能使用跨进程不稳定的 `System.HashCode`。道路、河流、中心走廊使用特征几何保护；不要恢复按水体类型一刀切的例外。
- `TileMutatorWorker_RiverIsland` 覆写了 `GetDisplacedPoint`，基类 patch 不会覆盖它；必须保留单独 Postfix 并复用普通河流的弯曲归零实现。

当前关键 genStep 顺序为：

`CenterCorridor(100) → CoastalEdgeFill(230) → SeamlessTile(389) → Roads(390) → SeamOverride(392) → ZoneRestore(1100) → EnterSpots(1490) → Fog(1500)`。

生成相关约束：

- 389 在清理前保存完整基础 terrain/自然岩/roof 快照，再铺 void 并刷新 PathGrid；392 混合并再次刷新 PathGrid。任何直接写 `terrainGrid.topGrid` 的路径都必须立即调用 `RecalculateAllPerceivedPathCosts()`。
- `GenStepDef.preventsGenSteps` 必须先执行互斥过滤，语义是保留声明者、移除被声明步骤；不要和 biome/mutator 的 `preventGenSteps` 混淆。
- 普通邻接地块可走分帧增量生成；原生 POI 保持原生同步 `GetOrGenerateMap` 契约。不得全局异步化 `MapGenerator.GenerateMap`，因为调用方同步解引用其返回值。
- 分帧生成的唯一对外入口是 `SeamlessTilePreloader.QueuePreload`；请求串行消费，忙态重排队。不要新增同步直调私有 `GenerateTileMap` 的旁路。
- 增量生成成功统一由 `FinishGeneration` 收尾；准备、genStep 和收尾异常统一进 `CleanupFailedGeneration`，负责清防重入状态、半成品 Map、邻接反链及已登记 parent。不要把清理分散进 onComplete 子步骤。
- 生成期间禁止存档。保存对话框层负责避免“显示成功但实际未存”，`GameDataSaveLoader.SaveGame` 层负责自动存档兜底。
- 增量路径没有调用原生 `MapGenerator.GenerateMap` 本体，因此只在成功完成后复放该方法的第三方 Harmony Postfix；Prefix、transpiler、finalizer 不得脱离原方法单独复放。同步/POI 路径本来会执行 patch，不得重复复放。
- MapPreview 后台线程只允许预览安全步骤。使用 `IsGeneratingPreviewOnCurrentThread` 区分当前线程，主线程正式生成仅在预览占用共享 static 时排队避让；临时采样集合必须为 `[ThreadStatic]`。
- 内置 Ocean 补全在 Mod 构造器读取设置后锁存，Def 修改延迟到 long event 收尾，并用 `DefDatabase.GetNamedSilentFail` 获取 Def；不要在构造器时点直接使用尚未注入的 DefOf。只补空表，不覆盖第三方已有配置；关闭后 Ocean 专用补全和步骤过滤整体退出。

## 7. 接缝参考与快照

- `SeamStripData` 已删除，禁止重新引用或持久化派生条带。
- 新图只参考按所在层规则相邻且实际存在于 `Find.Maps` 的地图。软休眠图仍可作为数据来源，封存或删除的图没有 Map，跳过参考。
- 映射格优先读取邻图当前 terrain/自然岩/roof；当前 terrain 为 null/void 时回落该图 389 前的完整基础快照。读取结果必须区分“无数据”和“有数据但岩/顶明确为 null”。
- 同步 `MapGenerator.GenerateMap` Prefix 与 `IncrementalMapGenerator.Start` 都必须在占用生成 static 之前调用 `EnsureNeighborSnapshots(targetTile)`，为目标周围实际加载的参考图补快照。MapPreview 当前线程、口袋图和未接入层跳过。失败时发出 Warning，仅跳过缺失的 void 侧采样。
- 地块图基础快照只驻内存并可按需重建；原生图的紧凑快照可持久化，用于卸载恢复。旧存档中的 `seamStrip` XML 自然忽略，下次保存消失，不做迁移或版本 bump。
- 快照 Def 表索引 0 保留为空；读取兼容旧零基格式。

## 8. 地图生命周期与天气域

完整规则见 `doc/地图滚动休眠.md`，实现必须保持以下边界：

- 软休眠不卸载 Map：Map 仍在 `Find.Maps` 并随档序列化，但 Map/Thing tick 停止、运行时邻接与跨图入口关闭。唤醒负责幂等恢复 tick 注册。休眠状态本身不序列化；手动休眠 tile 集合序列化，并在读档 `LoadedGame`、首 tick 前重新入睡。
- 距离源是所有玩家阵营 pawn 所在图与玩家远行队所在 tile 的并集；空源时本轮不睡不删。距离每轮用世界网格 BFS 现算，不维护会过期的距离图。
- `dormancySleepHops` 的 UI 与运行时下限都是 2；删除距离运行时至少等于休眠距离。保活条件集中在 governor：CurrentMap、含玩家 pawn、`IsProtectedHome`、已追踪活跃威胁。
- pawn 位置变动事件只调用 `SeamlessPawnLocationTracker.NotifyChanged()` 置脏；影子远行队维护和休眠 Sweep 在下一 `GameComponentTick` 的固定顺序执行。不要在 Thing tick 回调中直接睡图、删图或拆影子。
- 活跃威胁判定集中在 `SeamlessMapGovernance.HasActiveThreat`；不要把设置混入威胁事实谓词。敌人保活名单只代表当前生效的保护：默认开启的 `threatKeepaliveEnabled` 在 tick 安全点同步，变更先清名单并重跑距离 Sweep，仅发现入口按开关登记；轮询、保活与原因文案直接消费名单，不重复门控。告警快照单独实时读开关，保证暂停时关闭也隐藏，但不修改运行时名单。UI 不直接睡图/改 tick 表。发现走休眠 Sweep，清零走独立高频复查，二者不要合并。休眠图不因威胁或重新开启保护而自动唤醒。
- 降频是活跃与休眠之间的中间态。0% 时快速区外 Thing 从 tick 表摘除；恢复必须先 `RemoveAllFromMap` 再统一注册，避免 `TickList.RegisterThing` 双注册。Sleep 调 Unthrottle 时使用 `restoreTicks:false`。接缝快速区内 Thing 在 0% 仍全速。
- 殖民者栏过滤后必须同时重建 `cachedDrawLocs`、`cachedReorderableGroups` 和 `cachedScale`；反射 FieldInfo 静态缓存，不在每次 recache 重取。
- 原生 `ShouldRemoveMapNow` 家族由 governor 接管删除时机，但删除语义仍调用原版偏好决定是否同时移除 WorldObject。主动 WorldObject 销毁不属于这条被动接管路径。
- 前哨封存只适用于有 Home area 的地块图，保存 `ZoneMapRecord`；封存图没有 Map，不提供接缝参考。恢复顺序是自然生成、与当时活邻图混合、再在 1100 重放记录。所有自动、gizmo 和 Dev 删除必须经 `RemoveRollingMap`，由该入口统一决定封存、弹窗或删除。
- 可重建的运行时缓存及其 built/stale 标志应整体不序列化，并提供首 tick 自愈。禁止只持久化 built 标志而丢失字典内容。传送点的 arrival 缓存同理，读档后由首 tick 刷新。
- `seamBandCache`/`polygonCache` 在图删除时释放，换档时全清；不得改成进程内永不失效。

天气域采用“决策集中、执行各图”：

- 已登记地图在同一层内按 PrimaryBiome 和邻接连通性组成天气域。每图保留自己的 WeatherManager、WeatherDecider 和 SkyManager，仅共享决策与 Transition 事件。
- 域激活图是持久注册记录，不是每次重算时按 tile 编号推断。新域第一张报到图成为激活图；休眠、0% 凝固、删除或强制天气注册按既定事件交接。
- 被动成员的 WeatherDecider tick 整体短路；TransitionTo 与 DisableRainFor 在域内广播并用 try/finally 重入保护。执行类 patch 用 `Priority.Last` 尊重第三方取消，决策门使用 `Priority.First`。
- 口袋图、未接入层和未报到的图沿用原版天气行为。

## 9. 传送、交互与战斗

- 跨图执行以当前 Job 为准。Bridge/Pursue/Follow 在 `SeamlessTransferGrants` 绑定运行时接缝和驱动 Job；普通撤离直接读原版 Job 的离场语义和目标格。队伍状态与明确任务目标可入档，接缝、撤离选点缓存和许可由运行时重建。
- 无缝传送的 DeSpawn 是"假离场"：overseer 被传送时 `Pawn_MechanitorTracker.Notify_DeSpawned`（UndraftAllMechs——原版"overseer 离场即解除全部机械族征召"）在 `SeamlessMapTransfer.MechanitorDespawnSuppression` 窗口内被抑制，机械族征召状态跨 overseer 传送保留；真离场（组队/被俘/销毁）不受影响。
- 触发器必须在 `Pawn_PathFollower.TryEnterNextPathCell` Prefix 读取 `pather.nextCell`。Postfix 会晚于 job 完成和许可清理；传送成功后以 Map 是否变化决定是否跳过旧图方法体，不能用 `pawn.Spawned`。
- `TryTransferPawn` 不自行校验 pawn 与 spot 的格距；调用方负责保证正在进入/绑定该 spot，坐标映射只依赖 spot。
- 跨图命令的架构是“点击在真实邻图重放 + 公共函数层跨图化 + 分阶段目标载体 + StartPath 安全网”。菜单/选位期的 `SeamlessCommandTargets` 只临时绑定 Pawn；绕过原版 `PawnGotoAction`、经 `TryTakeOrderedJob` 下发的纯 Goto 必须把 Map+Cell 转交具体 Job，轮到该 Job `StartJob` 时在第三方 SetupToils 前转成 Bridge，排队期间不得只靠 Pawn 槽。纯 Goto 的 Grant 保存移动语义快照而非未启动 Job 引用；源图误登记的 destination 预约按 Job 精确释放，`Job.Clear` 清理未消费绑定以防对象池串目标。救援、俘虏、拘捕和搬起倒地者必须在原版驱动预约前桥接，落地后才写预约。其余 playerForced job 与未经过该入口的第三方路径继续由 StartPath 桥接。不要恢复整方法接管 FloatMenu 或为每个 provider 手工注入选项。designation 前置型命令的覆盖边界以审计文档为准。
- 机械师指挥半径（`MechanitorUtility.InMechanitorCommandRange`）的跨图语义 = 连续距离（用户定夺 2026-09-17）：评估框架 = target 所在图（Thing 以 `Thing.Map` 为权威；Cell 按重放槽 / `SeamlessCommandTargets` / CurrentMap 解析——全库 7 个调用点均为玩家菜单路径、无 AI 消费者，异图即可接管）。评估 = 把 overseer 经 `SeamlessVirtualTeleporter` 虚拟传送到下令图投影位后在目标框架上跑原版 `CanCommandTo`——与射击 `SeamlessCombatCoords.ToUnified` 同一邻居表平移契约，原版阈值与 CE Postfix 放宽整条链生效。勿改为把目标格投影回 overseer 图：`CanCommandTo` 对 target.Cell 的 InBounds 会把超过宿主 void 带宽（~13-17 格）的深点误判越界。勿在各 provider 分别打补丁。
- Follow/FollowClose 一律不得以跨图目标原生下发（JobDriver 跨图预约/寻路会失败）。`JobGiver_AIFollowPawn.TryGiveJob` 依据本地 duty、真实目标和可达性生成结构化 `Goto(followee)`，经 StartPath 桥接，落地后交还原版 AI。跟随仍可按几何邻接跨图。已有 Follow Job 的目标过缝时可直接接入同一桥接，踩缝前复核目标和原阶段。ThinkNode_Duty 会覆写 dutyTag，识别 Job 来源经结构与 JobGiver。
- 跨图寻路只支持单跳。桥点选择使用双侧代价场；普通 Pawn 与 VF 载具必须使用各自的路径成本源和准入规则。
- 外部 Mod 若用多个 spawned Pawn 表示一个移动主体，使用 `SeamlessTransferAssociations` provider 扩展；关联 Pawn 复用 `TryTransferPawnInternal(captureAssociations:false)`，不要在核心硬编码外部字段。Giddy-Up 恢复骑乘前必须结束旧图的 Mounted job，再调用其即时 GoMount。
- 离图按原版 Job 的离场与入队契约分流（见 `doc/边界行为表.md`）。普通撤离的 Goto 目标是传送点时，`JobDriver_Goto.TryExitMap` 推迟原生离场至该格。可安全交接的队伍跨图后由本地图 duty 重发撤离 Job。对端不可用时在接缝交还原版离场，落点暂时受阻时保留 AI 阶段并重新选点。必须入队和玩家直接离场保留原版流程。
- 跨图战斗覆盖原版/CE 的移动 projectile（含 flyOverhead）、CE instant RayCast 与纯格目标。坐标、LOS、射程和弹道以射手图统一坐标计算，逐格阻挡按归属图路由；爆炸 AoE 只在实际落点图原生结算，休眠邻图不可参与战斗。
- 弹丸在 `Projectile.TickInterval` Prefix 于越缝前迁移 Map，保持 origin/destination 平移和剩余飞行状态；交接后命中与爆炸交回原版目标图处理。
- `SeamlessVirtualTeleporter` 的评估窗口必须直写并恢复 `mapIndexOrState` 与 `positionInt`，禁止用 `Position` setter 触发两图网格簿记。
- Lord 的地图本地状态由所属地图管理。支持的队伍在 `SeamlessRaidContinuity` 交接阶段和成员，落地由本地 Lord 重建 duty，再由原版 AI 派发 Job。未知或依赖所属地图的阶段保留原版处理。mental state 是 pawn-local，不要清理。
- Pawn 脱离队伍并搬到另一张 Map 时，使用 `PawnLostCondition.ExitedMap`，与原版 `JobDriver_EnterPortal` 一致；`Vanished` 属于 `Pawn.Destroy` 的消失语义，会让 Hospitality 等消费者把正常跨图误判为整团失踪。这里只通知 lord，不得调用完整 `Pawn.ExitMap`（后者会执行转世界等真实离场副作用）。
- 受支持的袭击跨缝是同一队伍内的地图交接。追击资格由具体目标、任务和原 Lord 阶段决定，禁止恢复物种或 DLC 派系判据。原版 Lord 保有队伍计时、伤亡、撤退条件及任务信号，拆图分队只执行本地图职责。交接不触发队伍损失或败亡。依赖地图的集结、围攻、仪式、群迁和施工阶段留在所属图，具体行为见 [边界行为表](doc/边界行为表.md)。
- 武器射程映射曲线（默认关）：def 变异唯一入口是 `SeamlessRangeCurve`——启动长事件收尾快照原始射程，之后总是从原件重建式应用（幂等），关闭即还原；禁止增量二改 `range` 或绕开该入口散写。精度锚点距离的重映射只允许经 `Patches_RangeCurveAccuracy` 的两个 Prefix（`GetHitChanceFactor`/`HitFactorFromShooter` 入口逆映射），不得在调用点克隆原版插值公式或第二套映射；CE 不消费原版锚点，勿为其添加精度映射。两族精度 StatDef（武器 `Accuracy*` 与射手 `ShootingAccuracyFactor_*`）描述中的锚点距离文案同样只在 `SeamlessRangeCurve` 内快照-替换-还原——只替换独立数字 token（前后非数字），本地化措辞不动，勿在其他位置散改描述。

## 10. 原生 POI、派系基地与影子远行队

- 已接入层的原生 parent 占位使用原生同步 `GetOrGenerateMap`，保留 Settlement、Site 和第三方的生成语义。生成后接入邻接、天气、传送点和缓存。不要按具体 SitePart 建白名单。
- 中立/友方派系基地必须阻止原版 `CheckDefeated` 的“无敌对威胁即败亡”误判；敌对基地仍走原版。真败亡后邻接链接要重接到同 tile 的废墟 parent。
- 派系基地贸易商只在生成时选一次，不写原版 `pawn.trader` 或 `wantsToTradeWithColony`。对话复用原生 `Dialog_NodeTreeWithFactionInfo`，选项同时采集 `GetCaravanGizmos` 与 `GetFloatMenuOptions`，并显式过滤攻击、进入、访问等会二次进图的命令。
- 影子远行队是未加入 `Find.WorldObjects` 的常驻投影，用于兼容即时与延迟的远行队交互；不 tick、不序列化、不出现在世界图。不要回退到“加入世界对象表再逐面隐藏”。
- 影子成员不能经 `Caravan.AddPawn`/`ThingOwner.TryAdd` 注入；当前实现直接维护内部列表与 holdingOwner，因此所有 DeSpawn/真组队入口必须先释放影子持有关系，`GetRootMap` 对影子持有链返回实际地图。spawned + 影子 Caravan holdingOwner 有意打破"Spawned ⇒ ParentHolder == null"不变量；勿改 `ParentHolder` getter（会拆掉 OAYH 外交识别根基），第三方直读 `ParentHolder is Map` 的检查（如 MeleeAnim `IsPawnValid`）在 Compat 层逐一窄修。
- 影子维护与 spawnedThings 陈旧条目清扫依赖 `SeamlessPawnLocationTracker`；Wake 重注册只处理 `t.Map == map`，避免活 Pawn 双 tick、mapIndex 错位或被错误 Discard。
- 远行队进图（`CaravanEnterMapUtility.Enter` 的 `enterMode` 重载）只镜像原版选点：`enterMode` 与 `extraCellValidator` 必须参与，“地图边缘”只由根原语换成六边形传送圈；原版末位兜底 `CellFinder.RandomCell` 在裁切图上会落 void，必须换成六边形内可站立格。不要在该处按传送点自行取点或忽略模式（2026-11 教训：Center 模式的 Caravan Adventures“搭建营地”与原版定居/设立营地被送到六边形边缘，落进岩壁与 void 之间的口袋）。

## 11. 渲染与效果

- 邻图渲染设置独立于 REF/legacy 模拟底层。高兼容性路径由 `SeamlessNativeRendering` 选择可见图、投影与凸边界，交给 REF `MapRuntime.Rendering`。不得重复调用 `MapUpdate`、组件 Update、CameraDriver.Update 或实际 CurrentMap setter，不在 RE 复制原版绘制层清单。两条路径互斥，切换时释放旧缓冲。
- 高兼容性路径的帧宿主与 plan 集合在 REF `BeginFrame` 后固定到帧末。tick 内 `CurrentMap` 可以立即切换；实际相机在本帧提交前暂时回到原宿主的浮点 root/缩放，下一次 `CameraDriver.Update` 前恢复新图相机状态并使 `CurrentViewRect` 缓存失效。不得按 live `CurrentMap` 丢弃已收集 plan；计划收集时过滤当时已经停止的图，之后真实发生的 `MapUpdate` 取消或 Map 删除仍保持权威。旧版邻图渲染不接入这项帧级修复。

- 分区覆盖层的裁切交给 REF。消费方只在目标图层的绘制范围内显式选择提交，共享材质不足以识别图层。绘制接口见 [README 的接入第三方覆盖层](README.md#接入第三方覆盖层)。
- Endless Horizon 激活时，原图与 EH 的 `LightOverlay` mesh 只承载 glow/roof；每图唯一的天色平面复用 API `drawArea`，并同时覆盖地图与远景。`drawArea` 必须由当前聚焦图下全部候选 plan 的实际浮点显示变换统一做 Voronoi 切分，再反变换回各源图；禁止让各图用整数邻接 offset 独立推导，否则邻图与邻图之间会重叠或裂开。天色平面是 glow/roof 的底层 pass，必须使用独立材质、略低 render queue 与微小负高度偏移；不要和原生 lighting mesh 共用完全相同的材质/队列/深度，否则 1.7 批处理会吃掉聚焦图的共面天色。不要恢复逐六边形天色或方形并集补片，也不要按 EH 内部网格特征筛掉 `HorizonLighting`。
- 未进入 EH 天光分层时，高兼容性路径不另画矩形补层：聚焦图保留原版 lighting section，邻图已由 REF 按各自 footprint 裁切的 lighting section 直接使用聚焦图天色。识别聚焦 plan 必须比较 `MapRenderPlan.CurrentNativeView.Source` 与 `Current.Game.CurrentMap`；`MapRenderPlan.IsNativeView` 只表示邻图，聚焦图 identity plan 会返回 false。
- `SeamlessTileRenderer` 只处理已接入层的合法地图。口袋图和未接入层必须早退，避免清色覆盖星空或载具内部背景。
- 邻图静态层当前收集 Terrain、ThingsGeneral、LightingOverlay、FogOfWar，并把 Watergen 几何送入原版 WaterDepth 子相机。水面必须保留原 `TerrainWater` shader 与深度几何配对，禁止回退到静态 TerrainFade/Hard 贴图。
- WaterDepth 视区使用“当前视区 + 当前缩放半屏”的保守余量，解决快速横移时 RT 边缘 Clamp 拉伸；不要改成全图提交或第二套相机/RT。
- 邻图动态物单独绘制 Pawn、Projectile、RealtimeOnly Thing 和 Mote。Mote 保持源图归属与生命周期，仅在最终 `Mote.DrawMote` 出口通过 `SeamlessCompositeDrawContext` 平移。
- 当前不重复运行邻图整套 FleckManager；这样避免水波/水花使用 CurrentMap 水深而错层，也避免额外每帧成本。切到该图后 Fleck 恢复原版绘制。
- 邻图 section 只在进入视区且 dirty 时调用原版 `Section.TryUpdate(neighborView)`；不得恢复“任意脏就全图全层 RegenerateAllLayers 并清标记”。视区外 dirtyFlags 必须保留。
- 1.7 Waylith 的 `UnityStubs.CommandBuffer` 与 `Camera.AddCommandBuffer` 是只告警的桩；仅在该运行时用原版 `Graphics.DrawMesh` 分别向主图层和 WaterDepth 图层提交邻图网格。1.6 保持命令缓冲路径；不能把水深网格送到主图层。
- 1.6 命令缓冲路径即使没有邻居也要清色并清 CommandBuffer，防止上一帧残影；地图删除和换图时 terrain 与 water 两组 CommandBuffer 同步 clear/release。1.7 即时路径不创建这两组缓冲。

## 12. 兼容层通用纪律

- 兼容层全部软检测：目标 Mod 缺失时零行为、零错误；类型或签名漂移时 Warning 并安全降级，不能让兼容诊断杀死 RimExodus 初始化。
- 手动 `AccessTools.Method + harmony.Patch` 不受离线 PatchAll 验证器覆盖；必须 try/catch，并输出可核对的绑定成功行。
- 自动注册只收显式 `[HarmonyPatch]` 类，手动兼容辅助类留在手动路径。延迟注册的异常保护必须覆盖实际执行及反射参数求值。`just test-compat` 验证 1.7 两后端的绑定和兼容失败路径。
- Geological Landforms：分帧路径复刻其 Prepare/Cleanup 上下文；RimExodus parent 必须登记进 GL 的 IgnoredWorldObjects。GL 河流通过 Path tree 钉位，不能回退到离散函数场 warp 或生成后地形修补。GL 河缝对齐 = v9 端点钉位（PathTracer.Trace Prefix，含叶段 AngleTenacity 放宽至地貌自设 AngleLimitAbs 上限内；钉位 trace 的碰撞重试上限钳 12 防不收敛循环）+ v10 `PathFinder.FindPath` Prefix 接受收紧（钉位目标 TargetAcceptRadius→0.75·步长、PlanarTargetFallback→0；最后一档重试恢复 vanilla 洪量防 null→梯度跟随降级）+ v10d/g 终端收口（Postfix 截尾后接缝线穿越点节点与缝外垂直延伸节点，偏差按构造归零；中段偏差 12–40 格的制造腿必须通过**含余量的走廊检查**——沿线圆盘采样与已成形河带保持 ~12 格净空，只查河带本体时腿贴碰撞余量带通过仍会烧循环把无辜支流 stub 掉——并可锚点回溯，全被占则放弃收口保留 GL 路线）。**禁止整体位移 A\* 结果**（v10a 全路径 smoothstep 位移与烘焙碰撞处理器互搏致误差逐轮放大直至 stub 截断、河流整体消失，已撤销）——终端单点收口是唯一允许的事后修改；亦勿用 GridValueSupplier 委托包装（Vector2d 无编译引用需 emit）或 Segment 拆段预弯（无 Target 中段落入梯度跟随模式 + 单节点越界前科）。合流/分流地貌"分支点贴边无扭转空间"为结构性边界：走廊被阻挡的支流保留 GL 原生走向；实测个别支流仍会被 GL 碰撞处理器截断、在合流图一侧整体缺失（NO-CROSS，v10g 余量走廊也救不回——剩余碰撞来自 GL 原生拓扑与钉位目标的冲突，非我方制造腿）——已接受为已知边界（用户定夺 2026-09-17，不再深入 node 操作——那等于重写 GL 河流生成）。GL 1.7.13 起主程序集经 LunarLoader 懒加载（Assemblies 只有 LunarLoader.dll，真程序集在 Lunar/Components/）——GL 类型解析必须经 `SeamlessLandformsCompat.EnsureResolved` 可重试，最终注册兜底在生成入口（`EnsureNeighborSnapshots` 漏斗 → `EnsureRegisteredForGeneration`，原生/分帧两路径全覆盖）；勿回退为 RimExodusMod 构造器时点一次性解析（2026-09 教训：ctor 时点解析对 mod 列表顺序敏感，静默失效时河流地貌 tile 两边河 mutator 都不跑、地块图无河无地貌）。
- MapPreview：后台预览与正式生成共享 MapGenerator static，必须互斥；线程判定不能只看全局 IsGeneratingPreview。
- Vehicle Framework：跨图前先同步就绪化目标图 VehiclePathGrid，再用整车矩形与载具自己的成本源判断落点。不得用普通 Pawn 的 Walkable 或 thingGrid Standable 预筛深水/植被。VF 的 AnyRotation 可站和区域可达不保证逐步按行驶方向检查车身的 PathFinderV2 能到达。菜单和执行共用 VehicleApproach，两侧共用 SeamCandidates。单格验证不要再嵌套径向搜索；旧请求的 StopDead 可能同步等待，只在替换有遗留工作的载具命令时使用。详见 [跨图命令适配审计](doc/跨图命令适配审计.md)。
- Perspective Shift：WASD 绕过 job/pather，预加载和踩点需兼容钩子；传送方向以输入与邻接 `offsetDir` 的正点积门控，跨图后切 CurrentMap 并保留缩放。PS 与 VF 同装时驾驶路径走独立 vehicle movement 钩子。
- Achtung：`Controller.MouseDown` 的 Standable/Walkable/Fogged 查询必须共用公共鼠标拾取入口，在真实地图上读网格。不得依赖 Pawn 命令侧表补救 Standable 失败，也不得隐藏合法攀爬菜单。后续仍由公共 RCellFinder 真图选位与 Job 级 Goto 绑定接管，原因与拾取规则见 [跨图命令适配审计](doc/跨图命令适配审计.md)。
- VGE 世界炮击弹丸在离开发射图时交还 VGE 原生方形边界流程；抵达目标图后 `targetTile` 无效的落地弹丸仍走普通 RimExodus 直射逻辑。
- Combat Extended：保持单 DLL 软反射；同图始终交还 CE。CE verb 必须跳过通用 `Verb.TryFindShootLineFromTo` 接管，以 CE 自身 `TryFindCEShootLineFromTo` 底层钩子为跨图射程/LOS 唯一事实源；CE 浮点射线在可能为负的统一坐标上须先整体平移到非负域再枚举。纯格目标的真实 Map 只由 `SeamlessCrossMapCellTarget` 侧表承载，不注入假 Thing。移动 `ProjectileCE`（含 flyOverhead/guided/CIWS）在 `MoveForward` 后、越界/碰撞前迁移并平移全部位置状态；制导只在基础 worker 读目标时投影坐标，不复制导引算法。instant 在 `ProjectileCE.RayCast` 逐格路由并交还 CE Impact；Ability 在 `CE_Utility.LaunchProjectileCE` 公共入口修正角度。`globalTargetInfo` 有效的世界炮击不得误纳入。`Building_TurretGunCE` 静态构造器会加载 Unity 材质，炮塔 detour 必须延迟到 long event 主线程收尾注册。完整支持矩阵见 `doc/CombatExtended跨图射击适配.md`。

具体兼容实现和版本状态以 `README.md` 与 `Source/Compat/` 代码注释为准，不在本文件保留逐轮调试记录。

## 13. Harmony、日志与验证

- 能用 Prefix/Postfix、ref 改参或收尾字段修正完成的功能，不写 transpiler。必须写 transpiler 时，先对真实游戏 DLL 解码确认 IL；原地 mutate `CodeInstruction`，不要替换对象导致 labels 丢失。CLR 验证器无法发现全部 Mono DMD 非法 IL，游戏启动日志才是最终依据。
- Harmony 按参数名绑定；不确定时使用已核实的真实签名或位置参数。手动绑定的重载必须显式参数类型消歧。
- 分模块日志使用 `RimExodusLog` 与 `RimExodusLogModule`。新诊断消息走对应模块；Warn/Error 不受开关控制。低频生命周期与显式 Dev 动作可常开，热路径和周期细节必须门控。旧 `verboseLogging` 只保留存档兼容，不新增消费点。
- 离线 PatchAll 验证器位于 `C:\Users\Laure\.zcode\tmp\rimptest\`。新增或修改 Harmony patch 后运行它；当前记录基线（2026-09-24，含第五轮探针）为 `BOUND OK 146 / FAILED 25`，25 项中 17 项是历史已确认的 CLR 伪迹（`DrawTargetHighlightWithLayer` 与既有 `GenDraw` 绘制 patch 同为 `SecurityException: ECall`；`Patch_JobGiver_Manhunter_CrossMapMelee` 与 `MapInterface_SeamOutline` 等虚方法 patch 同为 `TypeLoadException: 接口中的非抽象、非 .cctor 方法`——游戏内绑定以 `GetPatchedMethods` 报告为准），另 8 项为诊断探针期同类伪迹：`Patch_TickManager_TickManagerUpdate_PerfProbe`（ECall；游戏内已实证出数）、`Patch_OverlayDrawer_DrawAllOverlays_PerfProbe`（经 ShaderDatabase cctor 的 ECall）、`Patch_GlowGrid_GlowGridUpdate_PerfProbe`（attr 读取即抛接口 TypeLoad）、`Patch_SkyManager_PerfProbe`/`Patch_PlantFallColors_PerfProbe`/`Patch_WaterInfo_PerfProbe`/`Patch_DesignationManager_PerfProbe`/`Patch_FleckManager_Update_PerfProbe`（均 ECall）；窗口报告里缺席的探针 = 游戏内也没绑上，需复核。探针移除后数字回落。基线变化时只更新当前数字与伪迹清单所在注释，不保留数字演进流水账。
- 最终确认必须包含游戏日志中的 Mod 实例化行与 `GetPatchedMethods` 报告。测试本地构建前先确认游戏实际加载的是刚编译 DLL，而不是 Workshop 旧版本。

## 14. 存档与卸载

- Mod 已发布，任何序列化字段、Scribe 键或 Def 删除/改名都要评估旧档；需要迁移或破坏兼容时必须先告知用户并由用户决定方案。
- 运行时可重建缓存默认不序列化；需要持久化时数据与有效性标志必须成套保存。
- 自定义 Def 的裸字段要显式赋值。`RimExodus_Void.texturePath` 即使游戏本体不渲染也必须存在，第三方小地图会读取它。
- 卸载前必须在 Mod 仍加载时运行“恢复原版兼容模式”，随后立即存档。恢复会删除无缝地块图、用基础快照回填原生图 void 区并移除传送点/隐形岩链接；无快照时只做边界地形降级恢复。
- `RimExodus_SeamlessEnterSpot` 与 `RimExodus_VoidRockLink` 为不可 Destroy Def，恢复时使用 DeSpawn；恢复写 terrain 只能在专用 `Restoring` 旗标范围内放行 void 写入守卫。
- 卸载后的首次读档可能出现残留组件类找不到的一次性红字；原版会回落为空组件，再保存一次即可清除。不要为消除此无害现象重新引入全局 SaveGame 组件剥离 patch。
