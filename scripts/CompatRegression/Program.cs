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
        CheckSeamlessLayerTopology(assembly, statics, Check);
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
            var selectClip = (Func<RimExodus.Maps.MapDrawCommand, bool?>)typeof(RimExodus.SeamlessNativeRendering)
                .GetField("SelectOverlayClip", statics)!.GetValue(null)!;
            var lighting = (LightingProbe)RuntimeHelpers.GetUninitializedObject(typeof(LightingProbe));
            lighting.OnVisible = () =>
            {
                Check(selectClip(default) == true, "lighting opts in even for partial edge sections");
                return false;
            };
            lighting.DrawLayer();
            Check(selectClip(default) == null, "other submissions retain automatic clipping");
            lighting.OnVisible = () => throw new InvalidOperationException("lighting probe");
            try { lighting.DrawLayer(); }
            catch (InvalidOperationException ex) when (ex.Message == "lighting probe") { }
            Check(selectClip(default) == null, "failed lighting draw restores automatic clipping");
            foreach (var method in new[]
            {
                AccessTools.Method(typeof(IncidentWorker_Raid), nameof(IncidentWorker_Raid.TryGenerateRaidInfo)),
                AccessTools.Method(typeof(IncidentWorker_MechCluster), "TryExecuteWorker")
            })
                Check(Harmony.GetPatchInfo(method).Transpilers.Any(p => p.owner == harmony.Id
                    && p.PatchMethod.DeclaringType?.Assembly == assembly),
                    "direct raid generation transpiler bound: " + method.DeclaringType!.Name + "." + method.Name);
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
            using var offsets = new NativeArray<int>(2, Allocator.Persistent);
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
            surfaceMap.uniqueID = 400;
            source.uniqueID = 401;
            target.uniqueID = 402;
            Set(game, "maps", new List<Map> { surfaceMap, source, target });
            var provider = new RegressionLayerProvider();
            check(RimExodus.SeamlessMapProviders.Register(layerDef, provider), "custom layer can register");
            source.GetComponent<RimExodus.SeamlessTileManager>().SetNeighbor(1, target.Parent, provider.Offset);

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

            provider.Offset = new IntVec3(24, 0, 0);
            var tryIdealOffset = topology.GetMethod("TryIdealOffset", statics)!;
            var idealArgs = new object[] { source.Tile, 32, target.Tile, 32, Vector2.zero };
            var aliasArgs = new object[] { source.Tile, 32, target.Tile, 32, Vector2.zero };
            check((bool)tryIdealOffset.Invoke(null, idealArgs)!
                && (Vector2)idealArgs[4] == new Vector2(provider.Offset.x, provider.Offset.z)
                && (bool)topology.GetMethod("TryOffsetUnrounded", statics)!.Invoke(null, aliasArgs)!
                && (Vector2)aliasArgs[4] == new Vector2(provider.Offset.x, provider.Offset.z),
                "ideal edge offset helper returns unrounded value and honors explicit provider offset");

            var mapDataType = assembly.GetType("RimExodus.SeamlessMapData", true)!;
            var tileOriginMethod = mapDataType.GetMethod("TileOrigin", statics)!;
            var rawOriginMethod = mapDataType.GetMethod("RawTileOrigin", statics)!;
            var setOriginMethod = mapDataType.GetMethod("SetTileOrigin", statics)!;
            Vector2 TileOriginOf(Map m) => (Vector2)tileOriginMethod.Invoke(null, new object[] { m })!;
            Vector2 RawOriginOf(Map m) => (Vector2)rawOriginMethod.Invoke(null, new object[] { m })!;
            bool SetOriginOf(Map m, Vector2 o) => (bool)setOriginMethod.Invoke(null, new object[] { m, o })!;

            var originType = assembly.GetType("RimExodus.SeamlessMapOrigin", true)!;
            var fitOrigin = originType.GetMethod("FitIntegerOrigin", statics)!;
            Vector2 Fit(Vector2[] values) => (Vector2)fitOrigin.Invoke(null, new object[] { new List<Vector2>(values) })!;
            check(Fit(Array.Empty<Vector2>()) == Vector2.zero, "origin fit of no constraints returns (0,0)");
            var fitExpected = new Vector2(10f, 4f);
            check(Fit(new[] { new Vector2(10.2f, 3.7f), new Vector2(10.8f, 4.4f) }) == fitExpected
                && Fit(new[] { new Vector2(10.8f, 4.4f), new Vector2(10.2f, 3.7f) }) == fitExpected,
                "integer origin fit minimizes L-infinity deviation and is order independent");
            var skewed = new List<Vector2>();
            for (var i = 0; i < 10; i++) skewed.Add(Vector2.zero);
            skewed.Add(new Vector2(10f, 0f));
            check(Fit(skewed.ToArray()) == new Vector2(5f, 0f),
                "integer origin fit searches range center, not only the constraint average");

            // Stable origin storage: tile parent field and native parent component field.
            var storageParent = Allocate<RimExodus.MapParent_SeamlessTile>();
            Set(storageParent, "neighbors", new List<RimExodus.NeighborLink>());
            var storageMap = MakeMap(new PlanetTile(3, seabed), storageParent);
            storageMap.uniqueID = 404;
            var nativeParent = Allocate<MapParent>();
            var nativeMap = MakeMap(new PlanetTile(4, seabed), nativeParent);
            nativeMap.uniqueID = 405;
            var nativeManager = nativeMap.GetComponent<RimExodus.SeamlessTileManager>();
            check(nativeManager.tileOrigin == Vector2.zero
                && TileOriginOf(nativeMap) == Vector2.zero && RawOriginOf(nativeMap) == Vector2.zero,
                "native parent map origin defaults to (0,0)");
            check(SetOriginOf(nativeMap, new Vector2(5f, -7f))
                && nativeManager.tileOrigin == new Vector2(5f, -7f)
                && TileOriginOf(nativeMap) == new Vector2(5f, -7f) && RawOriginOf(nativeMap) == new Vector2(5f, -7f),
                "native parent origin persisted in SeamlessTileManager and TileOrigin==RawTileOrigin");
            check(SetOriginOf(storageMap, new Vector2(11f, -7f))
                && storageParent.tileOrigin == new Vector2(11f, -7f)
                && TileOriginOf(storageMap) == new Vector2(11f, -7f) && RawOriginOf(storageMap) == new Vector2(11f, -7f),
                "tile parent origin persisted in MapParent_SeamlessTile and TileOrigin==RawTileOrigin");

            var savedMaps = (List<Map>)AccessTools.Field(typeof(Game), "maps")!.GetValue(game)!;
            var computeOrigin = originType.GetMethod("ComputeNewMapOrigin", statics)!;
            Vector2 ComputeOrigin(Map[] mapsList, PlanetTile tile, int size, Map exclude)
            {
                Set(game, "maps", new List<Map>(mapsList));
                return (Vector2)computeOrigin.Invoke(null, new object[] { tile, size, exclude! })!;
            }
            check(SetOriginOf(source, new Vector2(100f, -3f)), "source map stable origin writable");
            check(ComputeOrigin(new[] { source }, target.Tile, 32, null) == new Vector2(124f, -3f),
                "new map origin fits existing neighbor origin + unrounded ideal offset (no pairwise accumulation)");
            check(ComputeOrigin(Array.Empty<Map>(), target.Tile, 32, null) == Vector2.zero,
                "new map origin with no existing neighbors is (0,0)");

            var registerPending = originType.GetMethod("RegisterPending", statics)!;
            var applyOrigin = originType.GetMethod("ApplyGeneratedMapOrigin", statics)!;
            // Native parent: generated PRNG/POI map gets fitted origin before genSteps.
            var nativePoiParent = Allocate<MapParent>();
            var nativePoi = MakeMap(new PlanetTile(1, seabed), nativePoiParent);
            nativePoi.uniqueID = 406;
            Set(game, "maps", new List<Map> { source, nativePoi });
            applyOrigin.Invoke(null, new object[] { nativePoi, 32 });
            var nativePoiManager = nativePoi.GetComponent<RimExodus.SeamlessTileManager>();
            check(nativePoiManager.tileOrigin == new Vector2(124f, -3f)
                && TileOriginOf(nativePoi) == new Vector2(124f, -3f),
                "ApplyGeneratedMapOrigin fits and writes native parent map origin before genSteps");
            // Pending origin registered before native POI GetOrGenerateMap is consumed.
            var pendingParent = Allocate<MapParent>();
            var pendingMap = MakeMap(new PlanetTile(1, seabed), pendingParent);
            pendingMap.uniqueID = 407;
            Set(game, "maps", new List<Map> { source, pendingMap });
            registerPending.Invoke(null, new object[] { pendingMap.Tile, new Vector2(77f, 88f) });
            applyOrigin.Invoke(null, new object[] { pendingMap, 32 });
            check(pendingMap.GetComponent<RimExodus.SeamlessTileManager>().tileOrigin == new Vector2(77f, 88f),
                "pre-registered pending origin is written to native parent component before genSteps");

            // Neighbor link offsets = stable origin difference in both directions, ignoring passed pairwise arg.
            SetOriginOf(source, new Vector2(100f, -3f));
            SetOriginOf(target, new Vector2(124f, -3f));
            Set(game, "maps", new List<Map> { source, target });
            source.GetComponent<RimExodus.SeamlessTileManager>().neighbors.Clear();
            target.GetComponent<RimExodus.SeamlessTileManager>().neighbors.Clear();
            var registryType = assembly.GetType("RimExodus.SeamlessNeighborRegistry", true)!;
            registryType.GetMethod("RegisterNeighborBidirectional", statics)!.Invoke(null, new object[]
            {
                source, target.Parent, source.Tile, target.Tile, new IntVec3(999, 0, 999)
            });
            check(RimExodus.SeamlessTileGraph.TryGetNeighborLink(source, target, out var s2t)
                && s2t.offset == new IntVec3(24, 0, 0)
                && RimExodus.SeamlessTileGraph.TryGetNeighborLink(target, source, out var t2s)
                && t2s.offset == new IntVec3(-24, 0, 0),
                "RegisterNeighborBidirectional writes stable origin difference both ways (ignores pairwise arg)");
            source.GetComponent<RimExodus.SeamlessTileManager>().neighbors.Clear();
            target.GetComponent<RimExodus.SeamlessTileManager>().neighbors.Clear();
            typeof(RimExodus.SeamlessTileManager).GetMethod("EnsureNeighborRegistered", statics)!
                .Invoke(null, new object[] { source, source.Tile, target, target.Tile });
            check(RimExodus.SeamlessTileGraph.TryGetNeighborLink(source, target, out var e2t)
                && e2t.offset == new IntVec3(24, 0, 0)
                && RimExodus.SeamlessTileGraph.TryGetNeighborLink(target, source, out var et2)
                && et2.offset == new IntVec3(-24, 0, 0),
                "EnsureNeighborRegistered path also writes stable origin difference links");

            // View projection: same map 0, direct neighbor reciprocal, non-neighbor false, dormant source false.
            var local = new IntVec3(5, 0, 7);
            check(RimExodus.SeamlessViewProjection.TryProject(source, local, source, out var sameProjected)
                && sameProjected == local,
                "TryProject same map is identity with zero offset");
            check(RimExodus.SeamlessViewProjection.TryProject(source, Vector3.zero, target, out var s2tVec)
                && s2tVec == new Vector3(-24f, 0f, 0f)
                && RimExodus.SeamlessViewProjection.TryProject(target, Vector3.zero, source, out var t2sVec)
                && t2sVec == new Vector3(24f, 0f, 0f)
                && RimExodus.SeamlessViewProjection.TryProject(source, local, target, out var s2tCell)
                && s2tCell == local - new IntVec3(24, 0, 0)
                && RimExodus.SeamlessViewProjection.TryProject(target, s2tCell, source, out var roundTripCell)
                && roundTripCell == local,
                "TryProject direct neighbor uses round(O(source)-O(destination)) and is reciprocal");
            var farParent = Allocate<MapParent>();
            var farMap = MakeMap(new PlanetTile(2, seabed), farParent);
            farMap.uniqueID = 408;
            Set(game, "maps", new List<Map> { source, target, farMap });
            check(!RimExodus.SeamlessViewProjection.TryProject(source, Vector3.zero, farMap, out _)
                && !RimExodus.SeamlessViewProjection.TryProject(farMap, Vector3.zero, source, out _)
                && !RimExodus.SeamlessCombatCoords.TryGetCombatLink(source, farMap, out _),
                "non-neighbor TryProject/combat link rejected");
            var dormancyType = assembly.GetType("RimExodus.SeamlessDormancyManager", true)!;
            var dormantSet = (HashSet<Map>)dormancyType.GetField("dormantMaps", statics)!.GetValue(null)!;
            dormantSet.Add(target);
            try
            {
                check(!RimExodus.SeamlessViewProjection.TryProject(target, Vector3.zero, source, out _),
                    "dormant source TryProject rejected");
            }
            finally { dormantSet.Remove(target); }

            // A->B->C transitivity on a direct-neighbor triangle with fixed integer origins.
            var chainParentA = Allocate<MapParent>();
            var chainParentB = Allocate<MapParent>();
            var chainParentC = Allocate<MapParent>();
            var chainA = MakeMap(new PlanetTile(5, seabed), chainParentA);
            var chainB = MakeMap(new PlanetTile(6, seabed), chainParentB);
            var chainC = MakeMap(new PlanetTile(7, seabed), chainParentC);
            chainA.uniqueID = 410;
            chainB.uniqueID = 411;
            chainC.uniqueID = 412;
            SetOriginOf(chainA, new Vector2(10f, 20f));
            SetOriginOf(chainB, new Vector2(40f, 25f));
            SetOriginOf(chainC, new Vector2(65f, 40f));
            var managerA = chainA.GetComponent<RimExodus.SeamlessTileManager>();
            var managerB = chainB.GetComponent<RimExodus.SeamlessTileManager>();
            var managerC = chainC.GetComponent<RimExodus.SeamlessTileManager>();
            IntVec3 OffsetTo(Map neighbor, Map my)
            {
                var no = TileOriginOf(neighbor);
                var mo = TileOriginOf(my);
                return new IntVec3(Mathf.RoundToInt(no.x - mo.x), 0, Mathf.RoundToInt(no.y - mo.y));
            }
            managerA.SetNeighbor(chainB.Tile.tileId, chainParentB, OffsetTo(chainB, chainA));
            managerB.SetNeighbor(chainA.Tile.tileId, chainParentA, OffsetTo(chainA, chainB));
            managerB.SetNeighbor(chainC.Tile.tileId, chainParentC, OffsetTo(chainC, chainB));
            managerC.SetNeighbor(chainB.Tile.tileId, chainParentB, OffsetTo(chainB, chainC));
            managerA.SetNeighbor(chainC.Tile.tileId, chainParentC, OffsetTo(chainC, chainA));
            managerC.SetNeighbor(chainA.Tile.tileId, chainParentA, OffsetTo(chainA, chainC));
            Set(game, "maps", new List<Map> { chainA, chainB, chainC });
            IntVec3 ac = default;
            check(RimExodus.SeamlessViewProjection.TryProject(chainA, local, chainB, out var ab)
                && ab == local - new IntVec3(30, 0, 5)
                && RimExodus.SeamlessViewProjection.TryProject(chainB, local, chainC, out var bc)
                && bc == local - new IntVec3(25, 0, 15)
                && RimExodus.SeamlessViewProjection.TryProject(chainA, local, chainC, out ac)
                && ac == local - new IntVec3(55, 0, 20)
                && RimExodus.SeamlessViewProjection.TryProject(chainA, local, chainB, out var step1)
                && RimExodus.SeamlessViewProjection.TryProject(chainB, step1, chainC, out var step2)
                && step2 == ac,
                "TryProject triangle is reciprocal and exact transitive A->B->C");
            // Origin stability and view frame do not depend on Find.Maps order/membership.
            var placementType = assembly.GetType("RimExodus.SeamlessMapPlacement", true)!;
            var originMethod = placementType.GetMethod("Origin", statics)!;
            var tryOriginMethod = placementType.GetMethod("TryGetOrigin", statics)!;
            var versionProp = placementType.GetProperty("Version", statics)!;
            Vector2 PlacementOf(Map m) => (Vector2)originMethod.Invoke(null, new object[] { m })!;
            bool TryPlacementOf(Map m, out Vector2 value)
            {
                var args = new object[] { m, null };
                var ok = (bool)tryOriginMethod.Invoke(null, args)!;
                value = ok ? (Vector2)args[1] : Vector2.zero;
                return ok;
            }
            int PlacementVersion() => (int)versionProp.GetValue(null)!;
            Set(game, "maps", new List<Map> { chainC, chainA, chainB });
            check(TryPlacementOf(chainA, out var oa) && oa == new Vector2(10f, 20f)
                && TryPlacementOf(chainB, out var ob) && ob == new Vector2(40f, 25f)
                && TryPlacementOf(chainC, out var oc) && oc == new Vector2(65f, 40f)
                && PlacementOf(chainA) == oa && PlacementOf(chainB) == ob && PlacementOf(chainC) == oc,
                "stable origin lookup is independent of Find.Maps order");
            check(RimExodus.SeamlessViewProjection.TryProject(chainA, local, chainC, out var acReordered)
                && acReordered == ac,
                "TryProject is unchanged when Find.Maps order changes");
            Set(game, "maps", new List<Map> { chainB, chainC });
            check(TryPlacementOf(chainA, out var oaWithoutLoaded)
                && oaWithoutLoaded == new Vector2(10f, 20f),
                "stable origin does not depend on the map being present in Find.Maps");
            Set(game, "maps", new List<Map> { chainA, chainB, chainC });
            var ensureFresh = placementType.GetMethod("EnsureFresh", statics)!;
            ensureFresh.Invoke(null, null);
            var versionStable = PlacementVersion();
            var fastOk = true;
            for (var i = 0; i < 1000; i++)
            {
                if (!RimExodus.SeamlessViewProjection.TryProject(chainA, IntVec3.Zero, chainC, out var fastOffset)
                    || fastOffset != new IntVec3(-55, 0, -20)) { fastOk = false; break; }
            }
            ensureFresh.Invoke(null, null);
            check(fastOk && PlacementVersion() == versionStable,
                "TryProject reads stable origins directly (1000 calls, no version/signature scans)");
            var vBeforeOrigin = PlacementVersion();
            SetOriginOf(chainC, new Vector2(65f, 40f));
            check(PlacementVersion() != vBeforeOrigin,
                "origin write bumps placement version for per-map cache invalidation");
            check(TryPlacementOf(farMap, out var farOrigin)
                && TileOriginOf(nativeMap) == new Vector2(5f, -7f),
                "native parent and tile parent origins remain stable across map list churn");
            Console.WriteLine("[placement] stable origins + fitted origin + link/offset tests passed; version=" + PlacementVersion());
            Set(game, "maps", savedMaps);
            placementType.GetMethod("Invalidate", statics)!.Invoke(null, null);
            if (checkHorizon || checkHexMap != null)
            {
                provider.Offset = new IntVec3(24, 0, 0);
                provider.Hexagonal = true;
                RimExodus.SeamlessPolygonGeometry.ClearAllCaches();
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

    private sealed class RegressionLayerProvider : RimExodus.SeamlessMapProvider
    {
        internal IntVec3 Offset = new IntVec3(24, 0, 0);
        internal bool Hexagonal;

        public override bool Accepts(PlanetTile tile, MapParent parent) => true;
        public override WorldObjectDef GetMapParentDef(PlanetTile tile) => null!;
        public override IReadOnlyList<Vector2> GetFootprint(PlanetTile tile, int mapSize)
            => Hexagonal
                ? new[] { new Vector2(4, 10), new Vector2(16, 4), new Vector2(28, 10), new Vector2(28, 22), new Vector2(16, 28), new Vector2(4, 22) }
                : new[] { new Vector2(4, 4), new Vector2(28, 4), new Vector2(28, 28), new Vector2(4, 28) };

        public override RimExodus.SeamlessMapEdge GetEdge(PlanetTile tile, int edge, PlanetTile nativeNeighbor)
            => (tile.tileId, edge) switch
            {
                (0, 1) => new RimExodus.SeamlessMapEdge(new PlanetTile(1, tile.Layer), Offset),
                (1, 3) => new RimExodus.SeamlessMapEdge(new PlanetTile(0, tile.Layer), -Offset),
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
