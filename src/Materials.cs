using Kiln;

namespace AutoRoof;

/// <summary>Which block item places each building material, from the server's items, for names in the log and in chat.</summary>
internal sealed class Materials(Logger log)
{
    private Dictionary<byte, ItemInfo>? _byMaterial;

    public string NameOf(byte material) =>
        Load()?.GetValueOrDefault(material) is { } item ? item.DisplayName ?? item.Name : $"material {material}";

    private Dictionary<byte, ItemInfo>? Load()
    {
        if (_byMaterial is not null) return _byMaterial;
        var map = new Dictionary<byte, ItemInfo>();
        foreach (var item in Items.All)
        {
            var m = Build.MaterialOf(item.Id.Value);
            if (m == 0) continue;
            // Several items can place one material. Prefer one with a name players see.
            if (!map.TryGetValue(m, out var had) || (had.DisplayName is null && item.DisplayName is not null))
                map[m] = item;
        }
        if (map.Count == 0) return null;   // the world hasn't loaded its items yet: try again later
        log.Info($"{map.Count} building materials have a block item");
        return _byMaterial = map;
    }
}
