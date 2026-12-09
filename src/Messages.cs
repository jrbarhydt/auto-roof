using Kiln;

namespace AutoRoof;

// Every message is read back field by field with limits: what arrives comes from another machine.
// Both sides register them in the same order (AutoRoofMod.OnLoad); raise the channel version when a field changes.

/// <summary>What a command wants the player's aim for.</summary>
public enum AimPurpose : byte
{
    Probe = 1,
    Test = 2,
    Roof = 3,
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

/// <summary>Player to server: build a roof over the walls under <see cref="Aim"/>, with these settings.</summary>
public sealed record RoofRequest(Aim Aim, RoofShape Shape) : INetMessage<RoofRequest>
{
    public void Encode(NetWriter w)
    {
        Aim.Encode(w);
        w.Byte((byte)Shape.Style).Byte((byte)Shape.Pitch).Byte((byte)Shape.Out).Byte((byte)Shape.Down).Byte((byte)Shape.Overhang);
    }

    public static RoofRequest Decode(ref NetReader r)
    {
        var aim = Aim.Decode(ref r);
        return new(aim, new RoofShape((RoofStyle)r.Byte(), (RoofPitch)r.Byte(), r.Byte(), r.Byte(), r.Byte()));
    }
}

/// <summary>Player to server: take back my last roof.</summary>
public sealed record UndoRequest(byte Reserved) : INetMessage<UndoRequest>
{
    public void Encode(NetWriter w) => w.Byte(Reserved);
    public static UndoRequest Decode(ref NetReader r) => new(r.Byte());
}

/// <summary>Server to player, when it changes: whether they're in build mode with a roof piece in the hammer, the roof
/// material picked, and how many roofs they can take back.</summary>
public sealed record RoofMode(bool On, string Material, byte Undos) : INetMessage<RoofMode>
{
    public void Encode(NetWriter w) => w.Bool(On).String(Material).Byte(Undos);
    public static RoofMode Decode(ref NetReader r) => new(r.Bool(), r.String(120), r.Byte());
}

/// <summary>Server to player: a line to show on screen.</summary>
public sealed record Notice(string Text, byte Kind) : INetMessage<Notice>
{
    public void Encode(NetWriter w) => w.String(Text).Byte(Kind);
    public static Notice Decode(ref NetReader r) => new(r.String(300), r.Byte());
}

/// <summary>Player to server, while in roof mode and the aim or the settings change: what would Shift+R build there?
/// <see cref="Seq"/> comes back with the answer, so a late answer to an older question is dropped.</summary>
public sealed record PreviewRequest(uint Seq, Aim Aim, RoofShape Shape) : INetMessage<PreviewRequest>
{
    public void Encode(NetWriter w)
    {
        w.UInt32(Seq);
        new RoofRequest(Aim, Shape).Encode(w);
    }

    public static PreviewRequest Decode(ref NetReader r)
    {
        var seq = r.UInt32();
        var request = RoofRequest.Decode(ref r);
        return new(seq, request.Aim, request.Shape);
    }
}

/// <summary>Server to player: the roof Shift+R would build (see <see cref="Roofer.Preview"/>): whether it can, a line
/// on its cost or why not, and its new cells, 7 bytes each, from the <see cref="Origin"/> corner.</summary>
public sealed record RoofPreview(uint Seq, bool Ok, string Text, WorldPosition Origin, byte[] Cells) : INetMessage<RoofPreview>
{
    public void Encode(NetWriter w) => w.UInt32(Seq).Bool(Ok).String(Text).Position(Origin).Bytes(Cells);
    public static RoofPreview Decode(ref NetReader r) =>
        new(r.UInt32(), r.Bool(), r.String(400), r.Position3(), r.Bytes(Roofer.MaxPreviewCells * 7));
}

/// <summary>Player to server: remove the roof of this mod under <see cref="Aim"/> (Shift+X).</summary>
public sealed record RemoveRequest(Aim Aim) : INetMessage<RemoveRequest>
{
    public void Encode(NetWriter w) => Aim.Encode(w);
    public static RemoveRequest Decode(ref NetReader r) => new(Aim.Decode(ref r));
}
