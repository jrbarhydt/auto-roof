using Kiln;

namespace AutoRoof;

/// <summary>Builds a whole roof over a building at once.</summary>
public sealed class AutoRoofMod : Mod
{
    public override void OnLoad()
    {
        Log.Info($"loaded: server {(!(Client.Available && Client.IsRemote) && World.Available)}, client {Ui.Available}");
    }
}
