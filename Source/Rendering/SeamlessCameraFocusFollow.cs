using System;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 焦点跟着镜头走（2026-12，移植自 RimExodus.Borderless）。
    ///
    /// 连续摄像头允许镜头中心越过当前地图边界。RimExodus 只画**当前地图**的一圈邻图：
    /// 镜头在 A 图里推到 B 图深处时，视野外侧压着的是"B 的邻图"，那不是 A 的邻图，不会被画。
    /// 把 CurrentMap 切到 B 之后，这一圈就变成 B 的邻图，画面立刻有东西可画——黑色自然消失，
    /// 不需要改渲染层。
    ///
    /// 只在"镜头中心进入另一张有效地图方框 6 格以上"（<see cref="SeamlessCameraRange.TryFindValidMapAt"/>
    /// 的迟滞）时切换，并带 10 帧静默期 + 90 帧回切冷却：两张相邻图的方框有大块重叠，
    /// 没有冷却会在重叠区里来回弹，每弹一次就是一次切图。
    ///
    /// 调用时点固定为 `Game.UpdatePlay` 前缀里的帧准备阶段（在 REF 冻结本帧宿主之前）：
    /// 帧内切图虽然被 <see cref="SeamlessNativeRenderFrame"/> 兜得住，但会白白多花一帧；
    /// 放在帧起点则本帧的计划、宿主与相机从第一帧起就一致。
    /// </summary>
    internal static class SeamlessCameraFocusFollow
    {
        /// <summary>切图后的静默期：任何来源刚切完图，这段时间内不再自动切（防同帧反复）。</summary>
        private const int SuppressFrames = 10;

        /// <summary>回切冷却：刚离开的图在 N 帧内不再被自动切回（pawn 过缝后镜头停在缝上时防"过缝闪一下"）。</summary>
        private const int NoReturnFrames = 90;

        private static int suppressUntilFrame;
        private static int lastFromMapId = -1;
        private static int noReturnUntilFrame;
        private static int lastLogTick = -1000;

        internal static void Tick()
        {
            if (!SeamlessCameraRange.Enabled || Current.Game == null) return;
            if (Time.frameCount < suppressUntilFrame) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;
            // 只在两张图**都**是有效地图（家园 / 有玩家 pawn）之间自动切：玩家点进一张没有人的
            // 邻图看动物/物体时，镜头中心偶尔移出它的方框也不该被自动拽回殖民地——Borderless 的
            // 原始口径就是"两边都有效"（2026-12-03 用户实测：只查目标侧会随机取消焦点）。
            if (!SeamlessMapGovernance.IsEffectiveMap(current)) return;
            var driver = Find.CameraDriver;
            if (driver == null) return;

            var pos = SeamlessCameraControl.RootPosition(driver);
            if (!SeamlessCameraRange.TryFindValidMapAt(pos, current, out var target) || target == null || target == current)
                return;
            if (target.uniqueID == lastFromMapId && Time.frameCount < noReturnUntilFrame) return;
            if (!SeamlessViewProjection.TryProject(current, pos, target, out var projected)) return;

            var size = driver.RootSize;
            var newPos = new Vector3(projected.x, 0f, projected.z);
            suppressUntilFrame = Time.frameCount + SuppressFrames;
            lastFromMapId = current.uniqueID;
            noReturnUntilFrame = Time.frameCount + NoReturnFrames;

            // 走原版 setter：它负责休眠唤醒、殖民者栏刷新、地图 UI 通知等一整套切图语义。
            // 原生相机位置随后覆盖为"同一世界位置在新图坐标系里的坐标"。
            Current.Game.CurrentMap = target;
            driver.SetRootPosAndSize(newPos, size);
            SeamlessCameraControl.Apply(driver);

            if (RimExodusLog.Enabled(RimExodusLogModule.Transfer) && Find.TickManager != null
                && Find.TickManager.TicksGame - lastLogTick >= 120)
            {
                lastLogTick = Find.TickManager.TicksGame;
                Log.Message("[RimExodus] camera focus follows the view: map " + current.uniqueID
                    + " -> " + target.uniqueID + " at (" + newPos.x.ToString("F0") + ","
                    + newPos.z.ToString("F0") + ").");
            }
        }
    }
}
