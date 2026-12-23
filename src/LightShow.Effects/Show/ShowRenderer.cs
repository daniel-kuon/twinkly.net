using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Renders timelines and scenes of one show for one installation.
/// Anything containing a <see cref="Modifier"/> is rendered in fixed steps of <see cref="Modifier.StepSeconds"/>, every step in turn,
/// and the output is the frame of the latest step — so a frame looks the same whatever the frame rate and however playback got there.
/// One renderer plays one thing at a time. The effects of a show remember what they played (trails, particles), so a
/// second renderer on the same show objects would disturb the first: to render the same show twice at once, give the
/// second renderer its own copy of the show, as <see cref="Baker"/> does.</summary>
public sealed class ShowRenderer(Show show, LedGeometry geo, int seed = 1)
{
    /// <summary>How deep groups may sit inside groups; deeper ones draw nothing.</summary>
    internal const int MaxGroupDepth = 8;

    /// <summary>Most group copies (counting copies inside copies) played in one output frame; any further ones draw nothing.
    /// Keeps groups nested in groups, each with several copies, from multiplying into millions.</summary>
    public const int MaxGroupsPerFrame = 256;

    /// <summary>Most seconds replayed after a seek, however long the modifiers remember. A trail that never fades, or one
    /// whose decay is a formula, would otherwise be replayed from the start of its clip on every seek.</summary>
    public const double MaxReplaySeconds = 20;

    private delegate void Composer<T>(IEnumerable<(Layer, double)> active, EffectContext c, Span<T> output);

    private readonly Dictionary<object, string> _definitionJson = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _warnings = [];
    private int _groups;        // group copies played in this output frame (root only)
    private bool _skippedAhead; // live mode skipped a forward jump in this output frame (root only)
    private string[] _path = []; // ids of the groups this renderer sits inside, outermost first
    private Rgb[]? _rgb;
    private Rgba[]? _rgba;
    private object? _playing;
    private long _step;
    private double _time = double.NaN;

    public Show Show => show;

    /// <summary>Uses of designed effects look for edits of their design's layers only in every so-many-th output frame (1:
    /// in each). For small pictures that render often and need not follow an edit at once.</summary>
    public int DesignCheckEvery
    {
        get => (_root ?? this)._designCheckEvery;
        init => _designCheckEvery = value;
    }
    private readonly int _designCheckEvery = 1;

    /// <summary>What went wrong in the frame rendered last, in plain words; empty if nothing did. E.g. a group that
    /// contains itself, or more group copies than <see cref="MaxGroupsPerFrame"/>: those draw nothing.</summary>
    public IReadOnlyList<string> Warnings => (_root ?? this)._warnings;

    /// <summary>Music analysis at any show time, handed to effects as <see cref="EffectContext.MusicAt"/> and used for the steps
    /// between output frames. Leave null for live music, where only the current frame is known.</summary>
    public Func<double, MusicFrame>? MusicAt { get; set; }

    internal LedGeometry Geometry => geo;
    internal int Seed => seed;

    /// <summary>For playing live: after a forward jump of more than 0.5 s (a stall, a suspended app) trails and particles start
    /// afresh at the new time instead of being replayed, so a slow frame can never cause more work for the next one.
    /// Going back in time or switching to another timeline is replayed as usual.
    /// Leave off for scrubbing and rendering, where a frame must look the same however playback got there.</summary>
    public bool LiveMode
    {
        get => (_root ?? this)._liveMode;
        set => (_root ?? this)._liveMode = value;
    }
    private bool _liveMode;

    /// <summary>Simulate every step of a forward jump instead of resetting and replaying, however long the jump.
    /// For rendering frames far apart in one pass (see <see cref="Baker"/>).</summary>
    internal bool StepThroughGaps { get; set; }

    /// <summary>0 for a renderer made by the caller, +1 for each group level below it.</summary>
    internal int Depth { get; private init; }

    private ShowRenderer? _root; // the caller's renderer, if this one plays a group
    private long _frame;

