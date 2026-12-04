using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 让「空洞地形」（`RimExodus_Void` 这类 `dontRender` 地形）真正不画。
    ///
    /// 原版 `SectionLayer_Terrain.Regenerate` 对 `dontRender` 的格子仍然会提交一块
    /// `MatBases.ShadowMask` 的暗影 quad（半透明近黑）。在自己的方格里那是「这里没有地形」的占位，
    /// 但接缝图上，这一圈 void 格正好压在**别的图**画过来的地形上面：大多数位置被上层不透明地形盖住看不出来，
    /// 一旦某处没有别的地形压着（三图交汇顶点的 1 格残差、邻图水面在本图侧没有几何的位置），
    /// 它就变成沿接缝的一条深棕色/近黑锯齿带——这就是用户 2026-12-03 报的「接缝黑带」。
    ///
    /// 处理方式：terrain 层重建后，把 `MatBases.ShadowMask` 材质的子网格整块禁用。
    /// 该 def 的描述本来就是「透明」，禁用后 void 真正不画，接缝只画实际地形；可见区域里
    /// 应当有地形覆盖的格由 `SeamlessSeamGapFill`（本目录）按最近实体地形补画。
    ///
    /// 只动这一个材质：普通地形、水面、以及所有非 `dontRender` 地形的子网格都不受影响。
    /// </summary>
    // 手动绑定（同接缝垫底补丁，不能依赖 PatchAll）。见 RimExodusMod.RegisterManualPatches。
    internal static class Patch_SectionLayerTerrain_HideHoleShadow
    {
        private static readonly HashSet<Material> holeMaterials = new HashSet<Material>();
        private static int probeCount;

        private static void Postfix(SectionLayer_Terrain __instance)
        {
            try
            {
                if (__instance?.subMeshes == null || __instance.subMeshes.Count == 0) return;
                EnsureMaterials();
                var killed = 0;
                for (var i = 0; i < __instance.subMeshes.Count; i++)
                {
                    var subMesh = __instance.subMeshes[i];
                    if (subMesh?.material != null && holeMaterials.Contains(subMesh.material))
                    {
                        subMesh.disabled = true;
                        killed++;
                    }
                }

                if (killed > 0 && probeCount++ < 5)
                {
                    Log.Message("[HideHoleShadow] disabled=" + killed + "/" + __instance.subMeshes.Count +
                                " materials=" + holeMaterials.Count);
                }
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus] HideHoleShadow failed: " + ex, 0x5ea1f11);
            }
        }

        /// <summary>
        /// 收集「空洞地形」的材质：所有 `dontRender` 地形的 normal / polluted 材质，
        /// 加上原版给它们用的 `MatBases.ShadowMask` 占位材质。Def 数据库就绪后只算一次。
        /// </summary>
        private static void EnsureMaterials()
        {
            if (holeMaterials.Count > 0) return;
            foreach (var terrainDef in DefDatabase<TerrainDef>.AllDefsListForReading)
            {
                if (terrainDef == null || !terrainDef.dontRender) continue;
                if (terrainDef.DrawMatSingle != null) holeMaterials.Add(terrainDef.DrawMatSingle);
                if (terrainDef.DrawMatPolluted != null) holeMaterials.Add(terrainDef.DrawMatPolluted);
            }

            if (MatBases.ShadowMask != null) holeMaterials.Add(MatBases.ShadowMask);
        }
    }
}
