using System;
using HarmonyLib;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 相机底层读写（2026-12，无边世界：连续摄像头）。
    ///
    /// `CameraDriver` 的位置是私有字段 `rootPos`（浮点格坐标）。公开的 `MapPosition` 已取整，
    /// 跨图夹取会丢小数，不能拿来写。把 rootPos 写进相机 transform 的唯一入口是
    /// `ApplyPositionToGameObject`；移动后还必须作废 `lastViewRectGetFrame`（`CurrentViewRect`
    /// 的每帧缓存），否则本帧渲染仍按移动前的视野裁剪——表现为"镜头已经过去了、那边还没画出来"。
    ///
    /// 帧级事务已上移到 REF（`MapRuntime.Rendering` 的 `MapRenderFrameCoordinator`）：REF 负责
    /// "这一帧用哪个坐标系"，本类负责"玩家把镜头推到哪里"。读取走 REF 公开的
    /// `MapRenderService.CameraPosition`，避免两处各自解析私有字段；写入保持独立，失败时只禁用
    /// 连续摄像头，不牵连帧级修复。
    /// </summary>
    internal static class SeamlessCameraControl
    {
        private static bool resolved;
        private static bool ready;
        private static AccessTools.FieldRef<CameraDriver, Vector3> rootPos;
        private static System.Reflection.MethodInfo applyPosition;
        private static System.Reflection.FieldInfo viewRectFrame;

        /// <summary>私有字段解析成功（失败时连续摄像头整体降级为原版行为）。</summary>
        internal static bool Ready
        {
            get
            {
                Resolve();
                return ready;
            }
        }

        private static void Resolve()
        {
            if (resolved) return;
            resolved = true;
            try
            {
                rootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
                applyPosition = AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject");
                viewRectFrame = AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame");
                ready = rootPos != null && applyPosition != null && viewRectFrame != null;
            }
            catch (Exception ex)
            {
                ready = false;
                Log.WarningOnce("[RimExodus] Continuous camera could not resolve CameraDriver internals: " + ex,
                    0x52454331);
            }
            if (!ready)
                Log.WarningOnce("[RimExodus] Continuous camera is unavailable on this game version; "
                    + "the camera stays vanilla.", 0x52454332);
        }

        /// <summary>读浮点 rootPos（取整的 MapPosition 不能用于跨图夹取）。字段归 REF，读取走它的公开入口。</summary>
        internal static Vector3 RootPosition(CameraDriver driver)
        {
            if (driver == null) return Vector3.zero;
            var rendering = MapRuntime.Current?.Rendering;
            return rendering != null ? rendering.CameraPosition : driver.MapPosition.ToVector3();
        }

        /// <summary>写 rootPos 但不刷新 transform；同一帧里连续改多次时用，最后调一次 <see cref="Apply"/>。</summary>
        internal static bool SetRootPosition(CameraDriver driver, Vector3 position)
        {
            Resolve();
            if (!ready || driver == null) return false;
            try
            {
                rootPos(driver) = position;
                return true;
            }
            catch (Exception ex)
            {
                ready = false;
                Log.WarningOnce("[RimExodus] Continuous camera write failed; the camera stays vanilla: " + ex,
                    0x52454333);
                return false;
            }
        }

        /// <summary>把 rootPos 立刻写进相机 transform 并作废本帧的 CurrentViewRect 缓存。</summary>
        internal static void Apply(CameraDriver driver)
        {
            Resolve();
            if (!ready || driver == null) return;
            try
            {
                applyPosition.Invoke(driver, null);
                viewRectFrame.SetValue(null, -1);
            }
            catch (Exception ex)
            {
                ready = false;
                Log.WarningOnce("[RimExodus] Continuous camera apply failed; the camera stays vanilla: " + ex,
                    0x52454334);
            }
        }

        /// <summary>把镜头位置夹进指定地图的 [2, size-2] 方框（切图后保证新图第一帧有内容）。</summary>
        internal static void ClampIntoMap(CameraDriver driver, Map map)
        {
            if (driver == null || map == null || map.Disposed || !Ready) return;
            var pos = RootPosition(driver);
            var x = Mathf.Clamp(pos.x, 2f, map.Size.x - 2f);
            var z = Mathf.Clamp(pos.z, 2f, map.Size.z - 2f);
            if (Mathf.Abs(x - pos.x) < 0.01f && Mathf.Abs(z - pos.z) < 0.01f) return;
            driver.SetRootPosAndSize(new Vector3(x, 0f, z), driver.RootSize);
            Apply(driver);
        }
    }
}