    /// <summary>Number of the output frame being rendered; counted by the outermost renderer.</summary>
    internal long Frame => (_root ?? this)._frame;

    /// <summary>A renderer for the content of group <paramref name="definitionId"/>, played by this one.</summary>
    internal ShowRenderer Nested(string definitionId) =>
        new(show, geo, seed) { Depth = Depth + 1, _root = _root ?? this, _path = [.. _path, definitionId] };

    /// <summary>Whether this renderer plays the content of that group, directly or further up: a copy of it in here would never end.</summary>
    internal bool IsInside(string definitionId) => _path.Contains(definitionId);

    /// <summary>Asks for one of the <see cref="MaxGroupsPerFrame"/> places of this output frame.</summary>
    internal bool TakeGroupSlot()
    {
        var root = _root ?? this;
        if (root._groups < MaxGroupsPerFrame)
        {
            root._groups++;
            return true;
        }
        Warn($"More than {MaxGroupsPerFrame} group copies play at once; the rest draw nothing.");
        return false;
    }

    internal void Warn(string message)
    {
        var warnings = (_root ?? this)._warnings;
        if (!warnings.Contains(message)) warnings.Add(message);
    }

    /// <summary>Makes the next frame start afresh, as after a seek.</summary>
    internal void Forget() => _playing = null;

    /// <summary>The definition (a <see cref="GroupDefinition"/> or the layers of a <see cref="DesignedEffect"/>) as JSON, serialized at most
    /// once per output frame however many copies and steps ask for it.</summary>
    internal string Json(object definition)
    {
        var cache = (_root ?? this)._definitionJson;
        if (!cache.TryGetValue(definition, out string? json))
            cache[definition] = json = System.Text.Json.JsonSerializer.Serialize(definition, definition.GetType(), ShowStore.Options);
        return json;
    }

    /// <summary>Renders <paramref name="t"/> at <paramref name="time"/> seconds. If the time went backwards or jumped ahead by more
    /// than 0.5 s, all effects are reset and the clips active now are replayed, so remembered trails and particles are what
    /// they would be after playing straight through. The replay starts no earlier than the modifiers can remember
    /// (<see cref="Modifier.GetMemorySeconds"/>) and no earlier than <see cref="MaxReplaySeconds"/> before
    /// <paramref name="time"/>, so its cost does not grow with the length of the clips.
    /// With <see cref="LiveMode"/> on, a forward jump is not replayed at all.</summary>
    /// <param name="music">Music analysis at <paramref name="time"/>.</param>
    /// <param name="output">One entry per LED of the installation.</param>
    public void RenderTimeline(Timeline t, double time, MusicFrame music, Span<Rgb> output) =>
        RenderTimeline(t, time, music, output, ref _rgb, Compositor.Compose);

    /// <summary>Like <see cref="RenderTimeline(Timeline, double, MusicFrame, Span{Rgb})"/>, but leaves LEDs nothing draws on transparent.</summary>
    internal void RenderTimelineRgba(Timeline t, double time, MusicFrame music, Span<Rgba> output) =>
        RenderTimeline(t, time, music, output, ref _rgba, Compositor.ComposeRgba);

