using Kiln;

namespace AutoRoof;

/// <summary>
/// What a player has selected in build mode, read from the game's own components on the server:
/// <c>NetworkCursor.currentBuildingItemId</c> (the shape in the hammer; none outside build mode) and
/// <c>SlotSelection.materialSelection.blueprintMaterialRoofItemId</c> (the roof material picked).
/// </summary>
internal sealed class BuildSelection(Materials materials, Logger log)
{
    /// <summary><see cref="RoofShape"/>: a roof piece is in the hammer. <see cref="RoofItem"/>: the roof block item
    /// picked, and the material it places (0 when none).</summary>
    public readonly record struct Current(bool RoofShape, uint RoofItem, byte Material);

    private readonly Dictionary<EntityId, string> _logged = [];

    public Current Read(EntityId player)
    {
        if (!World.Available) return default;
        var hasCursor = World.TryRead<Ecs.NetworkCursor>(player, "NetworkCursor", out var cursor);
        var hasSlots = World.TryRead<Ecs.SlotSelection>(player, "SlotSelection", out var slots);
        uint shape = hasCursor ? cursor.currentBuildingItemId : 0;
        uint roofItem = hasSlots ? slots.materialSelection.blueprintMaterialRoofItemId : 0;

        var shapeName = shape == 0 ? null : Items.Get(new ItemId(shape))?.Name;
        var roof = shapeName?.Contains("Roof", StringComparison.OrdinalIgnoreCase) == true;
        var material = roofItem == 0 ? (byte)0 : Build.MaterialOf(roofItem);
        if (material < 128) material = 0;

        Trace(player, $"cursor {(hasCursor ? $"{shape:x8} {shapeName}" : "unreadable")}, " +
                      $"roof material {(hasSlots ? $"{roofItem:x8} -> {material} {materials.NameOf(material)}" : "unreadable")}, roof mode {roof}");
        return new Current(roof, material == 0 ? 0 : roofItem, material);
    }

    /// <summary>Logs what was read whenever it changes, so a test shows what the reads see.</summary>
    private void Trace(EntityId player, string line)
    {
        if (_logged.TryGetValue(player, out var had) && had == line) return;
        _logged[player] = line;
        log.Info($"player {player.Value}: {line}");
    }

    public void Forget(EntityId player) => _logged.Remove(player);
}
