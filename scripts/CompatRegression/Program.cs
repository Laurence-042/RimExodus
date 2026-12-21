using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

string game = Environment.GetEnvironmentVariable("RIMWORLD_DIR") ?? @"D:\SteamLibrary\steamapps\common\RimWorld";
AssemblyLoadContext.Default.Resolving += (_, name) => File.Exists(Path.Combine(game, name.Name + ".dll"))
    ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(game, name.Name + ".dll")) : null;
AssemblyLoadContext.Default.Resolving += (_, name) => name.Name == "0Harmony"
    ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Environment.GetEnvironmentVariable("HARMONY_PATH")
        ?? @"D:\SteamLibrary\steamapps\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll") : null;
// The game host is already loaded during real startup; the offline console must load it explicitly.
AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(game, "RimWorld.dll"));
if (args.Contains("dormant-raids")) DormantRaidChecks.Run();
else if (args.Length == 2 && args[0] == "endless-horizon") EndlessHorizonChecks.Run(args[1]);
else if (args.Length == 2 && args[0] == "insectoids") InsectoidsChecks.Run(args[1]);
else Audit.Run(args.Contains("preview-drift"), args.Contains("ref-backend"));

public static class Audit
{
    static List<Thing> ClusterIntercept(IntVec3 center, Map map, MechClusterSketch sketch,
        bool pods, bool assault, string tag) => new();

    static IEnumerable<CodeInstruction> MatchCluster(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var spawn = AccessTools.Method(typeof(MechClusterUtility), nameof(MechClusterUtility.SpawnCluster));
        if (code.Any(i => (i.operand as MethodInfo)?.Name == "MapStandaloneCluster"))
            throw new Exception("Cluster interceptor must run before placement mapping");
        code.Single(i => i.Calls(spawn)).operand = AccessTools.Method(typeof(Audit), nameof(ClusterIntercept));
        return code;
    }

    static void CheckClusterDeployment(Action<bool, string> check)
    {
        var worker = AccessTools.Method(typeof(IncidentWorker_MechCluster), "TryExecuteWorker");
        var interceptor = new Harmony("RimExodus.Tests.ClusterInterceptor");
        var match = AccessTools.Method(typeof(Audit), nameof(MatchCluster));
        try
        {
            interceptor.Patch(worker, transpiler: new HarmonyMethod(match));
            var code = PatchProcessor.GetCurrentInstructions(worker);
            int mapping = code.FindIndex(i => (i.operand as MethodInfo)?.Name == "MapStandaloneCluster");
            int deploy = code.FindIndex(i => i.Calls(AccessTools.Method(typeof(Audit), nameof(ClusterIntercept))));
            check(mapping >= 2 && deploy > mapping + 7 && code[mapping - 2].opcode == OpCodes.Ldloca_S
                && code[mapping - 1].opcode == OpCodes.Ldloc_1 && code[deploy - 7].opcode == OpCodes.Ldloc_2
                && code[deploy - 6].opcode == OpCodes.Ldloc_0,
                "standalone cluster maps center and host before third-party deployment");
        }
        finally { interceptor.Unpatch(worker, match); }
    }

    private sealed class FogProbe
    {
        public static readonly Material DarkFogMat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        public Action Draw = null!;
        [MethodImpl(MethodImplOptions.NoInlining)] public void Update() => Draw();
        [MethodImpl(MethodImplOptions.NoInlining)] public void Soft() => throw new InvalidOperationException("soft fog");
    }

    public static void BestAttackTarget(int value) { }
    public static void BestAttackTarget(string value) { }
    public static bool Global, OnThread, ThrowGetter;
    public static bool ReadGlobal() => ThrowGetter ? throw new InvalidOperationException("Injected getter failure") : Global;
    public static bool ReadThread() => OnThread;
    // Observe the actual patched DrawLayer scope without submitting a mesh to the GPU.
    private sealed class LightingProbe : SectionLayer_LightingOverlay
    {
        public LightingProbe(Section section) : base(section) { }
        public Func<bool> OnVisible;
        public override bool Visible => OnVisible();
    }

    private static void CheckVehicleCandidates(BindingFlags flags, Action<bool, string> check)
    {
        var candidates = typeof(RimExodus.SeamlessVehiclesCompat).GetMethod("SeamCandidates", flags)!;
        var band = new RimExodus.SeamlessPolygonGeometry.SeamBandInfo();
        var origin = new IntVec3(20, 0, 20);
        var corner = origin + new IntVec3(4, 0, 4);
        var shallow = origin + new IntVec3(1, 0, 0);
        var edge = origin + new IntVec3(-1, 0, 0);
        band.TransitionDepth[origin] = 1;
        band.TransitionDepth[corner] = 2;
        band.Band.Add(edge);
        band.Band.Add(shallow);
        IntVec3[] Search(IntVec3 center, int length) =>
            ((IEnumerable<IntVec3>)candidates.Invoke(null, new object[] { center, 4, length, band })!).ToArray();

        var cells = Search(origin, 5);
        check(cells.Length == 4 && cells.Distinct().Count() == 4, "vehicle search skips void and visits each cell once");
        check(cells[0] == origin && cells[1] == corner && cells.Skip(2).Contains(edge),
            "obstructed core retains seam fallback and diagonal corner");
        check(Search(origin, 8)[0] == corner, "larger vehicle prefers deeper core");
        check(Search(edge, 5)[0] == origin, "long vehicle approaches seam from core");
        check(Search(edge, 3)[0] == edge, "small vehicle retains nearest landing");
        check(GenRadial.NumCellsInRadius(0f) == 1 && GenRadial.RadialPattern[0] == IntVec3.Zero,
            "zero-radius VF query visits only requested cell");
    }

