using UnityEngine;
using RimWorld;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Single coordinate contract between seamless maps. A source-local point is either already in the
    /// destination map or translated into a common global view frame. Callers must explicitly choose
    /// the destination coordinate system and apply any view-specific policy themselves.
    ///
    /// Stable-origin contract: every seamless surface map has a persisted integer global
    /// origin O(map) assigned before its genSteps run. A direct-neighbor projection is
    /// round(O(source) - O(destination)); it is reciprocal and transitive, depends only on the two
    /// stored origins and does not require a loaded-map BFS or per-frame signature scan.
    /// </summary>
    public static class SeamlessViewProjection
    {
        /// <summary>
        /// Stable persisted origin O(map) for any seamless map (tile parent field or native parent
        /// component; (0,0) for null/old native maps). World coordinates = local coordinates + O(map).
        /// </summary>
        public static bool TryGetStableOrigin(Map map, out Vector2 origin)
        {
            origin = Vector2.zero;
            if (map == null || map.Disposed) return false;
            origin = SeamlessMapData.TileOrigin(map);
            return true;
        }

        /// <summary>
        /// Stable origin difference neighborLocal + offset = myLocal, i.e.
        /// round(O(neighbor) - O(my)). Use this instead of recomputing pairwise midpoints.
        /// </summary>
        public static IntVec3 StableNeighborOffset(Map neighbor, Map my)
            => SeamlessMapData.NeighborOffset(neighbor, my);

        /// <summary>
        /// View offset from source-local to destination-local coordinates:
        /// same map -> 0; otherwise only an active direct neighbor is accepted and the offset is
        /// round(O(source) - O(destination)). Non-neighbor, pocket/unaccepted maps and a dormant
        /// source return false. No link/placement fallback.
        /// </summary>
        private static bool TryGetViewOffset(Map sourceMap, Map destinationMap, out IntVec3 offset)
        {
            offset = IntVec3.Zero;
            if (sourceMap == null || destinationMap == null || sourceMap.Disposed || destinationMap.Disposed)
                return false;
            if (sourceMap == destinationMap) return true;
            if (SeamlessDormancyManager.IsDormant(sourceMap)) return false;
            if (sourceMap.Tile.Layer != destinationMap.Tile.Layer) return false;
            // Direct-neighbor gate: destination must hold a live link pointing back to source.
            // TryGetNeighborLink also rejects invalid/pocket/dormant source and cross-layer pairs.
            if (!SeamlessTileGraph.TryGetNeighborLink(destinationMap, sourceMap, out _)) return false;
            var sourceOrigin = SeamlessMapData.TileOrigin(sourceMap);
            var destinationOrigin = SeamlessMapData.TileOrigin(destinationMap);
            offset = new IntVec3(
                Mathf.RoundToInt(sourceOrigin.x - destinationOrigin.x), 0,
                Mathf.RoundToInt(sourceOrigin.y - destinationOrigin.y));
            return true;
        }

        public static bool TryProject(Map sourceMap, Vector3 sourceLocal, Map destinationMap, out Vector3 projected)
        {
            projected = sourceLocal;
            if (!TryGetViewOffset(sourceMap, destinationMap, out var offset)) return false;
            projected = SeamlessFramework.Enabled
                ? RimExodus.Maps.MapTransform.Translate(sourceLocal, offset)
                : sourceLocal + new Vector3(offset.x, 0f, offset.z);
            return true;
        }

        public static bool TryProject(Map sourceMap, IntVec3 sourceLocal, Map destinationMap, out IntVec3 projected)
        {
            if (TryGetViewOffset(sourceMap, destinationMap, out var offset))
            {
                projected = SeamlessFramework.Enabled ? RimExodus.Maps.MapTransform.Translate(sourceLocal, offset) : sourceLocal + offset;
                return true;
            }

            projected = IntVec3.Invalid;
            return false;
        }

        /// <summary>
        /// Symmetric projection helper for world-overlay pair validation. Only direct neighbors are
        /// accepted (same contract as <see cref="TryProject"/>); tries source→destination first and
        /// reverses destination→source when the source endpoint is dormant, so one dormant endpoint
        /// does not drop an otherwise valid direct pair.
        /// </summary>
        internal static bool TryProjectPair(Map sourceMap, Map destinationMap, out Vector3 projected)
        {
            if (TryProject(sourceMap, Vector3.zero, destinationMap, out projected)) return true;
            if (TryProject(destinationMap, Vector3.zero, sourceMap, out var reverse))
            {
                projected = new Vector3(-reverse.x, 0f, -reverse.z);
                return true;
            }
            projected = default;
            return false;
        }
    }
}
