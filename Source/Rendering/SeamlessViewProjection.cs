using UnityEngine;
using RimWorld;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Single coordinate contract between seamless maps. A source-local point is either already in the
    /// destination map or translated from one active direct neighbor. Callers must explicitly choose the
    /// destination coordinate system and apply any view-specific policy themselves.
    /// </summary>
    public static class SeamlessViewProjection
    {
        /// <summary>
        /// Resolves the translation from source-local coordinates into a destination map's coordinates.
        /// Only the same map or an active direct seamless neighbor is accepted.
        /// </summary>
        private static bool TryGetLink(Map sourceMap, Map destinationMap, out NeighborLink link)
        {
            link = null;
            if (sourceMap == null || destinationMap == null || sourceMap.Disposed || destinationMap.Disposed)
            {
                return false;
            }

            if (sourceMap == destinationMap)
            {
                return true;
            }

            if (!SeamlessTileGraph.TryGetNeighborLink(destinationMap, sourceMap, out var info)) return false;
            link = info.link;
            return true;
        }

        public static bool TryProject(Map sourceMap, Vector3 sourceLocal, Map destinationMap, out Vector3 projected)
        {
            projected = sourceLocal;
            if (!TryGetLink(sourceMap, destinationMap, out var link)) return false;
            if (link != null)
                projected += link.displayOffset ??= SeamlessMapTopology.DisplayOffset(destinationMap, sourceMap, link.offset);
            return true;
        }

        internal static bool TryPickNeighbor(Map host, Vector3 position, out Map map, out IntVec3 cell, out Vector3 local)
        {
            map = host;
            local = position;
            cell = SeamlessMapUtility.MouseCell(position);
            if (!SeamlessSpatialQueries.Available(host)) return false;
            var neighbors = SeamlessTileGraph.GetAllNeighbors(host);
            for (int i = 0; i < neighbors.Count; i++)
            {
                var source = neighbors[i].map;
                if (!SeamlessSpatialQueries.Available(source)
                    || !TryProject(source, Vector3.zero, host, out var offset)) continue;
                var point = position - offset;
                var candidate = SeamlessMapUtility.MouseCell(point);
                if (!candidate.InBounds(source)) continue;
                if (!SeamlessPolygonGeometry.ContainsPoint(SeamlessPolygonGeometry.BuildPolygonVertices(
                        source.Tile, source.Size.x), source.Size.x, candidate)) continue;
                map = source;
                cell = candidate;
                local = point;
                return true;
            }
            return false;
        }

        public static bool TryProject(Map sourceMap, IntVec3 sourceLocal, Map destinationMap, out IntVec3 projected)
        {
            if (TryGetLink(sourceMap, destinationMap, out var link))
            {
                projected = link == null ? sourceLocal : sourceLocal + link.offset;
                return true;
            }

            projected = IntVec3.Invalid;
            return false;
        }
    }
}