    private void RenderTimeline<T>(Timeline t, double time, MusicFrame music, Span<T> output, ref T[]? latest, Composer<T> compose)
    {
        bool targeted = t.Tracks.Exists(track => track.Clips.Exists(c => c is { AppliesTo: not null, Content: Modifier }));
        IEnumerable<(Layer, double)> Active(double at)
        {
            var active =
                from track in t.Tracks
                from clip in track.Clips
                let local = at - clip.Start
                where local >= 0 && local < clip.Duration
                select new Part(new Layer
                {
                    Content = Placed(clip),
                    Blend = track.Blend,
                    Opacity = track.Opacity * clip.FadeAt(local),
                    Mask = track.Mask,
                    Priority = track.Priority,
                    WhiteLight = track.WhiteLight,
                    Seconds = clip.Endless ? 0 : clip.Duration,
                }, local, clip, track);
            return targeted ? Stacked(t, active) : active.Select(p => (p.Layer, p.Local));
        }

        static Effect Placed(Clip clip)
        {
            if (clip.Content is GroupInstanceEffect group) group.ClipDuration = clip.Duration;
            return clip.Content;
        }

        var clips = t.Tracks.SelectMany(track => track.Clips);
        // ponytail: replays from the earliest clip active now, but no further back than the modifiers active now remember.
        // A modifier that also depended on a clip that has already ended (or on an earlier modifier's leftovers) is only
        // approximated, and so is anything remembered for longer than MaxReplaySeconds (a trail that never fades, a
        // memory that is unknown because a formula sets it); replay from 0 on a background thread if that ever shows.
        Render(t, clips.Select(c => c.Content), Active, time, music, output, ref latest, compose, replayFrom: () =>
        {
            var now = clips.Where(c => time >= c.Start && time < c.Start + c.Duration).ToList();
            // Memories add up when modifiers are stacked. On top comes the stretch a modifier fills in by itself when it is
            // first rendered: those steps saw the wrong frame below and must have been forgotten again at the target time.
            // The modifiers of a designed effect count like the clip's own: its use replays them from the same steps.
            double memory = now.Select(c => c.Content)
                               .SelectMany(e => DesignOf(e) is { } design ? design.Contents : [e])
                               .OfType<Modifier>().Sum(m => m.GetMemorySeconds());
            // Not Math.Min: the sum is NaN when a memory is, and that counts as "never forgets" too.
            memory = (memory <= MaxReplaySeconds ? memory : MaxReplaySeconds) + (Modifier.MaxCatchUpSteps + 2) * Modifier.StepSeconds;
            return Math.Max(now.Select(c => c.Start).DefaultIfEmpty(time).Min(), time - memory);
        });
    }

    /// <summary>How many modifiers with <see cref="Clip.AppliesTo"/> may build on one another.</summary>
    internal const int MaxStackedModifiers = 16;

    private sealed record Part(Layer Layer, double Local, Clip Clip, Track Track);

