using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Keeps the physical camera in the coordinate system captured by REF for the remainder of a
    /// render frame. Simulation may switch CurrentMap during TickManagerUpdate; the desired camera
    /// state is restored at the start of the next CameraDriver.Update, before the next plan set is
    /// collected. This is a display-only transaction and never delays the real focus change.
    /// </summary>
    internal static class SeamlessNativeRenderFrame
    {
        private static AccessTools.FieldRef<CameraDriver, Vector3> rootPos;
        private static AccessTools.FieldRef<CameraDriver, float> rootSize;
        private static MethodInfo applyPosition;
        private static FieldInfo viewRectFrame;
        private static bool resolved;
        private static bool ready;

        private static Game frameGame;
        private static Map frameHost;
        private static int frame = -1;
        private static Vector3 frameCameraPosition;
        private static float frameCameraSize;
        private static int alignedFrame = -1;

        private static bool restorePending;
        private static Game restoreGame;
        private static Map restoreMap;
        private static Vector3 restorePosition;
        private static float restoreSize;

        internal static Vector3 GetRootPosition(CameraDriver driver)
        {
            if (driver == null) return Vector3.zero;
            EnsureResolved();
            if (ready)
            {
                try { return rootPos(driver); }
                catch { }
            }
            return driver.MapPosition.ToVector3();
        }

        /// <summary>Called immediately before REF collects this frame's plan set.</summary>
        internal static void BeginFrame()
        {
            if (!SeamlessNativeRendering.Enabled || Current.Game == null || Find.CameraDriver == null
                || !EnsureResolved())
            {
                frameGame = null;
                frameHost = null;
                frame = -1;
                alignedFrame = -1;
                return;
            }

            frameGame = Current.Game;
            frameHost = Find.CurrentMap;
            frame = Time.frameCount;
            frameCameraPosition = GetRootPosition(Find.CameraDriver);
            frameCameraSize = Find.CameraDriver.RootSize;
            alignedFrame = -1;
        }

        /// <summary>
        /// Runs before REF opens a MapRenderScope. If focus changed after plan collection, remember
        /// the destination camera chosen by vanilla or another mod, then render this frame with the
        /// camera that belongs to the frozen plan host.
        /// </summary>
        internal static void AlignForMapUpdate()
        {
            if (!SeamlessNativeRendering.Enabled || frame != Time.frameCount || alignedFrame == frame
                || frameGame == null || frameGame != Current.Game || frameHost == null || frameHost.Disposed
                || Find.CurrentMap == null || Find.CurrentMap == frameHost || Find.CameraDriver == null
                || !EnsureResolved()) return;

            var driver = Find.CameraDriver;
            restoreGame = Current.Game;
            restoreMap = Find.CurrentMap;
            restorePosition = GetRootPosition(driver);
            restoreSize = driver.RootSize;

            if (!Apply(driver, frameCameraPosition, frameCameraSize)) return;
            restorePending = true;
            alignedFrame = frame;
        }

        /// <summary>Restores the destination camera before vanilla processes input for the next frame.</summary>
        internal static void RestoreBeforeCameraUpdate(CameraDriver driver)
        {
            if (!restorePending) return;
            restorePending = false;
            if (driver == null || restoreGame == null || restoreGame != Current.Game
                || restoreMap == null || restoreMap.Disposed || Find.CurrentMap != restoreMap) return;
            Apply(driver, restorePosition, restoreSize);
        }

        private static bool Apply(CameraDriver driver, Vector3 position, float size)
        {
            if (driver == null || !EnsureResolved()) return false;
            try
            {
                // Do not use SetRootPosAndSize here: it also clears drag/dolly state and changes
                // desiredSize. This transaction must affect only the physical display for one frame.
                rootPos(driver) = position;
                rootSize(driver) = size;
                applyPosition.Invoke(driver, null);
                viewRectFrame.SetValue(null, -1);
                return true;
            }
            catch (Exception ex)
            {
                ready = false;
                Log.WarningOnce("[RimExodus] Native render-frame camera coordination failed; "
                    + "mid-frame focus changes may expose an incomplete frame. " + ex, 0x52454643);
                return false;
            }
        }

        private static bool EnsureResolved()
        {
            if (resolved) return ready;
            resolved = true;
            try
            {
                rootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
                rootSize = AccessTools.FieldRefAccess<CameraDriver, float>("rootSize");
                applyPosition = AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject");
                viewRectFrame = AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame");
                ready = rootPos != null && rootSize != null && applyPosition != null && viewRectFrame != null;
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus] Native render-frame camera fields were not resolved: " + ex,
                    0x52454644);
                ready = false;
            }
            if (!ready)
                Log.WarningOnce("[RimExodus] Native render-frame camera coordination is unavailable; "
                    + "the game version may have changed.", 0x52454645);
            return ready;
        }

        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
        private static class CameraUpdatePatch
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix(CameraDriver __instance) => RestoreBeforeCameraUpdate(__instance);
        }

        [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
        private static class MapUpdatePatch
        {
            // Run immediately before REF's equally-late scope so ordinary third-party prefixes do
            // not observe the temporary display camera unless they explicitly order after REF.
            [HarmonyPriority(Priority.Last)]
            [HarmonyBefore("RimExodus.Maps")]
            private static void Prefix() => AlignForMapUpdate();
        }
    }
}
