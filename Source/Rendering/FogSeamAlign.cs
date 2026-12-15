#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// Render-only cross-map fog-of-war seam alignment (RimWorld 1.7 native neighbor rendering).
    ///
    /// Vanilla SectionLayer_FogOfWar.Regenerate reads only this map's Map.fogGrid.FogGrid_Unsafe.
    /// Adjacent maps cover the same world cells W = local + tileOrigin (square maps overlap by
    /// 30-156 cells), so their fog patterns disagree along the shared hex edge and clip as a
    /// straight line / stepped band. For every pair of direct-neighbor loaded maps we build a
    /// shared-cell mask; while a fog section regenerates we temporarily rewrite the fog bits in
    /// its rect+1 (which is what the 9-vertex alpha smoothing reads) to one unified world-cell
    /// display value, then restore the original bits in Postfix/Finalizer.
    ///
    /// Persistent Map.fogGrid, exploration state, save data, gameplay, movement, terrain and
    /// roof are never modified (only temporary bits in the same regeneration call, restored
    /// before returning). No terrain/roof/snow shader, material, phase or snow-depth change.
    ///
    /// Authority modes (dev A/B via %TEMP% files, read at most once per 120 frames):
    ///   default        -> OR   (fogged if ANY covering map is fogged; conservative: never reveals
    ///                            unexplored cells, minimal pixel delta, cross-focus stable)
    ///   rex-fog-authority-or     -> explicit OR
    ///   rex-fog-authority-minuid -> smallest uniqueID (same rule as snow S(W); can clear fog on
    ///                            a higher-uid map where the authority explored it)
    ///   rex-fog-authority-host   -> current focused map (Current.Game.CurrentMap; focus switch
    ///                            marks shared fog sections dirty; dev comparison only)
    ///   rex-fog-authority-and    -> fogged only if ALL covering maps are fogged (can reveal)
    ///   rex-no-fog-seam          -> disable alignment entirely (baseline vanilla fog behavior)
    /// Default no files -> enabled with OR; no log files and no Player.log lines.
    /// </summary>
    internal static class FogSeamAlign
    {
        private const string OptOutFile = "rex-no-fog-seam";
        private const string ModeOrFile = "rex-fog-authority-or";
        private const string ModeMinUidFile = "rex-fog-authority-minuid";
        private const string ModeHostFile = "rex-fog-authority-host";
        private const string ModeAndFile = "rex-fog-authority-and";
        private const int FileCheckFrames = 120;
        private const int MapCheckFrames = 15;
        private const int SectionSize = 17;
        private const int PendingDrainPerFrame = 256;

        private enum AuthorityMode
        {
            AnyFogged = 0,
            MinUid = 1,
            Host = 2,
            AllFogged = 3
        }

        private sealed class MapRef
        {
            internal Map Map;
            internal FogGrid FogGrid;
            internal int Uid;
            internal int Ox, Oz;
            internal int SizeX, SizeZ;
            internal int SectionsX, SectionsZ;
            internal byte[] Shared;
            internal bool[] SectionRaw;
            internal List<int> DirtySections;
            internal bool HasShared;
        }

        private static readonly AccessTools.FieldRef<FogGrid, NativeBitArray> FogRef =
            AccessTools.FieldRefAccess<FogGrid, NativeBitArray>("fogGrid");
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<MapRef> maps = new List<MapRef>();
        private static readonly Dictionary<Map, MapRef> byMap = new Dictionary<Map, MapRef>();
        private static readonly Dictionary<FogGrid, MapRef> byFog = new Dictionary<FogGrid, MapRef>();
        private static readonly List<int> savedCells = new List<int>();
        private static readonly List<bool> savedBits = new List<bool>();
        private static readonly List<long> pendingWorld = new List<long>();
        private static readonly HashSet<long> pendingWorldKeys = new HashSet<long>();
        private static int pendingWorldCursor;

        private static bool active;
        private static NativeBitArray activeFog;

        private static bool built;
        private static Game builtGame;
        private static string builtSignature;
        private static AuthorityMode builtMode;
        private static Map builtHost;
        private static Game failedGame;
        private static string failedSignature;
        private static bool gateOn = true;
        private static bool gateInitialized;
        private static AuthorityMode mode = AuthorityMode.AnyFogged;
        private static int lastFileCheckFrame = -1000;
        private static int lastMapCheckFrame = -1000;
        private static int mainThreadId;

        internal static bool Active => SeamlessNativeRendering.Enabled && gateOn && built;

        private static long Key(int wx, int wz) => ((long)wx << 32) ^ (uint)wz;

        internal static void Poll()
        {
            if (mainThreadId == 0) mainThreadId = Thread.CurrentThread.ManagedThreadId;
            if (Thread.CurrentThread.ManagedThreadId != mainThreadId) return;

            var frame = Time.frameCount;
            if (lastFileCheckFrame < 0 || frame - lastFileCheckFrame >= FileCheckFrames) RefreshGate();

            if (!SeamlessNativeRendering.Enabled || !gateOn)
            {
                if (built)
                {
                    MarkAllSharedDirty();
                    ClearState();
                }
                else
                {
                    ClearPending();
                }
                return;
            }
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            {
                if (built || pendingWorld.Count > 0 || failedSignature != null) ClearState();
                return;
            }
            if (built && builtGame != Current.Game) ClearState();

            if (built)
            {
                if (mode != builtMode)
                {
                    builtMode = mode;
                    MarkAllSharedDirty();
                }
                if (mode == AuthorityMode.Host)
                {
                    var host = Current.Game.CurrentMap;
                    if (host != builtHost)
                    {
                        builtHost = host;
                        MarkAllSharedDirty();
                    }
                }
                if (lastMapCheckFrame < 0 || frame - lastMapCheckFrame >= MapCheckFrames)
                {
                    lastMapCheckFrame = frame;
                    var sig = ComputeSignature();
                    if (sig != builtSignature) Rebuild(sig);
                }
                DrainPending();
                return;
            }

            if (lastMapCheckFrame < 0 || frame - lastMapCheckFrame >= MapCheckFrames || failedSignature == null)
            {
                lastMapCheckFrame = frame;
                var sig = ComputeSignature();
                if (failedGame == Current.Game && failedSignature != null && failedSignature == sig) return;
                Rebuild(sig);
            }
            DrainPending();
        }

        private static void RefreshGate()
        {
            var frame = Time.frameCount;
            lastFileCheckFrame = frame;
            var on = true;
            var m = AuthorityMode.AnyFogged;
            try
            {
                var temp = Path.GetTempPath();
                on = !File.Exists(Path.Combine(temp, OptOutFile));
                if (File.Exists(Path.Combine(temp, ModeMinUidFile))) m = AuthorityMode.MinUid;
                if (File.Exists(Path.Combine(temp, ModeAndFile))) m = AuthorityMode.AllFogged;
                if (File.Exists(Path.Combine(temp, ModeHostFile))) m = AuthorityMode.Host;
                if (File.Exists(Path.Combine(temp, ModeOrFile))) m = AuthorityMode.AnyFogged;
            }
            catch
            {
                on = true;
                m = AuthorityMode.AnyFogged;
            }
            if (!gateInitialized)
            {
                gateInitialized = true;
                gateOn = on;
                mode = m;
                return;
            }
            gateOn = on;
            mode = m;
        }

        private static void ClearState()
        {
            maps.Clear();
            byMap.Clear();
            byFog.Clear();
            built = false;
            builtGame = null;
            builtSignature = null;
            builtHost = null;
            failedGame = null;
            failedSignature = null;
            ClearPending();
            active = false;
            activeFog = default;
            savedCells.Clear();
            savedBits.Clear();
        }

        private static void ClearPending()
        {
            pendingWorld.Clear();
            pendingWorldKeys.Clear();
            pendingWorldCursor = 0;
        }

        private static string ComputeSignature()
        {
            var list = Find.Maps;
            if (list == null) return string.Empty;
            var sb = new StringBuilder(160);
            for (var i = 0; i < list.Count; i++)
            {
                var m = list[i];
                if (m == null || m.Disposed || m.IsPocketMap || m.fogGrid == null) continue;
                if (m.Size.x <= 0 || m.Size.z <= 0) continue;
                if (!SeamlessTileRegistry.GetMapWorldTile(m).Valid) continue;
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
                MarkAllSharedDirty();
                ClearState();
            }
            failedGame = null;
            failedSignature = null;
            string reason;
            try
            {
                reason = Build(signature);
            }
            catch (Exception error)
            {
                reason = error.GetType().Name + ": " + error.Message;
            }
            if (reason != null)
            {
                ClearState();
                failedGame = Current.Game;
                failedSignature = signature;
                try { Log.Warning("[RimExodus] fog seam align disabled: " + reason); } catch { }
                return;
            }
            MarkAllSharedDirty();
        }

        private static string Build(string signature)
        {
            maps.Clear();
            byMap.Clear();
            byFog.Clear();
            ClearPending();

            var all = Find.Maps;
            if (all == null || all.Count < 2)
            {
                built = true;
                builtGame = Current.Game;
                builtSignature = signature;
                builtMode = mode;
                builtHost = Current.Game.CurrentMap;
                return null;
            }

            var seenOrigins = new HashSet<long>();
            for (var i = 0; i < all.Count; i++)
            {
                var m = all[i];
                if (m == null || m.Disposed || m.IsPocketMap || m.fogGrid == null) continue;
                if (m.Size.x <= 0 || m.Size.z <= 0) continue;
                if (!SeamlessTileRegistry.GetMapWorldTile(m).Valid) continue;
                if (MapGenerator.mapBeingGenerated == m || IncrementalMapGenerator.IsGenerating(m)) continue;
                var origin = SeamlessMapData.TileOrigin(m);
                var ox = Mathf.RoundToInt(origin.x);
                var oz = Mathf.RoundToInt(origin.y);
                if (!seenOrigins.Add(Key(ox, oz)))
                    return "duplicate-origin uid" + m.uniqueID + " at " + ox + "," + oz;
                var sizeX = m.Size.x;
                var sizeZ = m.Size.z;
                var count = sizeX * sizeZ;
                var secX = (sizeX + SectionSize - 1) / SectionSize;
                var secZ = (sizeZ + SectionSize - 1) / SectionSize;
                var r = new MapRef
                {
                    Map = m,
                    FogGrid = m.fogGrid,
                    Uid = m.uniqueID,
                    Ox = ox, Oz = oz,
                    SizeX = sizeX, SizeZ = sizeZ,
                    SectionsX = secX, SectionsZ = secZ,
                    Shared = new byte[count],
                    SectionRaw = new bool[secX * secZ]
                };
                maps.Add(r);
                byMap[m] = r;
                byFog[m.fogGrid] = r;
            }
            if (maps.Count < 2)
            {
                built = true;
                builtGame = Current.Game;
                builtSignature = signature;
                builtMode = mode;
                builtHost = Current.Game.CurrentMap;
                return null;
            }

            for (var i = 0; i < maps.Count; i++)
            {
                var a = maps[i];
                for (var j = i + 1; j < maps.Count; j++)
                {
                    var b = maps[j];
                    if (!TryPairLinked(a, b)) continue;
                    var x0 = Math.Max(a.Ox, b.Ox);
                    var x1 = Math.Min(a.Ox + a.SizeX - 1, b.Ox + b.SizeX - 1);
                    var z0 = Math.Max(a.Oz, b.Oz);
                    var z1 = Math.Min(a.Oz + a.SizeZ - 1, b.Oz + b.SizeZ - 1);
                    if (x0 > x1 || z0 > z1) continue;
                    for (var wz = z0; wz <= z1; wz++)
                    {
                        var az = wz - a.Oz;
                        var bz = wz - b.Oz;
                        var ax = x0 - a.Ox;
                        var bx = x0 - b.Ox;
                        var ia = az * a.SizeX + ax;
                        var ib = bz * b.SizeX + bx;
                        var aSecRow = (az / SectionSize) * a.SectionsX;
                        var bSecRow = (bz / SectionSize) * b.SectionsX;
                        for (var wx = x0; wx <= x1; wx++, ia++, ib++, ax++, bx++)
                        {
                            if (a.Shared[ia] == 0)
                            {
                                a.Shared[ia] = 1;
                                a.SectionRaw[aSecRow + ax / SectionSize] = true;
                            }
                            if (b.Shared[ib] == 0)
                            {
                                b.Shared[ib] = 1;
                                b.SectionRaw[bSecRow + bx / SectionSize] = true;
                            }
                        }
                    }
                }
            }

            for (var i = 0; i < maps.Count; i++)
            {
                var r = maps[i];
                var list = new List<int>();
                for (var sz = 0; sz < r.SectionsZ; sz++)
                {
                    for (var sx = 0; sx < r.SectionsX; sx++)
                    {
                        var touched = false;
                        for (var dz = -1; dz <= 1 && !touched; dz++)
                        {
                            var nz = sz + dz;
                            if (nz < 0 || nz >= r.SectionsZ) continue;
                            for (var dx = -1; dx <= 1; dx++)
                            {
                                var nx = sx + dx;
                                if (nx < 0 || nx >= r.SectionsX) continue;
                                if (!r.SectionRaw[nz * r.SectionsX + nx]) continue;
                                touched = true;
                                break;
                            }
                        }
                        if (touched) list.Add((sx << 16) | sz);
                    }
                }
                r.DirtySections = list;
                r.HasShared = list.Count > 0;
            }

            built = true;
            builtGame = Current.Game;
            builtSignature = signature;
            builtMode = mode;
            builtHost = Current.Game.CurrentMap;
            return null;
        }

        private static bool TryPairLinked(MapRef a, MapRef b)
        {
            List<NeighborLink> links;
            try { links = SeamlessMapData.Neighbors(a.Map); }
            catch { return false; }
            if (links == null) return false;
            NeighborLink link = null;
            for (var i = 0; i < links.Count; i++)
            {
                var l = links[i];
                if (l?.neighbor?.Map == b.Map) { link = l; break; }
            }
            if (link == null) return false;
            var dx = b.Ox - a.Ox;
            var dz = b.Oz - a.Oz;
            if (Math.Abs(dx - link.offset.x) > 6 || Math.Abs(dz - link.offset.z) > 6) return false;
            if (SeamlessViewProjection.TryProject(b.Map, Vector3.zero, a.Map, out var projected)
                && (Mathf.Abs(projected.x - dx) > 0.51f || Mathf.Abs(projected.z - dz) > 0.51f)) return false;
            return true;
        }

        private static void MarkAllSharedDirty()
        {
            for (var i = 0; i < maps.Count; i++)
            {
                var r = maps[i];
                if (r == null || !r.HasShared || r.DirtySections == null) continue;
                var list = r.DirtySections;
                for (var k = 0; k < list.Count; k++)
                {
                    var packed = list[k];
                    MarkSection(r, packed >> 16, packed & 0xFFFF);
                }
            }
        }

        private static void MarkSection(MapRef r, int sx, int sz)
        {
            var map = r.Map;
            if (map == null || map.Disposed || map.mapDrawer == null) return;
            var x = sx * SectionSize;
            var z = sz * SectionSize;
            if (x >= r.SizeX || z >= r.SizeZ) return;
            map.mapDrawer.MapMeshDirty(new IntVec3(x, 0, z), MapMeshFlagDefOf.FogOfWar, false, false);
        }

        private static void MarkWorldSectionsDirty(int wx, int wz)
        {
            for (var i = 0; i < maps.Count; i++)
            {
                var r = maps[i];
                if (r == null || !r.HasShared || r.Map == null || r.Map.Disposed || r.Shared == null) continue;
                var lx = wx - r.Ox;
                var lz = wz - r.Oz;
                if ((uint)lx >= (uint)r.SizeX || (uint)lz >= (uint)r.SizeZ) continue;
                if (r.Shared[lz * r.SizeX + lx] == 0) continue;
                var minX = Math.Max(0, lx - 1);
                var maxX = Math.Min(r.SizeX - 1, lx + 1);
                var minZ = Math.Max(0, lz - 1);
                var maxZ = Math.Min(r.SizeZ - 1, lz + 1);
                var sx0 = minX / SectionSize;
                var sx1 = maxX / SectionSize;
                var sz0 = minZ / SectionSize;
                var sz1 = maxZ / SectionSize;
                for (var sz = sz0; sz <= sz1; sz++)
                    for (var sx = sx0; sx <= sx1; sx++)
                        MarkSection(r, sx, sz);
            }
        }

        private static void DrainPending()
        {
            if (pendingWorldCursor >= pendingWorld.Count)
            {
                if (pendingWorld.Count > 0) ClearPending();
                return;
            }
            var end = Math.Min(pendingWorld.Count, pendingWorldCursor + PendingDrainPerFrame);
            while (pendingWorldCursor < end)
            {
                var key = pendingWorld[pendingWorldCursor++];
                pendingWorldKeys.Remove(key);
                MarkWorldSectionsDirty((int)(key >> 32), (int)(uint)key);
            }
            if (pendingWorldCursor >= pendingWorld.Count)
            {
                ClearPending();
            }
            else if (pendingWorldCursor > 4096)
            {
                pendingWorld.RemoveRange(0, pendingWorldCursor);
                pendingWorldCursor = 0;
            }
        }

        internal static void OnFogCellChanged(FogGrid fogGrid, IntVec3 cell)
        {
            if (!Active || fogGrid == null) return;
            if (!byFog.TryGetValue(fogGrid, out var r) || r == null || !r.HasShared || r.Map == null || r.Map.Disposed) return;
            if ((uint)cell.x >= (uint)r.SizeX || (uint)cell.z >= (uint)r.SizeZ) return;
            var idx = cell.z * r.SizeX + cell.x;
            if (r.Shared[idx] == 0) return;
            var key = Key(cell.x + r.Ox, cell.z + r.Oz);
            if (pendingWorldKeys.Add(key)) pendingWorld.Add(key);
        }

        internal static void OnFogBulkChanged(FogGrid fogGrid)
        {
            if (!Active || fogGrid == null) return;
            if (!byFog.TryGetValue(fogGrid, out var r) || r == null || !r.HasShared) return;
            MarkAllSharedDirty();
            ClearPending();
        }

        internal static void BeginSection(SectionLayer_FogOfWar layer)
        {
            active = false;
            activeFog = default;
            savedCells.Clear();
            savedBits.Clear();
            if (!Active || layer == null) return;
            var section = SectionRef(layer);
            if (section == null) return;
            var map = section.map;
            if (map == null || map.Disposed || map.fogGrid == null) return;
            if (!byMap.TryGetValue(map, out var r) || r == null || !r.HasShared || r.Shared == null) return;
            var bits = FogRef(map.fogGrid);
            if (!bits.IsCreated) return;
            var rect = section.CellRect;
            var minX = Math.Max(0, rect.minX - 1);
            var maxX = Math.Min(r.SizeX - 1, rect.maxX + 1);
            var minZ = Math.Max(0, rect.minZ - 1);
            var maxZ = Math.Min(r.SizeZ - 1, rect.maxZ + 1);
            if (minX > maxX || minZ > maxZ) return;
            activeFog = bits;
            active = true;
            for (var z = minZ; z <= maxZ; z++)
            {
                var row = z * r.SizeX;
                for (var x = minX; x <= maxX; x++)
                {
                    var idx = row + x;
                    if (r.Shared[idx] == 0) continue;
                    var current = bits.IsSet(idx);
                    var display = ComputeDisplayBit(r, x, z, current);
                    if (display == current) continue;
                    savedCells.Add(idx);
                    savedBits.Add(current);
                    bits.Set(idx, display);
                }
            }
        }

        internal static void RestoreSection()
        {
            if (!active) return;
            active = false;
            var bits = activeFog;
            activeFog = default;
            try
            {
                var count = savedCells.Count;
                if (bits.IsCreated && count > 0)
                {
                    for (var i = 0; i < count; i++)
                        bits.Set(savedCells[i], savedBits[i]);
                }
            }
            catch
            {
                // Best effort restore; temporary bits only live during Regenerate.
            }
            savedCells.Clear();
            savedBits.Clear();
        }

        private static bool ComputeDisplayBit(MapRef r, int lx, int lz, bool current)
        {
            var wx = lx + r.Ox;
            var wz = lz + r.Oz;
            if (mode == AuthorityMode.Host)
            {
                var host = builtHost;
                if (host == r.Map) return current;
                if (host != null && byMap.TryGetValue(host, out var hr) && hr != null
                    && hr.Map != null && !hr.Map.Disposed && hr.FogGrid != null
                    && hr.Shared != null && hr.Map.fogGrid == hr.FogGrid)
                {
                    var hx = wx - hr.Ox;
                    var hz = wz - hr.Oz;
                    if ((uint)hx < (uint)hr.SizeX && (uint)hz < (uint)hr.SizeZ)
                    {
                        var hi = hz * hr.SizeX + hx;
                        if (hr.Shared[hi] != 0)
                        {
                            var hbits = FogRef(hr.FogGrid);
                            if (hbits.IsCreated) return hbits.IsSet(hi);
                        }
                    }
                }
                // Host does not cover this shared cell (or its grid is unavailable): fall through
                // to the stable minimum-uniqueID rule.
            }
            if (mode == AuthorityMode.MinUid || mode == AuthorityMode.Host)
            {
                MapRef best = null;
                var bestBit = false;
                for (var i = 0; i < maps.Count; i++)
                {
                    var c = maps[i];
                    if (c == null || c.Map == null || c.Map.Disposed || c.FogGrid == null || c.Shared == null) continue;
                    var x = wx - c.Ox;
                    var z = wz - c.Oz;
                    if ((uint)x >= (uint)c.SizeX || (uint)z >= (uint)c.SizeZ) continue;
                    var idx = z * c.SizeX + x;
                    if (c.Shared[idx] == 0) continue;
                    if (best != null && c.Uid >= best.Uid) continue;
                    var bits = FogRef(c.FogGrid);
                    if (!bits.IsCreated) continue;
                    best = c;
                    bestBit = bits.IsSet(idx);
                }
                return best != null ? bestBit : current;
            }
            var any = false;
            var all = true;
            var found = false;
            for (var i = 0; i < maps.Count; i++)
            {
                var c = maps[i];
                if (c == null || c.Map == null || c.Map.Disposed || c.FogGrid == null || c.Shared == null) continue;
                var x = wx - c.Ox;
                var z = wz - c.Oz;
                if ((uint)x >= (uint)c.SizeX || (uint)z >= (uint)c.SizeZ) continue;
                var idx = z * c.SizeX + x;
                if (c.Shared[idx] == 0) continue;
                var bits = FogRef(c.FogGrid);
                if (!bits.IsCreated) continue;
                var bit = bits.IsSet(idx);
                found = true;
                any |= bit;
                all &= bit;
            }
            if (!found) return current;
            return mode == AuthorityMode.AnyFogged ? any : all;
        }
    }

    [HarmonyPatch(typeof(SectionLayer_FogOfWar), nameof(SectionLayer_FogOfWar.Regenerate))]
    internal static class FogSeamAlignLayerPatch
    {
        [HarmonyPrefix]
        private static void Prefix(SectionLayer_FogOfWar __instance) => FogSeamAlign.BeginSection(__instance);

        [HarmonyPostfix]
        private static void Postfix() => FogSeamAlign.RestoreSection();

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception)
        {
            FogSeamAlign.RestoreSection();
            return __exception;
        }
    }

    [HarmonyPatch(typeof(FogGrid), "UnfogWorker")]
    internal static class FogSeamAlignUnfogPatch
    {
        [HarmonyPostfix]
        private static void Postfix(FogGrid __instance, IntVec3 c) => FogSeamAlign.OnFogCellChanged(__instance, c);
    }

    [HarmonyPatch(typeof(FogGrid), nameof(FogGrid.Refog))]
    internal static class FogSeamAlignRefogPatch
    {
        [HarmonyPostfix]
        private static void Postfix(FogGrid __instance) => FogSeamAlign.OnFogBulkChanged(__instance);
    }

    [HarmonyPatch(typeof(FogGrid), nameof(FogGrid.ClearAllFog))]
    internal static class FogSeamAlignClearFogPatch
    {
        [HarmonyPostfix]
        private static void Postfix(FogGrid __instance) => FogSeamAlign.OnFogBulkChanged(__instance);
    }

    [HarmonyPatch(typeof(FogGrid), "SetAllFogged")]
    internal static class FogSeamAlignSetAllFoggedPatch
    {
        [HarmonyPostfix]
        private static void Postfix(FogGrid __instance) => FogSeamAlign.OnFogBulkChanged(__instance);
    }

    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
    internal static class FogSeamAlignPollPatch
    {
        private static void Prefix() => FogSeamAlign.Poll();
    }
}
#endif
