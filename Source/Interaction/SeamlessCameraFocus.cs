using RimWorld;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodus
{
    public static class SeamlessCameraFocus
    {
        internal static MapCameraSnapshot CaptureFor(Map currentMap, Map targetMap, Vector3? fallback = null)
        {
            var camera = MapCameraSnapshot.Capture();
            if (!SeamlessViewProjection.TryProject(targetMap, Vector3.zero, currentMap, out var offset))
                return fallback.HasValue ? camera.At(fallback.Value) : default;
            var position = camera.Position - offset;
            return camera.At(new Vector3(position.x, 0f, position.z));
        }

        // Notify_SwitchedMap 会覆盖位置和缩放，必须在切图后一起恢复。
        internal static MapCameraSnapshot Focus(Map source, Map target, Vector3? fallback = null)
        {
            if (Find.CurrentMap == target) return default;
            var camera = CaptureFor(source, target, fallback);
            if (!camera.IsValid && !fallback.HasValue) return default;
            Current.Game.CurrentMap = target;
            if (Find.CurrentMap != target) return default;
            camera.Restore();
            return camera;
        }

        // 在续程前聚焦一次，避免 SelectInternal 再次跳镜头。
        public static void TryAutoFocusOnArrival(Pawn pawn, Map arrivalMap)
        {
            if (pawn?.IsColonist != true || arrivalMap?.Parent is not MapParent_SeamlessTile parent
                || parent.autoFocused || Find.CurrentMap is not { } currentMap || currentMap == arrivalMap) return;

            var camera = Focus(currentMap, arrivalMap);
            if (!camera.IsValid)
            {
                if (RimExodusLog.Enabled(RimExodusLogModule.Transfer))
                    Log.Message($"[RimExodus] Auto-focus skipped: no camera projection from map {currentMap.uniqueID} to {arrivalMap.uniqueID}.");
                return;
            }
            parent.autoFocused = true;
            if (RimExodusLog.Enabled(RimExodusLogModule.Transfer))
                Log.Message($"[RimExodus] Auto-focused to map {arrivalMap.uniqueID}, camera at {camera.Position}.");
        }
    }
}
