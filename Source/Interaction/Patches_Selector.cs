using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 让鼠标能选中渲染在宿主地图边界外的相邻地块（口袋地图）上的对象。
    /// 仿 VMF 的 Patch_Selector_SelectableObjectsUnderMouse：反查鼠标位置命中口袋地图时
    /// 在该 Map 上收集可选对象；未命中时回退原版，宿主地图自身选中不受影响。
    /// </summary>
    [HarmonyPatch(typeof(Selector), "SelectableObjectsUnderMouse")]
    public static class Patch_Selector_SelectableObjectsUnderMouse
    {
        public static bool Prefix(ref IEnumerable<object> __result)
        {
            var hostMap = Find.CurrentMap;
            var mouseMapPosition = UI.MouseMapPosition();
            if (hostMap == null
                || !SeamlessMapUtility.TryResolveMouse(mouseMapPosition, hostMap, out var targetMap,
                    out var targetLocalCell, out var localMousePosition))
            {
                return true;
            }

            var results = SelectableObjects(targetMap, targetLocalCell, localMousePosition).ToList();
            __result = results;
            return results.Count == 0;
        }

        private static IEnumerable<object> SelectableObjects(Map targetMap, IntVec3 targetLocalCell, Vector3 localMousePosition)
        {
            var targetingParameters = new TargetingParameters
            {
                mustBeSelectable = true,
                canTargetPawns = true,
                canTargetBuildings = true,
                canTargetItems = true,
                mapObjectTargetsMustBeAutoAttackable = false
            };

            var selectableList = SeamlessGenUI.ThingsUnderMouse(localMousePosition, 1f, targetingParameters,
                targetMap, localMousePosition, null);
            foreach (var thing in selectableList)
            {
                yield return thing;
            }

            var zone = targetMap.zoneManager.ZoneAt(targetLocalCell);
            if (zone != null)
            {
                yield return zone;
            }
        }
    }

    /// <summary>
    /// 选中跨地图 Thing 时，原生 SelectInternal 会切换 CurrentMap 并把相机硬跳到该 Thing 上（聚焦）。
    /// 对于无缝地块，我们希望切换地图后相机保持相对偏移（玩家看上去还在看接缝附近的同一位置），
    /// 而不是聚焦到选中的 Pawn。这里在切图前记录相机位置，切图后用无感偏移覆盖原生聚焦。
    /// </summary>
    [HarmonyPatch(typeof(Selector), "SelectInternal")]
    public static class Patch_Selector_SelectInternal
    {
        public static void Prefix(object obj, out (Map target, Vector3 position, float size) __state)
        {
            __state = default;

            // 仅当即将选中跨图 Thing 且目标地图是当前地图的直接邻居时，才记录无感上下文。
            var thing = obj as Thing;
            var currentMap = Find.CurrentMap;
            if (thing == null || currentMap == null)
            {
                return;
            }
            var targetMap = thing.MapHeld;
            if (targetMap == null || targetMap == currentMap)
            {
                return;
            }

            if (SeamlessCameraFocus.TryGetCameraPosition(currentMap, targetMap, out var position))
                __state = (targetMap, position, Find.CameraDriver.RootSize);
        }

        public static void Postfix((Map target, Vector3 position, float size) __state)
        {
            // SelectInternal 可能提前返回，只在确实切到目标图后恢复相机。
            if (__state.target == null || Find.CurrentMap != __state.target) return;
            var pos = __state.position;
            Find.CameraDriver.SetRootPosAndSize(new Vector3(pos.x, 0f, pos.z), __state.size);
        }
    }
}
