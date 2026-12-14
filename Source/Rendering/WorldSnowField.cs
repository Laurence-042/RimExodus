#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Render-only world snow field S(W) (Gate 2 production; RimWorld 1.7 only).
    ///
    /// Gameplay SnowGrid stays per-map and is never modified persistently. For shared world cells
    /// W = local + tileOrigin where at least two covering loaded maps can hold snow (non-void,
    /// snow-holding terrain, not water, not roofed, no full building), every map's snow layer
    /// temporarily reads the live depth of the covering map with the smallest uniqueID (authority).
    /// SeamSnowOwnerFill applies overrides for a section's rect+1 cells before
    /// SectionLayer_Snow.Regenerate and restores the original values in Postfix/Finalizer.
    ///
    /// The table is built only in Poll() on the main thread while Playing, when the field is active
    /// and the map set changes; section regeneration only reads the built tables. Map-set changes
    /// and gate toggles mark only the affected shared sections dirty once (3x3 halo aware).
    ///
    /// Default state (1.7 only): ON whenever nativeNeighborRendering (SeamlessNativeRendering.Enabled)
    /// is on and %TEMP%\rex-no-world-snow does not exist. Presence of rex-no-world-snow disables it
    /// (removed = re-enabled). Native neighbor rendering off = never built/run; all state is cleared.
    /// The old opt-in file rex-world-snow is obsolete and ignored.
    /// Diagnostics are strictly opt-in via %TEMP%\rex-world-snow-log; by default no
    /// rex-world-snow.log is written to %TEMP% and no build/stats Log lines are emitted.
    /// Temp files are re-read at most once per 120 frames (~2 s at 60 FPS), never per frame/command.
    /// </summary>
    internal static class WorldSnowField
    {
        private const string OptOutFile = "rex-no-world-snow";
        private const string LogGateFile = "rex-world-snow-log";
        private const string DiagFile = "rex-world-snow.log";
        private const int FileCheckFrames = 120;
        private const int MapCheckFrames = 30;
        private const int StatsFlushFrames = 60;
        private const int SectionSize = 17;
        private const int DirtySectionsPerFrame = 12;

        private sealed class MapBuffers
        {
            internal int SizeX, SizeZ;
            internal byte[] Status;
            internal short[] AuthMap;
            internal int[] AuthIndex;
        }

        private struct PendingDirty
        {
            internal Map Map;
            internal int X, Z;
            internal int Priority;
        }

        private sealed class MapRef
        {
            internal int Index;
            internal Map Map;
            internal int Uid;
            internal int Ox, Oz;
            internal int SizeX, SizeZ;
            internal NativeArray<float> Depth;
            internal MapBuffers Buffers;
            internal short[] AuthMap;
            internal int[] AuthIndex;
            internal bool HasShared;
            internal bool HasAuthority;
            internal int SharedCells;
            internal int AuthorityCells;
            internal int OverrideReads;
            internal int MinX = int.MaxValue, MaxX = int.MinValue, MinZ = int.MaxValue, MaxZ = int.MinValue;
            internal int AppliedCells;
            internal int AppliedSections;
            internal int RestoredCells;
            internal int RestoredSnowCells;
            internal int RestoredSections;
            internal int PeerDirtySections;
        }

        private sealed class Cover
        {
            internal int MapIndex;
            internal int LocalIndex;
            internal int LocalX, LocalZ;
        }

        private sealed class SharedCell
        {
            internal readonly List<Cover> Covers = new List<Cover>();
            internal int AuthorityMapIndex = -1;
            internal float LastAuthorityDepth;
        }

        private static readonly AccessTools.FieldRef<SnowGrid, NativeArray<float>> DepthRef =
            AccessTools.FieldRefAccess<SnowGrid, NativeArray<float>>("depthGrid");

        private static readonly Dictionary<long, SharedCell> shared = new Dictionary<long, SharedCell>();
        private static readonly List<MapRef> maps = new List<MapRef>();
        private static readonly Dictionary<Map, MapRef> byMap = new Dictionary<Map, MapRef>();
        private static readonly HashSet<long> dirtySections = new HashSet<long>();
        private static readonly Dictionary<Map, MapBuffers> mapBuffers = new Dictionary<Map, MapBuffers>();
        private static Game buffersGame;
        private static readonly List<PendingDirty> pendingDirty = new List<PendingDirty>();
        private static readonly HashSet<long> pendingDirtyKeys = new HashSet<long>();
        private static int pendingDirtyCursor;

        private static Game builtGame;
        private static string builtSignature;
        private static bool built;
        private static bool gateOn = true;
        private static bool logOn;
        private static bool hasGateState;
        private static bool wasNativeEnabled;
        private static int lastFileCheckFrame = -1000;
        private static int lastMapCheckFrame = -1000;
        private static int mainThreadId;
        private static Game failedGame;
        private static string failedSignature;
        private static int buildCount;
        private static int restoreErrors;
        private static bool statsDirty;
        private static int lastStatsFlushFrame = -1000;
        private static string lastBuildLine;

        internal static bool Active => SeamlessNativeRendering.Enabled && gateOn && built;

        /// <summary>Called once per frame from SeamlessNativeRendering.PrepareFrame (main thread).</summary>
        internal static void Poll()
        {
            if (mainThreadId == 0) mainThreadId = Thread.CurrentThread.ManagedThreadId;
            if (Thread.CurrentThread.ManagedThreadId != mainThreadId) return;

            DrainDirtyQueue();

            if (!SeamlessNativeRendering.Enabled)
            {
                // nativeNeighborRendering off: never build/run the field and stop all gate file IO.
                if (wasNativeEnabled || built || gateOn)
                {
                    if (built)
                    {
                        if (builtGame == Current.Game)
                        {
                            FlushStats("render-disabled");
                            MarkSharedDirty("render-disabled");
                        }
                        ClearBuilt();
                    }
                    if (wasNativeEnabled && logOn)
                        Diag("[gate] off reason=render-disabled frame=" + Time.frameCount + " tick=" + Tick
                            + " ownerFillOff=" + (SeamSnowOwnerFill.DisabledForDiagnostics ? 1 : 0));
                    gateOn = false;
                    hasGateState = true;
                    failedSignature = null;
                    failedGame = null;
                    wasNativeEnabled = false;
                    lastFileCheckFrame = -1000;
                    lastMapCheckFrame = -1000;
                }
                return;
            }

            if (!wasNativeEnabled)
            {
                // Native neighbor rendering became active: evaluate the opt-out/log files immediately.
                wasNativeEnabled = true;
                lastFileCheckFrame = -1000;
                lastMapCheckFrame = -1000;
            }

            var frame = Time.frameCount;
            if (lastFileCheckFrame < 0 || frame - lastFileCheckFrame >= FileCheckFrames) RefreshGate();
            if (!gateOn) return;
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null) return;

            if (built && builtGame == Current.Game)
            {
                if (logOn && statsDirty && frame - lastStatsFlushFrame >= StatsFlushFrames)
                    FlushStats("periodic");
                if (lastMapCheckFrame < 0 || frame - lastMapCheckFrame >= MapCheckFrames)
                {
                    lastMapCheckFrame = frame;
                    var currentSig = ComputeSignature();
                    if (currentSig != builtSignature) Rebuild(currentSig);
                }
                return;
            }

            if (lastMapCheckFrame < 0 || frame - lastMapCheckFrame >= MapCheckFrames || failedSignature == null)
            {
                lastMapCheckFrame = frame;
                var sig = ComputeSignature();
                if (failedGame == Current.Game && failedSignature != null && failedSignature == sig) return;
                Rebuild(sig);
            }
        }

        private static void RefreshGate()
        {
            var frame = Time.frameCount;
            lastFileCheckFrame = frame;
            bool on = true, log = false;
            try
            {
                var temp = Path.GetTempPath();
                on = !File.Exists(Path.Combine(temp, OptOutFile));
                log = File.Exists(Path.Combine(temp, LogGateFile));
            }
            catch
            {
                on = true;
                log = false;
            }
            if (!hasGateState)
            {
                hasGateState = true;
                gateOn = on;
                logOn = log;
                if (logOn)
                    Diag("[gate] init world=" + (gateOn ? 1 : 0) + " native=1 log=1 frame=" + frame + " tick=" + Tick);
                return;
            }
            if (log != logOn)
            {
                logOn = log;
                if (logOn)
                {
                    Diag("[gate] log=on world=" + (gateOn ? 1 : 0) + " native=1 frame=" + frame + " tick=" + Tick);
                    if (built && !string.IsNullOrEmpty(lastBuildLine)) Diag(lastBuildLine);
                    if (built && statsDirty) FlushStats("log-on");
                }
            }
            if (on != gateOn)
            {
                if (gateOn && built)
                {
                    if (builtGame == Current.Game)
                    {
                        FlushStats("gate-off");
                        MarkSharedDirty("gate-off");
                    }
                }
                ClearBuilt();
                failedSignature = null;
                failedGame = null;
                gateOn = on;
                lastMapCheckFrame = -1000;
                if (logOn)
                    Diag("[gate] " + (gateOn ? "on" : "off") + " frame=" + frame + " tick=" + Tick
                        + " native=1 ownerFillOff=" + (SeamSnowOwnerFill.DisabledForDiagnostics ? 1 : 0));
            }
        }

        private static void ClearBuilt()
        {
            shared.Clear();
            maps.Clear();
            byMap.Clear();
            built = false;
            builtGame = null;
            builtSignature = null;
            statsDirty = false;
            lastBuildLine = null;
        }

        private static long Key(int wx, int wz) => ((long)wx << 32) ^ (uint)wz;

        private static long PendingKey(Map map, int sx, int sz)
            => ((long)(uint)map.uniqueID << 32) ^ ((long)(sx & 0xFFFF) << 16) ^ (long)(sz & 0xFFFF);

        private static MapBuffers GetMapBuffers(Map map)
        {
            if (mapBuffers.TryGetValue(map, out var b) && b.SizeX == map.Size.x && b.SizeZ == map.Size.z)
                return b;
            var count = map.Size.x * map.Size.z;
            b = new MapBuffers
            {
                SizeX = map.Size.x, SizeZ = map.Size.z,
                Status = new byte[count],
                AuthMap = new short[count],
                AuthIndex = new int[count]
            };
            mapBuffers[map] = b;
            return b;
        }

        private static int Tick
        {
            get
            {
                try { return GenTicks.TicksGame; }
                catch { return -1; }
            }
        }

        private static string ComputeSignature()
        {
            var list = Find.Maps;
            if (list == null) return string.Empty;
            var sb = new StringBuilder(160);
            for (var i = 0; i < list.Count; i++)
            {
                var m = list[i];
                if (m == null || m.Disposed || m.IsPocketMap || m.snowGrid == null || m.terrainGrid == null
                    || m.Size.x <= 0 || m.Size.z <= 0 || m.Size.x != m.Size.z) continue;
                if (!SeamlessTileRegistry.GetMapWorldTile(m).Valid) continue;
                // Generating maps are not part of S(W) until generation finishes; excluding them
                // from the signature avoids a pointless rebuild when they first appear, then one
                // rebuild when they become complete.
                if (MapGenerator.mapBeingGenerated == m || IncrementalMapGenerator.IsGenerating(m)) continue;
                var origin = SeamlessMapData.TileOrigin(m);
                sb.Append(m.uniqueID).Append('@').Append(m.Size.x).Append('x').Append(m.Size.z).Append(':')
                    .Append(Mathf.RoundToInt(origin.x)).Append(',').Append(Mathf.RoundToInt(origin.y)).Append(';');
            }
            return sb.ToString();
        }

        private static void Rebuild(string signature)
        {
            if (built)
            {
                FlushStats("rebuild");
                if (builtGame == Current.Game) MarkSharedDirty("rebuild-old");
            }
            ClearBuilt();
            failedSignature = null;
            failedGame = null;

            string reason;
            try
            {
                reason = Build(signature);
            }
            catch (Exception error)
            {
                reason = "warn:build-exception " + error.GetType().Name + ": " + error.Message;
            }
            if (reason != null)
            {
                failedSignature = signature;
                failedGame = Current.Game;
                Diag("[disabled] reason=" + reason + " frame=" + Time.frameCount + " tick=" + Tick);
                if (reason.StartsWith("warn:", StringComparison.Ordinal))
                    Log.Warning("[RimExodus] world snow field disabled: " + reason.Substring(5));
                return;
            }
            MarkSharedDirty("build");
        }

        private static bool HasLink(Map from, Map to)
        {
            List<NeighborLink> links;
            try { links = SeamlessMapData.Neighbors(from); }
            catch { return false; }
            if (links == null) return false;
            for (var i = 0; i < links.Count; i++)
            {
                var link = links[i];
                if (link?.neighbor?.Map == to) return true;
            }
            return false;
        }

        /// <summary>
        /// Validate every direct neighbor link between included maps (raw tables, including dormant
        /// maps). The renderer uses originDelta only while |originDelta - link.offset| <= 6 on both
        /// axes; otherwise it falls back to link and W no longer matches display, so S(W) is disabled.
        /// </summary>
        private static bool ValidateNeighborLinks(out string bad)
        {
            bad = null;
            for (var i = 0; i < maps.Count; i++)
            {
                var r = maps[i];
                List<NeighborLink> links;
                try { links = SeamlessMapData.Neighbors(r.Map); }
                catch { links = null; }
                if (links == null) continue;
                for (var k = 0; k < links.Count; k++)
                {
                    var link = links[k];
                    if (link == null) continue;
                    var neighborMap = link.neighbor?.Map;
                    if (neighborMap == null || neighborMap.Disposed) continue;
                    if (!byMap.TryGetValue(neighborMap, out var nr)) continue;
                    var dx = nr.Ox - r.Ox;
                    var dz = nr.Oz - r.Oz;
                    if (Math.Abs(dx - link.offset.x) > 6 || Math.Abs(dz - link.offset.z) > 6)
                    {
                        bad = "warn:coordinate-fallback uid" + r.Uid + "->uid" + nr.Uid
                            + " link=(" + link.offset.x + "," + link.offset.z + ") originDelta=(" + dx + "," + dz + ")";
                        return false;
                    }
                    if (SeamlessViewProjection.TryProject(neighborMap, Vector3.zero, r.Map, out var projected)
                        && (Mathf.Abs(projected.x - dx) > 0.51f || Mathf.Abs(projected.z - dz) > 0.51f))
                    {
                        bad = "warn:coordinate-mismatch uid" + r.Uid + "->uid" + nr.Uid
                            + " projected=(" + projected.x.ToString("0.#", CultureInfo.InvariantCulture) + ","
                            + projected.z.ToString("0.#", CultureInfo.InvariantCulture) + ") originDelta=(" + dx + "," + dz + ")";
                        return false;
                    }
                }
            }
            return true;
        }

        // 0 = unknown, 1 = void, 2 = water, 3 = non-snow terrain/dontRender,
        // 4 = roofed, 5 = full building, 6 = eligible (can hold snow).
        // - Full buildings cannot coexist with snow (SnowGrid.CanHaveSnow / CanCoexistWithSnow).
        // - Roofed cells do not receive snowfall and roof state can differ across maps (Gate 0
        //   measured 130 roof-mismatch W in a 10-map test); excluding them avoids S(W) forcing snow under
        //   a roof or erasing open-sky snow through an authority roofed cell (0-depth snow hole).
        private static byte ComputeStatus(MapRef r, SeamlessPolygonGeometry.SeamBandInfo band,
            IntVec3 local, int localIndex, TerrainDef voidDef)
        {
            var terrain = r.Map.terrainGrid.TerrainAt(local);
            if (terrain == null || terrain == voidDef
                || SeamlessPolygonGeometry.IsVoidCell(band, r.Map.Tile.tileId, r.SizeX, local)) return 1;
            if (terrain.IsWater) return 2;
            if (!terrain.holdSnowOrSand || terrain.dontRender) return 3;
            if (r.Map.roofGrid.Roofed(local)) return 4;
            var building = r.Map.edificeGrid[localIndex];
            if (building != null && building.def.category == ThingCategory.Building
                && building.def.Fillage == FillCategory.Full) return 5;
            return 6;
        }

        private static byte CachedStatus(MapRef r, int mapIndex, SeamlessPolygonGeometry.SeamBandInfo band,
            IntVec3 local, int localIndex, byte[][] cache, TerrainDef voidDef)
        {
            var arr = cache[mapIndex];
            if (arr != null)
            {
                var v = arr[localIndex];
                if (v != 0) return v;
            }
            var status = ComputeStatus(r, band, local, localIndex, voidDef);
            if (arr == null)
            {
                arr = new byte[r.SizeX * r.SizeZ];
                cache[mapIndex] = arr;
            }
            arr[localIndex] = status;
            return status;
        }

        private static void AddCover(SharedCell cell, int mapIndex, int localIndex, int lx, int lz)
        {
            for (var i = 0; i < cell.Covers.Count; i++)
                if (cell.Covers[i].MapIndex == mapIndex) return;
            cell.Covers.Add(new Cover { MapIndex = mapIndex, LocalIndex = localIndex, LocalX = lx, LocalZ = lz });
        }

        private static void PackStatus(Dictionary<long, ulong> dict, long key, int mapIndex, byte status)
        {
            var shift = mapIndex * 4;
            var mask = 0xFUL << shift;
            var value = (ulong)status << shift;
            if (dict.TryGetValue(key, out var bits))
            {
                if (((bits & mask) >> shift) >= status) return;
                dict[key] = (bits & ~mask) | value;
            }
            else
            {
                dict[key] = value;
            }
        }

        private static string Build(string signature)
        {
            var all = Find.Maps;
            if (all == null || all.Count < 2) return "no-maps";
            if (buffersGame != Current.Game)
            {
                mapBuffers.Clear();
                buffersGame = Current.Game;
                pendingDirty.Clear();
                pendingDirtyKeys.Clear();
                pendingDirtyCursor = 0;
            }
            var seenOrigins = new HashSet<long>();
            for (var i = 0; i < all.Count; i++)
            {
                var m = all[i];
                if (m == null || m.Disposed || m.IsPocketMap || m.snowGrid == null || m.terrainGrid == null) continue;
                if (m.Size.x <= 0 || m.Size.z <= 0 || m.Size.x != m.Size.z) continue;
                if (!SeamlessTileRegistry.GetMapWorldTile(m).Valid) continue;
                if (MapGenerator.mapBeingGenerated == m || IncrementalMapGenerator.IsGenerating(m)) continue;
                var origin = SeamlessMapData.TileOrigin(m);
                var ox = Mathf.RoundToInt(origin.x);
                var oz = Mathf.RoundToInt(origin.y);
                if (!seenOrigins.Add(Key(ox, oz)))
                    return "warn:duplicate-origin uid" + m.uniqueID + " at " + ox + "," + oz;
                var depth = DepthRef(m.snowGrid);
                if (!depth.IsCreated) continue;
                var buffers = GetMapBuffers(m);
                Array.Clear(buffers.Status, 0, buffers.Status.Length);
                var r = new MapRef
                {
                    Index = maps.Count, Map = m, Uid = m.uniqueID, Ox = ox, Oz = oz,
                    SizeX = m.Size.x, SizeZ = m.Size.z, Depth = depth, Buffers = buffers
                };
                maps.Add(r);
                byMap[m] = r;
            }
            if (maps.Count < 2) return "no-maps";
            if (!ValidateNeighborLinks(out var bad)) return bad;

            var bands = new SeamlessPolygonGeometry.SeamBandInfo[maps.Count];
            for (var i = 0; i < maps.Count; i++)
            {
                try { bands[i] = SeamlessPolygonGeometry.BuildSeamBand(maps[i].Map.Tile.tileId, maps[i].SizeX); }
                catch { bands[i] = null; }
                if (bands[i] == null) return "warn:seam-band-unavailable uid" + maps[i].Uid;
            }
            TerrainDef voidDef = null;
            try { voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void"); }
            catch { }

            var started = Environment.TickCount;
            var cache = new byte[maps.Count][];
            for (var i = 0; i < maps.Count; i++) cache[i] = maps[i].Buffers.Status;
            // The eligibility funnel is diagnostic only. Building it used to allocate a
            // 124k-entry dictionary and walk every overlapping cell a second time even with
            // the log gate off; only maintain it when the diagnostic log was on at build time.
            var collectFunnel = logOn && maps.Count <= 16;
            var overlapStatus = collectFunnel ? new Dictionary<long, ulong>(1024) : null;
            var skippedPairs = 0;
            var verifiedPairs = 0;
            var skipDetails = logOn ? new List<string>() : null;
            for (var i = 0; i < maps.Count; i++)
            {
                var a = maps[i];
                var bandA = bands[i];
                for (var j = i + 1; j < maps.Count; j++)
                {
                    var b = maps[j];
                    var bandB = bands[j];
                    var x0 = Math.Max(a.Ox, b.Ox);
                    var x1 = Math.Min(a.Ox + a.SizeX - 1, b.Ox + b.SizeX - 1);
                    var z0 = Math.Max(a.Oz, b.Oz);
                    var z1 = Math.Min(a.Oz + a.SizeZ - 1, b.Oz + b.SizeZ - 1);
                    if (x0 > x1 || z0 > z1) continue;
                    // Build pairs by world-square overlap; only verified direct-neighbor pairs can
                    // contribute shared cells. Unverified overlapping pairs are skipped and logged.
                    if (!HasLink(a.Map, b.Map) && !HasLink(b.Map, a.Map))
                    {
                        skippedPairs++;
                        if (skipDetails != null)
                        {
                            var detail = "[skip] pair=uid" + a.Uid + "-uid" + b.Uid + " reason=non-neighbor-overlap"
                                + " originDelta=(" + (b.Ox - a.Ox) + "," + (b.Oz - a.Oz) + ")";
                            skipDetails.Add(detail);
                        }
                        continue;
                    }
                    verifiedPairs++;
                    for (var wz = z0; wz <= z1; wz++)
                    {
                        var lzA = wz - a.Oz;
                        var lzB = wz - b.Oz;
                        var rowA = lzA * a.SizeX;
                        var rowB = lzB * b.SizeX;
                        for (var wx = x0; wx <= x1; wx++)
                        {
                            var lxA = wx - a.Ox;
                            var lxB = wx - b.Ox;
                            var la = new IntVec3(lxA, 0, lzA);
                            var ia = rowA + lxA;
                            var statusA = CachedStatus(a, i, bandA, la, ia, cache, voidDef);
                            var lb = new IntVec3(lxB, 0, lzB);
                            var ib = rowB + lxB;
                            var statusB = CachedStatus(b, j, bandB, lb, ib, cache, voidDef);
                            if (overlapStatus != null)
                            {
                                var key0 = Key(wx, wz);
                                PackStatus(overlapStatus, key0, i, statusA);
                                PackStatus(overlapStatus, key0, j, statusB);
                            }
                            if (statusA != 6 || statusB != 6) continue;
                            var key = Key(wx, wz);
                            if (!shared.TryGetValue(key, out var cell))
                            {
                                cell = new SharedCell();
                                shared[key] = cell;
                            }
                            AddCover(cell, i, ia, la.x, la.z);
                            AddCover(cell, j, ib, lb.x, lb.z);
                        }
                    }
                }
            }

            var peerOverrides = 0;
            var sharedCells = 0;
            var covers = 0;
            foreach (var cell in shared.Values)
            {
                if (cell.Covers.Count < 2) continue;
                sharedCells++;
                covers += cell.Covers.Count;
                var best = cell.Covers[0];
                for (var i = 1; i < cell.Covers.Count; i++)
                {
                    var c = cell.Covers[i];
                    if (maps[c.MapIndex].Uid < maps[best.MapIndex].Uid) best = c;
                }
                cell.AuthorityMapIndex = best.MapIndex;
                var auth = maps[best.MapIndex];
                auth.HasAuthority = true;
                auth.AuthorityCells++;
                cell.LastAuthorityDepth = auth.Depth[best.LocalIndex];
                for (var i = 0; i < cell.Covers.Count; i++)
                {
                    var c = cell.Covers[i];
                    var r = maps[c.MapIndex];
                    if (r.AuthMap == null)
                    {
                        var count = r.SizeX * r.SizeZ;
                        var b = r.Buffers;
                        if (b.AuthMap == null || b.AuthMap.Length != count)
                        {
                            b.AuthMap = new short[count];
                            b.AuthIndex = new int[count];
                        }
                        var authMap = b.AuthMap;
                        var authIndex = b.AuthIndex;
                        for (var k = 0; k < count; k++) { authMap[k] = -1; authIndex[k] = -1; }
                        r.AuthMap = authMap;
                        r.AuthIndex = authIndex;
                    }
                    r.AuthMap[c.LocalIndex] = (short)best.MapIndex;
                    r.AuthIndex[c.LocalIndex] = best.LocalIndex;
                    r.HasShared = true;
                    r.SharedCells++;
                    if (c.LocalX < r.MinX) r.MinX = c.LocalX;
                    if (c.LocalX > r.MaxX) r.MaxX = c.LocalX;
                    if (c.LocalZ < r.MinZ) r.MinZ = c.LocalZ;
                    if (c.LocalZ > r.MaxZ) r.MaxZ = c.LocalZ;
                    if (c.MapIndex != best.MapIndex)
                    {
                        peerOverrides++;
                        r.OverrideReads++;
                    }
                }
            }

            // Eligibility funnel over unique overlapping W (for <=16 maps): sequential filters.
            int overlapW = 0, nonVoidW = 0, waterFreeW = 0, snowTerrW = 0, roofFreeW = 0, eligibleW = 0;
            if (overlapStatus != null)
            {
                foreach (var kv in overlapStatus)
                {
                    var bits = kv.Value;
                    int c1 = 0, c2 = 0, c3 = 0, c4 = 0, c5 = 0, c6 = 0;
                    for (var mi = 0; mi < maps.Count; mi++)
                    {
                        var s = (int)((bits >> (mi * 4)) & 0xF);
                        if (s == 0) continue;
                        c1++;
                        if (s >= 2) c2++;
                        if (s >= 3) c3++;
                        if (s >= 4) c4++;
                        if (s >= 5) c5++;
                        if (s >= 6) c6++;
                    }
                    if (c1 >= 2) overlapW++;
                    if (c2 >= 2) nonVoidW++;
                    if (c3 >= 2) waterFreeW++;
                    if (c4 >= 2) snowTerrW++;
                    if (c5 >= 2) roofFreeW++;
                    if (c6 >= 2) eligibleW++;
                }
                overlapStatus.Clear();
            }
            Array.Clear(cache, 0, cache.Length);

            built = true;
            builtGame = Current.Game;
            builtSignature = signature;
            buildCount++;
            statsDirty = false;
            lastStatsFlushFrame = Time.frameCount;
            var ms = Environment.TickCount - started;
            var sb = new StringBuilder();
            sb.Append("[build] #").Append(buildCount).Append(" frame=").Append(Time.frameCount)
              .Append(" tick=").Append(Tick).Append(" maps=").Append(maps.Count)
              .Append(" verifiedPairs=").Append(verifiedPairs)
              .Append(" skippedPairs=").Append(skippedPairs)
              .Append(" sharedCells=").Append(sharedCells)
              .Append(" covers=").Append(covers)
              .Append(" peerOverrides=").Append(peerOverrides)
              .Append(" ms=").Append(ms)
              .Append(" ownerFillOff=").Append(SeamSnowOwnerFill.DisabledForDiagnostics ? 1 : 0);
            if (collectFunnel)
            {
                sb.Append(" overlapW=").Append(overlapW)
                  .Append(" nonVoid=").Append(nonVoidW)
                  .Append(" waterFree=").Append(waterFreeW)
                  .Append(" snowTerrain=").Append(snowTerrW)
                  .Append(" roofFree=").Append(roofFreeW)
                  .Append(" eligible=").Append(eligibleW)
                  .Append(" exclVoid=").Append(overlapW - nonVoidW)
                  .Append(" exclWater=").Append(nonVoidW - waterFreeW)
                  .Append(" exclNonHold=").Append(waterFreeW - snowTerrW)
                  .Append(" exclRoof=").Append(snowTerrW - roofFreeW)
                  .Append(" exclEdifice=").Append(roofFreeW - eligibleW);
            }
            else if (logOn)
            {
                sb.Append(" funnel=skipped(>16 maps)");
            }
            else
            {
                sb.Append(" funnel=logoff");
            }
            for (var i = 0; i < maps.Count; i++)
            {
                var r = maps[i];
                if (!r.HasShared) continue;
                sb.Append(" uid").Append(r.Uid).Append(" shared=").Append(r.SharedCells)
                  .Append(" auth=").Append(r.AuthorityCells).Append(" read=").Append(r.OverrideReads);
            }
            var line = sb.ToString();
            lastBuildLine = line;
            if (logOn)
            {
                Diag(line);
                if (skipDetails != null)
                    for (var i = 0; i < skipDetails.Count; i++) Diag(skipDetails[i]);
                Log.Message("[RimExodus] world snow field: " + line);
            }
            if (skippedPairs > 0)
                Log.Warning("[RimExodus] world snow field: skipped " + skippedPairs
                    + " unverified overlapping map pair(s)");
            return null;
        }

        private static int MarkDirty(Map map, IntVec3 local)
        {
            if (map == null || map.Disposed) return 0;
            var drawer = map.mapDrawer;
            if (drawer == null) return 0;
            try
            {
                drawer.MapMeshDirty(local, MapMeshFlagDefOf.Snow, false, false);
                return 1;
            }
            catch
            {
                return 0;
            }
        }

        private static long SectionKey(int mapIndex, int x, int z)
            => ((long)mapIndex << 48) ^ ((long)((x / SectionSize) & 0xFFF) << 24) ^ (long)((z / SectionSize) & 0xFFF);

        /// <summary>
        /// Mark sections whose rect+1 snow-layer sampling can read depth at (x,z): the containing
        /// section plus the sections of the 8 neighbor cells (equivalent to regenAdjacentCells:true
        /// for MapMeshDirty, deduplicated per section). Returns the number of sections marked.
        /// </summary>
        private static int MarkSectionsAround(MapRef r, int mapIndex, int x, int z)
        {
            if (r.Map == null || r.Map.Disposed) return 0;
            var count = 0;
            for (var dz = -1; dz <= 1; dz++)
            {
                var nz = z + dz;
                if (nz < 0 || nz >= r.SizeZ) continue;
                for (var dx = -1; dx <= 1; dx++)
                {
                    var nx = x + dx;
                    if (nx < 0 || nx >= r.SizeX) continue;
                    var key = SectionKey(mapIndex, nx, nz);
                    if (!dirtySections.Add(key)) continue;
                    count += MarkDirty(r.Map, new IntVec3(nx, 0, nz));
                }
            }
            return count;
        }

        private static int MarkSharedDirty(string reason)
        {
            if (shared.Count == 0 || maps.Count == 0) return 0;
            dirtySections.Clear();
            var driver = Find.CameraDriver;
            var hasView = driver != null;
            var view = hasView ? driver.CurrentViewRect : default;
            var focus = Find.CurrentMap;
            var batch = new List<PendingDirty>();
            foreach (var cell in shared.Values)
            {
                if (cell == null) continue;
                var cellCovers = cell.Covers;
                for (var i = 0; i < cellCovers.Count; i++)
                {
                    var c = cellCovers[i];
                    if (c == null || c.MapIndex < 0 || c.MapIndex >= maps.Count) continue;
                    var r = maps[c.MapIndex];
                    if (r.Map == null || r.Map.Disposed) continue;
                    for (var dz = -1; dz <= 1; dz++)
                    {
                        var nz = c.LocalZ + dz;
                        if (nz < 0 || nz >= r.SizeZ) continue;
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var nx = c.LocalX + dx;
                            if (nx < 0 || nx >= r.SizeX) continue;
                            var key = SectionKey(c.MapIndex, nx, nz);
                            if (!dirtySections.Add(key)) continue;
                            var sx = nx / SectionSize;
                            var sz = nz / SectionSize;
                            batch.Add(new PendingDirty
                            {
                                Map = r.Map,
                                X = sx,
                                Z = sz,
                                Priority = SectionPriority(r.Map, sx, sz, focus, hasView,
                                    view.minX, view.minZ, view.maxX, view.maxZ)
                            });
                        }
                    }
                }
            }
            dirtySections.Clear();
            var sections = batch.Count;
            if (sections == 0) return 0;
            batch.Sort((u, v) =>
            {
                var c = u.Priority.CompareTo(v.Priority);
                if (c != 0) return c;
                c = u.Map.uniqueID.CompareTo(v.Map.uniqueID);
                if (c != 0) return c;
                c = u.X.CompareTo(v.X);
                return c != 0 ? c : u.Z.CompareTo(v.Z);
            });
            for (var i = 0; i < batch.Count; i++)
            {
                var p = batch[i];
                var pk = PendingKey(p.Map, p.X, p.Z);
                if (!pendingDirtyKeys.Add(pk)) continue;
                pendingDirty.Add(p);
            }
            Diag("[dirty] reason=" + reason + " frame=" + Time.frameCount + " tick=" + Tick
                + " sections=" + sections + " queued=" + pendingDirty.Count + " budget=" + DirtySectionsPerFrame);
            return sections;
        }

        private static bool OverlapsSection(int minX, int minZ, int maxX, int maxZ,
            int vMinX, int vMinZ, int vMaxX, int vMaxZ)
            => minX <= vMaxX && maxX >= vMinX && minZ <= vMaxZ && maxZ >= vMinZ;

        private static int SectionPriority(Map map, int sx, int sz, Map focus, bool hasView,
            int viewMinX, int viewMinZ, int viewMaxX, int viewMaxZ)
        {
            if (map == null) return 3;
            var minX = sx * SectionSize;
            var minZ = sz * SectionSize;
            var maxX = Math.Min(map.Size.x - 1, minX + SectionSize - 1);
            var maxZ = Math.Min(map.Size.z - 1, minZ + SectionSize - 1);
            if (map == focus)
                return hasView && OverlapsSection(minX, minZ, maxX, maxZ,
                    viewMinX, viewMinZ, viewMaxX, viewMaxZ) ? 0 : 1;
            if (hasView && focus != null
                && SeamlessViewProjection.TryProject(map, Vector3.zero, focus, out var projected))
            {
                var ox = Mathf.RoundToInt(projected.x);
                var oz = Mathf.RoundToInt(projected.z);
                if (OverlapsSection(minX, minZ, maxX, maxZ,
                        viewMinX - ox, viewMinZ - oz, viewMaxX - ox, viewMaxZ - oz))
                    return 2;
            }
            return 3;
        }

        /// <summary>
        /// Spread queued snow section dirty marks over frames. Visible host/neighbor sections
        /// are enqueued first, so the current screen becomes correct within the first batches;
        /// non-visible shared sections drain later (~0.4 s for 329 sections at 12/frame). The
        /// queue always drains, even while the field is gated off, so opt-out/native-off still
        /// restore every shared section without one large batch.
        /// </summary>
        private static void DrainDirtyQueue()
        {
            if (pendingDirtyCursor >= pendingDirty.Count)
            {
                if (pendingDirty.Count > 0)
                {
                    pendingDirty.Clear();
                    pendingDirtyKeys.Clear();
                    pendingDirtyCursor = 0;
                }
                return;
            }
            var end = Math.Min(pendingDirty.Count, pendingDirtyCursor + DirtySectionsPerFrame);
            while (pendingDirtyCursor < end)
            {
                var p = pendingDirty[pendingDirtyCursor++];
                pendingDirtyKeys.Remove(PendingKey(p.Map, p.X, p.Z));
                if (p.Map == null || p.Map.Disposed) continue;
                MarkDirty(p.Map, new IntVec3(p.X * SectionSize, 0, p.Z * SectionSize));
            }
            if (pendingDirtyCursor >= pendingDirty.Count)
            {
                pendingDirty.Clear();
                pendingDirtyKeys.Clear();
                pendingDirtyCursor = 0;
            }
            else if (pendingDirtyCursor > 4096)
            {
                pendingDirty.RemoveRange(0, pendingDirtyCursor);
                pendingDirtyCursor = 0;
            }
        }

        /// <summary>
        /// Apply S(W) overrides for one snow section (rect+1 cells), saving original values for the
        /// Postfix/Finalizer restore. When this map is the authority for cells in the section, peer
        /// sections that render those cells are marked dirty only when the authority depth actually
        /// changed since the last propagation (halo-aware, deduplicated per section).
        /// </summary>
        internal static int ApplySection(Map map, CellRect rect, ref NativeArray<float> grid, CellIndices indices,
            List<int> savedCells, List<float> savedValues, out short[] overrides, out int peerSectionsMarked)
        {
            overrides = null;
            peerSectionsMarked = 0;
            if (!SeamlessNativeRendering.Enabled || !gateOn || !built || map == null || !grid.IsCreated) return 0;
            if (Current.Game == null || builtGame != Current.Game) return 0;
            if (mainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != mainThreadId) return 0;
            if (savedCells == null || savedValues == null) return 0;
            if (!byMap.TryGetValue(map, out var self) || !self.HasShared || self.AuthMap == null) return 0;
            overrides = self.AuthMap;
            if (rect.maxX + 1 < self.MinX || rect.minX - 1 > self.MaxX
                || rect.maxZ + 1 < self.MinZ || rect.minZ - 1 > self.MaxZ) return 0;

            var applied = 0;
            var marked = 0;
            var canMarkPeers = self.HasAuthority;
            if (canMarkPeers) dirtySections.Clear();
            var minX = Math.Max(0, rect.minX - 1);
            var maxX = Math.Min(self.SizeX - 1, rect.maxX + 1);
            var minZ = Math.Max(0, rect.minZ - 1);
            var maxZ = Math.Min(self.SizeZ - 1, rect.maxZ + 1);
            for (var z = minZ; z <= maxZ; z++)
            {
                for (var x = minX; x <= maxX; x++)
                {
                    var idx = indices.CellToIndex(x, z);
                    var ai = self.AuthMap[idx];
                    if (ai < 0) continue;
                    if (ai == self.Index)
                    {
                        if (!canMarkPeers) continue;
                        var authIdx = self.AuthIndex[idx];
                        if (authIdx != idx) continue;
                        var wx = x + self.Ox;
                        var wz = z + self.Oz;
                        if (!shared.TryGetValue(Key(wx, wz), out var cell)) continue;
                        var depth = grid[idx];
                        if (cell.LastAuthorityDepth == depth) continue;
                        cell.LastAuthorityDepth = depth;
                        var cellCovers = cell.Covers;
                        for (var i = 0; i < cellCovers.Count; i++)
                        {
                            var c = cellCovers[i];
                            if (c.MapIndex == self.Index) continue;
                            var peer = maps[c.MapIndex];
                            if (peer.Map == null || peer.Map.Disposed) continue;
                            marked += MarkSectionsAround(peer, c.MapIndex, c.LocalX, c.LocalZ);
                        }
                        continue;
                    }
                    if (ai >= maps.Count) continue;
                    var auth = maps[ai];
                    if (auth.Map == null || auth.Map.Disposed || auth.Map.snowGrid == null) continue;
                    var authIdx2 = self.AuthIndex[idx];
                    if (authIdx2 < 0 || authIdx2 >= auth.SizeX * auth.SizeZ) continue;
                    if (!auth.Depth.IsCreated) continue;
                    var depth2 = auth.Depth[authIdx2];
                    if (grid[idx] == depth2) continue;
                    savedCells.Add(idx);
                    savedValues.Add(grid[idx]);
                    grid[idx] = depth2;
                    applied++;
                }
            }
            if (canMarkPeers) dirtySections.Clear();
            peerSectionsMarked = marked;
            if (applied > 0)
            {
                self.AppliedCells += applied;
                self.AppliedSections++;
                statsDirty = true;
            }
            if (marked > 0)
            {
                self.PeerDirtySections += marked;
                statsDirty = true;
            }
            return applied;
        }

        internal static void NoteRestore(Map map, int cells, int snowCells)
        {
            if (!built || cells <= 0 || map == null) return;
            if (byMap.TryGetValue(map, out var r))
            {
                if (snowCells > cells) snowCells = cells;
                if (snowCells < 0) snowCells = 0;
                r.RestoredCells += cells;
                r.RestoredSnowCells += snowCells;
                r.RestoredSections++;
                statsDirty = true;
            }
        }

        internal static void NoteRestoreFailure(Map map, Exception error)
        {
            restoreErrors++;
            statsDirty = true;
            var text = "[restore-error] uid=" + (map != null ? map.uniqueID : -1)
                + " frame=" + Time.frameCount + " tick=" + Tick
                + " " + (error != null ? error.GetType().Name + ": " + error.Message : "unknown");
            Diag(text);
            if (restoreErrors <= 5) Log.Warning("[RimExodus] world snow field restore failed: " + text);
        }

        private static void FlushStats(string reason)
        {
            if (!logOn || !built || maps.Count == 0 || !statsDirty) return;
            var sb = new StringBuilder();
            sb.Append("[stats] reason=").Append(reason)
              .Append(" frame=").Append(Time.frameCount)
              .Append(" tick=").Append(Tick)
              .Append(" build=").Append(buildCount);
            long totalApplied = 0, totalRestored = 0, totalRestoredSnow = 0, totalPeerDirty = 0;
            var totalAppliedSections = 0;
            for (var i = 0; i < maps.Count; i++)
            {
                var r = maps[i];
                if (r.AppliedCells == 0 && r.AppliedSections == 0 && r.RestoredCells == 0
                    && r.RestoredSections == 0 && r.PeerDirtySections == 0) continue;
                sb.Append(" uid").Append(r.Uid)
                  .Append(" appliedCells=").Append(r.AppliedCells)
                  .Append(" appliedSections=").Append(r.AppliedSections)
                  .Append(" restoredCells=").Append(r.RestoredCells)
                  .Append(" restoredSnowCells=").Append(r.RestoredSnowCells)
                  .Append(" restoredFillCells=").Append(r.RestoredCells - r.RestoredSnowCells)
                  .Append(" restoredSections=").Append(r.RestoredSections)
                  .Append(" peerDirty=").Append(r.PeerDirtySections);
                totalApplied += r.AppliedCells;
                totalAppliedSections += r.AppliedSections;
                totalRestored += r.RestoredCells;
                totalRestoredSnow += r.RestoredSnowCells;
                totalPeerDirty += r.PeerDirtySections;
            }
            sb.Append(" totalAppliedCells=").Append(totalApplied)
              .Append(" totalAppliedSections=").Append(totalAppliedSections)
              .Append(" totalRestoredCells=").Append(totalRestored)
              .Append(" totalRestoredSnowCells=").Append(totalRestoredSnow)
              .Append(" totalRestoredFillCells=").Append(totalRestored - totalRestoredSnow)
              .Append(" totalPeerDirty=").Append(totalPeerDirty)
              .Append(" restoreErrors=").Append(restoreErrors);
            Diag(sb.ToString());
            statsDirty = false;
            lastStatsFlushFrame = Time.frameCount;
        }

        private static void Diag(string text)
        {
            if (!logOn) return;
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), DiagFile),
                    DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text + Environment.NewLine);
            }
            catch
            {
                // dev diagnostic only
            }
        }
    }
}
#endif
