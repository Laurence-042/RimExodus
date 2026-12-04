using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 连续摄像头：放宽 `CameraDriver.Update` 里两个 `Mathf.Clamp(rootPos.x/z, 2, size-2)`。
    ///
    /// 原版每帧把镜头夹在当前地图的 `[2, size-2]` 内。这里换成"可活动范围并集"的包围盒，
    /// 真正的形状判定交给 Postfix（落到矩形并集的台阶外就夹到最近矩形）——只在边界停住，
    /// 不回正、不甩镜头，但必须立刻重刷 transform 并作废视野缓存。
    ///
    /// transpiler 的纪律（见 AGENTS 第 13 条）：只原地 mutate `CodeInstruction` 的 opcode/operand，
    /// 不替换对象（会丢 labels）；只认"正好两个 `Mathf.Clamp(float,float,float)`"这一种原版形状，
    /// 数量不对就只记一条 Warning 并原样返回——安全降级 = 原版行为。
    /// 设置关闭时 ClampX/ClampZ 内部直接回落 Mathf.Clamp，效果与不装补丁一致。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_CameraDriver_Update_ContinuousClamp
    {
        private static bool reported;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            var clampFloat = AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp),
                new[] { typeof(float), typeof(float), typeof(float) });
            var clampX = AccessTools.Method(typeof(Patch_CameraDriver_Update_ContinuousClamp), nameof(ClampX));
            var clampZ = AccessTools.Method(typeof(Patch_CameraDriver_Update_ContinuousClamp), nameof(ClampZ));
            var seen = 0;
            for (var i = 0; i < list.Count && seen < 2; i++)
            {
                var instruction = list[i];
                if (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) continue;
                if (!Equals(instruction.operand, clampFloat)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = seen == 0 ? clampX : clampZ;
                seen++;
            }
            if (seen != 2 && !reported)
            {
                reported = true;
                Log.Warning("[RimExodus] Continuous camera found " + seen
                    + " Mathf.Clamp(float) calls in CameraDriver.Update (expected 2); the camera stays vanilla.");
            }
            return list;
        }

        /// <summary>transpiler：第 1 个 clamp（x 轴）。</summary>
        private static float ClampX(float value, float min, float max)
        {
            var map = Find.CurrentMap;
            if (map == null || !SeamlessCameraRange.Enabled)
                return Mathf.Clamp(value, min, max);
            SeamlessCameraRange.Bounds(map, out var low, out var high, out _, out _);
            return Mathf.Clamp(value, low, high);
        }

        /// <summary>transpiler：第 2 个 clamp（z 轴）。</summary>
        private static float ClampZ(float value, float min, float max)
        {
            var map = Find.CurrentMap;
            if (map == null || !SeamlessCameraRange.Enabled)
                return Mathf.Clamp(value, min, max);
            SeamlessCameraRange.Bounds(map, out _, out _, out var low, out var high);
            return Mathf.Clamp(value, low, high);
        }
    }

    /// <summary>
    /// 并集约束（`CameraDriver.Update` 的 Postfix）：包围盒放宽之后，矩形并集有台阶，
    /// 落到台阶外就退回最近合法矩形。
    /// `ApplyPositionToGameObject` 在原方法末尾已经跑过，只改字段 = 本帧仍按越界位置渲染，
    /// 所以必须立刻重刷 transform，并作废 `CurrentViewRect` 缓存——否则本帧的邻图渲染仍按旧
    /// 视野裁剪，看起来就是"镜头过去了、那边还黑着"。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class Patch_CameraDriver_Update_UnionGuard
    {
        private static void Postfix(CameraDriver __instance)
        {
            if (__instance == null || Find.CurrentMap == null || !SeamlessCameraRange.Enabled) return;
            var position = SeamlessCameraControl.RootPosition(__instance);
            if (SeamlessCameraRange.TryClampIntoUnion(position, out var clamped)
                && (clamped - position).sqrMagnitude >= 0.0001f)
            {
                SeamlessCameraControl.SetRootPosition(__instance, clamped);
                SeamlessCameraControl.Apply(__instance);
            }
            // 2026-12-04：这里原本还会调用 SeamlessCameraCoverageGuard（先挪镜头、挪不动再收视野）。
            // 用户实机（海边、地图上边界、最远缩放 RootSize=60）触发连续强制放大：
            // 守卫按"有没有地图真的画了地形"采样，接缝的顶点缝必然判成未覆盖，于是 60 → 55 → 44
            // 一路把视距压下来（Player.log 2026-12-04 11:32–11:35 的 rootSize 60.0 -> 55.1 -> 44.5）。
            // 视区里的空洞格现在由 SeamlessTileRenderer.CollectViewBackdrop 补画（近黑像素 0），
            // 不再需要限制视野；镜头只由玩家输入 + 有效地图并集决定，任何情况下都不改缩放。
            // 镜头在动：补唤醒当前图的休眠邻圈（每秒一次），并给靠近接缝的方向提前解冻对端。
            SeamlessWorldCoverage.EnsureVisibleRingAwake();
            SeamlessWorldCoverage.PrewarmApproach();
        }
    }
}
