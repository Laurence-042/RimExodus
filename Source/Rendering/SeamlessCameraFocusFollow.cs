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

        /// <summary>上一帧看到的当前地图（识别"地图是被别人切走的" = 玩家点击切换）。</summary>
        private static int lastSeenMapId = -1;

        /// <summary>焦点是玩家点击切进无效图的：在镜头中心离开那张图的方框之前，规则 1 不生效。</summary>
        private static bool manualFocus;

        internal static void Tick()
        {
            if (!SeamlessCameraRange.Enabled || Current.Game == null) return;
            if (Time.frameCount < suppressUntilFrame) return;
            var current = Find.CurrentMap;
            if (current == null || current.Disposed) return;

            // 焦点来源（2026-12-04 用户定稿的三条规则）：
            //  · 2.1 镜头移动、中心进入有效地图 ⇒ 强制切到有效地图（有效→有效、无效→有效都一样）；
            //  · 2.2 玩家**点击**无效地图里的 tile/实体切过去的焦点，此时 2.1 不生效；
            //  · 2.3 在无效地图内移动、没进入有效地图 ⇒ 不切。
            // 判定 2.2 的边界：地图不是被我们自己切走的、且落在无效图上 ⇒ 玩家点入。
            // 之后只要镜头中心**还在这张无效图的方框里**就压住规则 1（玩家正在观察它）；
            // 一旦中心离开方框（往有效图方向推出去），规则 1 立刻接管——这正是 2.1 要的行为。
            var effectiveNow = SeamlessMapGovernance.IsEffectiveMap(current);
            if (lastSeenMapId != current.uniqueID)
            {
                var switchedByUs = Time.frameCount < suppressUntilFrame;
                lastSeenMapId = current.uniqueID;
                manualFocus = !switchedByUs && !effectiveNow;
            }
            else if (effectiveNow)
            {
                manualFocus = false;
            }

            if (manualFocus)
            {
                var driverForBox = Find.CameraDriver;
                if (driverForBox == null) return;
                var p = SeamlessCameraControl.RootPosition(driverForBox);
                const float keep = 4f;
                if (p.x >= -keep && p.x <= current.Size.x + keep && p.z >= -keep && p.z <= current.Size.z + keep)
                    return; // 2.2/2.3：还在这张无效图里
                manualFocus = false; // 离开方框 ⇒ 放行规则 1
            }

            // 目标侧仍只认有效地图（TryFindValidMapAt 内部过滤），无效图永远不会被自动切进去。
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
