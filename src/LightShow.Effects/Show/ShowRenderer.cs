using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Renders timelines and scenes of one show for one installation.
/// Anything containing a <see cref="Modifier"/> is rendered in fixed steps of <see cref="Modifier.StepSeconds"/>, every step in turn,
/// and the output is the frame of the latest step — so a frame looks the same whatever the frame rate and however playback got there.
/// One renderer plays one thing at a time; use a second renderer to play two at once.</summary>
public sealed class ShowRenderer(Show show, LedGeometry geo, int seed = 1)
{
    /// <summary>How deep groups may sit inside groups; deeper ones (e.g. a group that contains itself) draw nothing.</summary>
    internal const int MaxGroupDepth = 8;

    private readonly Rgb[] _frame = new Rgb[geo.Count];
    private object? _playing;
    private long _step;
    private double _time = double.NaN;

    public Show Show => show;

    /// <summary>Music analysis at any show time, handed to effects as <see cref="EffectContext.MusicAt"/> and used for the steps
    /// between output frames. Leave null for live music, where only the current frame is known.</summary>
    public Func<double, MusicFrame>? MusicAt { get; set; }

    internal int Depth { get; private init; }

    /// <summary>A renderer for the content of a group played by this one.</summary>
    internal ShowRenderer Nested() => new(show, geo, seed) { Depth = Depth + 1 };

    /// <summary>Renders <paramref name="t"/> at <paramref name="time"/> seconds. If the time went backwards or jumped ahead by more
    /// than 0.5 s, all effects are reset and the clips active now are replayed from their start, so remembered trails and
    /// particles are what they would be after playing straight through.</summary>
    /// <param name="music">Music analysis at <paramref name="time"/>.</param>
    /// <param name="output">One entry per LED of the installation.</param>
    public void RenderTimeline(Timeline t, double time, MusicFrame music, Span<Rgb> output)
    {
        IEnumerable<(Layer, double)> Active(double at) =>
            from track in t.Tracks
            from clip in track.Clips
            let local = at - clip.Start
            where local >= 0 && local < clip.Duration
            select (new Layer
            {
                Content = Placed(clip),
                Blend = track.Blend,
                Opacity = track.Opacity * clip.FadeAt(local),
                Mask = track.Mask,
                Priority = track.Priority,
            }, local);

        static Effect Placed(Clip clip)
        {
            if (clip.Content is GroupInstanceEffect group) group.ClipDuration = clip.Duration;
            return clip.Content;
        }

        var clips = t.Tracks.SelectMany(track => track.Clips);
        // ponytail: replays from the earliest clip active now. A modifier that also depended on a clip that has already ended
        // (or on an earlier modifier's leftovers) is only approximated; replay from 0 if that ever shows.
        Render(t, clips.Select(c => c.Content), Active, time, music, output,
            replayFrom: () => clips.Where(c => time >= c.Start && time < c.Start + c.Duration).Select(c => c.Start).DefaultIfEmpty(time).Min());
    }

    /// <summary>Renders <paramref name="s"/>, <paramref name="time"/> seconds after it was switched on. After a jump in time
    /// trails and particles simply start afresh: a scene has no fixed start worth replaying from.</summary>
    public void RenderScene(Scene s, double time, MusicFrame music, Span<Rgb> output) =>
        Render(s, s.Layers.Select(l => l.Content), at => s.Layers.Select(l => (l, at)), time, music, output, replayFrom: () => time);

    private void Render(object source, IEnumerable<Effect> contents, Func<double, IEnumerable<(Layer, double)>> active,
        double time, MusicFrame music, Span<Rgb> output, Func<double> replayFrom)
    {
        if (!Simulates(contents, Depth))
        {
            double dt = time - _time;
            _time = time;
            Compose(active(time), time, dt > 0 ? dt : 0, music, output);
            return;
        }

        long target = Modifier.StepAt(time);
        if (!ReferenceEquals(source, _playing) || target < _step || target - _step > Modifier.MaxCatchUpSteps)
        {
            foreach (var effect in contents) effect.Reset();
            _playing = source;
            _step = Math.Min(Modifier.StepAt(replayFrom()), target) - 1;
        }
        while (_step < target)
        {
            double at = ++_step * Modifier.StepSeconds;
            Compose(active(at), at, Modifier.StepSeconds, MusicAt?.Invoke(at) ?? music, _frame);
        }
        _frame.CopyTo(output);
    }

    private void Compose(IEnumerable<(Layer, double)> active, double time, double dt, MusicFrame music, Span<Rgb> output) =>
        Compositor.Compose(active, new EffectContext
        {
            Time = time, Dt = dt, Geometry = geo, Music = music, MusicAt = MusicAt, Seed = seed, Renderer = this,
        }, output);

    /// <summary>Whether any of the effects, or anything inside the groups they play, remembers earlier frames.</summary>
    private bool Simulates(IEnumerable<Effect> contents, int depth) => depth <= MaxGroupDepth && contents.Any(e =>
        e is Modifier ||
        e is GroupInstanceEffect copy && show.Groups.Find(g => g.Id == copy.DefinitionId) is { } definition &&
        Simulates(definition.Content.Tracks.SelectMany(t => t.Clips).Select(c => c.Content), depth + 1));
}