    public static void Run(bool drift, bool shared)
    {
        int checks = 0;
        void Check(bool ok, string label) { checks++; if (!ok) throw new Exception(label); }
        var assembly = typeof(RimExodus.RimExodusMod).Assembly;
        const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        CheckSeamlessLayerTopology(assembly, statics, Check, checkHorizon: !drift);
        CheckVehicleCandidates(statics, Check);
        var preview = assembly.GetType("RimExodus.SeamlessMapPreviewCompat", true)!;
        if (!drift)
        {
            CheckRaidContinuity(assembly, statics, Check);
            CheckCastGateComposition(shared, Check);
        }
        bool Read(string name) => (bool)preview.GetProperty(name, statics)!.GetValue(null)!;
        Check(!Read("IsPreviewInFlight") && !Read("IsGeneratingPreviewOnCurrentThread"), "absent MapPreview is inert");
        var harmony = new Harmony("RE.Regression.Compat");
        try
        {
            foreach (string name in new[] { "SeamlessAchtungCompat", "SeamlessPerspectiveShiftCompat", "SeamlessVehiclesCompat", "SeamlessVMFTargetingCompat", "SeamlessVMFDisembarkDiagnostics", "SeamlessVEFCompat", "SeamlessInsectoidsCompat", "SeamlessDMSCompat", "SeamlessGLRiverCompat", "SeamlessSurveillanceCompat" })
            {
                assembly.GetType("RimExodus." + name, true)!.GetMethod("Register", statics)!.Invoke(null, new object[] { harmony });
                Check(!harmony.GetPatchedMethods().Any(), "absent adapter is inert: " + name);
            }
            var vmfTransit = assembly.GetType("RimExodus.SeamlessVMFTransitCompat", true)!;
            vmfTransit.GetMethod("Register", statics)!.Invoke(null, null);
            vmfTransit.GetMethod("BeforeVehicleTransfer", statics)!.Invoke(null, new object[] { null, null });
            Check(!harmony.GetPatchedMethods().Any(), "absent VMF transfer guard is inert");
            var refPreview = typeof(RimExodus.Maps.MapModule).Assembly.GetType("RimExodus.Maps.MapPreviewGenerationPatch", true)!;
            void RegisterPreview() => refPreview.GetMethod("Register", statics)!.Invoke(null, new object[] { harmony });
            RegisterPreview();
            Check(!harmony.GetPatchedMethods().Any(), "absent preview installs no hook");
            var target = LoadPreviewFixture(drift);
            Global = OnThread = true;
            if (drift)
            {
                Check(!Read("IsPreviewInFlight"), "signature drift is contained");
                Check(!Read("IsGeneratingPreviewOnCurrentThread"), "drift remains disabled");
                Console.WriteLine($"{checks} MapPreview signature-drift checks passed (synthetic API fixture).");
                return;
            }
            Check(Read("IsPreviewInFlight") && Read("IsGeneratingPreviewOnCurrentThread"), "late load resolves previous absence");
            OnThread = false;
            Check(Read("IsPreviewInFlight") && !Read("IsGeneratingPreviewOnCurrentThread"), "global and thread status stay distinct");
            Global = false; OnThread = true;
            Check(!Read("IsGeneratingPreviewOnCurrentThread"), "thread-only flag is insufficient");
            RegisterPreview(); RegisterPreview();
            var info = Harmony.GetPatchInfo(target);
            Check(info.Prefixes.Count(p => p.owner == harmony.Id) == 1 && info.Finalizers.Count(p => p.owner == harmony.Id) == 1,
                "manual preview registration retries absence and is idempotent");
            ThrowGetter = true;
            Check(!Read("IsPreviewInFlight"), "getter failure contained");
            ThrowGetter = false; Global = true;
            Check(!Read("IsPreviewInFlight"), "failed getter does not flood retries");

            // Real PatchAll, not a mirror of Harmony's discovery rules. Manual helpers must be ignored.
            if (shared)
            {
                assembly.GetType("RimExodus.SeamlessFramework", true)!.GetField("<Enabled>k__BackingField", statics)!.SetValue(null, true);
                typeof(RimExodus.Maps.MapModule).GetMethod("InstallCorePatches", statics)!.Invoke(null, new object[] { harmony });
                typeof(RimExodus.Maps.MapCombatModule).GetMethod("InstallCombatPatches", statics)!.Invoke(null, new object[] { harmony });
            }
            harmony.PatchAll(assembly);
            var lightingMap = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            lightingMap.info = new MapInfo { Size = new IntVec3(20, 1, 20) };
            var plan = new RimExodus.Maps.MapRenderPlan(lightingMap,
                Matrix4x4.identity, default, new RimExodus.Maps.MapRenderOptions { Lighting = RimExodus.Maps.MapLightingMode.Continuous });
            var selectClip = AccessTools.Method(plan.GetType(), "SelectClip")
                .CreateDelegate<Func<RimExodus.Maps.MapDrawCommand, bool?>>(plan);
            var lighting = (LightingProbe)RuntimeHelpers.GetUninitializedObject(typeof(LightingProbe));
            SurfaceLayoutChecks.Run(plan, Check);
            var currentLayer = AccessTools.Property(plan.GetType(), "CurrentLayer");
            lighting.OnVisible = () =>
            {
                Check((currentLayer.GetValue(plan) != null) == shared, "RE selects the lighting region inside the REF layer scope");
                return false;
            };
            lighting.DrawLayer();
            Check(currentLayer.GetValue(plan) == null, "other submissions retain automatic clipping");
            lighting.OnVisible = () => throw new InvalidOperationException("lighting probe");
            try { lighting.DrawLayer(); }
            catch (InvalidOperationException ex) when (ex.Message == "lighting probe") { }
            Check(currentLayer.GetValue(plan) == null, "failed lighting draw restores automatic clipping");
            var environment = assembly.GetType("RimExodus.SeamlessEnvironmentOverlays", true)!;
            var scopeType = plan.GetType().Assembly.GetType("RimExodus.Maps.MapRenderScope", true)!;
            var scope = RuntimeHelpers.GetUninitializedObject(scopeType);
            AccessTools.Field(scopeType, "Plan").SetValue(scope, plan);
            var currentScope = AccessTools.Field(scopeType, "current");
            var probe = new FogProbe();
            foreach (var (method, prefix) in new[] { ("Update", "HardFog"), ("Soft", "Prefix") })
                harmony.Patch(AccessTools.Method(typeof(FogProbe), method), new HarmonyMethod(environment, prefix),
                    finalizer: new HarmonyMethod(environment, "Finalizer"));
            probe.Draw = () =>
            {
                Check(plan.ClipEnvironment.enabled && ReferenceEquals(plan.ClipEnvironment.only, FogProbe.DarkFogMat)
                    && selectClip(default) == false, "Hard fog excludes unrelated submissions");
                try { probe.Soft(); }
                catch (InvalidOperationException ex) when (ex.Message == "soft fog") { }
                Check(ReferenceEquals(plan.ClipEnvironment.only, FogProbe.DarkFogMat), "Failed nested fog restores material filter");
            };
            currentScope.SetValue(null, scope);
            try { probe.Update(); }
            finally { currentScope.SetValue(null, null); }
            Check(!plan.ClipEnvironment.enabled, "Fog scope restores unselected terrain");
            foreach (var method in new[]
            {
                AccessTools.Method(typeof(IncidentWorker_Raid), nameof(IncidentWorker_Raid.TryGenerateRaidInfo)),
                AccessTools.Method(typeof(IncidentWorker_MechCluster), "TryExecuteWorker")
            })
                Check(Harmony.GetPatchInfo(method).Transpilers.Any(p => p.owner == harmony.Id
                    && p.PatchMethod.DeclaringType?.Assembly == assembly),
                    "direct raid generation transpiler bound: " + method.DeclaringType!.Name + "." + method.Name);
            CheckClusterDeployment(Check);
            var raidExecute = AccessTools.Method(typeof(IncidentWorker_Raid), "TryExecuteWorker");
            var raidExecutePatches = Harmony.GetPatchInfo(raidExecute);
            Check(!raidExecutePatches.Transpilers.Any(p => p.owner == harmony.Id
                    && p.PatchMethod.DeclaringType?.Assembly == assembly),
                "raid execution keeps its original method body");
            var makeLords = AccessTools.Method(typeof(RaidStrategyWorker), nameof(RaidStrategyWorker.MakeLords));
            var makeLordsPatches = Harmony.GetPatchInfo(makeLords);
            Check(makeLordsPatches.Prefixes.Any(p => p.owner == harmony.Id
                    && p.PatchMethod.DeclaringType?.Assembly == assembly)
                && makeLordsPatches.Postfixes.Any(p => p.owner == harmony.Id
                    && p.PatchMethod.DeclaringType?.Assembly == assembly),
                "native Lord creation is redirected only at the strategy boundary");
            var mechMakeLords = AccessTools.Method(typeof(RaidStrategyWorker_SiegeMechanoid),
                nameof(RaidStrategyWorker.MakeLords));
            var mechMakeLordsPatches = Harmony.GetPatchInfo(mechMakeLords);
            Check(mechMakeLordsPatches == null || !mechMakeLordsPatches.Prefixes.Any(p => p.owner == harmony.Id
                    && p.PatchMethod.DeclaringType?.Assembly == assembly),
                "mech-cluster empty MakeLords override is not intercepted");
            // Caravan entry: the enterMode overload must stay intercepted. The hexagon-safe fallback and the
            // transfer-spot placement used mid-retrofit both live in this prefix.
            var caravanEnter = AccessTools.Method(typeof(CaravanEnterMapUtility), nameof(CaravanEnterMapUtility.Enter), new[]
            {
                typeof(Caravan), typeof(Map), typeof(CaravanEnterMode), typeof(CaravanDropInventoryMode),
                typeof(bool), typeof(Predicate<IntVec3>)
            });
            Check(Harmony.GetPatchInfo(caravanEnter).Prefixes.Any(p => p.owner == harmony.Id
                && p.PatchMethod.DeclaringType?.Assembly == assembly), "caravan entry mode overload is intercepted");
            var projectileOwner = shared ? typeof(RimExodus.Maps.MapModule).Assembly : assembly;
            Check(harmony.GetPatchedMethods().Any(method => method.DeclaringType == typeof(Projectile)
                    && method.Name == "TickInterval" && Harmony.GetPatchInfo(method).Prefixes
                        .Any(patch => patch.owner == harmony.Id && patch.PatchMethod.DeclaringType!.Assembly == projectileOwner)),
                "vanilla mortar projectiles retain the active backend's seam handoff");
            CheckSplitRaidDefeat(assembly, Check);
            RaidTransitChecks.Run(assembly, Check);
            CrossMapRaidChecks.Run(assembly, shared, Check);
            if (shared)
            {
                var callbacks = harmony.GetPatchedMethods().Select(Harmony.GetPatchInfo).SelectMany(p =>
                    p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers))
                    .Where(p => p.owner == harmony.Id).Select(p => p.PatchMethod.DeclaringType).ToHashSet();
                Check(!assembly.GetTypes().Where(t => t.GetMethod("UseLegacyBackend", statics) != null).Any(callbacks.Contains),
                    "REF mode excludes legacy combat callbacks");
                Check(callbacks.Any(t => t!.GetCustomAttributes(false).Any(a => a.GetType().Name == "CombatPatchAttribute")),
                    "REF mode installs shared combat callbacks");
            }
            Check(!harmony.GetPatchedMethods().Select(Harmony.GetPatchInfo).SelectMany(p =>
                p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers))
                .Any(p => p.owner == harmony.Id && p.PatchMethod.DeclaringType != refPreview
                    && !Attribute.IsDefined(p.PatchMethod.DeclaringType!, typeof(HarmonyPatch))), "automatic scan excludes unannotated helpers");
            typeof(RimExodus.RimExodusMod).GetMethod("RegisterManualPatches", statics)!.Invoke(null, new object[] { harmony });
            foreach (string name in new[] { "FindRoadExitCell", "ApplyDistanceField", "RefinePath", "GetMapEdgeNodes" })
                Check(harmony.GetPatchedMethods().Any(m => m.Name == name), "manual hook bound: " + name);
            RiverSeamChecks.Run(assembly, harmony, Check);
            Check(harmony.GetPatchedMethods().Count(m => m.Name == "TryFindRandomEdgeCellWith") == 2, "both manual edge overloads bound");
            var binder = assembly.GetType("RimExodus.SeamlessPatchBinding", true)!.GetMethod("TryBind", statics)!;
            bool Attempt(Func<MethodBase> lookup) => (bool)binder.Invoke(null, new object[] {
                harmony, "injected missing target", lookup, typeof(Audit), nameof(ReadThread), false })!;
            Check(!Attempt(() => null!), "missing manual target contained");
            Check(!Attempt(() => throw new AmbiguousMatchException("Injected lookup drift")), "lookup failure contained before Patch");
            CheckAchtungHook(assembly, harmony, Check);
            CheckVmfTargetingHook(assembly, harmony, Check);
            foreach (var adapter in new[] { assembly.GetType("RimExodus.SeamlessCombatExtendedCompat", true)!,
                typeof(RimExodus.Maps.MapModule).Assembly.GetType("RimExodus.Maps.CombatExtendedBridge", true)! })
            {
                var ready = adapter.GetField("initialized", statics)!;
                object previous = ready.GetValue(null)!;
                int before = harmony.GetPatchedMethods().Count();
                try
                {
                    ready.SetValue(null, true);
                    // Ambiguous finder lookup throws before TryPatch. Execute the real deferred guard.
                    adapter.GetMethod("RegisterDeferredHooks", statics)!.Invoke(null, new object[] { harmony, null!, null!, typeof(Audit) });
                    Check(harmony.GetPatchedMethods().Count() == before, "deferred CE signature failure contained: " + adapter.Name);
                }
                finally { ready.SetValue(null, previous); }
            }
            int gameMethods = harmony.GetPatchedMethods().Count(m => m.Module.Assembly != target.Module.Assembly);
            Console.WriteLine($"{checks} compatibility checks passed ({(shared ? "REF" : "legacy")}); automatic/manual hooks bound {gameMethods} game methods plus one preview fixture. No game launched.");
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    private static void CheckRaidContinuity(Assembly assembly, BindingFlags statics, Action<bool, string> check)
    {
        var continuity = assembly.GetType("RimExodus.SeamlessRaidContinuity", true)!;
        var canPursue = continuity.GetMethod("IsPursuitPhase", statics)!.CreateDelegate<Func<Lord, bool>>();
        var toilField = AccessTools.Field(typeof(Lord), "curLordToil");
        var jobField = AccessTools.Field(typeof(Lord), "curJob");
        var lord = new Lord();
        var original = new LordJob_AssaultColony(null, canTimeoutOrFlee: false);
        jobField.SetValue(lord, original);
        toilField.SetValue(lord, new LordToil_AssaultColony());
        check(canPursue(lord), "an active assault is portable without a faction");

        jobField.SetValue(lord, new LordJob_AssistColony());
        toilField.SetValue(lord, RuntimeHelpers.GetUninitializedObject(typeof(LordToil_HuntEnemies)));
        check(canPursue(lord), "native allied hunting may pursue when it has a real enemy target");
        toilField.SetValue(lord, new LordToil_ExitMap());
        check(!canPursue(lord), "an allied exit stage cannot start pursuing");
        jobField.SetValue(lord, original);

        toilField.SetValue(lord, new LordToil_AssaultColonySappers());
        check(!canPursue(lord), "active construction targets anchor sappers to their map");
        toilField.SetValue(lord, new LordToil_AssaultColonyBreaching());
        check(!canPursue(lord), "an active breaching grid anchors the squad to its map");
        jobField.SetValue(lord, new LordJob_Siege());
        toilField.SetValue(lord, new LordToil_Siege(IntVec3.Zero, 60f));
        check(!canPursue(lord), "an active siege remains attached to its emplacements");
        var attack = new LordToil_AssaultColony();
        toilField.SetValue(lord, attack);
        check(canPursue(lord), "a siege squad can pursue after switching to the assault subgraph");

        jobField.SetValue(lord, new LordJob_ChimeraAssault());
        toilField.SetValue(lord, new LordToil_ChimeraAttack());
        check(canPursue(lord), "a chimera's combat phase is portable");
        toilField.SetValue(lord, new LordToil_ChimeraStalk());
        check(!canPursue(lord), "stalking cannot issue a pursuit grant");

        jobField.SetValue(lord, RuntimeHelpers.GetUninitializedObject(typeof(LordJob_PsychicRitualRepeating)));
        toilField.SetValue(lord, new LordToil_DefendPoint(IntVec3.Zero, 10f));
        check(!canPursue(lord), "ritual defenders remain on the ritual map");
        toilField.SetValue(lord, new LordToil_AssaultColony());
        check(canPursue(lord), "post-ritual assault is portable while its original controller stays anchored");
        jobField.SetValue(lord, RuntimeHelpers.GetUninitializedObject(typeof(LordJob_HateChant)));
        toilField.SetValue(lord, new LordToil_HateChant());
        check(!canPursue(lord), "active chants cannot issue pursuit grants");
        toilField.SetValue(lord, new LordToil_AssaultColony());
        check(canPursue(lord), "chanters can pursue after the chant has ended");

        var outerSpawn = assembly.GetType("RimExodus.SeamlessRaidOuterSpawn", true)!;
        var usesNativeEntry = outerSpawn
            .GetMethod("UsesNativeEntry", statics)!.CreateDelegate<Func<RaidStrategyDef, bool>>();
        check(usesNativeEntry(new RaidStrategyDef { workerClass = typeof(RaidStrategyWorker_PsychicRitualSiege) }),
            "psychic ritual siege keeps native entry");
        check(!usesNativeEntry(new RaidStrategyDef { workerClass = typeof(RaidStrategyWorker_SiegeMechanoid) }),
            "MechClusterDrop can materialize its complete cluster on a neighboring host");
        check(!usesNativeEntry(new RaidStrategyDef { workerClass = typeof(RaidStrategyWorker_Siege) }),
            "ordinary walking siege can choose a neighboring camp");
        check(!usesNativeEntry(new RaidStrategyDef { workerClass = typeof(RaidStrategyWorker_StageThenAttack) }),
            "staged walking raids can select a neighboring arrival map");
        check(!usesNativeEntry(new RaidStrategyDef { workerClass = typeof(RaidStrategyWorker_ImmediateAttackBreaching) }),
            "breachers can march to their attacked map");
        CheckRaidEntryPreferences(outerSpawn, statics, usesNativeEntry, check);

        var directSpawn = assembly.GetType("RimExodus.SeamlessRaidDirectSpawn", true)!;
        var rayExit = directSpawn.GetMethod("TryRayExit", statics)!;
        var square = new List<Vector2>
        {
            new(-10f, -10f), new(10f, -10f), new(10f, 10f), new(-10f, 10f)
        };
        object[] sourceRay = { square, Vector2.zero, Vector2.right, -1, null, null };
        check((bool)rayExit.Invoke(null, sourceRay)! && (int)sourceRay[5]! == 1
            && Vector2.Distance((Vector2)sourceRay[4]!, new Vector2(10f, 0f)) < 0.001f,
            "native direction reaches the attacked map's selected seam");
        object[] hostRay = { square, new Vector2(-9.95f, 0f), Vector2.right, 3, null, null };
        check((bool)rayExit.Invoke(null, hostRay)! && (int)hostRay[5]! == 1,
            "the same ray crosses the host and ignores its shared seam");
        var qFar = (Vector2)hostRay[4]!;
        var mapped = qFar + (new Vector2(-10f, 0f) - qFar).normalized * 2f;
        check(Vector2.Distance(mapped, new Vector2(8f, 0f)) < 0.001f,
            "far-side mapping preserves the native point's two-cell inward depth");

        var forDestination = typeof(RimExodus.LordJob_SeamlessRaidMarch).GetMethod("ForDestination",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        const int attackedTile = 123;
        var target = new PlanetTile(attackedTile, -1);
        var neighbor = new PlanetTile(124, -1);
        foreach (var sappers in new[] { true, false })
        {
            var march = new RimExodus.LordJob_SeamlessRaidMarch(null, attackedTile, "raid-fixture",
                sappers, !sappers, false, false, false, marching: true);
            check(forDestination.Invoke(march, new object[] { null!, neighbor }) == march
                && march.CreateGraph().StartingToil is LordToil_AssaultColony, "march uses regular combat on the host map");
            var attackJob = (RimExodus.LordJob_SeamlessRaidMarch)forDestination.Invoke(march, new object[] { null!, target })!;
            var expectedPhase = sappers ? typeof(LordToil_AssaultColonySappers) : typeof(LordToil_AssaultColonyBreaching);
            check(!attackJob.Marching && attackJob.CreateGraph().StartingToil.GetType() == expectedPhase,
                "only arrival on the attacked tile activates " + expectedPhase.Name);
            check(forDestination.Invoke(attackJob, new object[] { null!, neighbor }) == attackJob
                && forDestination.Invoke(attackJob, new object[] { null!, target }) == attackJob,
                "an operational squad does not reset when moving away or back");
        }

        var previousGame = Current.Game;
        try
        {
            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            Current.Game = game;
            var component = Activator.CreateInstance(continuity, game)!;
            Map MakeMap()
            {
                var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
                map.events = new MapEvents(map);
                map.lordManager = new LordManager(map);
                return map;
            }
            var source = MakeMap();
            var destination = MakeMap();
            lord.lordManager = destination.lordManager;
            destination.lordManager.lords.Add(lord);
            var stagingJob = new LordJob_StageThenAttack(null, new IntVec3(4, 0, 7), 259);
            var stagingToil = new LordToil_Stage(new IntVec3(4, 0, 7));
            var graph = new StateGraph();
            graph.AddToil(stagingToil);
            graph.AddToil(attack);
            AccessTools.Field(typeof(Lord), "graph").SetValue(lord, graph);
            jobField.SetValue(lord, stagingJob);
            toilField.SetValue(lord, stagingToil);
            lord.ticksInToil = 167;
            lord.numPawnsLostViolently = 2;
            lord.numPawnsEverGained = 7;
            lord.questTags = new List<string> { "raid-quest" };
            lord.inSignalLeave = "raid-leave";
            lord.loadID = 211;

            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            check(!canPursue(lord), "a staged raid does not allow a premature pursuit");
            continuity.GetMethod("RegisterDirectSquad", instance)!
                .Invoke(component, new object[] { lord, source, null! });
            var registered = (IDictionary)AccessTools.Field(continuity, "byLord").GetValue(component)!;
            var registeredSquad = registered[lord]!;
            check((Map)AccessTools.Field(registeredSquad.GetType(), "AttackedMap").GetValue(registeredSquad)! == source,
                "direct registration records the attacked map without moving the authority");
            check(source.lordManager.lords.Count == 0 && destination.lordManager.lords.Single() == lord,
                "direct registration leaves the native Lord on its generation map");
            check(lord.LordJob == stagingJob && lord.Graph == graph && lord.CurLordToil == stagingToil && lord.ticksInToil == 167,
                "direct registration retains the running graph, exact phase and elapsed time");
            check(stagingToil.FlagLoc == new IntVec3(4, 0, 7)
                && (IntVec3)AccessTools.Field(typeof(LordJob_StageThenAttack), "stageLoc").GetValue(stagingJob)! == new IntVec3(4, 0, 7)
                && (int)AccessTools.Field(typeof(LordJob_StageThenAttack), "raidSeed").GetValue(stagingJob)! == 259,
                "the host-native staging coordinates and raid seed stay unchanged");
            check(lord.numPawnsLostViolently == 2 && lord.numPawnsEverGained == 7,
                "direct registration preserves the original squad casualty denominator and losses");
            check(lord.loadID == 211 && lord.questTags.Single() == "raid-quest" && lord.inSignalLeave == "raid-leave",
                "the original quest receiver keeps its identity, tags and leave signal");
            toilField.SetValue(lord, attack);
            check(canPursue(lord), "the staged squad can pursue after switching to native assault");

            var siegeSource = MakeMap();
            var siegeHost = MakeMap();
            var siegeLord = new Lord { lordManager = siegeHost.lordManager, loadID = 212, ticksInToil = 50 };
            siegeHost.lordManager.lords.Add(siegeLord);
            var oldCamp = new IntVec3(12, 0, 14);
            const float budget = 96f;
            var siegeJob = new LordJob_Siege(null, oldCamp, budget);
            var travel = new LordToil_Travel(oldCamp);
            var siege = new LordToil_Siege(oldCamp, budget);
            var siegeGraph = new StateGraph();
            siegeGraph.AddToil(travel);
            siegeGraph.AddToil(siege);
            AccessTools.Field(typeof(Lord), "graph").SetValue(siegeLord, siegeGraph);
            jobField.SetValue(siegeLord, siegeJob);
            toilField.SetValue(siegeLord, travel);

            var siegeData = (LordToilData_Siege)siege.data;
            check(!canPursue(siegeLord), "siege travel does not allow premature pursuit");
            continuity.GetMethod("RegisterDirectSquad", instance)!
                .Invoke(component, new object[] { siegeLord, siegeSource, null! });
            check(siegeSource.lordManager.lords.Count == 0 && siegeHost.lordManager.lords.Single() == siegeLord
                && siegeLord.Graph == siegeGraph && siegeLord.CurLordToil == travel && siegeLord.ticksInToil == 50,
                "neighbor siege is created on its final host with the original Lord, graph and travel clock");
            check(travel.FlagLoc == oldCamp && siege.FlagLoc == oldCamp && siegeData.blueprintPoints == budget
                && (IntVec3)AccessTools.Field(typeof(LordJob_Siege), "siegeSpot").GetValue(siegeJob)! == oldCamp
                && (float)AccessTools.Field(typeof(LordJob_Siege), "blueprintPoints").GetValue(siegeJob)! == budget,
                "host-native travel, artillery construction and saved job share one camp without rerolling its budget");
            toilField.SetValue(siegeLord, siege);
            check(!canPursue(siegeLord), "an established siege remains a map-bound phase");
        }
        finally { Current.Game = previousGame; }
    }

    private static void CheckRaidEntryPreferences(Type outerSpawn, BindingFlags statics,
        Func<RaidStrategyDef, bool> usesNativeEntry, Action<bool, string> check)
    {
        var set = outerSpawn.GetMethod("SetEntryPreference", statics)!;
        var read = outerSpawn.GetMethod("EntryPreference", statics)!;
        var scopeType = set.GetParameters()[1].ParameterType;
        var preferenceType = set.GetParameters()[3].ParameterType;
        var settingsField = AccessTools.Field(typeof(RimExodus.RimExodusMod), "<Settings>k__BackingField");
        var previous = settingsField.GetValue(null);
        var settings = new RimExodus.RimExodusSettings();
        settings.raidOuterSpawnLocalIncidents.Add("fixture");
        settingsField.SetValue(null, settings);
        string Read(string scope) => read.Invoke(null, new[] { settings, Enum.Parse(scopeType, scope), "fixture" })!.ToString()!;
        void Set(string scope, string value) => set.Invoke(null, new[] { settings, Enum.Parse(scopeType, scope),
            "fixture", Enum.Parse(preferenceType, value) });
        try
        {
            var strategy = new RaidStrategyDef { defName = "fixture", workerClass = typeof(RaidStrategyWorker_SiegeMechanoid) };
            var isMapBound = outerSpawn.GetMethod("IsStrategyMapBound", statics)!.CreateDelegate<Func<RaidStrategyDef, bool>>();
            var nativeReason = outerSpawn.GetMethod("ResolvedNativeReason", statics)!.CreateDelegate<Func<IncidentParms, string>>();
            var arrival = new PawnsArrivalModeDef { defName = "fixture", walkIn = true,
                workerClass = typeof(PawnsArrivalModeWorker_EdgeWalkIn) };
            var parms = new IncidentParms { raidStrategy = strategy, raidArrivalMode = arrival };
            check(Read("Incident") == "Native" && Read("Strategy") == "Default", "old incident preferences keep their scope");
            Set("Strategy", "Outer");
            check(!usesNativeEntry(strategy) && !isMapBound(strategy) && Read("Incident") == "Native",
                "mech-cluster drops can choose a neighboring generation host");
            Set("Arrival", "Native");
            check(Read("Arrival") == "Native" && nativeReason(parms)?.Contains("configured") == true,
                "a resolved walk-in arrival can independently request vanilla placement and name the reason");
            Set("Arrival", "Outer");
            arrival.walkIn = false;
            arrival.workerClass = typeof(PawnsArrivalModeWorker_ClusterDrop);
            check(nativeReason(parms) == null,
                "an explicitly enabled mech-cluster drop can use neighboring placement");
            Set("Arrival", "Default");
            check(nativeReason(parms)?.Contains("defaults to native") == true,
                "air arrivals remain native by default until the player enables them");
            settings.logCombat = true;
            check(RimExodus.RimExodusLog.Enabled(RimExodus.RimExodusLogModule.Combat)
                && !RimExodus.RimExodusLog.Enabled(RimExodus.RimExodusLogModule.CombatExtended),
                "raid messages use the cross-map combat switch independently of the CE switch");
            outerSpawn.GetMethod("ResetEntryPreferences", statics)!.Invoke(null, new object[] { settings });
            check(!usesNativeEntry(strategy) && Read("Incident") == "Default" && Read("Arrival") == "Default",
                "reset restores each raid entry default and clears legacy overrides");
            strategy.workerClass = typeof(RaidStrategyWorker_Siege);
            Set("Strategy", "Native");
            check(usesNativeEntry(strategy), "players can opt ordinary siege back into native entry");
            outerSpawn.GetMethod("ResetEntryPreferences", statics)!.Invoke(null, new object[] { settings });
            check(!usesNativeEntry(strategy), "reset restores neighboring entry for ordinary siege");
        }
        finally { settingsField.SetValue(null, previous); }
    }

    private static void CheckSplitRaidDefeat(Assembly assembly, Action<bool, string> check)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var continuity = assembly.GetType("RimExodus.SeamlessRaidContinuity", true)!;
        var detach = continuity.GetMethod("DetachForHandoff", instance)!;
        var arrive = continuity.GetMethod("Arrive", instance)!;
        var previousGame = Current.Game;
        var previousHunt = DutyDefOf.HuntEnemiesIndividual;
        var previousExit = DutyDefOf.ExitMapBest;
        var previousLanguage = LanguageDatabase.activeLanguage;
        var previousDefaultLanguage = LanguageDatabase.defaultLanguage;
        var prefsField = AccessTools.Field(typeof(Prefs), "data");
        var previousPrefs = prefsField.GetValue(null);
        try
        {
            var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
            game.signalManager = new SignalManager();
            game.uniqueIDsManager = new UniqueIDsManager();
            game.tickManager = new TickManager();
            game.components = new List<GameComponent>();
            Current.Game = game;
            var component = (GameComponent)Activator.CreateInstance(continuity, game)!;
            var receiver = new RaidSignalReceiver();
            game.signalManager.RegisterReceiver(receiver);

            Map MakeMap()
            {
                var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
                map.events = new MapEvents(map);
                map.lordManager = new LordManager(map);
                map.deferredSpawner = new DeferredSpawner(map);
                map.attackTargetsCache = new AttackTargetsCache(map);
                return map;
            }
            Pawn MakePawn(int id)
            {
                var pawn = (Pawn)RuntimeHelpers.GetUninitializedObject(typeof(Pawn));
                pawn.def = new ThingDef { defName = "RaidFixturePawn" };
                pawn.kindDef = new PawnKindDef { combatPower = 140f };
                pawn.thingIDNumber = id;
                pawn.mindState = (Pawn_MindState)RuntimeHelpers.GetUninitializedObject(typeof(Pawn_MindState));
                return pawn;
            }

            var source = MakeMap();
            var destination = MakeMap();
            var localPawn = MakePawn(1);
            var pursuer = MakePawn(2);
            var secondPursuer = MakePawn(3);
            var lord = LordMaker.MakeNewLord(new Faction { def = new FactionDef { autoFlee = false } },
                new LordJob_GorehulkAssault(), source, new[] { localPawn, pursuer, secondPursuer });
            lord.questTags = new List<string> { "raid-fixture" };
            lord.ticksInToil = 514;
            var graph = lord.Graph;
            var originalLootThreshold = StealAIUtility.StartStealingMarketValueThreshold(lord);
            var squad = detach.Invoke(component, new object[] { lord, pursuer, true });
            arrive.Invoke(component, new[] { squad, pursuer, destination, lord.LordJob, (object)0, true });
            detach.Invoke(component, new object[] { lord, secondPursuer, true });
            arrive.Invoke(component, new[] { squad, secondPursuer, destination, lord.LordJob, (object)0, true });
            var local = pursuer.GetLord();
            check(local != lord && local == secondPursuer.GetLord() && local.Map == destination
                && local.LordJob.GetType() == lord.LordJob.GetType(),
                "split raid preserves native local orders under the original squad");
            check(StealAIUtility.StartStealingMarketValueThreshold(lord) == originalLootThreshold,
                "the native loot threshold still counts the full active squad");
            local.LordTick();
            check(local.ticksInToil == lord.ticksInToil && lord.ticksInToil == 514 && lord.numPawnsEverGained == 3,
                "a detachment uses the squad clock and does not count transfers as reinforcements");
            local.Notify_PawnLost(secondPursuer, PawnLostCondition.Killed);
            check(lord.numPawnsLostViolently == 1 && receiver.Defeats == 0,
                "a detachment reports real casualties to the original squad");

            lord.Notify_PawnLost(localPawn, PawnLostCondition.Killed);
            check(receiver.Defeats == 0 && source.lordManager.lords.Contains(lord),
                "the original map clearing does not emit defeat while a detachment remains");
            component.GameComponentTick();
            check(pursuer.GetLord() == lord && lord.Map == destination && lord.Graph == graph
                && lord.numPawnsLostViolently == 2, "remaining members regain the same authority and casualty count");
            lord.Notify_PawnLost(pursuer, PawnLostCondition.Killed);
            check(receiver.Defeats == 1, "real squad defeat emits the original quest signal exactly once");

            DutyDefOf.HuntEnemiesIndividual = new DutyDef();
            DutyDefOf.ExitMapBest = new DutyDef();
            var fixtureLanguage = new LoadedLanguage("English");
            AccessTools.Field(typeof(LoadedLanguage), "workerInt").SetValue(fixtureLanguage, new LanguageWorker_English());
            AccessTools.Field(typeof(LoadedLanguage), "dataIsLoaded").SetValue(fixtureLanguage, true);
            LanguageDatabase.activeLanguage = LanguageDatabase.defaultLanguage = fixtureLanguage;
            prefsField.SetValue(null, new PrefsData());
            var ally = MakePawn(4);
            var allyFaction = new Faction { def = new FactionDef { autoFlee = false }, Name = "Fixture allies" };
            var alliedLord = LordMaker.MakeNewLord(allyFaction,
                new LordJob_AssistColony(allyFaction, new IntVec3(7, 0, 9)), source, new[] { ally });
            var allies = detach.Invoke(component, new object[] { alliedLord, ally, true });
            check(allies != null, "the native allied hunt phase can keep its squad during pursuit");
            arrive.Invoke(component, new[] { allies, ally, destination, alliedLord.LordJob, (object)0, true });
            var alliedLocal = ally.GetLord();
            check(alliedLocal != alliedLord && alliedLord.Map == source && alliedLocal.Map == destination
                && ally.mindState.duty.def == DutyDefOf.HuntEnemiesIndividual
                && !ally.mindState.duty.focusSecond.IsValid,
                "allied pursuit rebuilds native hunt duty without carrying the source rally coordinates");
            alliedLord.GotoToil(alliedLord.Graph.lordToils.First(toil => toil is LordToil_ExitMap));
            check(alliedLocal.CurLordToil is LordToil_ExitMap && ally.mindState.duty.def == DutyDefOf.ExitMapBest
                && alliedLord.numPawnsEverGained == 1 && alliedLord.numPawnsLostViolently == 0,
                "the original allied Lord can order a remote pawn to exit through its local duty");
        }
        finally
        {
            DutyDefOf.HuntEnemiesIndividual = previousHunt;
            DutyDefOf.ExitMapBest = previousExit;
            LanguageDatabase.activeLanguage = previousLanguage;
            LanguageDatabase.defaultLanguage = previousDefaultLanguage;
            prefsField.SetValue(null, previousPrefs);
            Current.Game = previousGame;
        }
    }

