namespace AutoRoof;

public enum RoofStyle : byte
{
    /// <summary>Two slopes meeting at a ridge along the long side; the end walls are filled up to the roof.</summary>
    Gable,
    /// <summary>Four slopes, no gable walls; a pyramid on a square.</summary>
    Hip,
    /// <summary>One slope, rising from the wall you aim at; the other walls are filled up to the roof.</summary>
    Shed,
}

public enum RoofPitch : byte
{
    /// <summary>45°, as the game's own roof pieces: one cell up for each cell in.</summary>
    Normal,
    /// <summary>2:1, about 27°: one cell up for every two in.</summary>
    Low,
    /// <summary>1:2, about 63°: two cells up for each cell in, two cells per column so they touch.</summary>
    Steep,
}

/// <summary>A roof's settings. <see cref="Out"/>: eave cells past the wall's top outer edge; <see cref="Down"/>: how
/// many cells below the wall top the eave ends; <see cref="Overhang"/>: cells past the end walls (gable and shed).</summary>
public readonly record struct RoofShape(RoofStyle Style, RoofPitch Pitch, int Out, int Down, int Overhang)
{
    public const int MaxOut = 4, MaxDown = 8, MaxOverhang = 4;

    public static readonly RoofShape Default = new(RoofStyle.Gable, RoofPitch.Normal, 2, 2, 1);

    /// <summary>The eave drop that carries the roof's slope straight on.</summary>
    public static int StraightDown(RoofPitch pitch, int @out) => pitch switch
    {
        RoofPitch.Low => @out / 2,
        RoofPitch.Steep => 2 * @out,
        _ => @out,
    };

    /// <summary>Within the limits: values that come from another machine.</summary>
    public RoofShape Clamped() => this with
    {
        Style = Enum.IsDefined(Style) ? Style : RoofStyle.Gable,
        Pitch = Enum.IsDefined(Pitch) ? Pitch : RoofPitch.Normal,
        Out = Math.Clamp(Out, 0, MaxOut),
        Down = Math.Clamp(Down, 0, MaxDown),
        Overhang = Math.Clamp(Overhang, 0, MaxOverhang),
    };

    public static string Name(RoofStyle style) => style switch
    {
        RoofStyle.Hip => "Hip",
        RoofStyle.Shed => "Shed",
        _ => "Gable",
    };

    public static string Name(RoofPitch pitch) => pitch switch
    {
        RoofPitch.Low => "Low",
        RoofPitch.Steep => "Steep",
        _ => "45°",
    };

    public override string ToString() => $"{Name(Style)} {Name(Pitch)}, eave out {Out} down {Down}, overhang {Overhang}";
}
