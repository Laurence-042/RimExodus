using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>Consumer selection only; the native update/draw scopes belong to REF.</summary>
    public sealed class SeamlessNativeRendering : GameComponent
    {
        private readonly List<SeamlessTileGraph.NeighborInfo> neighbors = new List<SeamlessTileGraph.NeighborInfo>();
#if RIMWORLD_1_7
        private readonly Dictionary<Map, CellRect> endlessHorizonViews = new Dictionary<Map, CellRect>();
        private readonly HashSet<Map> separatedSkyMaps = new HashSet<Map>();
        private readonly List<MapRenderPlan> endlessHorizonPlans = new List<MapRenderPlan>();
        private int endlessHorizonViewFrame = -1;
#endif
        private static Color focusedSkyTint = Color.white;
        private static int focusedSkyTintFrame = int.MinValue;
        private bool registered;
        private bool wasEnabled;
        public static bool Enabled => RimExodusMod.Settings?.nativeNeighborRendering == true;
        [System.ThreadStatic] private static bool drawingLightingSection;
        private static readonly System.Func<MapDrawCommand, bool?> SelectOverlayClip = command =>
        {
#if RIMWORLD_1_7
            // Endless Horizon's external drawing keeps the old no-clip semantics.
            if (SeamlessEndlessHorizonCompat.Drawing) return false;
#endif
            // The last row/column can be smaller than REF's automatic 17 × 17 threshold.
            // Lighting sections take priority over snow matching so the upstream lighting-clip
            // behavior is preserved even if a material name happens to contain "snow".
            if (drawingLightingSection) return true;
#if RIMWORLD_1_7
            // Explicitly clip snow layers: semi-transparent snow sections would otherwise be drawn
            // by both maps in the overlap band. The shared seam footprint keeps one side only.
            var material = command.Material;
            if (material != null)
            {
                if (ReferenceEquals(material, MatBases.Snow)) return true;
                var name = material.name;
                if (!string.IsNullOrEmpty(name) && name.IndexOf("snow", System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
#endif
            return null;
        };

        // LightOverlay is shared with other passes. Scope the opt-in to the layer itself.
        [HarmonyPatch(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer))]
        private static class LightingSectionPatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(MapDrawLayer __instance, out bool __state)
            {
                __state = drawingLightingSection;
                drawingLightingSection = __instance is SectionLayer_LightingOverlay;
            }

            private static void Finalizer(bool __state) => drawingLightingSection = __state;
        }
        /// <summary>当前 GameComponent 实例；雪层数据补写（SeamSnowOwnerFill）与渲染共用同一张归属表。</summary>
        private static SeamlessNativeRendering current;
        internal static SeamlessNativeRendering Instance => current;

#if RIMWORLD_1_7
        // World-stable snow texture phase: object-space UV is anchored to the fixed world origin
        // (0,0), i.e. the root/native map's local coordinate frame. REF bakes this offset into every
        // snow command (host AND neighbors) and cancels it with the command matrix, so world display
        // positions stay unchanged while the Snow shader samples W.xz everywhere instead of the
        // current host's local frame. Since the anchor never reads CurrentMap, switching focus no
        // longer translates the snow phase; each map's baked mesh cache key is also focus-invariant.
        private static readonly Vector3 SnowPhaseWorldOrigin = Vector3.zero;
        private static readonly Func<Map, Vector3> SnowPhaseOffsetProvider = SnowPhaseOffsetFor;

        private static Vector3 SnowPhaseOffsetFor(Map map)
        {
            if (map == null || map.Disposed) return Vector3.zero;
            var origin = SeamlessMapData.TileOrigin(map);
            return new Vector3(
                Mathf.RoundToInt(origin.x) - SnowPhaseWorldOrigin.x, 0f,
                Mathf.RoundToInt(origin.y) - SnowPhaseWorldOrigin.z);
        }
#endif

        public SeamlessNativeRendering(Game game) { current = this; }

        private void PrepareFrame()
        {
#if RIMWORLD_1_7
            separatedSkyMaps.Clear();
            SnowPhaseAnchor.OffsetProvider = Enabled ? SnowPhaseOffsetProvider : null;
#endif
            var rendering = MapRuntime.Current.Rendering;
            if (!registered)
            {
                rendering.SetProvider(SeamlessFramework.Owner, CollectViews);
                registered = true;
            }
            if (wasEnabled != Enabled)
            {
                rendering.Clear();
                SeamlessTileRenderer.ReleaseForRenderPathChange();
                wasEnabled = Enabled;
            }
#if RIMWORLD_1_7
            WorldSnowField.Poll();
#endif
            RefreshSnowLayersOnce();
        }

        private bool snowRefreshScheduled;
        private bool snowLayersRefreshed;
        private int snowRefreshFrame = -1;

        /// <summary>
        /// 读档后一次性重刷接缝带两侧的雪层：雪层 section 可能在邻图加载/雪深就位之前就已 Regenerate，
        /// 之后不再变脏，导致 <see cref="SeamSnowOwnerFill"/> 永远没机会补写（2026-12-14 实测露土条仍在）。
        /// 标记接缝影响域（B + 外/内条带）的 Snow flag；一次性，不每帧做。
        /// </summary>
        private void RefreshSnowLayersOnce()
        {
            if (snowLayersRefreshed) return;
            if (Current.ProgramState != ProgramState.Playing) return;   // 读档完成前 Find.Maps 是逐张填的
            var host = Find.CurrentMap;
            if (host == null || host.Disposed || Find.Maps.Count < 2 || MapGenerator.mapBeingGenerated != null) return;
            if (!snowRefreshScheduled)
            {
                snowRefreshScheduled = true;
                snowRefreshFrame = Time.frameCount + 20;   // 等所有邻图/雪深就位
                return;
            }
            if (Time.frameCount < snowRefreshFrame) return;
            snowLayersRefreshed = true;
            try
            {
                SeamSnowOwnerFill.MarkRegionSnowDirty(host);
                var neighbors = SeamlessTileGraph.GetAllNeighbors(host);
                if (neighbors != null)
                    for (var i = 0; i < neighbors.Count; i++)
                    {
                        var m = neighbors[i].map;
                        if (m == null || m == host || m.Disposed) continue;
                        SeamSnowOwnerFill.MarkRegionSnowDirty(m);
                    }
            }
            catch
            {
                // 只影响首帧视觉刷新，失败不致命
            }
        }

        private sealed class ViewInfo
        {
            internal Map Map;
            internal PlanetTile Tile;
            internal Matrix4x4 Transform;
            internal Vector2 Offset;
            internal IReadOnlyList<Vector2> Original;
            internal readonly List<Vector2> Pending = new List<Vector2>(8);
            internal IReadOnlyList<Vector2> Applied;
            // display-space endpoints of every polygon edge after the pairwise shared-line pass
            internal Vector2[] LineA;
            internal Vector2[] LineB;
            // world-vertex cluster index per polygon vertex (shared by all views at that corner)
            internal int[] VertexCluster;
        }

        private readonly List<ViewInfo> viewInfos = new List<ViewInfo>(16);
        private readonly List<SeamlessTileGraph.NeighborInfo> geometryNeighbors =
            new List<SeamlessTileGraph.NeighborInfo>(8);
        private int viewInfoCount;
        // Visible/renderable entries are [0, visibleViewCount): host first, then host's direct neighbours.
        // Entries after that are geometry-only (direct neighbours of visible maps) so shared vertices at
        // three-map corners don't depend on which maps happen to be direct neighbours of the host.
        private int visibleViewCount;

        private ViewInfo AddViewInfo(Map map, PlanetTile tile, Matrix4x4 transform, Vector2 offset)
        {
            if (viewInfoCount == viewInfos.Count) viewInfos.Add(new ViewInfo());
            var info = viewInfos[viewInfoCount++];
            info.Map = map;
            info.Tile = tile;
            info.Transform = transform;
            info.Offset = offset;
            return info;
        }

        private void CollectViews(Map host, List<MapRenderPlan> output)
        {
#if RIMWORLD_1_7
            endlessHorizonViews.Clear();
            endlessHorizonPlans.Clear();
            endlessHorizonViewFrame = Time.frameCount;
#endif
            if (!Enabled) return;
            var hostTile = SeamlessTileRegistry.GetMapWorldTile(host);
            if (!hostTile.Valid) return;
            neighbors.Clear();
            SeamlessTileGraph.PopulateNeighbors(host, neighbors);
            var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
            viewInfoCount = 0;
            visibleViewCount = 0;
            AddViewInfo(host, hostTile, Matrix4x4.identity, Vector2.zero);
#if RIMWORLD_1_7
            // REF clips LocalView to the source rectangle. EH's public external-draw API needs
            // the uncut source-local camera rect so its ring remains visible beyond that rectangle.
            endlessHorizonViews[host] = view;
#endif
            foreach (var neighbor in neighbors)
            {
                if (neighbor.map == null || neighbor.map.Disposed || IncrementalMapGenerator.IsGenerating(neighbor.map)
                    || SeamlessDormancyManager.IsDormant(neighbor.map)
                    || !SeamlessViewProjection.TryProject(neighbor.map, Vector3.zero, host, out var offset)) continue;
                var transform = Matrix4x4.Translate(offset);
#if !RIMWORLD_1_7
                var localView = new MapTransform(transform).LocalView(view);
                if (!localView.Overlaps(CellRect.WholeMap(neighbor.map))) continue;
#endif
                AddViewInfo(neighbor.map, neighbor.map.Tile, transform, new Vector2(offset.x, offset.z));
            }
            visibleViewCount = viewInfoCount;

            // Seam footprint geometry needs every direct neighbour of every visible map, even when
            // that neighbour is two hops from the host and not rendered itself: a visible map's
            // polygon vertices are intersections/expansions of all its incident seam edges. If
            // those hidden neighbours are omitted, changing the host changes which edges are
            // expanded and shared vertices shift by ~1 cell at three-map corners.
            for (var i = 0; i < visibleViewCount; i++)
            {
                var baseInfo = viewInfos[i];
                geometryNeighbors.Clear();
                SeamlessTileGraph.PopulateNeighbors(baseInfo.Map, geometryNeighbors);
                for (var j = 0; j < geometryNeighbors.Count; j++)
                {
                    var nm = geometryNeighbors[j].map;
                    if (nm == null || nm.Disposed || IncrementalMapGenerator.IsGenerating(nm)
                        || SeamlessDormancyManager.IsDormant(nm)) continue;
                    var already = false;
                    for (var k = 0; k < viewInfoCount; k++)
                    {
                        if (viewInfos[k].Map != nm) continue;
                        already = true;
                        break;
                    }
                    if (already) continue;
                    if (!SeamlessViewProjection.TryProject(nm, Vector3.zero, baseInfo.Map, out var rel)) continue;
                    var offset = baseInfo.Offset + new Vector2(rel.x, rel.z);
                    var transform = Matrix4x4.Translate(new Vector3(offset.x, 0f, offset.y));
                    AddViewInfo(nm, nm.Tile, transform, offset);
                }
            }

            BuildSeamFootprints(host);

#if RIMWORLD_1_7
            for (var i = 0; i < visibleViewCount; i++)
            {
                var info = viewInfos[i];
                endlessHorizonPlans.Add(CreateView(info.Map, info.Tile, info.Transform, view, info.Applied));
            }
            // Every EH domain must be derived from the same frozen host-space plan set. Pairwise
            // source offsets are not transitive under the world projection, so independently
            // calculated neighbor regions can overlap or leave cracks between two outer maps.
            SeamlessEndlessHorizonCompat.PrepareCompositeRegions(host, endlessHorizonPlans);
            for (var i = 0; i < endlessHorizonPlans.Count; i++)
            {
                var plan = endlessHorizonPlans[i];
                var localView = plan.Transform.LocalView(view);
                if (plan.Source != host)
                {
                    var visibleBounds = CellRect.WholeMap(plan.Source)
                        .ExpandedBy(SeamlessEndlessHorizonCompat.VisibilityPadding(plan.Source));
                    if (!localView.Overlaps(visibleBounds)) continue;
                    endlessHorizonViews[plan.Source] = localView;
                }
                // The focused map's full-rectangle mod overlays must not cover neighboring polygons either.
                output.Add(plan);
            }
#else
            for (var i = 1; i < visibleViewCount; i++)
            {
                var info = viewInfos[i];
                output.Add(CreateView(info.Map, info.Tile, info.Transform, view, info.Applied));
            }
            // The focused map's full-rectangle mod overlays must not cover the neighboring polygons either.
            output.Insert(0, CreateView(host, hostTile, Matrix4x4.identity, view, viewInfos[0].Applied));
#endif
        }

        /// <summary>
        /// 该图的本地格能不能承担雪（雪权资格）：接缝带几何判定非 void + 地形可积雪 + 非水。
        /// 唯一归属口径：void/水永远不占雪权；接缝带 B 内（含离散边/带外圈）算实地形。
        /// 供接缝雪层数据补写查邻图雪源；渲染裁剪由 A2b 共享 footprint 完成。
        /// </summary>
        internal static bool ServesSnow(Map map, IntVec3 local)
        {
            if (map == null || map.Disposed || !local.InBounds(map)) return false;
            var terrain = map.terrainGrid.TerrainAt(local);
            if (terrain == null || !terrain.holdSnowOrSand || terrain.IsWater || terrain.dontRender) return false;
            var band = SeamlessPolygonGeometry.BuildSeamBand(map.Tile.tileId, map.Size.x);
            return !SeamlessPolygonGeometry.IsVoidCell(band, map.Tile.tileId, map.Size.x, local);
        }

        /// <summary>
        /// 接缝共享边：把每对相邻图的裁剪多边形改成**同一条 display 空间共享边**。
        /// 参考边优先取 host 自己的多边形边（host 在 display 空间即本地），否则取 uniqueID 小的一端；
        /// 另一端把该边反变换回自己的本地帧（减去自己的浮点视图偏移）。这样两侧 overlay 的
        /// 裁剪线严格重合，消掉「平行四边形重叠带」；A1 保证偏移是浮点，边界不会再差 1 格。
        /// 只改渲染计划，不改 terrainGrid / 不改变世界判定。dev A/B：%TEMP%\rex-no-seam-footprint。
        /// </summary>
        private void BuildSeamFootprints(Map host)
        {
            for (var i = 0; i < viewInfoCount; i++)
            {
                var info = viewInfos[i];
                info.Original = SeamlessPolygonGeometry.GetCachedPolygonVertices(info.Tile, info.Map.Size.x);
                var n = info.Original.Count;
                info.Pending.Clear();
                info.Pending.AddRange(info.Original);
                if (info.LineA == null || info.LineA.Length < n)
                {
                    info.LineA = new Vector2[n];
                    info.LineB = new Vector2[n];
                }
                for (var k = 0; k < n; k++)
                {
                    info.LineA[k] = info.Original[k] + info.Offset;
                    info.LineB[k] = info.Original[(k + 1) % n] + info.Offset;
                }
            }
            if (NoSeamFootprint)
            {
                // Pending 还是原多边形：用一次换对象还原（只在这里同步一次，避免每帧来回换对象
                // 导致 MapOverlayClipper 每帧重建裁剪网格）。
                ApplyFootprints();
                return;
            }

            var pairs = 0;
            var adjusted = 0;
            for (var i = 0; i < viewInfoCount; i++)
            {
                for (var j = i + 1; j < viewInfoCount; j++)
                {
                    var a = viewInfos[i];
                    var b = viewInfos[j];
                    if (a.Map == b.Map) continue;
                    var edgeA = WorldTileGeometry.FindNeighborIndex(a.Tile, b.Tile);
                    var edgeB = WorldTileGeometry.FindNeighborIndex(b.Tile, a.Tile);
                    if (edgeA < 0 || edgeB < 0) continue;
                    pairs++;
                    // 参考边必须与当前焦点（host）无关：两图各自的切平面投影 + 整数偏移下，
                    // 同一条世界共享边在两端局部帧里并不完全重合；若随 host 换参考端，切图瞬间
                    // A2b 缝线会整体跳约一格。固定按 uniqueID 小的一端作参考，
                    // 同一对邻居在任何 host 下都得到同一条世界缝线。
                    var aIsOwner = a.Map.uniqueID < b.Map.uniqueID;
                    var owner = aIsOwner ? a : b;
                    var other = aIsOwner ? b : a;
                    var ownerEdge = aIsOwner ? edgeA : edgeB;
                    var otherEdge = aIsOwner ? edgeB : edgeA;
                    if (ownerEdge >= owner.Original.Count || otherEdge >= other.Original.Count) continue;
                    // 参考端（owner）的共享边：沿「图心→边中点」向外的法线推一个接缝带宽度，
                    // 覆盖参考端自己贴边那一圈真实地形（否则这圈 overlay 被本图多边形裁掉 → 裸带）。
                    var r0 = owner.Original[ownerEdge] + owner.Offset;
                    var r1 = owner.Original[(ownerEdge + 1) % owner.Original.Count] + owner.Offset;
                    var edgeMid = (r0 + r1) * 0.5f;
                    var edgeDir = r1 - r0;
                    var edgeNormal = new Vector2(-edgeDir.y, edgeDir.x);
                    if (edgeNormal.sqrMagnitude < 1e-6f) continue;
                    edgeNormal.Normalize();
                    var ownerCenter = new Vector2(owner.Map.Size.x * 0.5f, owner.Map.Size.z * 0.5f) + owner.Offset;
                    if (Vector2.Dot(edgeNormal, edgeMid - ownerCenter) < 0f) edgeNormal = -edgeNormal;
                    r0 += edgeNormal * SeamBandExtra;
                    r1 += edgeNormal * SeamBandExtra;
                    owner.LineA[ownerEdge] = r0;
                    owner.LineB[ownerEdge] = r1;
                    // 对端从同一条线开始画：参考端覆盖的那条带不会被两端各画一遍。
                    var o0 = other.Original[otherEdge];
                    var o1 = other.Original[(otherEdge + 1) % other.Original.Count];
                    if ((o0 - r1).sqrMagnitude + (o1 - r0).sqrMagnitude
                        < (o0 - r0).sqrMagnitude + (o1 - r1).sqrMagnitude)
                    {
                        other.LineA[otherEdge] = r1;
                        other.LineB[otherEdge] = r0;
                    }
                    else
                    {
                        other.LineA[otherEdge] = r0;
                        other.LineB[otherEdge] = r1;
                    }
                    adjusted++;
                }
            }

            BuildSharedVertices();

            // 调整后的多边形必须仍是凸的（REF 的裁剪假设凸多边形）；否则恢复原多边形。
            var rejected = 0;
            for (var i = 0; i < viewInfoCount; i++)
            {
                var info = viewInfos[i];
                if (IsConvex(info.Pending)) continue;
                rejected++;
                info.Pending.Clear();
                info.Pending.AddRange(info.Original);
            }
            ApplyFootprints();
            lastAdjusted = adjusted;
            lastRejected = rejected;
            lastPairs = pairs;
        }

        /// <summary>
        /// 三图顶点收口：相邻三张图的共享边各自向不同法线外推 1.2 格后，三条线在顶点处
        /// 形成一个三角形；逐对写顶点会让三张图各占一个角 → 露地形（褐三角）。
        /// 这里把所有图的原始顶点按 display 空间聚类成「世界顶点」，每个世界顶点取该处
        /// 所有边线的交点（取离原始顶点最远的交点，尽量盖住接缝带），三张图共用同一个点，
        /// 边也共用同一对端点 → 顶点处严格无洞、无叠。边线本身仍是 A2b 的共享外推线。
        /// </summary>
        private void BuildSharedVertices()
        {
            clusterRep.Clear();
            clusterSums.Clear();
            clusterCounts.Clear();
            for (var i = 0; i < viewInfoCount; i++)
            {
                var info = viewInfos[i];
                var n = info.Original.Count;
                if (info.VertexCluster == null || info.VertexCluster.Length < n) info.VertexCluster = new int[n];
                for (var k = 0; k < n; k++)
                {
                    var p = info.Original[k] + info.Offset;
                    var found = -1;
                    for (var c = 0; c < clusterRep.Count; c++)
                    {
                        if ((clusterRep[c] - p).sqrMagnitude <= 9f) { found = c; break; }
                    }
                    if (found < 0)
                    {
                        found = clusterRep.Count;
                        clusterRep.Add(p);
                        clusterSums.Add(p);
                        clusterCounts.Add(1);
                    }
                    else
                    {
                        clusterSums[found] += p;
                        clusterCounts[found] = clusterCounts[found] + 1;
                    }
                    info.VertexCluster[k] = found;
                }
            }

            if (sharedPoints.Length < clusterRep.Count) sharedPoints = new Vector2[clusterRep.Count];
            for (var c = 0; c < clusterRep.Count; c++)
            {
                var rep = clusterSums[c] / clusterCounts[c];
                lineA.Clear();
                lineB.Clear();
                for (var i = 0; i < viewInfoCount; i++)
                {
                    var info = viewInfos[i];
                    var n = info.Original.Count;
                    for (var e = 0; e < n; e++)
                    {
                        if (info.VertexCluster[e] != c && info.VertexCluster[(e + 1) % n] != c) continue;
                        AddUniqueLine(info.LineA[e], info.LineB[e]);
                    }
                }
                var point = rep;
                var farthest = -1f;
                for (var x = 0; x < lineA.Count; x++)
                {
                    for (var y = x + 1; y < lineA.Count; y++)
                    {
                        if (!TryIntersect(lineA[x], lineB[x], lineA[y], lineB[y], out var p)) continue;
                        var d = (p - rep).sqrMagnitude;
                        if (d > farthest) { farthest = d; point = p; }
                    }
                }
                // 不能把顶点推到任何一张成员图的地图方块之外：那张图没有方块外的雪网格，
                // 它“拥有”的接缝带就没人画（三图顶点褐色三角洞的根因）。夹到成员方块交集内，
                // 方块外的带由仍有方块覆盖的邻图来画。
                var minX = float.MinValue;
                var maxX = float.MaxValue;
                var minZ = float.MinValue;
                var maxZ = float.MaxValue;
                for (var i = 0; i < viewInfoCount; i++)
                {
                    var info = viewInfos[i];
                    for (var k = 0; k < info.Original.Count; k++)
                    {
                        if (info.VertexCluster[k] != c) continue;
                        minX = Mathf.Max(minX, info.Offset.x);
                        maxX = Mathf.Min(maxX, info.Offset.x + info.Map.Size.x);
                        minZ = Mathf.Max(minZ, info.Offset.y);
                        maxZ = Mathf.Min(maxZ, info.Offset.y + info.Map.Size.z);
                    }
                }
                if (minX <= maxX && minZ <= maxZ)
                    point = new Vector2(Mathf.Clamp(point.x, minX, maxX), Mathf.Clamp(point.y, minZ, maxZ));
                sharedPoints[c] = point;
            }

            for (var i = 0; i < viewInfoCount; i++)
            {
                var info = viewInfos[i];
                var n = info.Original.Count;
                for (var k = 0; k < n; k++)
                    info.Pending[k] = sharedPoints[info.VertexCluster[k]] - info.Offset;
            }
        }

        private void AddUniqueLine(Vector2 a, Vector2 b)
        {
            for (var i = 0; i < lineA.Count; i++)
            {
                if (((lineA[i] - a).sqrMagnitude < 1e-4f && (lineB[i] - b).sqrMagnitude < 1e-4f)
                    || ((lineA[i] - b).sqrMagnitude < 1e-4f && (lineB[i] - a).sqrMagnitude < 1e-4f)) return;
            }
            lineA.Add(a);
            lineB.Add(b);
        }

        private static bool TryIntersect(Vector2 a, Vector2 b, Vector2 c, Vector2 d, out Vector2 p)
        {
            var r = b - a;
            var s = d - c;
            var denom = r.x * s.y - r.y * s.x;
            p = default;
            if (Mathf.Abs(denom) < 1e-6f) return false;
            var t = ((c.x - a.x) * s.y - (c.y - a.y) * s.x) / denom;
            p = a + r * t;
            return true;
        }

        /// <summary>
        /// REF 的 MapOverlayClipper 用「引用相等」判断要不要重建裁剪网格：内容变了必须换新对象，
        /// 否则同一列表被原地改内容时永远命中旧缓存（A2 首版无效的真因）；内容不变则复用同一对象，
        /// 不能每帧换（否则每帧重建裁剪网格，实测 66→35 fps）。
        /// </summary>
        private void ApplyFootprints()
        {
            for (var i = 0; i < viewInfoCount; i++)
            {
                var info = viewInfos[i];
                if (SamePoints(info.Applied, info.Pending)) continue;
                info.Applied = new List<Vector2>(info.Pending);
            }
        }

        private static bool SamePoints(IReadOnlyList<Vector2> applied, List<Vector2> pending)
        {
            if (applied == null || pending == null || applied.Count != pending.Count) return false;
            for (var i = 0; i < pending.Count; i++)
                if ((applied[i] - pending[i]).sqrMagnitude > 1e-6f) return false;
            return true;
        }

        private const float SeamBandExtra = 1.2f;
        private readonly List<Vector2> clusterRep = new List<Vector2>(64);
        private readonly List<Vector2> clusterSums = new List<Vector2>(64);
        private readonly List<int> clusterCounts = new List<int>(64);
        private readonly List<Vector2> lineA = new List<Vector2>(64);
        private readonly List<Vector2> lineB = new List<Vector2>(64);
        private Vector2[] sharedPoints = new Vector2[0];
        private static int lastAdjusted = -1;
        private static int lastRejected = -1;
        private static int lastPairs = -1;

        private static bool IsConvex(List<Vector2> polygon)
        {
            var count = polygon.Count;
            if (count < 3) return false;
            var sign = 0;
            for (var i = 0; i < count; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % count];
                var c = polygon[(i + 2) % count];
                var cross = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
                if (Mathf.Abs(cross) < 0.0001f) continue;
                var current = cross > 0f ? 1 : -1;
                if (sign == 0) sign = current;
                else if (sign != current) return false;
            }
            return sign != 0;
        }

        private static int seamGateFrame = -1;
        private static bool seamDisabled;

        private static bool NoSeamFootprint
        {
            get
            {
                if (seamGateFrame < 0 || Time.frameCount - seamGateFrame > 30)
                {
                    seamGateFrame = Time.frameCount;
                    seamDisabled = System.IO.File.Exists(System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "rex-no-seam-footprint"));
                }
                return seamDisabled;
            }
        }

