using System.Runtime.CompilerServices;
using Verse;

namespace RimExodus
{
    /// <summary>共用 VEF 残骸选点的几何口径。每图建表一次，void 与接缝带三圈均不能生成。</summary>
    internal sealed class SeamlessSpawnCore
    {
        private static readonly ConditionalWeakTable<Map, SeamlessSpawnCore> Cache = new();
        private readonly bool[] cells;
        private readonly int width, height;

        private SeamlessSpawnCore(Map map)
        {
            width = map.Size.x;
            height = map.Size.z;
            cells = new bool[width * height];
            var tile = SeamlessTileRegistry.GetMapWorldTile(map);
            var band = SeamlessPolygonGeometry.BuildSeamBand(tile, width);
            foreach (var cell in map.AllCells)
                cells[map.cellIndices.CellToIndex(cell)] = !band.Band.Contains(cell)
                    && !SeamlessPolygonGeometry.IsVoidCell(band, tile, width, cell);
        }

        internal static SeamlessSpawnCore For(Map map) => SeamlessTileRegistry.GetMapWorldTile(map).Valid
            ? Cache.GetValue(map, m => new SeamlessSpawnCore(m)) : null;

        internal bool Contains(IntVec3 cell) => (uint)cell.x < (uint)width && (uint)cell.z < (uint)height
            && cells[cell.z * width + cell.x];

        internal bool Contains(CellRect rect)
        {
            foreach (var cell in rect)
                if (!Contains(cell)) return false;
            return true;
        }
    }
}