    private sealed class RaidSignalReceiver : ISignalReceiver
    {
        internal int Defeats;

        public void Notify_SignalReceived(Signal signal)
        {
            if (signal.tag == "raid-fixture.AllEnemiesDefeated") Defeats++;
        }
    }

    internal static void CheckSeamlessLayerTopology(Assembly assembly, BindingFlags statics, Action<bool, string> check,
        bool checkHorizon = false, Action<Map> checkHexMap = null)
    {
        var previous = Current.Game;
        T Allocate<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        void Set<T>(T instance, string field, object value) where T : class
            => AccessTools.Field(typeof(T), field).SetValue(instance, value);

        Map MakeMap(PlanetTile tile, MapParent parent)
        {
            Set<WorldObject>(parent, "tile", tile);
            var map = Allocate<Map>();
            map.info = new MapInfo { parent = parent, Size = new IntVec3(32, 1, 32) };
            var manager = new RimExodus.SeamlessTileManager(map);
            map.components = new List<MapComponent> { manager };
            Set(manager, "ProviderMapPrepared", true);
            return map;
        }

        try
        {
            var game = Allocate<Game>();
            var world = Allocate<World>();
            var grid = Allocate<WorldGrid>();
            var surface = Allocate<SurfaceLayer>();
            var seabed = Allocate<SurfaceLayer>();
            var layerDef = new PlanetLayerDef { defName = "Regression_Seabed" };
            using var offsets = new NativeArray<int>(3, Allocator.Persistent);
            Set<PlanetLayer>(seabed, "tileIDToNeighbors_offsets", offsets);
            Set<PlanetLayer>(surface, "isRootSurface", true);
            Set<PlanetLayer>(seabed, "layerId", 2);
            Set<PlanetLayer>(seabed, "def", layerDef);
            Set(grid, "surface", surface);
            Set(grid, "planetLayers", new Dictionary<int, PlanetLayer> { [0] = surface, [2] = seabed });
            world.grid = grid;
            world.worldObjects = new WorldObjectsHolder();
            Set(game, "worldInt", world);
            Current.Game = game;

            var surfaceMap = MakeMap(new PlanetTile(1, surface), Allocate<RimExodus.MapParent_SeamlessTile>());
            var source = MakeMap(new PlanetTile(0, seabed), Allocate<MapParent>());
            var target = MakeMap(new PlanetTile(1, seabed), Allocate<MapParent>());
            Set(game, "maps", new List<Map> { surfaceMap, source, target });
            game.components = new List<GameComponent> { new RimExodus.Maps.MapRuntime(game) };
            var provider = new RegressionLayerProvider();
            check(RimExodus.SeamlessMapProviders.Register(layerDef, provider), "custom layer can register");
            void CheckCenters()
            {
                var geometry = typeof(RimExodus.SeamlessPolygonGeometry);
                var build = AccessTools.Method(geometry, "BuildSeamBand", new[] { typeof(PlanetTile), typeof(int) })
                    .CreateDelegate<Func<PlanetTile, int, RimExodus.SeamlessPolygonGeometry.SeamBandInfo>>();
                var isVoid = AccessTools.Method(geometry, "IsVoidCell", new[] {
                    typeof(RimExodus.SeamlessPolygonGeometry.SeamBandInfo), typeof(PlanetTile), typeof(int), typeof(IntVec3) });
                var band = build(source.Tile, 32);
                var owns = AccessTools.Method(band.GetType(), "ContainsCenter").CreateDelegate<Func<IntVec3, bool>>(band);
                var vertices = provider.GetFootprint(source.Tile, 32).ToList();
                bool Matches(IntVec3 c)
                {
                    bool inside = RimExodus.SeamlessPolygonGeometry.ContainsPoint(vertices, 32, c);
                    bool hole = (bool)isVoid.Invoke(null, new object[] { band, source.Tile, 32, c })!;
                    return owns(c) == inside && hole == (!inside && !band.Band.Contains(c))
                        && hole == band.OuterStripDepth.ContainsKey(c)
                        && (inside && !band.Band.Contains(c)) == band.TransitionDepth.ContainsKey(c);
                }
                check(new CellRect(0, 0, 32, 32).All(Matches) && band.DiscreteEdge.Any(owns)
                    && band.DiscreteEdge.Any(c => !owns(c)) && !owns(new IntVec3(-1, 0, 12))
                    && !owns(new IntVec3(32, 0, 12)) && build(source.Tile, 32) == band,
                    "cached centers match polygon, both edge sides, void and depth domains across the map");
            }
            CheckCenters();
            source.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(1, target.Parent, provider.Offset);
            target.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(0, source.Parent, -provider.Offset);
            check(!RimExodus.SeamlessTileRegistry.TryGetOwnerNeighbor(source, new IntVec3(27, 0, 16), out _, out _)
                && RimExodus.SeamlessTileRegistry.TryGetOwnerNeighbor(source, new IntVec3(28, 0, 16), out var owner, out var localCell)
                && owner == target && localCell == new IntVec3(4, 0, 16), "combat ownership changes within the shared seam");

            var mouse = typeof(RimExodus.SeamlessMapUtility).GetMethod("TryResolveMouse", statics)!;
            foreach (float x in new[] { -10.75f, -1f, -0.25f })
            {
                var args = new object[] { new Vector3(x, 0f, 12.75f), target, null, null, null };
                check((bool)mouse.Invoke(null, args)! && args[2] == source
                    && (IntVec3)args[3] == new IntVec3(24 + Mathf.FloorToInt(x), 0, 12)
                    && (Vector3)args[4] == new Vector3(24 + x, 0f, 12.75f),
                    $"negative mouse X {x} resolves the neighboring cell and preserves its fraction");
            }
            check(!RimExodus.SeamlessMapUtility.TryResolveMapPosition(new Vector3(0f, 0f, -0.25f),
                    null, out _, out var cell) && cell == new IntVec3(0, 0, -1),
                "mouse Z immediately below zero belongs to cell -1");

            var cameraField = AccessTools.Field(typeof(Current), "cameraDriverInt");
            var previousCamera = cameraField.GetValue(null);
            try
            {
                var driver = Allocate<CameraDriver>();
                Set(driver, "rootPos", new Vector3(19.25f, 0f, 12.75f));
                Set(driver, "rootSize", 31.5f);
                cameraField.SetValue(null, driver);
                var project = typeof(RimExodus.SeamlessCameraFocus).GetMethod("CaptureFor", statics)!;
                var snapshot = (RimExodus.Maps.MapCameraSnapshot)project.Invoke(null, new object[] { source, target, null })!;
                check(snapshot.IsValid && snapshot.Position == new Vector3(-4.75f, 0f, 12.75f) && snapshot.RootSize == 31.5f,
                    "focus change preserves fractional camera X, Z and zoom across the seam");
            }
            finally { cameraField.SetValue(null, previousCamera); }

            var parse = assembly.GetType("RimExodus.SeamlessTileScribe", true)!.GetMethod("Parse", statics)!
                .CreateDelegate<Func<string, PlanetTile>>();
            check(parse("1") == surfaceMap.Tile && parse("1,2") == target.Tile, "released integer and native layered addresses load");
            var findLayeredMap = typeof(RimExodus.SeamlessTileGraph).GetMethod("TryGetMapByWorldTile", statics,
                null, new[] { typeof(PlanetTile), typeof(Map).MakeByRefType() }, null)!;
            var lookup = new object[] { target.Tile, null };
            check(RimExodus.SeamlessTileGraph.TryGetMapByWorldTile(1, out var root) && root == surfaceMap
                && (bool)findLayeredMap.Invoke(null, lookup)! && (Map)lookup[1] == target,
                "global tile lookup distinguishes equal indices on separate layers");
            check(RimExodus.SeamlessTileGraph.TryGetNeighborLink(source, target, out var link)
                && link.map == target && link.offset == provider.Offset
                && !RimExodus.SeamlessTileGraph.TryGetNeighborLink(source, surfaceMap, out _),
                "a two-map query resolves exactly the linked neighbor");
            check(RimExodus.SeamlessTileGraph.TryGetNeighborLinkByWorldTile(source, 1, out link)
                && link.map == target && link.worldTile == 1, "legacy neighbor indices are scoped to the source layer");

            source.info.isPocketMap = true;
            check(!RimExodus.SeamlessTileGraph.TryGetNeighborLink(source, target, out _), "a pocket map cannot expose outgoing links");
            source.info.isPocketMap = false;
            target.info.isPocketMap = true;
            check(!(bool)findLayeredMap.Invoke(null, lookup)!
                && !RimExodus.SeamlessTileGraph.TryGetNeighborLink(source, target, out _)
                && RimExodus.SeamlessTileGraph.GetAllNeighbors(source).Count == 0
                && !RimExodus.SeamlessViewProjection.TryProject(target, IntVec3.Zero, source, out _),
                "a stale pocket destination cannot be looked up, enumerated or projected");
            target.info.isPocketMap = false;

            var topology = assembly.GetType("RimExodus.SeamlessMapTopology", true)!;
            var edges = topology.GetMethod("Edges", statics)!.CreateDelegate<Func<PlanetTile, int, List<RimExodus.SeamlessMapEdge>>>();
            var tryOffset = topology.GetMethod("TryOffset", statics)!;
            var connection = new object[] { source.Tile, 32, target.Tile, 32, IntVec3.Zero };
            check(edges(source.Tile, 32)[1].Destination == target.Tile && (bool)tryOffset.Invoke(null, connection)!
                && (IntVec3)connection[4] == provider.Offset, "an aligned edge is advertised and resolves to its offset");
            provider.Offset = new IntVec3(100, 0, 0);
            check(!edges(source.Tile, 32)[1].Destination.Valid && !edges(target.Tile, 32)[3].Destination.Valid
                && !(bool)tryOffset.Invoke(null, connection)!, "a misaligned reciprocal edge is closed at both ends and cannot link");
            // Two cursor positions in the same negative host cell straddle a source grid line.
            provider.Offset = new IntVec3(24, 0, 0);
            provider.Fractional = true;
            RimExodus.SeamlessPolygonGeometry.ClearAllCaches();
            CheckCenters();
            source.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(1, target.Parent, provider.Offset);
            target.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(0, source.Parent, -provider.Offset);
            var mid = new Vector3(28.375f, 0, 16.25f);
            check(RimExodus.SeamlessViewProjection.TryProject(source, mid, target, out var mapped)
                && mapped == new Vector3(4, 0, 16)
                && RimExodus.SeamlessViewProjection.TryProject(target, mapped, source, out var back) && back == mid
                && RimExodus.SeamlessViewProjection.TryProject(source, IntVec3.Zero, target, out var discrete)
                && discrete == -provider.Offset, "continuous edge midpoints coincide while logical offsets stay integral");
            void CheckClick(float x)
            {
                var input = new Vector3(x, 0, 12.875f);
                var expected = new Vector3(x + 24.375f, 0, 13.125f);
                var args = new object[] { input, target, null, null, null };
                check((bool)mouse.Invoke(null, args)! && args[2] == source
                    && (IntVec3)args[3] == new IntVec3(Mathf.FloorToInt(expected.x), 0, 13)
                    && (Vector3)args[4] == expected
                    && RimExodus.SeamlessViewProjection.TryProject(source, expected, target, out var screen)
                    && screen == input, $"mouse {x} is inverse-projected before flooring");
            }
            CheckClick(-10.5f);
            CheckClick(-10.25f);
            var settings = AccessTools.Field(typeof(RimExodus.RimExodusMod), "<Settings>k__BackingField");
            var previousSettings = settings.GetValue(null);
            var renderer = new RimExodus.SeamlessNativeRendering(game);
            game.components.Add(renderer);
            try
            {
                settings.SetValue(null, new RimExodus.RimExodusSettings { nativeNeighborRendering = true });
                var plans = (List<RimExodus.Maps.MapRenderPlan>)AccessTools.Field(renderer.GetType(), "framePlans").GetValue(renderer)!;
                var view = new CellRect(-32, 0, 64, 32);
                var createView = AccessTools.Method(renderer.GetType(), "CreateView")
                    .CreateDelegate<Func<Map, Matrix4x4, CellRect, int, RimExodus.Maps.MapRenderPlan>>();
                plans.Add(createView(target, Matrix4x4.identity, view, 0));
                Set(renderer, "plansFrame", Time.frameCount);
                var soil = new TerrainDef { defName = "Soil" };
                var hole = new TerrainDef { defName = "RimExodus_Void" };
                void AddPlan(Map map)
                {
                    map.cellIndices = new CellIndices(map);
                    map.terrainGrid = new TerrainGrid(map);
                    Array.Fill(map.terrainGrid.topGrid, soil);
                    plans.Add(createView(map, Matrix4x4.Translate(new Vector3(-24.375f, 0, -0.25f)),
                        view, plans.Count));
                }
                var point = new Vector3(-10.5f, 0, 12.875f);
                bool Picks(Map expected) => RimExodus.SeamlessMapUtility.TryResolveMapPosition(point, target,
                    out var hit, out var local) && hit == expected && local == new IntVec3(13, 0, 13);
                var rear = MakeMap(new PlanetTile(2, seabed), Allocate<MapParent>());
                game.Maps.Add(rear);
                AddPlan(rear);
                AddPlan(source);
                check(plans.All(p => p.Lighting == RimExodus.Maps.MapLightingMode.Continuous)
                    && plans.Select(p => p.BackgroundOrder).SequenceEqual(new[] { 0, 1, 2 }),
                    "focus and both neighbors share lighting stages without changing pick order");
                CheckClick(-10.5f);
                CheckClick(-10.25f);
                int index = source.cellIndices.CellToIndex(13, 13);
                source.terrainGrid.topGrid[index] = hole;
                check(Picks(rear), "front void exposes rear terrain in the same frame");
                source.terrainGrid.topGrid[index] = soil;
                plans.RemoveRange(1, 2);
                check(!RimExodus.SeamlessMapUtility.TryResolveMapPosition(point, target, out _, out _),
                    "a frame miss cannot pick a culled neighbor");
                AddPlan(source);
                AddPlan(rear);
                check(Picks(rear), "reversing submitted views reverses the selected map");
                game.Maps.Remove(rear);
                CheckEdgeLayers(source, target, soil, hole, check);
            }
            finally
            {
                game.components.Remove(renderer);
                settings.SetValue(null, previousSettings);
            }
            var lines = PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(Pawn_JobTracker), "DrawLinesBetweenTargets"));
            check(RimExodus.Patch_Pawn_JobTracker_DrawLinesBetweenTargets.Transpiler(lines)
                .Count(i => (i.operand as MethodInfo)?.Name == "DisplayCenter") == 2,
                "current target and first queued line share the projected endpoint");
            var drag = PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(MultiPawnGotoController), "ProcessInputEvents"));
            check(RimExodus.Patch_MultiPawnGotoController_Input.Transpiler(drag)
                .Count(i => (i.operand as MethodInfo)?.DeclaringType == typeof(RimExodus.Patch_MultiPawnGotoController_Input)) == 2,
                "formation drag resolves both cursor and bounds in the target frame");
            provider.Fractional = false;
            source.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(1, target.Parent, provider.Offset);
            target.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(0, source.Parent, -provider.Offset);
            if (checkHorizon || checkHexMap != null)
            {
                provider.Offset = new IntVec3(24, 0, 0);
                provider.Hexagonal = true;
                RimExodus.SeamlessPolygonGeometry.ClearAllCaches();
                CheckCenters();
                if (checkHorizon) EndlessHorizonChecks.CheckGeometry(source, check);
                checkHexMap?.Invoke(source);
            }
        }
        finally
        {
            RimExodus.SeamlessPolygonGeometry.ClearAllCaches();
            Current.Game = previous;
        }
    }

    private static void CheckEdgeLayers(Map source, Map target, TerrainDef soil, TerrainDef hole, Action<bool, string> check)
    {
        var type = typeof(RimExodus.RimExodusMod).Assembly.GetType("RimExodus.SeamlessEdgeLayers", true)!;
        var transform = AccessTools.Method(type, "Transpiler");
        foreach (var layer in new[] { typeof(SectionLayer_Snow), typeof(SectionLayer_Sand) })
        {
            var method = AccessTools.Method(layer, "Regenerate");
            var il = PatchProcessor.GetOriginalInstructions(method);
            var result = ((IEnumerable<CodeInstruction>)transform.Invoke(null, new object[] { il, method })!).ToList();
            var hook = result.Single(i => (i.operand as MethodInfo)?.Name == "Adjust");
            check(result.IndexOf(hook) > result.FindIndex(i => i.opcode == OpCodes.Stelem_R4)
                && result.IndexOf(hook) < result.FindIndex(i => (i.operand as FieldInfo)?.Name == "vertexWeights"),
                layer.Name + " adjusts only depth before interpolation");
        }
        var section = (Section)RuntimeHelpers.GetUninitializedObject(typeof(Section));
        AccessTools.Field(typeof(Section), "map").SetValue(section, source);
        target.cellIndices = new CellIndices(target);
        target.terrainGrid = new TerrainGrid(target);
        Array.Fill(target.terrainGrid.topGrid, soil);
        target.edificeGrid = new EdificeGrid(target);
        using var snow = target.snowGrid = new SnowGrid(target);
        using var sand = target.sandGrid = (SandGrid)RuntimeHelpers.GetUninitializedObject(typeof(SandGrid));
        AccessTools.Field(typeof(SandGrid), "map").SetValue(sand, target);
        AccessTools.Field(typeof(SandGrid), "depthGrid").SetValue(sand, new NativeArray<float>(1024, Allocator.Persistent));
        var depths = (NativeArray<float>)AccessTools.Field(typeof(SnowGrid), "depthGrid").GetValue(snow)!;
        var center = new IntVec3(29, 0, 16);
        var sample = center + IntVec3.East;
        var real = new IntVec3(6, 0, 16);
        source.terrainGrid.topGrid[source.cellIndices.CellToIndex(sample)] = hole;
        var args = new object[] { section, null };
        AccessTools.Method(type, "Prefix").Invoke(null, args);
        try
        {
            var adjust = AccessTools.Method(type, "Adjust").CreateDelegate<Action<IntVec3, float[], bool>>();
            float[] values = { .3f, 0, 0, 0, 0, 0, 0, 0, 1 };
            depths[target.cellIndices.CellToIndex(real)] = 1;
            adjust(center, values, true);
            check(values[6] == 1 && values[0] == .3f, "snow borrows only void, preserving local samples");
            foreach (int i in new[] { 4, 5 })
            {
                var c = center + GenAdj.AdjacentCellsAndInsideForUV[i];
                source.terrainGrid.topGrid[source.cellIndices.CellToIndex(c)] = hole;
                depths[target.cellIndices.CellToIndex(c.x - 24, c.z)] = 1;
            }
            adjust(center, values, true);
            check((values[4] + values[5] + values[6] + values[8]) / 4 == 1, "three full samples restore a full NE corner");
            adjust(center, values, false);
            check(values[6] == 0 && values[8] == 1, "zero sand is a valid remote sample");
            var rock = new Building { def = new ThingDef { building = new BuildingProperties { isNaturalRock = true } } };
            AccessTools.Field(typeof(Thing), "mapIndexOrState").SetValue(rock, (sbyte)Find.Maps.IndexOf(source));
            var flags = AccessTools.Method(AccessTools.Inner(type, "Rock"), "Flags")
                .CreateDelegate<Func<LinkFlags, IntVec3, Thing, LinkFlags>>();
            int diagonal = target.cellIndices.CellToIndex(real + new IntVec3(1, 0, 1));
            var rockLayer = AccessTools.Inner(type, "RockLayer");
            foreach (bool native in new[] { true, false })
            {
                RimExodus.RimExodusMod.Settings.nativeNeighborRendering = native;
                object[] things = { section, null };
                AccessTools.Method(rockLayer, "Prefix").Invoke(null, things);
                try
                {
                    target.edificeGrid.InnerArray[diagonal] = rock;
                    check(flags(LinkFlags.None, sample, rock) == LinkFlags.Rock, $"diagonal rock joins, native={native}");
                    target.edificeGrid.InnerArray[diagonal] = null;
                    check(flags(LinkFlags.Wall | LinkFlags.Rock, sample, rock) == LinkFlags.Wall, "mining overrides only Rock");
                    target.terrainGrid.topGrid[target.cellIndices.CellToIndex(real)] = hole;
                    check(flags(LinkFlags.Rock, sample, rock) == LinkFlags.Rock
                        && flags(LinkFlags.None, sample, rock) == LinkFlags.None, "missing terrain preserves local link flags");
                }
                finally
                {
                    target.terrainGrid.topGrid[target.cellIndices.CellToIndex(real)] = soil;
                    RimExodus.RimExodusMod.Settings.nativeNeighborRendering = true;
                    AccessTools.Method(rockLayer, "Finalizer").Invoke(null, new[] { things[1] });
                }
            }
            var sections = new Section[2, 2];
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++) sections[x,z] = (Section)RuntimeHelpers.GetUninitializedObject(typeof(Section));
            source.mapDrawer = new MapDrawer(source);
            AccessTools.Field(typeof(MapDrawer), "sections").SetValue(source.mapDrawer, sections);
            var notify = AccessTools.Method(type, "Notify").CreateDelegate<Action<Map, IntVec3, ulong, bool>>();
            var savedState = Current.ProgramState;
            try
            {
                Current.ProgramState = ProgramState.Playing;
                notify(target, real, 1, false);
                notify(target, real + IntVec3.East, 2, false);
                RimExodus.RimExodusMod.Settings.nativeNeighborRendering = false;
                notify(target, real + IntVec3.East, 4, true);
                check(sections[1,0].dirtyFlags == 5 && sections[1,1].dirtyFlags == 5 && sections[0,0].dirtyFlags == 0,
                    "reverse projection marks adjacent sections, only rock expands the source window");
                var manager = source.GetComponent<RimExodus.SeamlessTileManager>();
                var dirty = AccessTools.Field(typeof(RimExodus.SeamlessTileManager), "dirtyEdgeLayers");
                dirty.SetValue(manager, 8UL);
                AccessTools.Method(type, "RefreshDirtyEdges").Invoke(null, new object[] { source });
                check(sections[1,0].dirtyFlags == 13 && (ulong)dirty.GetValue(manager)! == 0,
                    "legacy neighbor collection consumes pending edge updates without losing existing flags");
            }
            finally
            {
                Current.ProgramState = savedState;
                RimExodus.RimExodusMod.Settings.nativeNeighborRendering = true;
            }
            target.terrainGrid.topGrid[target.cellIndices.CellToIndex(real)] = hole;
            adjust(center, values, false);
            check(values[6] == 1, "missing terrain restores local depth");
            target.terrainGrid.topGrid[target.cellIndices.CellToIndex(real)] = soil;
            RimExodus.RimExodusMod.Settings.nativeNeighborRendering = false;
            object[] nested = { section, null };
            AccessTools.Method(type, "Prefix").Invoke(null, nested);
            adjust(center, values, false);
            check(values[6] == 1, "old rendering leaves the original sample untouched");
            AccessTools.Method(type, "Finalizer").Invoke(null, new[] { nested[1] });
            RimExodus.RimExodusMod.Settings.nativeNeighborRendering = true;
            adjust(center, values, false);
            check(values[6] == 0, "nested section restores the previous sample scope");
        }
        finally { AccessTools.Method(type, "Finalizer").Invoke(null, new[] { args[1] }); }
    }

    private sealed class RegressionLayerProvider : RimExodus.SeamlessMapProvider
    {
        internal IntVec3 Offset = new IntVec3(24, 0, 0);
        internal bool Hexagonal;
        internal bool Fractional;

        public override bool Accepts(PlanetTile tile, MapParent parent) => true;
        public override WorldObjectDef GetMapParentDef(PlanetTile tile) => null!;
        public override IReadOnlyList<Vector2> GetFootprint(PlanetTile tile, int mapSize)
            => Fractional && tile.tileId == 0
                ? new[] { new Vector2(4, 4), new Vector2(28.375f, 4.25f), new Vector2(28.375f, 28.25f), new Vector2(4, 28) }
                : Hexagonal
                ? new[] { new Vector2(4, 10), new Vector2(16, 4), new Vector2(28, 10), new Vector2(28, 22), new Vector2(16, 28), new Vector2(4, 22) }
                : new[] { new Vector2(4, 4), new Vector2(28, 4), new Vector2(28, 28), new Vector2(4, 28) };

        public override RimExodus.SeamlessMapEdge GetEdge(PlanetTile tile, int edge, PlanetTile nativeNeighbor)
            => (tile.tileId, edge) switch
            {
                (0, 1) => new RimExodus.SeamlessMapEdge(new PlanetTile(1, tile.Layer), Fractional ? null : Offset),
                (1, 3) => new RimExodus.SeamlessMapEdge(new PlanetTile(0, tile.Layer), Fractional ? null : -Offset),
                _ => default
            };
    }

    private static void CheckAchtungHook(Assembly assembly, Harmony harmony, Action<bool, string> check)
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Achtung.ControllerFixture"),
            AssemblyBuilderAccess.Run).DefineDynamicModule("fixture");
        var type = module.DefineType("AchtungMod.Controller", TypeAttributes.Public);
        var method = type.DefineMethod("MouseDown", MethodAttributes.Public,
            typeof(bool), new[] { typeof(UnityEngine.Vector3), typeof(int), typeof(bool) });
        var il = method.GetILGenerator();
        var cell = il.DeclareLocal(typeof(IntVec3));
        il.Emit(OpCodes.Ldloca_S, cell);
        il.Emit(OpCodes.Initobj, typeof(IntVec3));
        il.Emit(OpCodes.Ldloc, cell);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, AccessTools.Method(typeof(GenGrid), nameof(GenGrid.Standable),
            new[] { typeof(IntVec3), typeof(Map) })!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, cell);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, AccessTools.Method(typeof(GenGrid), nameof(GenGrid.Walkable),
            new[] { typeof(IntVec3), typeof(Map) })!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, cell);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, AccessTools.Method(typeof(GridsUtility), nameof(GridsUtility.Fogged),
            new[] { typeof(IntVec3), typeof(Map) })!);
        il.Emit(OpCodes.Ret);
        var target = type.CreateType()!.GetMethod("MouseDown")!;

        var adapter = assembly.GetType("RimExodus.SeamlessAchtungCompat", true)!;
        adapter.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { harmony });
        var transpiler = adapter.GetMethod("MouseDownTranspiler", BindingFlags.Static | BindingFlags.NonPublic)!;
        check(Harmony.GetPatchInfo(target)?.Transpilers
            .Any(p => p.owner == harmony.Id && p.PatchMethod == transpiler) == true,
            "Achtung MouseDown REF cell-space hooks bind against expected signature and IL anchors");
        harmony.Unpatch(target, transpiler);
    }

    private static void CheckVmfTargetingHook(Assembly assembly, Harmony harmony, Action<bool, string> check)
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VMF.TargetingFixture"),
            AssemblyBuilderAccess.Run).DefineDynamicModule("fixture");
        var type = module.DefineType("VehicleMapFramework.GenUIOnVehicle", TypeAttributes.Public);
        var method = type.DefineMethod("TargetsAtMouse", MethodAttributes.Public | MethodAttributes.Static,
            typeof(IEnumerable<LocalTargetInfo>), new[] { typeof(TargetingParameters), typeof(bool), typeof(ITargetingSource) });
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ret);
        var thingsMethod = type.DefineMethod("ThingsUnderMouse", MethodAttributes.Public | MethodAttributes.Static,
            typeof(List<Thing>), new[] { typeof(Vector3), typeof(float), typeof(TargetingParameters), typeof(ITargetingSource) });
        var thingsIl = thingsMethod.GetILGenerator();
        thingsIl.Emit(OpCodes.Ldnull); thingsIl.Emit(OpCodes.Ret);
        var vmfType = type.CreateType()!;
        var target = vmfType.GetMethod("TargetsAtMouse")!;
        var vmfThings = vmfType.GetMethod("ThingsUnderMouse")!;
        var vmfDriver = module.DefineType("VehicleMapFramework.JobDriverAcrossMaps", TypeAttributes.Public);
        var destMapGetter = vmfDriver.DefineMethod("get_DestMap", MethodAttributes.Public | MethodAttributes.SpecialName,
            typeof(Map), Type.EmptyTypes);
        var destIl = destMapGetter.GetILGenerator();
        destIl.Emit(OpCodes.Ldnull); destIl.Emit(OpCodes.Ret);
        vmfDriver.DefineProperty("DestMap", PropertyAttributes.None, typeof(Map), Type.EmptyTypes)
            .SetGetMethod(destMapGetter);
        vmfDriver.CreateType();
        var vmfVehicle = module.DefineType("VehicleMapFramework.VehiclePawnWithMap", TypeAttributes.Public);
        vmfVehicle.DefineField("interiorMap", typeof(Map), FieldAttributes.Private);
        vmfVehicle.CreateType();
        check(AccessTools.TypeByName("VehicleMapFramework.GenUIOnVehicle") != null,
            "late VMF targeting fixture resolves by type name");
        check(AccessTools.Method(AccessTools.TypeByName("VehicleMapFramework.GenUIOnVehicle"),
            "TargetsAtMouse", new[] { typeof(TargetingParameters), typeof(bool), typeof(ITargetingSource) }) == target,
            "VMF alternate Targeter signature resolves");
        var replayPatch = assembly.GetType("RimExodus.Patch_FloatMenuContext_Ctor_GenUIRedirect", true)!;
        var redirect = replayPatch.GetMethod("RedirectThingsUnderMouse", BindingFlags.Static | BindingFlags.NonPublic)!;
        var redirected = ((IEnumerable<CodeInstruction>)redirect.Invoke(null,
            new object[] { new[] { new CodeInstruction(OpCodes.Call, vmfThings) } })!).Single();
        var replayPicker = assembly.GetType("RimExodus.SeamlessGenUI", true)!
            .GetMethod("ThingsUnderMouseReplay", BindingFlags.Static | BindingFlags.Public)!;
        check(redirected.Calls(replayPicker),
            "FloatMenu replay wraps the picker installed by the earlier map owner");
        check(replayPicker.Invoke(null, new object[] { Vector3.zero, 0.8f, null!, null! }) == null,
            "ordinary picking continues through the earlier map owner's implementation");
        var adapter = assembly.GetType("RimExodus.SeamlessVMFTargetingCompat", true)!;
        adapter.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { harmony });
        var callback = adapter.GetMethod("Prefix", BindingFlags.Static | BindingFlags.Public)!;
        check(Harmony.GetPatchInfo(target)?.Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == callback) == true,
            "VMF alternate Targeter entry binds when its API is present");
        harmony.Unpatch(target, callback);

        var diagnostics = assembly.GetType("RimExodus.SeamlessVMFDisembarkDiagnostics", true)!;
        diagnostics.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { harmony });
        var genSpawn = AccessTools.Method(typeof(GenSpawn), nameof(GenSpawn.Spawn),
            new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4),
                typeof(WipeMode), typeof(bool), typeof(bool) })!;
        var recovery = AccessTools.Method(typeof(Verse.AI.Pawn_PathFollower),
            nameof(Verse.AI.Pawn_PathFollower.TryRecoverFromUnwalkablePosition), new[] { typeof(bool) })!;
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        var before = diagnostics.GetMethod("SpawnPrefix", flags)!;
        var after = diagnostics.GetMethod("SpawnPostfix", flags)!;
        var recover = diagnostics.GetMethod("RecoveryPrefix", flags)!;
        check(Harmony.GetPatchInfo(genSpawn)?.Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == before) == true
            && Harmony.GetPatchInfo(genSpawn)?.Postfixes.Any(p => p.owner == harmony.Id && p.PatchMethod == after) == true
            && Harmony.GetPatchInfo(recovery)?.Prefixes.Any(p => p.owner == harmony.Id && p.PatchMethod == recover) == true,
            "VMF disembark diagnostic hooks bind when its API is present");
        harmony.Unpatch(genSpawn, before);
        harmony.Unpatch(genSpawn, after);
        harmony.Unpatch(recovery, recover);

        var transit = assembly.GetType("RimExodus.SeamlessVMFTransitCompat", true)!;
        transit.GetMethod("Register", flags)!.Invoke(null, null);
        check(transit.GetField("vehicleWithMapType", flags)!.GetValue(null) != null
            && transit.GetField("acrossMapsDriverType", flags)!.GetValue(null) != null
            && transit.GetField("interiorMapField", flags)!.GetValue(null) != null
            && transit.GetField("destMapProperty", flags)!.GetValue(null) != null,
            "VMF vehicle-transfer guard resolves late-loaded VMF members");
    }

    private static void CheckCastGateComposition(bool shared, Action<bool, string> check)
    {
        var owner = shared ? typeof(RimExodus.Maps.MapModule).Assembly : typeof(RimExodus.RimExodusMod).Assembly;
        var name = shared ? "RimExodus.Maps.Patch_Verb_LaunchProjectile_TryCastShot"
            : "RimExodus.Patch_Verb_LaunchProjectile_TryCastShot";
        var transpiler = owner.GetType(name, true)!.GetMethod("Transpiler", BindingFlags.Public | BindingFlags.Static)!;
        var original = AccessTools.Method(typeof(Verb_LaunchProjectile), "TryCastShot", Type.EmptyTypes)!;
        var getThing = AccessTools.PropertyGetter(typeof(LocalTargetInfo), nameof(LocalTargetInfo.Thing));
        var getMap = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map));
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VMF.CastGateFixture"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("fixture");
        var type = module.DefineType("VehicleMapFramework.VehicleMapUtility", TypeAttributes.Public);
        var baseMap = type.DefineMethod("BaseMap", MethodAttributes.Public | MethodAttributes.Static,
            typeof(Map), new[] { typeof(Thing) });
        var il = baseMap.GetILGenerator();
        il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ret);
        var vmfMap = type.CreateType()!.GetMethod("BaseMap")!;
        List<CodeInstruction> Original() => PatchProcessor.GetOriginalInstructions(original);
        List<CodeInstruction> Apply(List<CodeInstruction> codes)
            => ((IEnumerable<CodeInstruction>)transpiler.Invoke(null, new object[] { codes })!).ToList();
        int TargetRead(List<CodeInstruction> codes)
        {
            for (int i = 0; i + 1 < codes.Count; i++)
                if (codes[i].Calls(getThing)
                    && (codes[i + 1].Calls(getMap) || codes[i + 1].Calls(vmfMap))) return i;
            return -1;
        }
        void FoldToVmf(List<CodeInstruction> codes)
        {
            int at = TargetRead(codes);
            check(at >= 0, "original target-map read found");
            codes[at + 1].opcode = OpCodes.Call;
            codes[at + 1].operand = vmfMap;
        }
        void CheckGate(List<CodeInstruction> codes, bool vmfFirst)
        {
            int at = TargetRead(codes);
            check(at >= 0, "VMF target-map read retained");
            check(codes[at + 1].Calls(vmfMap), "VMF BaseMap retained");
            check(codes[at + 2].opcode == OpCodes.Ldarg_0
                && codes[at + 3].operand is MethodInfo gate
                && gate.Name == "TargetMapForCastGate"
                && gate.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(Map), typeof(Verb) }),
                "cast gate receives VMF-normalized map " + (vmfFirst ? "after VMF" : "before VMF"));
        }
        var afterVmf = Original(); FoldToVmf(afterVmf); CheckGate(Apply(afterVmf), true);
        var beforeVmf = Apply(Original()); FoldToVmf(beforeVmf); CheckGate(beforeVmf, false);
    }

    private static MethodInfo LoadPreviewFixture(bool drift)
    {
        // Fixtures test loader timing and failure handling, not third-party version compatibility.
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("MapPreview.RegressionFixture"), AssemblyBuilderAccess.Run).DefineDynamicModule("fixture");
        var request = module.DefineType("MapPreview.MapPreviewRequest", TypeAttributes.Public).CreateType()!;
        var result = module.DefineType("MapPreview.MapPreviewResult", TypeAttributes.Public).CreateType()!;
        void Property(TypeBuilder type, string name, MethodInfo getter)
        {
            var returnType = getter == null ? typeof(string) : typeof(bool);
            var property = type.DefineProperty(name, PropertyAttributes.None, returnType, Type.EmptyTypes);
            var method = type.DefineMethod("get_" + name, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName, returnType, Type.EmptyTypes);
            var il = method.GetILGenerator();
            if (getter == null) il.Emit(OpCodes.Ldstr, "changed signature"); else il.Emit(OpCodes.Call, getter);
            il.Emit(OpCodes.Ret); property.SetGetMethod(method);
        }
        var api = module.DefineType("MapPreview.MapPreviewAPI", TypeAttributes.Public);
        Property(api, "IsGeneratingPreview", drift ? null : typeof(Audit).GetMethod(nameof(ReadGlobal)));
        api.CreateType();
        var generator = module.DefineType("MapPreview.MapPreviewGenerator", TypeAttributes.Public);
        Property(generator, "IsGeneratingOnCurrentThread", typeof(Audit).GetMethod(nameof(ReadThread)));
        var generate = generator.DefineMethod("GeneratePreview", MethodAttributes.Public | MethodAttributes.Static, typeof(void), new[] { request, result });
        generate.GetILGenerator().Emit(OpCodes.Ret);
        return generator.CreateType()!.GetMethod("GeneratePreview")!;
    }
}
