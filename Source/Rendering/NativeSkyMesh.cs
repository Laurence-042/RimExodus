using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// native 天色网格：把视野切成 8 格网格，顶点色按到各图多边形的距离混合该图 sky。
    /// 全视野网格直接覆盖 host + 邻图；各图自己的 lighting section 只保留 glow/roof
    /// （见 <see cref="Patch_NativeNeighborVisualOwner"/>），本网格负责统一天色，避免每图各染一层
    /// 造成双重暗化。
    ///
    /// 只依赖公开面：SeamlessTileGraph.PopulateNeighbors / SeamlessPolygonGeometry /
    /// SeamlessViewProjection.TryProject / SeamlessDormancyManager / IncrementalMapGenerator。
    /// </summary>
    internal static class NativeSkyMesh
    {
        private const float GridStep = 8f;
        private const float BlendWidth = 24f;

        private struct MapEntry
        {
            internal readonly Map map;
            internal readonly List<Vector2> polygon;
            internal readonly Color sky;
            internal readonly Vector2 offset;

            internal MapEntry(Map map, List<Vector2> polygon, Color sky, Vector2 offset)
            {
                this.map = map;
                this.polygon = polygon;
                this.sky = sky;
                this.offset = offset;
            }
        }

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>();
        private static readonly List<MapEntry> maps = new List<MapEntry>();
        private static readonly List<Vector3> verts = new List<Vector3>();
        private static readonly List<Color32> vertexColors = new List<Color32>();
        private static readonly List<int> tris = new List<int>();
        private static readonly Dictionary<int, (int tile, int size, List<Vector2> polygon)> polygonCache =
            new Dictionary<int, (int, int, List<Vector2>)>();

        private static Mesh mesh;
        private static int lastGeometrySignature;
        private static int lastColorFrame = -9999;
        private static bool cacheValid;

        internal static Mesh Mesh => mesh;

        internal static bool Build(Map hostMap)
        {
            if (hostMap == null || hostMap.Disposed) return false;
            if (!DebugViewSettings.drawLightingOverlay) return false;

            var driver = Find.CameraDriver;
            if (driver == null) return false;

            if (mesh == null)
            {
                mesh = new Mesh { name = "RimExodus_NativeSkyTint" };
                mesh.MarkDynamic();
            }

            maps.Clear();
            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(hostMap, neighbors);

            var view = driver.CurrentViewRect;
            var signature = GeometrySignature(hostMap, view);
            if (cacheValid && signature == lastGeometrySignature && mesh != null
                && Time.frameCount - lastColorFrame < 30)
                return true;

            var hostPoly = PolygonOf(hostMap);
            if (hostPoly == null || hostPoly.Count < 3) return false;
            maps.Add(new MapEntry(hostMap, hostPoly, SkyOf(hostMap), Vector2.zero));

            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                if (neighbor.map == null || neighbor.map.Disposed) continue;
                if (SeamlessDormancyManager.IsDormant(neighbor.map)) continue;
                if (IncrementalMapGenerator.IsGenerating(neighbor.map)) continue;
                if (!SeamlessViewProjection.TryProject(neighbor.map, Vector3.zero, hostMap, out var projected))
                    continue;
                var polygon = PolygonOf(neighbor.map);
                if (polygon == null || polygon.Count < 3) continue;
                maps.Add(new MapEntry(neighbor.map, polygon, SkyOf(neighbor.map),
                    new Vector2(projected.x, projected.z)));
            }

            var raw = view;
            var marginX = 8;
            var marginZ = 8;
            var minX = (float)raw.minX - marginX;
            var maxX = (float)raw.maxX + marginX;
            var minZ = (float)raw.minZ - marginZ;
            var maxZ = (float)raw.maxZ + marginZ;
            var y = AltitudeLayer.LightingOverlay.AltitudeFor();

            var cols = Mathf.Clamp(Mathf.CeilToInt((maxX - minX) / GridStep), 1, 512);
            var rows = Mathf.Clamp(Mathf.CeilToInt((maxZ - minZ) / GridStep), 1, 512);
            var stepX = (maxX - minX) / cols;
            var stepZ = (maxZ - minZ) / rows;

            verts.Clear();
            vertexColors.Clear();
            tris.Clear();
            for (var r = 0; r <= rows; r++)
            {
                var z = minZ + r * stepZ;
                for (var c = 0; c <= cols; c++)
                {
                    var x = minX + c * stepX;
                    verts.Add(new Vector3(x, y, z));
                    vertexColors.Add(SkyAt(new Vector2(x, z)));
                }
            }

            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < cols; c++)
                {
                    var i0 = r * (cols + 1) + c;
                    var i1 = i0 + 1;
                    var i2 = i0 + cols + 1;
                    var i3 = i2 + 1;
                    tris.Add(i0); tris.Add(i2); tris.Add(i3);
                    tris.Add(i0); tris.Add(i3); tris.Add(i1);
                }
            }

            var colors = new Color32[verts.Count];
            for (var i = 0; i < colors.Length; i++) colors[i] = vertexColors[i];

            mesh.Clear();
            mesh.SetVertices(verts);
            mesh.colors32 = colors;
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            lastGeometrySignature = signature;
            lastColorFrame = Time.frameCount;
            cacheValid = true;
            return true;
        }

        private static int GeometrySignature(Map hostMap, CellRect view)
        {
            unchecked
            {
                var hash = 17;
                hash = hash * 31 + hostMap.uniqueID;
                hash = hash * 31 + hostMap.Tile.tileId;
                hash = hash * 31 + hostMap.Size.x;
                hash = hash * 31 + view.minX;
                hash = hash * 31 + view.minZ;
                hash = hash * 31 + view.Width;
                hash = hash * 31 + view.Height;
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var map = neighbors[i].map;
                    if (map == null || map.Disposed) continue;
                    if (SeamlessDormancyManager.IsDormant(map)) continue;
                    if (IncrementalMapGenerator.IsGenerating(map)) continue;
                    hash = hash * 31 + map.uniqueID;
                    hash = hash * 31 + map.Tile.tileId;
                    hash = hash * 31 + map.Size.x;
                }
                return hash;
            }
        }

        private static List<Vector2> PolygonOf(Map map)
        {
            if (map == null || map.Disposed) return null;
            var tile = map.Tile;
            if (!tile.Valid) return null;
            var size = map.Size.x;
            if (polygonCache.TryGetValue(map.uniqueID, out var cached) && cached.tile == tile.tileId && cached.size == size)
                return cached.polygon;

            var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile.tileId, size);
            if (polygon == null || polygon.Count < 3) return null;
            polygonCache[map.uniqueID] = (tile.tileId, size, polygon);
            return polygon;
        }

        private static Color SkyOf(Map map)
        {
            if (map == null || map.Disposed) return Color.white;
            if (map.Biome != null && map.Biome.disableSkyLighting) return Color.white;
            return map.skyManager != null ? map.skyManager.CurSky.colors.sky : Color.white;
        }

        private static Color SkyAt(Vector2 p)
        {
            if (maps.Count == 0) return Color.white;
            var r = 0f; var g = 0f; var b = 0f; var sum = 0f;
            var nearest = float.MaxValue;
            var nearestSky = maps[0].sky;
            for (var i = 0; i < maps.Count; i++)
            {
                var entry = maps[i];
                var local = p - entry.offset;
                var inside = SeamlessPolygonGeometry.ContainsPointAt(entry.polygon, local.x, local.y);
                var d = inside ? 0f : DistanceToPolygon(p, entry.polygon, entry.offset);
                if (d < nearest) { nearest = d; nearestSky = entry.sky; }
                var w = inside ? 1f : Mathf.Max(0f, 1f - d / BlendWidth);
                if (w <= 0f) continue;
                r += entry.sky.r * w; g += entry.sky.g * w; b += entry.sky.b * w; sum += w;
            }

            if (sum <= 1e-5f) return nearestSky;
            return new Color(r / sum, g / sum, b / sum, 1f);
        }

        private static float DistanceToPolygon(Vector2 p, List<Vector2> polygon, Vector2 offset)
        {
            var best = float.MaxValue;
            for (var i = 0; i < polygon.Count; i++)
            {
                var j = (i + 1) % polygon.Count;
                var a = new Vector2(polygon[i].x + offset.x, polygon[i].y + offset.y);
                var b = new Vector2(polygon[j].x + offset.x, polygon[j].y + offset.y);
                var ab = b - a;
                var len2 = ab.sqrMagnitude;
                var t = len2 > 1e-6f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / len2) : 0f;
                var d = (p - (a + ab * t)).sqrMagnitude;
                if (d < best) best = d;
            }

            return best >= float.MaxValue ? float.MaxValue : Mathf.Sqrt(best);
        }
    }
}
