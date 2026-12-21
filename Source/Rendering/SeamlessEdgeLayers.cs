using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Samples = RimExodus.SeamlessSpatialQueries.Samples;

namespace RimExodus
{
    [HarmonyPatch]
    internal static class SeamlessEdgeLayers
    {
        [ThreadStatic] private static Samples current;
        [ThreadStatic] private static List<SeamlessTileGraph.NeighborInfo> neighbors;
        private static bool Eligible(Map map) => !SeamlessMapPreviewCompat.IsGeneratingPreviewOnCurrentThread
            && SeamlessSpatialQueries.Available(map);

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(SectionLayer_Snow), typeof(SectionLayer_Sand) })
                yield return AccessTools.Method(type, nameof(SectionLayer.Regenerate));
        }

        private static void Prefix(Section ___section, out Samples __state)
        {
            __state = current;
            current = default;
            var map = ___section.map;
            if (!SeamlessNativeRendering.Enabled || !Eligible(map)) return;
            current.Map = map;
            current.Band = SeamlessPolygonGeometry.BuildSeamBand(SeamlessTileRegistry.GetMapWorldTile(map), map.Size.x);
        }
        private static void Finalizer(Samples __state) => current = __state;

        // Both versions finish the depth loop with UV[8] = center. Pollution reuses the array later.
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var type = original.DeclaringType;
            var code = new List<CodeInstruction>(instructions);
            int index = -1;
            for (int i = 3; i + 7 < code.Count; i++)
                if (code[i].opcode == OpCodes.Stelem_R4 && code[i - 3].IsLdloc()
                    && code[i - 2].Calls(AccessTools.Method(typeof(CellIndices), nameof(CellIndices.CellToIndex), new[] { typeof(IntVec3) }))
                    && code[i - 1].operand is MethodInfo getter && getter.Name == "get_Item"
                    && code[i + 6].LoadsConstant(9) && (code[i + 7].opcode == OpCodes.Blt || code[i + 7].opcode == OpCodes.Blt_S))
                {
                    if (index >= 0) { index = -1; break; }
                    index = i;
                }
            if (index < 0) Log.Warning($"[RimExodus] {type.Name} depth loop changed, keeping original samples.");
            else code.InsertRange(index + 8, new[] { code[index - 3].Clone(), new CodeInstruction(OpCodes.Ldarg_0),
                CodeInstruction.LoadField(type, "adjValuesTmp"), new CodeInstruction(type == typeof(SectionLayer_Snow) ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
                CodeInstruction.Call(typeof(SeamlessEdgeLayers), nameof(Adjust)) });
            return code;
        }

        private static void Adjust(IntVec3 center, float[] values, bool snow)
        {
            var map = current.Map;
            if (map == null || !current.Band.OuterRing.Contains(center) || !SeamlessMapUtility.HasTerrain(map, center)) return;
            for (int i = 0; i < 8; i++)
            {
                var c = center + GenAdj.AdjacentCellsAndInsideForUV[i];
                if (!c.InBounds(map) || map.terrainGrid.TerrainAt(c)?.defName != "RimExodus_Void") continue;
                values[i] = !current.TryNeighbor(c, out var a) ? values[8]
                    : snow ? a.Map.snowGrid.GetDepth(a.Cell) : a.Map.sandGrid.GetDepth(a.Cell);
            }
        }

        // Both renderers print natural rocks, independently of the snow/sand depth patches.
        [HarmonyPatch(typeof(SectionLayer_Things), nameof(SectionLayer_Things.Regenerate))]
        private static class RockLayer
        {
            private static void Prefix(Section ___section, out Samples __state)
            {
                __state = current;
                current = default;
                if (Eligible(___section.map)) current.Map = ___section.map;
            }
            private static void Finalizer(Samples __state) => current = __state;
        }

        [HarmonyPatch(typeof(Graphic_Linked), nameof(Graphic_Linked.ShouldLinkWith))]
        private static class Rock
        {
            // Only change the Rock bit after vanilla's map edge and foundation gates.
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var code = new List<CodeInstruction>(instructions);
                var read = AccessTools.Method(typeof(LinkGrid), nameof(LinkGrid.LinkFlagsAt));
                int i = code.FindIndex(c => c.Calls(read));
                if (i < 0 || i != code.FindLastIndex(c => c.Calls(read)))
                    Log.Warning("[RimExodus] LinkFlagsAt changed, keeping original rock links.");
                else code.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
                    CodeInstruction.Call(typeof(Rock), nameof(Flags)) });
                return code;
            }
            private static LinkFlags Flags(LinkFlags flags, IntVec3 c, Thing parent)
            {
                if (current.Map == null || parent.def.building?.isNaturalRock != true || parent.Map != current.Map
                    || current.Map.terrainGrid.TerrainAt(c)?.defName != "RimExodus_Void"
                    || !current.TryNeighbor(c, out var a)) return flags;
                // Only override this draw's Rock bit. Existing linkers still supply the local fallback.
                foreach (var delta in GenAdj.AdjacentCellsAndInside)
                {
                    var cell = a.Cell + delta;
                    if (cell.InBounds(a.Map) && SeamlessMapUtility.HasTerrain(a.Map, cell)
                        && SeamlessSeamOverride.RockDefAt(a.Map, cell) != null) return flags | LinkFlags.Rock;
                }
                return flags & ~LinkFlags.Rock;
            }
        }

        internal static ulong DepthFlags => (ulong)MapMeshFlagDefOf.Snow | MapMeshFlagDefOf.Sand;

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty), new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) })]
        private static class DepthChanged
        {
            private static void Postfix(Map ___map, IntVec3 __0, ulong __1)
            {
                if (SeamlessNativeRendering.Enabled && (__1 & DepthFlags) != 0) Notify(___map, __0, __1 & DepthFlags, false);
            }
        }
        [HarmonyPatch(typeof(LinkGrid), nameof(LinkGrid.Notify_LinkerCreatedOrDestroyed))]
        private static class RockChanged
        {
            private static void Postfix(Map ___map, Thing __0)
            {
                if (__0.def.building?.isNaturalRock == true && Eligible(___map))
                    foreach (var c in __0.OccupiedRect()) Notify(___map, c, MapMeshFlagDefOf.Things, true);
            }
        }

        private static void Notify(Map map, IntVec3 c, ulong flags, bool rock)
        {
            if (Current.ProgramState != ProgramState.Playing || !Eligible(map)) return;
            neighbors ??= new();
            if (neighbors.Count != 0) return; // MapMeshDirty below re-enters with the same depth flags.
            try
            {
                SeamlessTileGraph.PopulateNeighbors(map, neighbors);
                foreach (var n in neighbors)
                {
                    var other = n.map;
                    if (!SeamlessSpatialQueries.Available(other) || !SeamlessViewProjection.TryProject(map, c, other, out var y)) continue;
                    var band = SeamlessPolygonGeometry.BuildSeamBand(SeamlessTileRegistry.GetMapWorldTile(other), other.Size.x);
                    if (rock) foreach (var d in GenAdj.AdjacentCellsAndInside) Mark(y + d);
                    else Mark(y);
                    void Mark(IntVec3 p)
                    {
                        if (band.OuterStripDepth.TryGetValue(p, out int depth) && depth == 1 && !SeamlessMapUtility.HasTerrain(other, p))
                            other.mapDrawer?.MapMeshDirty(p, flags, true, false);
                    }
                }
            }
            finally { neighbors.Clear(); }
        }

        internal static void RefreshDirtyEdges(Map map)
        {
            var manager = map.GetComponent<SeamlessTileManager>();
            if (manager == null || manager.dirtyEdgeLayers == 0 || !SeamlessSpatialQueries.Available(map)) return;
            var band = SeamlessPolygonGeometry.BuildSeamBand(SeamlessTileRegistry.GetMapWorldTile(map), map.Size.x);
            foreach (var c in band.OuterRing) map.mapDrawer.SectionAt(c).dirtyFlags |= manager.dirtyEdgeLayers;
            manager.dirtyEdgeLayers = 0;
        }

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDrawerUpdate_First))]
        private static class TopologyChanged
        {
            private static void Prefix(Map ___map, Section[,] ___sections)
            {
                if (___sections != null) RefreshDirtyEdges(___map);
            }
        }
    }
}
