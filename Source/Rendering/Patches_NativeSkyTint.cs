using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// native 天色提交：每帧把 <see cref="NativeSkyMesh"/> 的全视野网格用克隆的 LightOverlay 材质提交一次。
    /// 提交点在本帧焦点切换之后、REF 冻结本帧计划之前（Game.UpdatePlay 前缀，Priority 100），
    /// 避免切图帧按旧图坐标提交导致整帧没有天色。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class Patch_NativeSkyTint
    {
        private static int lastSubmitFrame = -1;
        private static Material tintMaterial;

        [HarmonyPriority(100)]
        [HarmonyBefore("RimExodus.Maps")]
        private static void Prefix() => SubmitFrameTint();

        private static void SubmitFrameTint()
        {
            if (!SeamlessNativeRendering.Enabled) return;
            if (!WorldRendererUtility.DrawingMap) return;
            var host = Find.CurrentMap;
            if (host == null || host.Disposed) return;
            if (Time.frameCount == lastSubmitFrame) return;
            if (!NativeSkyMesh.Build(host)) return;

            lastSubmitFrame = Time.frameCount;
            if (tintMaterial == null)
            {
                // 克隆材质，避免直接改 MatBases.LightOverlay 的属性范围。
                tintMaterial = new Material(MatBases.LightOverlay)
                {
                    name = "RimExodus_NativeSkyTint"
                };
            }

            // 天色由顶点色携带；材质色置零，shader 输出 vColor。
            tintMaterial.color = new Color(0f, 0f, 0f, 1f);
            tintMaterial.renderQueue = 4000;
            Graphics.DrawMesh(NativeSkyMesh.Mesh, Matrix4x4.identity, tintMaterial,
                0, null, 0, null, false, false);
        }
    }
}
