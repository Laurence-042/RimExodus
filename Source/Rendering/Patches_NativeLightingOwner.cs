using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// native 视觉单 owner（分层部分）：开启高兼容性原版邻图渲染时，所有地图的
    /// <see cref="SectionLayer_LightingOverlay"/> 只保留 glow/roof 顶点色通道，天色统一由
    /// <see cref="NativeSkyMesh"/> 的全视野网格提供；同时跳过 ExteriorLightingOverlay。
    ///
    /// 背景：LightOverlay 材质色参与“按图天色染色”，各图方形会伸进邻图并重复染色，
    /// 在六边形之外留下半透明矩形带。让每张图只留 glow、天色改由单一 owner 网格提交，
    /// 才能与“谁在哪一层画了哪块地形”解耦。
    /// 只在 native 后端生效；legacy 仍走 SeamlessTileRenderer 的旧路径。
    /// </summary>
    [HarmonyPatch(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer))]
    internal static class Patch_NativeNeighborVisualOwner
    {
        private struct State
        {
            internal bool changed;
            internal List<(LayerSubMesh mesh, Material material)> replaced;
        }

        private static readonly AccessTools.FieldRef<MapDrawLayer, List<LayerSubMesh>> subMeshesRef =
            AccessTools.FieldRefAccess<MapDrawLayer, List<LayerSubMesh>>("subMeshes");

        private static Material glowMaterial;

        private static Material GlowMaterial
        {
            get
            {
                if (glowMaterial == null)
                {
                    glowMaterial = new Material(MatBases.LightOverlay)
                    {
                        name = "RimExodus_NativeNeighborGlowOnly",
                        color = new Color(1f, 1f, 1f, 0f)
                    };
                }
                return glowMaterial;
            }
        }

        private static bool Prefix(MapDrawLayer __instance, out State __state)
        {
            __state = default;
            if (!SeamlessNativeRendering.Enabled) return true;
            if (__instance is MapDrawLayer_ExteriorLightingOverlay) return false;
            if (!(__instance is SectionLayer_LightingOverlay)) return true;

            var subs = subMeshesRef(__instance);
            var glow = GlowMaterial;
            if (subs == null || glow == null) return true;

            var replaced = new List<(LayerSubMesh mesh, Material material)>();
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (sub?.material != MatBases.LightOverlay) continue;
                replaced.Add((sub, sub.material));
                sub.material = glow;
            }

            if (replaced.Count == 0) return true;
            __state.changed = true;
            __state.replaced = replaced;
            return true;
        }

        private static void Postfix(State __state)
        {
            if (!__state.changed || __state.replaced == null) return;
            for (var i = 0; i < __state.replaced.Count; i++)
            {
                var item = __state.replaced[i];
                if (item.mesh != null) item.mesh.material = item.material;
            }
        }
    }
}
