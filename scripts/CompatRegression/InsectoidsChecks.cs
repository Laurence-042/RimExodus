using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;
using Verse;

internal static class InsectoidsChecks
{
    private static Predicate<IntVec3> nearCandidate;
    private static string reported;
    public sealed class FixtureThing : Thing { public override void PostMake() { } }

    private static bool RejectPlacement(Predicate<IntVec3> extraValidator, ref bool __result)
    {
        nearCandidate = extraValidator;
        __result = false;
        return false;
    }

    private static bool CaptureError(string __0) { reported = __0; return false; }

    internal static void Run(string path)
    {
        var upstream = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path));
        var hiveType = upstream.GetType("VFEInsectoids.InsectMapGenDef", true);
        var re = typeof(RimExodus.RimExodusMod).Assembly;
        var compat = re.GetType("RimExodus.SeamlessInsectoidsCompat", true);
        var harmony = new Harmony("RE.Regression.Insectoids");
        var prefs = AccessTools.Field(typeof(Prefs), "data");
        var oldPrefs = prefs.GetValue(null);
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); }
        try
        {
            prefs.SetValue(null, new PrefsData());
            AccessTools.Method(compat, "Bind").Invoke(null, new object[] { harmony, hiveType });
            var hooks = harmony.GetPatchedMethods().ToArray();
            Check(hooks.Length == 4 && hooks.All(m => m.DeclaringType.Assembly == upstream),
                "all four hooks must bind to the supplied Insectoids DLL");
            harmony.Patch(AccessTools.Method(typeof(GenPlace), nameof(GenPlace.TryPlaceThing), new[] {
                typeof(Thing), typeof(IntVec3), typeof(Map), typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(),
                typeof(Action<Thing, int>), typeof(Predicate<IntVec3>), typeof(Rot4?), typeof(int) }),
                prefix: new HarmonyMethod(typeof(InsectoidsChecks), nameof(RejectPlacement)));
            harmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) }),
                prefix: new HarmonyMethod(typeof(InsectoidsChecks), nameof(CaptureError)));
            Audit.CheckSeamlessLayerTopology(re, AccessTools.all, Check, checkHexMap: map =>
            {
                map.cellIndices = new CellIndices(map);
                object[] beginArgs = { map, null };
                AccessTools.Method(compat, "BeginGeneration").Invoke(null, beginArgs);
                try
                {
                    var context = AccessTools.Field(compat, "current").GetValue(null);
                    var core = AccessTools.Field(context.GetType(), "Core").GetValue(context);
                    var contains = AccessTools.Method(core.GetType(), "Contains", new[] { typeof(IntVec3) })
                        .CreateDelegate<Func<IntVec3, bool>>(core);
                    var fits = AccessTools.Method(compat, "FootprintFits");
                    var def = new ThingDef { defName = "TestHive", size = new IntVec2(3, 2) };
                    var edge = map.AllCells.First(c => contains(c) &&
                        !GenAdj.OccupiedRect(c, def.defaultPlacingRot, def.Size).All(contains));
                    Check(!(bool)fits.Invoke(null, new object[] { core, def, edge }), "partial hive footprint was accepted");
                    Check((bool)fits.Invoke(null, new object[] { core, def, map.Center }), "interior hive was rejected");
                    def.randomizeRotationOnSpawn = true;
                    foreach (var c in map.AllCells.Where(contains))
                        Check((bool)fits.Invoke(null, new object[] { core, def, c }) ==
                            Enumerable.Range(0, 4).All(i => GenAdj.OccupiedRect(c, new Rot4(i), def.Size).All(contains)),
                            "random rotation can cross the seam");

                    var spawn = AccessTools.Method(hiveType, "SpawnThing");
                    var occupied = new HashSet<IntVec3>();
                    AccessTools.Field(hiveType, "badCells").SetValue(null, occupied);
                    Check(spawn.Invoke(null, new object[] { map, def, edge, ThingPlaceMode.Direct }) == null,
                        "direct placement accepted a partial footprint");
                    def.category = ThingCategory.Filth;
                    Check(spawn.Invoke(null, new object[] { map, def, edge, ThingPlaceMode.Near }) == null,
                        "filth bypassed the direct placement check");
                    def.category = ThingCategory.Item;
                    def.thingClass = typeof(FixtureThing);
                    Check(spawn.Invoke(null, new object[] { map, def, edge, ThingPlaceMode.Near }) == null
                        && nearCandidate != null && nearCandidate(map.Center) && !nearCandidate(edge),
                        "Near placement failed to filter the actual destination or to handle native placement failure");

                    // Run the real upstream loop with two empty scattered selections. Both must
                    // reach the failure counter without reserving any cells or aborting the loop.
                    var closure = hooks.Single(m => m.Name.Contains("g__SpawnHiveSurroundings"));
                    var instance = Activator.CreateInstance(closure.DeclaringType);
                    var hive = Activator.CreateInstance(hiveType);
                    var surroundings = New("HiveSurroundings");
                    var settings = New("SpawnSettings");
                    var entry = New("ThingCommonality");
                    void Set(object owner, string name, object value) => AccessTools.Field(owner.GetType(), name).SetValue(owner, value);
                    void SetList(object owner, string name, object item)
                    {
                        var field = AccessTools.Field(owner.GetType(), name);
                        var list = (System.Collections.IList)Activator.CreateInstance(field.FieldType);
                        list.Add(item);
                        field.SetValue(owner, list);
                    }
                    object New(string name) => Activator.CreateInstance(upstream.GetType("VFEInsectoids." + name, true));
                    Set(entry, "thing", def);
                    Set(entry, "commonality", 1f);
                    SetList(settings, "thingCommonalities", entry);
                    Set(settings, "loopCount", new IntRange(0, 0));
                    Set(settings, "insectSpawnThingsAmount", new IntRange(1, 1));
                    SetList(surroundings, "spawnSettings", settings);
                    Set(hive, "hiveSurroundings", surroundings);
                    Set(instance, "<>4__this", hive);
                    Set(instance, "map", map);
                    Set(instance, "mapValidCells", new HashSet<IntVec3>());
                    closure.Invoke(instance, new object[] { new HashSet<IntVec3>() });
                    Check((int)AccessTools.Field(context.GetType(), "Failures").GetValue(context) == 5 && occupied.Count == 0,
                        "a failed surrounding object interrupted the loop or reserved a cell");
                }
                finally { AccessTools.Method(compat, "EndGeneration").Invoke(null, new[] { beginArgs[1] }); }
                Check(reported != null && reported.Contains("5 failed placement(s)") && reported.Contains("TestHive")
                    && reported.Contains("footprint") && reported.Contains("Player.log") && reported.Contains("Workshop"),
                    "generation must log the failure count, cause and reporting instructions");
            });
            Console.WriteLine("Insectoids: real DLL hooks bound; core footprints, rotations, filth and failed surroundings loop passed.");
        }
        finally
        {
            prefs.SetValue(null, oldPrefs);
            harmony.UnpatchAll(harmony.Id);
        }
    }
}
