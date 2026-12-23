namespace LightShow.Effects;

/// <param name="TypeName">The "$type" value in saved shows; never change it.</param>
/// <param name="Family">Picker group: Math, Random, Shape, Classic, Music, Expression or Modifier.</param>
/// <param name="Description">One line saying what it looks like, for the effect list.</param>
/// <param name="Create">A new instance with its default parameters (see <see cref="Effect.Params"/>).</param>
public sealed record EffectInfo(string TypeName, string DisplayName, string Family, string Description, Func<Effect> Create);

/// <summary>Every built-in effect. The first use of this class also registers them all with <see cref="EffectJson"/>;
/// call <see cref="EnsureRegistered"/> before loading a show if nothing has touched <see cref="All"/> yet.</summary>
public static class EffectRegistry
{
    private static readonly List<EffectInfo> Infos = [];

    static EffectRegistry()
    {
        Add<PlaneSweep>("planeSweep", "Plane Sweep", "Math", "A soft band of light sweeping through along one axis, again and again.");
        Add<Spiral>("spiral", "Spiral", "Math", "Bands winding around the tree like a garland, rotating.");
        Add<RainbowAngle>("rainbowAngle", "Rainbow Wheel", "Math", "The full color wheel around the vertical axis, turning.");
        Add<SpherePulse>("spherePulse", "Sphere Pulse", "Math", "Shells of light growing out of a center and fading as they expand.");
        Add<Ripples>("ripples", "Ripples", "Math", "Continuous waves running outward from a center point.");
        Add<Noise3D>("noise3D", "Aurora / Plasma", "Math", "Slowly drifting clouds of palette color: aurora, plasma or embers.");
        Add<Fire>("fire", "Fire", "Math", "Flames licking upward: hot at the bottom, flickering tongues above.");
        Add<Lighthouse>("lighthouse", "Lighthouse", "Math", "Beams of light circling the vertical axis.");
        Add<HeightGradient>("heightGradient", "Height Gradient", "Math", "The palette laid out from bottom to top, optionally scrolling.");

        Add<Sparkle>("sparkle", "Sparkle", "Random", "Short glints on random LEDs.");
        Add<RandomFill>("randomFill", "Random Fill", "Random", "LEDs come on one by one in random order, hold, then go out again.");
        Add<Confetti>("confetti", "Confetti", "Random", "Random LEDs pop up in palette colors and fade out slowly.");
        Add<Meteors>("meteors", "Meteors", "Random", "Bright heads with fading tails streaking down from the top.");
        Add<Fireworks>("fireworks", "Fireworks", "Random", "Bursts at random spots: a flash that expands into a glittering shell.");

        Add<SphereEffect>("sphere", "Sphere", "Shape", "A ball (or shell) of one color at a place and size you choose; keyframe it to move.");
        Add<Balls>("balls", "Balls", "Shape", "Balls of light you place, size and color; each can move, grow and have a hole.");

        Add<Solid>("solid", "Solid Color", "Classic", "One color everywhere.");
        Add<Chase>("chase", "Chase", "Classic", "Comets running along the wiring, one palette color after the other.");
        Add<Snowfall>("snowfall", "Snowfall", "Classic", "Soft flakes drifting down slowly.");
        Add<Rain>("rain", "Rain", "Classic", "Fast streaks falling.");
        Add<Twinkle>("twinkle", "Twinkle", "Classic", "Every LED breathes at its own pace, like candle-lit fairy lights.");
        Add<Strobe>("strobe", "Strobe", "Classic", "Everything flashes on and off.");

        Add<BeatPulse>("beatPulse", "Beat Pulse", "Music", "A dim glow that flares on every beat of the music.");
        Add<SpectrumByHeight>("spectrumByHeight", "Spectrum by Height", "Music", "Bass lights the bottom, mids the middle, treble the top.");
        Add<VuFill>("vuFill", "VU Fill", "Music", "A level meter: lit from the bottom up to the current loudness.");
        Add<BeatBurst>("beatBurst", "Beat Burst", "Music", "Every beat throws a shell of light out from a center.");

        Add<ExpressionEffect>("expression", "Expression", "Expression", "Your own formulas for color per LED, from position, time and music.");

        Add<Trail>("trail", "Trail", "Modifier", "Modifier: leaves a fading afterglow behind everything below it.");
        Add<Fall>("fall", "Gravity", "Modifier", "Modifier: everything lit below it falls down as one piece and bounces.");
        Add<Gravity>("gravity", "Drip", "Modifier", "Modifier: lit LEDs below it drip sparks that fall and bounce.");
        Add<Drift>("drift", "Drift", "Modifier", "Modifier: lit LEDs below it shed particles that float away.");
        Add<Spread>("spread", "Spread", "Modifier", "Modifier: softens what is below by mixing each LED with its neighbors.");

        EffectJson.Register<GroupInstanceEffect>("group"); // placed by grouping clips, not picked from the list
        EffectJson.Register<DesignedEffectInstance>("designed"); // listed per show, see DesignedEffect.ToInfo
    }

    public static IReadOnlyList<EffectInfo> All => Infos;

    /// <summary>Does nothing itself: calling it runs the static constructor, which registers the effects for JSON.</summary>
    public static void EnsureRegistered() { }

    private static void Add<T>(string typeName, string displayName, string family, string description) where T : Effect, new()
    {
        EffectJson.Register<T>(typeName);
        Infos.Add(new EffectInfo(typeName, displayName, family, description, () => new T()));
    }
}
