using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 连续摄像头的可活动范围（2026-12，移植自 RimExodus.Borderless）。
    ///
    /// 原版 `CameraDriver.Update` 把 `rootPos` 夹在当前地图的 `[2, size-2]` 里。无缝世界里
    /// 当前地图周围一圈已加载邻图会被画进同一坐标系，所以可活动范围应该是**所有有效地图
    /// 方框的并集**：每张图贡献自己的 `[2, size-2]` 正方形，按 <see cref="SeamlessViewProjection"/>
    /// 平移到宿主坐标系，并集就是"镜头中心可以站的地方"。
    ///
    /// 为什么只算**有效地图**（<see cref="SeamlessMapGovernance.IsEffectiveMap"/>）：单张没人没家的
    /// 新图周围只有无人邻图时，活动范围必须与纯原版完全一致——这样周围一圈邻图正好盖满屏幕，
    /// 不会因为镜头跟着地图走而把没生成的区域露出来。只有玩家真的在第二张图上有了立足点
    /// （走过去留下 pawn，或自己的前哨 / 家园），活动范围才向它扩展。
    /// **当前地图若无效，不计入范围**（2026-12-04 用户定案，规则 2）：玩家点击无效图里的 tile/实体
    /// 把焦点切过去后，镜头仍夹在上一个有效地图的方框里，范围不扩到无效图的未加载边缘；焦点可以
    /// 停在那张图上观察，但不会被允许走到它四周没生成的地方。
    ///
    /// 夹取形状是**矩形并集**而不是包围盒：包围盒只用来放宽原版 clamp（transpiler 的 Bounds），
    /// 落到并集外的台阶处由 Postfix 夹回最近矩形；不回正、不甩镜头。
    /// </summary>
    internal static class SeamlessCameraRange
    {
        private struct UnionRect
        {
            public float minX, maxX, minZ, maxZ;
            public bool Contains(float x, float z) => x >= minX && x <= maxX && z >= minZ && z <= maxZ;
        }

        private static readonly List<UnionRect> rects = new List<UnionRect>();
        private static readonly List<UnionRect> pending = new List<UnionRect>();
        private static Map cachedHost;
        private static int cachedSignature = int.MinValue;
        private static int cachedFrame = -1;
        private static bool valid;

        internal static bool RangeValid => valid;

        internal static int RectCount => rects.Count;

        /// <summary>连续摄像头是否接管（总开关 + 设置开启 + 当前地图有效 + 相机私有字段可解析）。</summary>
        internal static bool Enabled
        {
            get
            {
                if (!EndlessWorld.Enabled) return false;
                if (RimExodusMod.Settings?.continuousCamera != true) return false;
                if (Current.Game == null) return false;
                var map = Find.CurrentMap;
                if (map == null || map.Disposed) return false;
                return SeamlessCameraControl.Ready;
            }
        }

        /// <summary>transpiler 用的包围盒：只用于放宽原版 clamp，真正的形状判定走 <see cref="TryClampIntoUnion"/>。</summary>
        internal static void Bounds(Map host, out float minX, out float maxX, out float minZ, out float maxZ)
        {
            var sizeX = host != null && !host.Disposed ? host.Size.x : 250f;
            var sizeZ = host != null && !host.Disposed ? host.Size.z : 250f;
            Ensure(host);
            if (!valid || rects.Count == 0)
            {
                minX = 2f;
                maxX = sizeX - 2f;
                minZ = 2f;
                maxZ = sizeZ - 2f;
                return;
            }
            var bboxMinX = float.MaxValue;
            var bboxMaxX = float.MinValue;
            var bboxMinZ = float.MaxValue;
            var bboxMaxZ = float.MinValue;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (r.minX < bboxMinX) bboxMinX = r.minX;
                if (r.maxX > bboxMaxX) bboxMaxX = r.maxX;
                if (r.minZ < bboxMinZ) bboxMinZ = r.minZ;
                if (r.maxZ > bboxMaxZ) bboxMaxZ = r.maxZ;
            }
            // 并集必须包含原版矩形：范围只许放宽，不许收窄（收窄会让原版 clamp 把镜头推得更里面）。
            minX = Mathf.Min(2f, bboxMinX);
            maxX = Mathf.Max(sizeX - 2f, bboxMaxX);
            minZ = Mathf.Min(2f, bboxMinZ);
            maxZ = Mathf.Max(sizeZ - 2f, bboxMaxZ);
        }

        /// <summary>把越界的镜头位置夹到最近的合法矩形；返回 true = 需要重刷相机变换。</summary>
        internal static bool TryClampIntoUnion(Vector3 pos, out Vector3 clamped)
        {
            clamped = pos;
            Ensure(Find.CurrentMap);
            if (!valid || rects.Count == 0) return false;
            for (var i = 0; i < rects.Count; i++)
                if (rects[i].Contains(pos.x, pos.z)) return false;

            var bestDist = float.MaxValue;
            var found = false;
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                var cx = Mathf.Clamp(pos.x, r.minX, r.maxX);
                var cz = Mathf.Clamp(pos.z, r.minZ, r.maxZ);
                var d = (cx - pos.x) * (cx - pos.x) + (cz - pos.z) * (cz - pos.z);
                if (d >= bestDist) continue;
                bestDist = d;
                clamped = new Vector3(cx, pos.y, cz);
                found = true;
            }
            return found;
        }

        /// <summary>
        /// 镜头中心落进另一张**有效地图**的方框时返回它（焦点跟随用）。
        /// 迟滞：镜头中心还在当前图方框内（留 4 格死区）就绝不换图——两张相邻图的方框有约
        /// 34 格重叠，按"离边框最远"挑会在重叠区里来回弹，每弹一次就是一次切图。
        /// </summary>
        internal static bool TryFindValidMapAt(Vector3 pos, Map host, out Map target)
        {
            target = null;
            if (host == null || host.Disposed) return false;

            // 迟滞：镜头中心还在当前地图方框内（留 4 格死区）就绝不换图——两张相邻图的方框有
            // 约 34 格重叠，按"离边框最远"挑会在重叠区里来回弹，每弹一次就是一次切图。
            // 当前地图本身是不是"有效地图"都适用：查看一张尚无玩家的邻图时也不该被拽走。
            // 迟滞只对**有效图**有意义：两张有效图方框有大块重叠，按"离边框最远"挑会来回弹。
            // 当前图是**无效图**时不做这个迟滞——规则 1 要求"无效图 → 有效图"必须切，
            // 而镜头范围本就夹在有效图并集里，中心通常还在无效图方框内，迟滞会把规则 1 永久挡住
            // （2026-12-04 自测实测：stage3 switch=FAIL(still invalid)）。
            if (SeamlessMapGovernance.IsEffectiveMap(host))
            {
                const float keep = 4f;
                if (pos.x >= -keep && pos.x <= host.Size.x + keep
                    && pos.z >= -keep && pos.z <= host.Size.z + keep)
                    return false;
            }

            var bestMargin = float.MinValue;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap || m == host) continue;
                if (!SeamlessMapGovernance.IsEffectiveMap(m)) continue;
                var mTile = SeamlessTileRegistry.GetMapWorldTile(m);
                if (!mTile.Valid || mTile.Layer != host.Tile.Layer) continue;
                if (!SeamlessViewProjection.TryProject(m, Vector3.zero, host, out var off)) continue;
                var minX = off.x + 2f;
                var maxX = off.x + m.Size.x - 2f;
                var minZ = off.z + 2f;
                var maxZ = off.z + m.Size.z - 2f;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ) continue;
                // 命中的是"离边框最远"的那张（重叠区里选更深入的那个），并留 6 格迟滞。
                var margin = Mathf.Min(Mathf.Min(pos.x - minX, maxX - pos.x), Mathf.Min(pos.z - minZ, maxZ - pos.z));
                if (margin < 6f || margin <= bestMargin) continue;
                bestMargin = margin;
                target = m;
            }
            return target != null;
        }

        // ------------------------------------------------------------------ 重建

        /// <summary>
        /// 每帧最多重建一次；签名 = 有效地图集合（uniqueID + tile + 舍入后的平移）。
        /// 平移用 <see cref="SeamlessViewProjection.TryProject"/> 的浮点结果：REF 与 legacy 的
        /// 平移都经同一入口，签名的舍入只用于"变了才重建"，不参与实际夹取。
        /// </summary>
        private static void Ensure(Map host)
        {
            if (host == null || host.Disposed || !host.Tile.Valid)
            {
                valid = false;
                rects.Clear();
                cachedHost = null;
                cachedSignature = int.MinValue;
                cachedFrame = -1;
                return;
            }
            if (cachedFrame == Time.frameCount && cachedHost == host) return;

            pending.Clear();
            var signature = 17;
            for (var i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m == null || m.Disposed || m.IsPocketMap) continue;
                // 只有有效地图（家园 / 有玩家 pawn）进入活动范围。当前地图若是无效邻图，焦点可以
                // 停在它上面（看接缝附近的生物/物体），但镜头仍夹在最近的有效地图里——否则范围会
                // 扩到无效图，被推到它没有加载邻图的边缘时就会露出未加载区域。
                // （2026-12-03 用户定案：严格只按有效图，当前图不扩范围。）
                if (!SeamlessMapGovernance.IsEffectiveMap(m)) continue;
                var tile = SeamlessTileRegistry.GetMapWorldTile(m);
                if (!tile.Valid || tile.Layer != host.Tile.Layer) continue;

                float ox = 0f, oz = 0f;
                if (m != host)
                {
                    if (!SeamlessViewProjection.TryProject(m, Vector3.zero, host, out var off)) continue;
                    ox = off.x;
                    oz = off.z;
                }
                pending.Add(new UnionRect
                {
                    minX = ox + 2f,
                    maxX = ox + m.Size.x - 2f,
                    minZ = oz + 2f,
                    maxZ = oz + m.Size.z - 2f
                });
                signature = signature * 31 + m.uniqueID;
                signature = signature * 31 + tile.tileId;
                signature = signature * 31 + Mathf.RoundToInt(ox * 4f);
                signature = signature * 31 + Mathf.RoundToInt(oz * 4f);
            }

            cachedFrame = Time.frameCount;
            if (cachedHost == host && cachedSignature == signature) return;
            cachedHost = host;
            cachedSignature = signature;
            rects.Clear();
            rects.AddRange(pending);
            valid = rects.Count > 0;
        }
    }
}
