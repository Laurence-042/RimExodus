using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 接缝「黑洞格」垫底烘焙（2026-12-03，修「六边形地图之间露出黑色虚空」）。
    ///
    /// 【现象】沿六边形接缝有一条 1–2 格宽的深棕/近黑锯齿带，只在聚焦某张图时出现。
    ///
    /// 【成因（2026-12-03 实机 + 反编译确认）】
    /// 1. 绘制顺序：`Map.MapUpdate()` 只画当前图（`mapDrawer.DrawMapMesh()`），邻图是之后
    ///    `MapInterfaceUpdate → MapComponentUtility.MapComponentOnDraw` 才画的，**邻图画在当前图之上**；
    ///    因此邻图内容能否出图，取决于当前图那一格有没有更近的不透明地形。
    /// 2. 当前图多边形外铺 `RimExodus_Void`（`dontRender`），那些格当前图**什么都不画**。
    /// 3. 于是这些格只剩邻图画过来的一层；而邻图若在那里是**水面**，`TerrainWater` 的
    ///    `roughFade`（宽窄由 `_AlphaAddTex` 噪声决定）会把边缘 alpha 拉低、且水面本身
    ///    `depthTest=false/透明`，背后没有任何不透明内容 → 露出相机清色 = 黑带。
    ///    同一条缝若邻居是陆地，那块不透明，就看不出来——所以只有「本图 void + 邻图水面」的薄带会黑。
    ///
    /// 【做法】不动地形数据、不新建网格、不改玩法：在 `SectionLayer_Terrain.Regenerate` 前后做一次
    /// **临时地形替换**——把本段里「是 void、且没有任何邻图用**非水面实体地形**盖住它」的格，
    /// 临时写成邻图对应格的地形（水面也照抄——正好给水面边缘渐隐垫一层同材质、同位置的底），
    /// 让原版把 mesh 按那块材质烘焙出来，随后立即还原成 void。
    ///
    /// 这样那些格由**当前图自己的 terrain 层**画出邻图那块地形，走引擎既有绘制路径。
    /// 不能改用自建 Mesh 提交：1.7/Waylith 下从 `MapComponentDraw` 新提交的网格不出图
    /// （`Mesh.SetVertices` 系列 vertexCount 恒 0；改用 `mesh.vertices` 属性写进去后 `vertexCount` 正常、
    /// 画面仍无像素），见 `_attic/SeamlessSeamGapFill.experimental-v3-20261203.cs`。
    ///
    /// 【为什么不改地形】地形是玩法权威（通行/建造/存档）。这里只在 `Regenerate` 的调用栈内临时改
    /// `topGrid`，Postfix 立即还原，不刷 PathGrid、不标 dirty、不影响存档。同款手法在本仓库有先例
    /// （`RimWorldWaves/Source/SnowMirrorPatch.cs` 在 Regenerate 前后临时写雪深）。
    ///
    /// 【覆盖范围】只处理「void 且没有被非水实体地形盖住」的格：
    /// - 有邻图陆地盖住 → 不动（邻图那层本来就不透明）；
    /// - 只有邻图水面盖住 → 垫同款水面（消除水边渐隐露底）；
    /// - 谁都没盖住（多边形两端投影残差造成的真空洞，用户 2026-12-03 指出）→ 垫最近邻陆地兜底。
    /// void 深处（远离接缝、邻图方形也覆盖不到的角落）不动。
    /// </summary>
    /// <summary>
    /// 注意：**不要**给它挂 `[HarmonyPatch]`。本模组用 `harmony.PatchAll()`，而 PatchAll 在某个类
    /// 绑定失败时会把后面的类整段跳过（REF 后端只绑到 205 个方法，legacy 217 —— 2026-12-04 实测）。
    /// 这个补丁是修接缝黑带的唯一实现，必须由 <see cref="RimExodusMod.RegisterManualPatches"/>
    /// 手动绑定，绑定成功会打 `Manual patch bound: SectionLayer_Terrain.Regenerate`。
    /// </summary>
    internal static class Patch_SectionLayerTerrain_BakeSeamGap
    {
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors = new List<SeamlessTileGraph.NeighborInfo>();
        private static TerrainDef voidDef;
        private static TerrainDef landFallback;
        private static bool announced;

        private static TerrainDef LandFallback
            => landFallback ??= DefDatabase<TerrainDef>.GetNamedSilentFail("Gravel");

        internal static void Prefix(SectionLayer_Terrain __instance, out List<KeyValuePair<int, TerrainDef>> __state)
        {
            __state = null;
            if (!announced)
            {
                announced = true;
                Log.Warning("[RimExodus] seam-gap build 2026-12-04b active (bake 补丁已挂载).");
            }

            try
            {
                var map = mapRef(__instance);
                var section = sectionRef(__instance);
                if (map?.terrainGrid == null || section == null) return;
                if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;

                var topGrid = map.terrainGrid.topGrid;
                var indices = map.cellIndices;
                neighbors.Clear();
                SeamlessTileGraph.PopulateNeighbors(map, neighbors);
                if (neighbors.Count == 0) return; // 口袋图 / 未接入层

                List<KeyValuePair<int, TerrainDef>> changed = null;
                foreach (var cell in section.CellRect)
                {
                    var index = indices.CellToIndex(cell);
                    if (index < 0 || index >= topGrid.Length) continue;
                    if (topGrid[index] != voidDef) continue;
                    if (!TryGetBackdropTerrain(cell, out var backdrop)) continue;
                    changed ??= new List<KeyValuePair<int, TerrainDef>>();
                    changed.Add(new KeyValuePair<int, TerrainDef>(index, topGrid[index]));
                    topGrid[index] = backdrop;
                }

                if (changed != null)
                {
                }

                if (!announced)
                {
                    announced = true;
                    Log.Message("[RimExodus] 接缝空洞垫底补丁已生效（SeamGap bake active）");
                }

                __state = changed;
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus] BakeSeamGap prefix failed: " + ex, 0x5ea1f12);
            }
        }

        internal static void Postfix(List<KeyValuePair<int, TerrainDef>> __state, SectionLayer_Terrain __instance)
        {
            if (__state == null) return;
            try
            {
                var topGrid = mapRef(__instance)?.terrainGrid?.topGrid;
                if (topGrid == null) return;
                for (var i = 0; i < __state.Count; i++)
                {
                    var entry = __state[i];
                    if (entry.Key >= 0 && entry.Key < topGrid.Length) topGrid[entry.Key] = entry.Value;
                }
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus] BakeSeamGap postfix failed: " + ex, 0x5ea1f13);
            }
        }

        /// <summary>
        /// 判断这个 void 格需不需要垫底，并给出垫什么：
        /// 已被邻图**非水面实体地形**盖住 → 不需要；只有水面盖住 → 垫那块水面；完全没有 → 垫陆地兜底。
        /// </summary>
        private static bool TryGetBackdropTerrain(IntVec3 cell, out TerrainDef backdrop)
        {
            backdrop = null;
            TerrainDef waterCover = null;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                var neighborMap = neighbor.map;
                if (neighborMap == null || neighborMap.Disposed) continue;
                var local = new IntVec3(cell.x - neighbor.offset.x, 0, cell.z - neighbor.offset.z);
                if (!local.InBounds(neighborMap)) continue;
                var def = neighborMap.terrainGrid.TerrainAt(local);
                if (def == null || def.dontRender || def == voidDef) continue;
                // 2026-12-04 实验：不再因为"邻图有实体覆盖"就跳过——整圈 void 都垫底，
                // 这样接缝顶点那 1–2 格（谁都不覆盖）一定被填上；有邻图实体覆盖的格本来就看不见差异。
                waterCover ??= def;
            }

            backdrop = waterCover ?? LandFallback;
            return backdrop != null;
        }
    }
}
