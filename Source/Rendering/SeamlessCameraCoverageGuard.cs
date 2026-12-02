using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 视野覆盖守卫（2026-12，移植自 RimExodus.Borderless）。
    ///
    /// 连续摄像头只约束了**镜头中心**；屏幕上还能看到 `RootSize × 2` 高、`RootSize × aspect × 2`
    /// 宽的范围。横屏拉远时视野四角可能刚好越过"当前图 + 正在画的直接邻图"拼成的边界，
    /// 露出没有画出来的黑底——原版那一圈"视野 + 活动范围"本来就比已画区域大一点点。
    ///
    /// 做法：视野矩形取 9 个采样点（四角 + 四边中点 + 中心），逐点检查是否落在**已渲染地图**
    /// （当前图 + 非休眠直接邻图）的方框内：
    /// - 全覆盖 ⇒ 什么都不做（绝大多数帧）；
    /// - 有角露出去 ⇒ 先试"把镜头往并集里挪一点"（位移 ≤ 24 格，能全覆盖就只挪镜头，不缩视野）；
    /// - 挪也不行（视野本身比已画区域大）⇒ 二分找最大的可用缩放，最多压到原视野的 60%；
    ///   连 60% 都盖不住（世界边缘、没有更多邻图）就只记一条低频日志，不动视野。
    ///
    /// 没有邻图正在画（drawRects ≤ 1）时整段早退：普通单图的原版边界行为不属于本守卫的职责，
    /// 否则只会在每张普通地图的边缘白白把视野收小。
    /// </summary>
    internal static class SeamlessCameraCoverageGuard
    {
        /// <summary>最多缩到原来的多少（再小就不值得为两个角牺牲视野）。</summary>
        private const float MinSizeFactor = 0.6f;

        /// <summary>方框内缩容差（格）：接缝两侧有 1–3 格残差，按缩完的方框判定更接近实际像素。</summary>
        private const float RectInset = 2.5f;

        /// <summary>为"把视野挪回已画区域"允许移动镜头的最大距离（格）。超过就改成缩视野。</summary>
        private const float MaxNudgeCells = 24f;

        /// <summary>连续多少帧都判定"修不了"才打一条日志（正常游玩零日志）。</summary>
        private const int WarnIntervalFrames = 600;

        private struct Rect2
        {
            public float minX, maxX, minZ, maxZ;

            public bool Contains(float x, float z, float inset)
                => x >= minX + inset && x <= maxX - inset && z >= minZ + inset && z <= maxZ - inset;
        }

        private static readonly List<Rect2> drawRects = new List<Rect2>();
        private static int rectFrame = -1;
        private static Map rectMap;
        private static int lastWarnFrame = -1000;

        internal static bool Enabled => EndlessWorld.Enabled
            && RimExodusMod.Settings?.cameraCoverageGuard == true;

        /// <summary>`CameraDriver.Update` 的 Postfix 调用（位置与缩放都已由原版与并集夹取写好）。</summary>
        internal static void Tick(CameraDriver driver)
        {
            if (!Enabled || driver == null || !SeamlessCameraControl.Ready) return;
            var map = Find.CurrentMap;
            if (map == null || map.Disposed) return;
            var size = driver.RootSize;
            if (size <= 4f) return;
            EnsureRects(map);
            if (drawRects.Count <= 1) return; // 没有邻图参与绘制：保留原版边界，不接管
            var aspect = UI.screenHeight > 0 ? (float)UI.screenWidth / UI.screenHeight : 16f / 9f;
            var position = SeamlessCameraControl.RootPosition(driver);
            if (Covered(position, size, aspect)) return;

            // 1) 先试"把镜头往内挪一点"：找一张能整个装下视野的图，把中心夹进去。
            if (TryFindFittingNudge(position, size, aspect, out var nudge))
            {
                driver.SetRootPosAndSize(new Vector3(nudge.x, 0f, nudge.z), size);
                SeamlessCameraControl.Apply(driver);
                return;
            }

            // 2) 再试缩视野：二分找"刚好全被盖住"的最大 RootSize。
            var low = size * MinSizeFactor;
            if (!Covered(position, low, aspect))
            {
                if (Time.frameCount - lastWarnFrame > WarnIntervalFrames)
                {
                    lastWarnFrame = Time.frameCount;
                    Log.Message("[RimExodus] View coverage: even at " + low.ToString("F1")
                        + " the view is larger than the drawn maps (map " + map.uniqueID
                        + "); leaving the zoom alone.");
                }
                return;
            }
            var a = low;
            var b = size;
            for (var i = 0; i < 12; i++)
            {
                var mid = (a + b) * 0.5f;
                if (Covered(position, mid, aspect)) a = mid;
                else b = mid;
            }
            var target = a * 0.995f;
            if (size - target < 0.5f) return; // 差别太小，不值得动
            driver.SetRootPosAndSize(new Vector3(position.x, 0f, position.z), target);
            SeamlessCameraControl.Apply(driver);
        }

        /// <summary>视野能整个装进"某张已渲染图"时，把镜头中心夹到那张图的可用范围内（取最近）。</summary>
        private static bool TryFindFittingNudge(Vector3 position, float rootSize, float aspect, out Vector3 result)
        {
            result = position;
            var halfH = rootSize;
            var halfW = rootSize * aspect;
            var best = float.MaxValue;
            var found = false;
            for (var i = 0; i < drawRects.Count; i++)
            {
                var r = drawRects[i];
                var minX = r.minX + halfW + RectInset;
                var maxX = r.maxX - halfW - RectInset;
                var minZ = r.minZ + halfH + RectInset;
                var maxZ = r.maxZ - halfH - RectInset;
                if (minX > maxX || minZ > maxZ) continue; // 视野比这张图还大，装不下
                var cx = Mathf.Clamp(position.x, minX, maxX);
                var cz = Mathf.Clamp(position.z, minZ, maxZ);
                var d = (cx - position.x) * (cx - position.x) + (cz - position.z) * (cz - position.z);
                if (d >= best) continue;
                best = d;
                result = new Vector3(cx, position.y, cz);
                found = true;
            }
            return found && best <= MaxNudgeCells * MaxNudgeCells;
        }

        /// <summary>视野矩形的 9 个采样点是否全落在已渲染地图的方框里。</summary>
        private static bool Covered(Vector3 position, float rootSize, float aspect)
        {
            if (drawRects.Count == 0) return true; // 拿不到就放行（不接管比乱缩安全）
            var halfH = rootSize;
            var halfW = rootSize * aspect;
            for (var i = -1; i <= 1; i++)
            {
                for (var j = -1; j <= 1; j++)
                {
                    var x = position.x + i * halfW;
                    var z = position.z + j * halfH;
                    if (!AnyRectContains(x, z)) return false;
                }
            }
            return true;
        }

        private static bool AnyRectContains(float x, float z)
        {
            for (var i = 0; i < drawRects.Count; i++)
                if (drawRects[i].Contains(x, z, RectInset)) return true;
            return false;
        }

        /// <summary>
        /// 已渲染地图 = 当前图 + 正在画的直接邻图（<see cref="SeamlessTileGraph.GetAllNeighbors"/>，
        /// 休眠图不在其中）。按当前图坐标系投影成方框；每帧缓存一次。
        /// </summary>
        private static void EnsureRects(Map map)
        {
            if (rectFrame == Time.frameCount && rectMap == map) return;
            rectFrame = Time.frameCount;
            rectMap = map;
            drawRects.Clear();
            AddRect(map, 0f, 0f);
            List<SeamlessTileGraph.NeighborInfo> neighbors;
            try { neighbors = SeamlessTileGraph.GetAllNeighbors(map); }
            catch { return; }
            if (neighbors == null) return;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                if (neighbor.map == null || neighbor.map.Disposed) continue;
                if (!SeamlessViewProjection.TryProject(neighbor.map, Vector3.zero, map, out var offset)) continue;
                AddRect(neighbor.map, offset.x, offset.z);
            }
        }

        private static void AddRect(Map map, float ox, float oz)
        {
            drawRects.Add(new Rect2
            {
                minX = ox,
                maxX = ox + map.Size.x,
                minZ = oz,
                maxZ = oz + map.Size.z
            });
        }
    }
}
