using Kiln;

namespace AutoRoof;

/// <summary>The cells a roof sets: where, and what (the roof material, or a wall's own cell in a gable end).</summary>
internal sealed record RoofPlan(Dictionary<CellPos, Voxel> Cells, CellBox Box, string Summary);

/// <summary>
/// Works out a roof over <see cref="Walls"/>, the way the game's own roof pieces are made (docs/roof-pieces.md): one
/// cell per column, at fill 0, its height the steps in from the nearest eave. At the wall's top outer edge the roof
/// sits on the wall top. Eaves run out and down from there; past the end walls the slope carries on (overhang).
/// </summary>
internal static class RoofPlanner
{
    // The sides of the rectangle.
    private enum Side { West, East, South, North }

    /// <param name="ridgeAlongX">Gable: the ridge runs along x (the eaves are the south and north sides).</param>
    /// <param name="aimedSide">Shed: the low side, the wall the player aimed at.</param>
    public static RoofPlan Plan(Walls walls, RoofShape shape, byte material, bool ridgeAlongX, int aimedSide)
    {
        var eaves = shape.Style switch
        {
            RoofStyle.Hip => new[] { Side.West, Side.East, Side.South, Side.North },
            RoofStyle.Shed => [(Side)aimedSide],
            _ => ridgeAlongX ? [Side.South, Side.North] : [Side.West, Side.East],
        };
        int Reach(Side s) => eaves.Contains(s) ? shape.Out : shape.Overhang;
        var (x0, x1) = (walls.MinX - Reach(Side.West), walls.MaxX + Reach(Side.East));
        var (z0, z1) = (walls.MinZ - Reach(Side.South), walls.MaxZ + Reach(Side.North));

        // Steps in from the nearest eave: 0 on the wall's outer column, below 0 on the eave.
        int Steps(int x, int z) => eaves.Min(s => s switch
        {
            Side.West => x - walls.MinX,
            Side.East => walls.MaxX - x,
            Side.South => z - walls.MinZ,
            _ => walls.MaxZ - z,
        });
        int Height(int x, int z)
        {
            var d = Steps(x, z);
            if (d < 0)
            {
                // The eave: Out cells out and Down cells down, spread evenly, from the wall's top outer edge.
                var e = Math.Min(-d, Math.Max(shape.Out, 1));
                return walls.Top + 1 - (int)Math.Round((double)shape.Down * e / Math.Max(shape.Out, 1), MidpointRounding.AwayFromZero);
            }
            return walls.Top + 1 + shape.Pitch switch
            {
                RoofPitch.Low => d / 2,
                RoofPitch.Steep => 2 * d,
                _ => d,
            };
        }

        var heights = new Dictionary<(int, int), int>();
        for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
                heights[(x, z)] = Height(x, z);

        var cells = new Dictionary<CellPos, Voxel>();
        var roof = Voxel.Of(material, 0);   // fill 0, as the game's own roof pieces
        foreach (var ((x, z), h) in heights)
        {
            // Up to one below the highest neighbour, so cells of a steep slope touch at faces, as the game's mesh needs.
            var highest = h;
            foreach (var n in new[] { (x - 1, z), (x + 1, z), (x, z - 1), (x, z + 1) })
                if (heights.TryGetValue(n, out var nh)) highest = Math.Max(highest, nh);
            for (var y = h; y <= Math.Max(h, highest - 1); y++) cells[new CellPos(x, y, z)] = roof;
        }

        // Gable ends: each wall column on the edge goes up to the roof, in its own cell.
        var gable = 0;
        foreach (var ((x, z), wall) in walls.Edge)
            for (var y = walls.Top + 1; y < heights[(x, z)]; y++)
                if (cells.TryAdd(new CellPos(x, y, z), wall)) gable++;

        var minY = cells.Keys.Min(c => c.Y);
        var maxY = cells.Keys.Max(c => c.Y);
        var box = new CellBox(x0, minY, z0, x1 - x0 + 1, maxY - minY + 1, z1 - z0 + 1);
        var summary = $"{shape}, eaves on {string.Join(", ", eaves)}, {cells.Count - gable} roof cells and {gable} gable cells in {box}";
        return new RoofPlan(cells, box, summary);
    }
}
