using Kiln;

namespace AutoRoof;

// Every message is read back field by field with limits: what arrives comes from another machine.
// Both sides register them in the same order (AutoRoofMod.OnLoad); raise the channel version when a field changes.

/// <summary>What a command wants the player's aim for.</summary>
public enum AimPurpose : byte
{
    Probe = 1,
    Test = 2,
}

/// <summary>Why the player's game sent no hit.</summary>
public enum AimProblem : byte
{
    None,
    /// <summary>This Kiln can't read the crosshair.</summary>
    Unavailable,
    /// <summary>The crosshair isn't on anything.</summary>
    NoHit,
}

/// <summary>Server to player: tell me what your crosshair is on (a command needs it).</summary>
public sealed record AimRequest(AimPurpose Purpose) : INetMessage<AimRequest>
{
    public void Encode(NetWriter w) => w.Byte((byte)Purpose);
    public static AimRequest Decode(ref NetReader r) => new((AimPurpose)r.Byte());
}

/// <summary>Player to server: the point the crosshair hits, the surface's normal there, and the voxel material the
/// player's game saw (0 when it hit no voxel). <see cref="Problem"/> says why there's no hit.</summary>
public sealed record Aim(AimPurpose Purpose, AimProblem Problem, WorldPosition At, float NormalX, float NormalY, float NormalZ, byte Material)
    : INetMessage<Aim>
{
    public void Encode(NetWriter w) =>
        w.Byte((byte)Purpose).Byte((byte)Problem).Position(At).Single(NormalX).Single(NormalY).Single(NormalZ).Byte(Material);
    public static Aim Decode(ref NetReader r) =>
        new((AimPurpose)r.Byte(), (AimProblem)r.Byte(), r.Position3(), r.Single(), r.Single(), r.Single(), r.Byte());
}
