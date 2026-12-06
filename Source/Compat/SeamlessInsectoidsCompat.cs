using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace RimExodus
{
    internal static class SeamlessInsectoidsCompat
    {
        [ThreadStatic] private static Generation current;

        private sealed class Generation
        {
            internal SeamlessSpawnCore Core;
            internal Map Map;
            internal int Failures;
            internal string FirstFailure;

            internal void Failed(ThingDef def, IntVec3 cell, ThingPlaceMode mode, string reason)
            {
                if (++Failures == 1) FirstFailure = $"{def?.defName ?? "<missing def>"} at {cell} ({mode}): {reason}";
            }
        }

        internal static void Register(Harmony harmony)
        {
            try
            {
                if (!LoadedModManager.RunningModsListForReading.Exists(mod =>
                    string.Equals(mod.PackageIdPlayerFacing, "OskarPotocki.VFE.Insectoid2", StringComparison.OrdinalIgnoreCase))) return;
                Bind(harmony, AccessTools.TypeByName("VFEInsectoids.InsectMapGenDef"));
                Log.Message("[RimExodus] Insectoids 2 compat: bound hive candidate, footprint and failed-placement filters.");
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimExodus] Insectoids 2 compat: hive placement filters disabled (binding failed): {ex}");
            }
        }

        internal static void Bind(Harmony harmony, Type type)
        {
            // 两版工坊 DLL 的本地函数都在这一闭包上。先检查整组签名，最后才打开生成窗口；
            // 前面的任一绑定失败，已挂上的钩子仍交还原方法。
            var closure = type?.GetNestedType("<>c__DisplayClass4_0", AccessTools.all);
            if (closure == null) throw new MissingMemberException("InsectMapGenDef.DoMapGen closure");
            var generate = AccessTools.DeclaredMethod(type, "DoMapGen", new[] { typeof(Map) });
            var validate = AccessTools.DeclaredMethod(closure, "<DoMapGen>g__BaseValidator|7",
                new[] { typeof(IntVec3), typeof(bool) });
            var spawn = AccessTools.DeclaredMethod(type, "SpawnThing",
                new[] { typeof(Map), typeof(ThingDef), typeof(IntVec3), typeof(ThingPlaceMode) });
            var surroundings = AccessTools.DeclaredMethod(closure, "<DoMapGen>g__SpawnHiveSurroundings|9",
                new[] { typeof(HashSet<IntVec3>) });
            if (generate == null || validate?.ReturnType != typeof(bool) || spawn?.ReturnType != typeof(Thing)
                || surroundings == null || AccessTools.DeclaredField(type, "badCells")?.FieldType != typeof(HashSet<IntVec3>))
                throw new MissingMemberException("InsectMapGenDef hive generation methods or badCells");

            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(SeamlessInsectoidsCompat), name);
            harmony.Patch(surroundings, transpiler: Hook(nameof(GuardOccupiedRect)));
            harmony.Patch(validate, postfix: Hook(nameof(FilterCell)));
            harmony.Patch(spawn, prefix: Hook(nameof(PlaceInCore)));
            harmony.Patch(generate, prefix: Hook(nameof(BeginGeneration)), finalizer: Hook(nameof(EndGeneration)));
        }

        private static void BeginGeneration(Map __0, out Generation __state)
        {
            __state = current;
            current = null;
            try
            {
                var core = SeamlessSpawnCore.For(__0);
                if (core != null) current = new Generation { Map = __0, Core = core };
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimExodus] Insectoids 2 compat: could not resolve core geometry for map {__0?.uniqueID}: {ex}");
            }
        }

        private static void EndGeneration(Generation __state)
        {
            var finished = current;
            current = __state;
            if (finished == null || finished.Failures == 0) return;
            Log.Error($"[RimExodus:Compat] Insectoids 2 hive generation on map={finished.Map.uniqueID}, tile={finished.Map.Tile}: "
                + $"{finished.Failures} failed placement(s). Skipped unplaced objects and continued generation. "
                + $"First failure: {finished.FirstFailure}. "
                + "Insectoids selects cells on a rectangular map. The entire footprint must fit inside the seam band's inner boundary; "
                + "a failed surrounding placement has no footprint to record. "
                + "Please report this in the RimExodus Steam Workshop discussion with the full Player.log, "
                + "mod list, world seed, tile and steps to reproduce.");
        }

        // 同一判据涵盖初始 mapValidCells、选巢、菌毯 flood fill 和周边物件候选格。
        private static void FilterCell(IntVec3 __0, ref bool __result)
        {
            if (__result && current != null) __result = current.Core.Contains(__0);
        }

        private static bool PlaceInCore(Map __0, ThingDef __1, IntVec3 __2, ThingPlaceMode __3,
            HashSet<IntVec3> ___badCells, ref Thing __result)
        {
            var generation = current;
            if (generation == null || generation.Map != __0) return true;
            var map = __0;
            var def = __1;
            var cell = __2;
            var mode = __3;
            __result = null;
            Thing created = null;
            try
            {
                bool Fits(IntVec3 candidate) => FootprintFits(generation.Core, def, candidate);
                // Direct 不消费 extraValidator；GenPlace 也会把 Filth 的 Near 强制改成 Direct。
                // Near 的中心仅是搜索起点，每个真正候选格均须用同一 footprint 校验。
                if (!cell.InBounds(map) || ((mode == ThingPlaceMode.Direct || def.category == ThingCategory.Filth) && !Fits(cell)))
                {
                    generation.Failed(def, cell, mode, cell.IsValid ? "the footprint crosses the core boundary"
                        : "Insectoids found no candidate among the available hive cells");
                    return false;
                }

                created = ThingMaker.MakeThing(def);
                if (!GenPlace.TryPlaceThing(created, cell, map, mode, out var placed, extraValidator: Fits)
                    || placed == null || !placed.Spawned)
                {
                    generation.Failed(def, cell, mode, "the game could not place the object within the core; terrain, occupancy or lack of space can prevent placement");
                    return false;
                }
                // 堆叠时 placed 是地图上真正的栈，created 可能已被吸收。
                __result = placed;
            }
            catch (Exception ex)
            {
                // 第三方 SpawnSetup 可能在登记实体后才抛异常；已落地的实体继续占用真实足迹。
                if (created?.Map == map && created.Spawned) __result = created;
                generation.Failed(def, cell, mode, $"placement threw {ex}");
            }
            if (__result != null) ___badCells.UnionWith(__result.OccupiedRect());
            return false;
        }

        private static bool FootprintFits(SeamlessSpawnCore core, ThingDef def, IntVec3 cell)
        {
            if (def.Size.x == 1 && def.Size.z == 1) return core.Contains(cell);
            if (!def.randomizeRotationOnSpawn)
                return core.Contains(GenAdj.OccupiedRect(cell, def.defaultPlacingRot, def.Size));
            // GenSpawn 在最终落地时才抽方向；偶数尺寸在相反朝向也可能覆盖不同的格子。
            for (int i = 0; i < 4; i++)
                if (!core.Contains(GenAdj.OccupiedRect(cell, new Rot4(i), def.Size))) return false;
            return true;
        }

        // VFEI 在循环中丢弃无候选的尝试、无条件读取 SpawnThing 返回值的占地。仅在核心区窗口
        // 将 Invalid 送入 PlaceInCore 统计（创建物件之前退出），失败返回空足迹，原循环继续。
        private static IEnumerable<CodeInstruction> GuardOccupiedRect(IEnumerable<CodeInstruction> instructions)
        {
            var original = AccessTools.Method(typeof(GenAdj), nameof(GenAdj.OccupiedRect), new[] { typeof(Thing) });
            var guarded = AccessTools.Method(typeof(SeamlessInsectoidsCompat), nameof(SurroundingRect));
            var valid = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.IsValid));
            var attempt = AccessTools.Method(typeof(SeamlessInsectoidsCompat), nameof(ShouldHandleCandidate));
            int matches = 0, candidates = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(original))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = guarded;
                    matches++;
                }
                else if (instruction.Calls(valid))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = attempt;
                    candidates++;
                }
                yield return instruction;
            }
            if (matches != 1 || candidates != 1)
                throw new InvalidOperationException($"Unexpected surroundings IL: OccupiedRect={matches}, IsValid={candidates}.");
        }

        private static bool ShouldHandleCandidate(ref IntVec3 cell) => current != null || cell.IsValid;
        private static CellRect SurroundingRect(Thing placed) =>
            placed == null && current != null ? CellRect.Empty : placed.OccupiedRect();
    }
}
