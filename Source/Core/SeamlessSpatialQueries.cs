using System;
using System.Collections.Generic;
using RimExodus.Maps;
using Verse;

namespace RimExodus
{
    /// <summary>Simulation geometry is independent of both backend and drawing settings.</summary>
    internal static class SeamlessSpatialQueries
    {
        private static readonly Func<Map, MapCellSpace> Provider = Capture;
        internal static void Configure() => MapRuntime.Current?.Spatial.SetProvider(SeamlessFramework.Owner, Provider);
        internal static bool Available(Map map) => map != null && !map.Disposed
            && SeamlessTileRegistry.GetMapWorldTile(map).Valid
            && !SeamlessDormancyManager.IsDormant(map) && !IncrementalMapGenerator.IsGenerating(map);

        internal static bool TryCapture(Map map, out MapCellSpace space)
        {
            space = null;
            var runtime = MapRuntime.Current;
            if (runtime == null) return false;
            runtime.Spatial.SetProvider(SeamlessFramework.Owner, Provider);
            return runtime.Spatial.TryCapture(SeamlessFramework.Owner, map, out space);
        }
        private static MapCellSpace Capture(Map reference)
        {
            if (!Available(reference)) return null;
            var entries = new List<MapCellPlacement> { Placement(reference, IntVec3.Zero) };
            // 邻图按绘制顺序的逆序登记：接缝拐角同一格同时落在两张邻图多边形内时，
            // MapCellSpace.TryResolve 取首个命中，逆序即得到后画（屏幕上层）的那张图。
            // 参考图仍在最前，保持“当前图优先”的归属规则。
            var neighbors = SeamlessTileGraph.GetAllNeighbors(reference);
            for (var i = neighbors.Count - 1; i >= 0; i--)
            {
                var neighbor = neighbors[i];
                if (Available(neighbor.map) && SeamlessViewProjection.TryProject(neighbor.map, IntVec3.Zero, reference, out var origin))
                    entries.Add(Placement(neighbor.map, origin));
            }
            return new MapCellSpace(reference, entries);
        }
        private static MapCellPlacement Placement(Map map, IntVec3 origin)
        {
            int size = map.Size.x;
            var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(SeamlessTileRegistry.GetMapWorldTile(map), size);
            // Same reference-first ownership rule as SeamlessTileRegistry, including boundary ties.
            return new MapCellPlacement(map, origin, cell => SeamlessPolygonGeometry.ContainsPoint(polygon, size, cell));
        }
    }
}
