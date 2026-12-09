using Kiln;

namespace AutoRoof;

/// <summary>The walls a roof goes on: the rectangle around their tops (cells, both ends included), the top layer, and the
/// top cell of each wall column on the rectangle's edge (copied for gable ends).</summary>
internal sealed record Walls(int MinX, int MaxX, int MinZ, int MaxZ, int Top, Dictionary<(int X, int Z), Voxel> Edge)
{
    public int SizeX => MaxX - MinX + 1;
    public int SizeZ => MaxZ - MinZ + 1;
    public override string ToString() => $"x {MinX}..{MaxX}, z {MinZ}..{MaxZ} ({SizeX} x {SizeZ} cells), top y {Top}";
}

/// <summary>
/// Finds the walls from the one the player aims at: up to that wall's top, then along every building cell at that
/// height with no building cell above it, joined at edges or corners. A ceiling flush with the wall tops joins in too,
/// which doesn't change the rectangle.
/// </summary>
internal sealed class WallFinder(Logger log)
{
    public const int Reach = 64;             // cells each way from the aimed wall: buildings up to 32 m across
    private const int MaxClimb = 32;         // cells from the aimed cell up to the wall top
    private const double MinCoverage = 0.6;  // how much of each side of the rectangle must be wall top

    /// <summary>The walls, or null and why not, in words for the player.</summary>
    public async Task<(Walls? Walls, string Why)> Find(CellPos aimed)
    {
        // Up the aimed column to its top.
        var column = new CellBox(aimed.X, aimed.Y, aimed.Z, 1, MaxClimb + 1, 1);
        if (!await Build.Load(column)) return (null, "That area isn't loaded. Try again.");
        var up = Build.Read(column);
        if (!up[0].IsBuilding) return (null, "Aim at the top of a wall.");
        var climb = 0;
        while (climb < MaxClimb && up[climb + 1].IsBuilding) climb++;
        if (climb == MaxClimb) return (null, "That wall is too tall to find its top. Aim at its top edge.");
        var top = aimed.Y + climb;

        // The top layer and the one above it, around the wall.
        var box = new CellBox(aimed.X - Reach, top, aimed.Z - Reach, 2 * Reach + 1, 2, 2 * Reach + 1);
        if (!await Build.Load(box)) return (null, "That area isn't loaded. Try again.");
        var cells = Build.Read(box);
        int Index(int x, int y, int z) => x + box.SizeX * (y + box.SizeY * z);
        bool IsTop(int x, int z) => cells[Index(x, 0, z)].IsBuilding && !cells[Index(x, 1, z)].IsBuilding;

        var seen = new bool[box.SizeX * box.SizeZ];
        var queue = new Queue<(int X, int Z)>();
        queue.Enqueue((Reach, Reach));
        seen[Reach + box.SizeX * Reach] = true;
        int minX = Reach, maxX = Reach, minZ = Reach, maxZ = Reach, count = 0;
        while (queue.TryDequeue(out var c))
        {
            count++;
            (minX, maxX, minZ, maxZ) = (Math.Min(minX, c.X), Math.Max(maxX, c.X), Math.Min(minZ, c.Z), Math.Max(maxZ, c.Z));
            if (c.X == 0 || c.Z == 0 || c.X == box.SizeX - 1 || c.Z == box.SizeZ - 1)
            {
                log.Info($"walls: the wall tops at y {top} reach the edge of the {box.SizeX}-cell search");
                return (null, $"These walls are bigger than {Reach / 2} m each way from where you aim, or joined to something that is.");
            }
            for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var (x, z) = (c.X + dx, c.Z + dz);
                    if ((dx == 0 && dz == 0) || seen[x + box.SizeX * z] || !IsTop(x, z)) continue;
                    seen[x + box.SizeX * z] = true;
                    queue.Enqueue((x, z));
                }
        }

        // Each side of the rectangle must be mostly wall top.
        int Covered(int x0, int z0, int x1, int z1)
        {
            var n = 0;
            for (var z = z0; z <= z1; z++)
                for (var x = x0; x <= x1; x++)
                    if (seen[x + box.SizeX * z]) n++;
            return n;
        }
        var (sizeX, sizeZ) = (maxX - minX + 1, maxZ - minZ + 1);
        var sides = new[]
        {
            ("west (low x)", Covered(minX, minZ, minX, maxZ), sizeZ),
            ("east (high x)", Covered(maxX, minZ, maxX, maxZ), sizeZ),
            ("south (low z)", Covered(minX, minZ, maxX, minZ), sizeX),
            ("north (high z)", Covered(minX, maxZ, maxX, maxZ), sizeX),
        };
        var walls = new Walls(box.X + minX, box.X + maxX, box.Z + minZ, box.Z + maxZ, top, []);
        log.Info($"walls: from cell {aimed} up {climb} to the top; {count} wall-top cells; rectangle {walls}; " +
                 $"sides {string.Join(", ", sides.Select(s => $"{s.Item1} {s.Item2}/{s.Item3}"))}");
        if (sizeX < 3 || sizeZ < 3) return (null, "Aim at the top of a building's walls: these don't go round a room.");
        if (sides.FirstOrDefault(s => s.Item2 < s.Item3 * MinCoverage) is { Item1: not null } open)
            return (null, $"The walls don't close round a rectangle at the same height (the {open.Item1.Split(' ')[0]} side is open).");

        for (var z = minZ; z <= maxZ; z++)
            for (var x = minX; x <= maxX; x++)
                if ((x == minX || x == maxX || z == minZ || z == maxZ) && seen[x + box.SizeX * z])
                    walls.Edge[(box.X + x, box.Z + z)] = cells[Index(x, 0, z)];
        return (walls, "");
    }
}
