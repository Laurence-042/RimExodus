#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Shared map/neighbor-link helpers for the 1.7 render-only world seam fields
    /// (snow depth field and future fog alignment). Keep the exact map filter and
    /// coordinate tolerances here so both consumers agree.
    /// </summary>
    internal static class SeamlessSharedWorld
    {
        internal static long Key(int wx, int wz) => ((long)wx << 32) ^ (uint)wz;

        internal static bool IsUsableMap(Map m, bool requireFogGrid, bool requireSnowGrids, bool requireSquare)
        {
            if (m == null || m.Disposed || m.IsPocketMap) return false;
            if (requireFogGrid && m.fogGrid == null) return false;
            if (requireSnowGrids && (m.snowGrid == null || m.terrainGrid == null)) return false;
            if (m.Size.x <= 0 || m.Size.z <= 0 || (requireSquare && m.Size.x != m.Size.z)) return false;
            if (!SeamlessTileRegistry.GetMapWorldTile(m).Valid) return false;
            if (MapGenerator.mapBeingGenerated == m || IncrementalMapGenerator.IsGenerating(m)) return false;
            return true;
        }

        /// <summary>Find the neighbor link from <paramref name="from"/> to <paramref name="to"/>, if any.</summary>
        internal static bool TryGetNeighborLink(Map from, Map to, out NeighborLink link)
        {
            link = null;
            if (from == null || to == null) return false;
            List<NeighborLink> links;
            try { links = SeamlessMapData.Neighbors(from); }
            catch { return false; }
            if (links == null) return false;
            for (var i = 0; i < links.Count; i++)
            {
                var candidate = links[i];
                if (candidate?.neighbor?.Map != to) continue;
                link = candidate;
                return true;
            }
            return false;
        }

        /// <summary>Renderer uses originDelta only while |originDelta - link.offset| <= 6 on both axes.</summary>
        internal static bool WithinLinkTolerance(NeighborLink link, int dx, int dz)
            => link != null
               && Math.Abs(dx - link.offset.x) <= 6
               && Math.Abs(dz - link.offset.z) <= 6;

        /// <summary>Missing projection (or agreement within 0.51 cells) passes the coordinate check.</summary>
        internal static bool MatchesProjection(Map from, Map to, int dx, int dz)
            => !SeamlessViewProjection.TryProject(from, Vector3.zero, to, out var projected)
               || (Mathf.Abs(projected.x - dx) <= 0.51f && Mathf.Abs(projected.z - dz) <= 0.51f);
    }
}
#endif
