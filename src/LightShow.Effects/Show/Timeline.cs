namespace LightShow.Effects;

/// <summary>A row of clips that share blending, opacity and mask. Clips on one track should not overlap.</summary>
public sealed class Track
{
    /// <summary>Stable name for references from <see cref="Clip.AppliesTo"/>; unique within its timeline.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public BlendMode Blend { get; set; }
    public float Opacity { get; set; } = 1f;
    /// <summary>Higher draws on top; list order on ties.</summary>
    public int Priority { get; set; }
    public Mask? Mask { get; set; }
    /// <summary>Show the track's clips as white light (see <see cref="Layer.WhiteLight"/>).</summary>
    public bool WhiteLight { get; set; }
    public List<Clip> Clips { get; set; } = [];
}

/// <summary>A show programmed against time, optionally to a piece of music.</summary>
public sealed class Timeline
{
    public string Name { get; set; } = "";
    /// <summary>Seconds.</summary>
    public double Length { get; set; }
    public string? MusicPath { get; set; }
    /// <summary>Hash of the music file the timeline was programmed to, to notice when the file changed.</summary>
    public string? MusicHash { get; set; }
    public List<Track> Tracks { get; set; } = [];
}
