using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 稳定全局原点（O(map)）薄门面：原点在每张地图生成时拟合并持久化
    /// （地块 parent 的 <see cref="MapParent_SeamlessTile.tileOrigin"/> / 原生 parent 图的
    /// <see cref="SeamlessTileManager.tileOrigin"/>），本类不再做 Find.Maps BFS 或 link 派生，
    /// 所有查询直接读稳定原点。保留既有 API 供外部（渲染缓存、Waves 反射、测试）编译/调用：
    /// - <see cref="Origin"/> / <see cref="TryGetOrigin"/> / <see cref="TryGetOrigins"/>；
    /// - <see cref="Version"/> / <see cref="EnsureFresh"/> / <see cref="Invalidate"/>：
    ///   版本在原点写入、邻居登记/清理、地图生成/移除（以及 EnsureFresh 发现换档/地图数变化）时递增，
    ///   供按地图缓存状态的消费者失效缓存。
    /// </summary>
    internal static class SeamlessMapPlacement
    {
        private static int version;
        private static Game trackedGame;
        private static int trackedMapCount = -1;

        /// <summary>Monotonic placement revision; consumers with per-map caches compare this to
        /// invalidate previously returned offsets.</summary>
        internal static int Version => version;

        /// <summary>
        /// Cheap once-per-frame refresh: bumps <see cref="Version"/> when the game or loaded map count
        /// changes. Projection itself reads stable origins directly (O(1)); no signature scans.
        /// </summary>
        internal static void EnsureFresh()
        {
            var game = Current.Game;
            var count = Find.Maps?.Count ?? 0;
            if (!ReferenceEquals(trackedGame, game) || count != trackedMapCount)
            {
                trackedGame = game;
                trackedMapCount = count;
                version++;
            }
        }

        /// <summary>Bump the placement revision (origin writes, link registration/cleanup, map add/remove).</summary>
        internal static void Invalidate()
        {
            version++;
        }

        /// <summary>Stable map origin (0 for null). Kept for external/legacy readers (e.g. Waves reflection).</summary>
        internal static Vector2 Origin(Map map)
        {
            return SeamlessMapData.TileOrigin(map);
        }

        /// <summary>
        /// Stable-origin lookup for loaded seamless map instances. Returns false for null/disposed,
        /// pocket maps and maps whose world tile is not accepted in the seamless layers.
        /// </summary>
        internal static bool TryGetOrigin(Map map, out Vector2 origin)
        {
            origin = Vector2.zero;
            if (map == null || map.Disposed) return false;
            if (!SeamlessTileRegistry.GetMapWorldTile(map).Valid) return false;
            origin = SeamlessMapData.TileOrigin(map);
            return true;
        }

        /// <summary>Look up two stable origins.</summary>
        internal static bool TryGetOrigins(Map first, Map second, out Vector2 firstOrigin, out Vector2 secondOrigin)
        {
            firstOrigin = Vector2.zero;
            secondOrigin = Vector2.zero;
            return TryGetOrigin(first, out firstOrigin) && TryGetOrigin(second, out secondOrigin);
        }

        /// <summary>
        /// Compatibility view-frame lookup: stable origins plus whether source is a direct neighbor
        /// of destination (destination's link to source) and that stored link offset. Projection
        /// (<see cref="SeamlessViewProjection.TryProject"/>) now reads stable origins directly.
        /// </summary>
        internal static bool TryGetViewFrame(Map sourceMap, Map destinationMap,
            out Vector2 sourceOrigin, out Vector2 destinationOrigin, out IntVec3 linkOffset, out bool hasDirectLink)
        {
            sourceOrigin = Vector2.zero;
            destinationOrigin = Vector2.zero;
            linkOffset = IntVec3.Zero;
            hasDirectLink = false;
            if (sourceMap == null || destinationMap == null || sourceMap.Disposed || destinationMap.Disposed)
                return false;
            if (!TryGetOrigin(sourceMap, out sourceOrigin)) return false;
            if (!TryGetOrigin(destinationMap, out destinationOrigin)) return false;
            if (SeamlessTileGraph.TryGetNeighborLink(destinationMap, sourceMap, out var info))
            {
                hasDirectLink = true;
                linkOffset = info.offset;
            }
            return true;
        }
    }
}