    /// <summary>The layers of some tracks and the modifier that changes only those, as one picture.</summary>
    private sealed class StackEffect(List<(Layer, double)> layers) : Effect
    {
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) =>
            Compositor.ComposeRgba(layers, c, output);
    }

    /// <summary>The layers from the bottom up, where each modifier with <see cref="Clip.AppliesTo"/> is put together with its
    /// tracks. The result takes the place of the topmost of these tracks, so what lies over them still does.</summary>
    // ponytail: tracks one modifier has put together are one picture for the next: another modifier on just one of them
    // changes them all. Render such a track twice if that is ever wanted.
    private List<(Layer, double)> Stacked(Timeline t, IEnumerable<Part> active)
    {
        // The place of each track, bottom to top: by priority, then by list order.
        var order = t.Tracks.OrderBy(track => track.Priority).ToList();
        List<(int Place, HashSet<string?> Tracks, Layer Layer, double Local, Clip? Clip, int Depth)> parts =
            [.. active.Select(p => (order.IndexOf(p.Track), new HashSet<string?> { p.Track.Id }, p.Layer, p.Local, (Clip?)p.Clip, 0)).OrderBy(p => p.Item1)];
        foreach (var modifier in parts.Where(p => p.Clip is { AppliesTo: not null, Content: Modifier }).ToList())
        {
            if (!parts.Remove(modifier)) continue; // another modifier has already taken it in
            var changed = parts.Where(p => p.Tracks.Overlaps(modifier.Clip!.AppliesTo!)).ToList();
            int depth = changed.Select(p => p.Depth).DefaultIfEmpty().Max() + 1;
            if (depth > MaxStackedModifiers) // each one is rendered inside the next: a show from elsewhere must not overflow the stack
            {
                Warn($"More than {MaxStackedModifiers} modifiers change the same tracks; the rest change nothing.");
                continue;
            }
            parts.RemoveAll(changed.Contains);
            int place = order.FindLastIndex(track => modifier.Clip!.AppliesTo!.Contains(track.Id)); // also while they show nothing
            var layers = changed.Append(modifier).Select((p, i) =>
            {
                p.Layer.Priority = i;
                return (p.Layer, p.Local);
            }).ToList();
            var joined = (place < 0 ? modifier.Place : place, changed.Append(modifier).SelectMany(p => p.Tracks).ToHashSet(),
                new Layer { Content = new StackEffect(layers) }, 0.0, (Clip?)null, depth);
            int at = parts.FindIndex(p => p.Place > joined.Item1);
            parts.Insert(at < 0 ? parts.Count : at, joined);
        }
        return [.. parts.Select((p, i) =>
        {
            p.Layer.Priority = i;
            return (p.Layer, p.Local);
        })];
    }

    /// <summary>Renders <paramref name="s"/>, <paramref name="time"/> seconds after it was switched on. After a jump in time
    /// trails and particles simply start afresh: a scene has no fixed start worth replaying from.</summary>
    public void RenderScene(Scene s, double time, MusicFrame music, Span<Rgb> output) =>
        Render(s, s.Layers.Select(l => l.Content), at => s.Layers.Select(l => (l, at)), time, music, output, ref _rgb,
            Compositor.Compose, replayFrom: () => time);

    private void Render<T>(object source, IEnumerable<Effect> contents, Func<double, IEnumerable<(Layer, double)>> active,
        double time, MusicFrame music, Span<T> output, ref T[]? latest, Composer<T> compose, Func<double> replayFrom)
    {
        if (_root == null)
        {
            _frame++;
            _definitionJson.Clear();
            _warnings.Clear();
            _groups = 0;
            _skippedAhead = false;
        }

        EffectContext Context(double at, double dt, MusicFrame m) => new()
        {
            Time = at, Dt = dt, Geometry = geo, Music = m, MusicAt = MusicAt, Seed = seed, Renderer = this,
        };

        if (!Simulates(contents))
        {
            double dt = time - _time;
            _time = time;
            compose(active(time), Context(time, dt > 0 ? dt : 0, music), output);
            return;
        }

        latest ??= new T[geo.Count];
        long target = Modifier.StepAt(time);
        bool same = ReferenceEquals(source, _playing);
        if (!same || target < _step || target - _step > Modifier.MaxCatchUpSteps && !StepThroughGaps)
        {
            // Live: carry on from the new time without replaying after a forward jump — also inside a group, which starts
            // over (not "same") because the renderer playing it skipped ahead. Going back or switching timelines replays.
            var root = _root ?? this;
            bool skip = LiveMode && (same ? target > _step : root._skippedAhead);
            root._skippedAhead |= skip;
            foreach (var effect in contents) effect.Reset();
            _playing = source;
            _step = (skip ? target : Math.Min(Modifier.StepAt(replayFrom()), target)) - 1;
        }
        while (_step < target)
        {
            double at = ++_step * Modifier.StepSeconds;
            compose(active(at), Context(at, Modifier.StepSeconds, MusicAt?.Invoke(at) ?? music), latest);
        }
        latest.CopyTo(output);
    }

    /// <summary>The design <paramref name="effect"/> is a use of; null if it is none or the show does not have it.</summary>
    private DesignedEffect? DesignOf(Effect effect) =>
        effect is DesignedEffectInstance use ? show.Designs?.Find(d => d?.Id == use.DefinitionId) : null;

    /// <summary>Whether any of the effects, or anything inside the groups they play or the designed effects they use,
    /// remembers earlier frames.</summary>
    private bool Simulates(IEnumerable<Effect> contents)
    {
        HashSet<object> seen = []; // every group and design is looked at once, however often and however deep it is used
        bool Any(IEnumerable<Effect> effects) => effects.Any(e =>
            e is Modifier ||
            e is GroupInstanceEffect copy &&
            show.Groups.Find(g => g.Id == copy.DefinitionId) is { } definition && seen.Add(definition) &&
            Any(definition.Content.Tracks.SelectMany(t => t.Clips).Select(c => c.Content)) ||
            DesignOf(e) is { } design && seen.Add(design) && Any(design.Contents));
        return Any(contents);
    }
}