#if RIMWORLD_1_7
        internal static bool TryGetEndlessHorizonView(Map map, out CellRect view)
        {
            view = default;
            var component = Current.Game?.GetComponent<SeamlessNativeRendering>();
            return component != null && component.endlessHorizonViewFrame == Time.frameCount
                && component.endlessHorizonViews.TryGetValue(map, out view);
        }

#endif

        internal static bool TryGetSeparatedSkyTint(Map map, out Color tint)
        {
#if RIMWORLD_1_7
            tint = Color.white;
            if (!Enabled || map == null || !WorldRendererUtility.DrawingMap) return false;
            var component = Current.Game?.GetComponent<SeamlessNativeRendering>();
            if (component == null || !component.separatedSkyMaps.Contains(map)) return false;
            tint = map.Biome != null && map.Biome.disableSkyLighting
                ? new Color(1f, 1f, 1f, 0f)
                : map.skyManager.CurSky.colors.sky;
            return true;
#else
            tint = Color.white;
            return false;
#endif
        }

        internal static bool TryGetFocusedSkyTint(out Color color)
        {
            color = focusedSkyTint;
            return focusedSkyTintFrame >= Time.frameCount - 1;
        }

        private static MapRenderPlan CreateView(Map map, PlanetTile tile, Matrix4x4 transform, CellRect view,
            IReadOnlyList<Vector2> footprint)
            => new MapRenderPlan(map, transform, view, new MapRenderOptions
            {
                OverlayFootprint = footprint ?? SeamlessPolygonGeometry.GetCachedPolygonVertices(tile, map.Size.x),
                OverlayClipSelector = SelectOverlayClip
            });
        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class PreparePatch
        {
            [HarmonyPriority(Priority.First)]
            [HarmonyBefore("RimExodus.Maps")]
            private static void Prefix() => Current.Game.GetComponent<SeamlessNativeRendering>().PrepareFrame();
        }

        [HarmonyPatch(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate))]
        private static class NeighborSkyPatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Postfix()
            {
                if (!Enabled || Current.Game == null) return;
                var view = MapRenderPlan.CurrentNativeView;
                if (view == null) return;

                var sourceTint = MatBases.LightOverlay.color;

                // CurrentNativeView includes the focused identity plan as well as neighbor plans.
                // Capture the source map's own tint before either the EH split path removes the sky
                // channel or the ordinary native path normalizes neighbors to the focused tint.
                if (view.Source == Current.Game.CurrentMap)
                {
                    focusedSkyTint = sourceTint;
                    focusedSkyTintFrame = Time.frameCount;
                }
#if RIMWORLD_1_7
                // EH and the map both submit LightOverlay meshes. Keep those meshes as the
                // glow/roof channel only, then draw one sky plane over their shared DrawArea.
                // This also neutralizes EH's rectangular far-light frame without identifying
                // or patching any internal EH type.
                if (SeamlessEndlessHorizonCompat.TryPrepareSeparatedLighting(view.Source))
                {
                    Current.Game.GetComponent<SeamlessNativeRendering>().separatedSkyMaps.Add(view.Source);
                    MatBases.LightOverlay.color = new Color(1f, 1f, 1f, 0f);
                    return;
                }
#endif
                else MatBases.LightOverlay.color = TryGetFocusedSkyTint(out var tint)
                    ? tint
                    : new Color(1f, 1f, 1f, 0f);
            }
        }
    }
}
