namespace LightShow.Effects;

/// <param name="TypeName">The "$type" value in saved shows; never change it.</param>
/// <param name="Family">Picker group: Math, Random, Shape, Classic, Music, Expression or Modifier.</param>
/// <param name="Create">A new instance with its default parameters (see <see cref="Effect.Params"/>).</param>
public sealed record EffectInfo(string TypeName, string DisplayName, string Family, Func<Effect> Create);

/// <summary>Every built-in effect. The first use of this class also registers them all with <see cref="EffectJson"/>;
/// call <see cref="EnsureRegistered"/> before loading a show if nothing has touched <see cref="All"/> yet.</summary>
public static class EffectRegistry
{
    private static readonly List<EffectInfo> Infos = [];

    static EffectRegistry()
    {
        Add<PlaneSweep>("planeSweep", "Plane Sweep", "Math");
        Add<Spiral>("spiral", "Spiral", "Math");
        Add<RainbowAngle>("rainbowAngle", "Rainbow Wheel", "Math");
        Add<SpherePulse>("spherePulse", "Sphere Pulse", "Math");
        Add<Ripples>("ripples", "Ripples", "Math");
        Add<Noise3D>("noise3D", "Aurora / Plasma", "Math");
        Add<Fire>("fire", "Fire", "Math");
        Add<Lighthouse>("lighthouse", "Lighthouse", "Math");
        Add<HeightGradient>("heightGradient", "Height Gradient", "Math");

        Add<Sparkle>("sparkle", "Sparkle", "Random");
        Add<RandomFill>("randomFill", "Random Fill", "Random");
        Add<Confetti>("confetti", "Confetti", "Random");
        Add<Meteors>("meteors", "Meteors", "Random");
        Add<Fireworks>("fireworks", "Fireworks", "Random");

        Add<SphereEffect>("sphere", "Sphere", "Shape");

        Add<Solid>("solid", "Solid Color", "Classic");
        Add<Chase>("chase", "Chase", "Classic");
        Add<Snowfall>("snowfall", "Snowfall", "Classic");
        Add<Rain>("rain", "Rain", "Classic");
        Add<Twinkle>("twinkle", "Twinkle", "Classic");
        Add<Strobe>("strobe", "Strobe", "Classic");

        Add<BeatPulse>("beatPulse", "Beat Pulse", "Music");
        Add<SpectrumByHeight>("spectrumByHeight", "Spectrum by Height", "Music");
        Add<VuFill>("vuFill", "VU Fill", "Music");
        Add<BeatBurst>("beatBurst", "Beat Burst", "Music");

        Add<ExpressionEffect>("expression", "Expression", "Expression");

        Add<Trail>("trail", "Trail", "Modifier");
        Add<Gravity>("gravity", "Gravity", "Modifier");
        Add<Drift>("drift", "Drift", "Modifier");
        Add<Spread>("spread", "Spread", "Modifier");

        EffectJson.Register<GroupInstanceEffect>("group"); // placed by grouping clips, not picked from the list
    }

    public static IReadOnlyList<EffectInfo> All => Infos;

    /// <summary>Does nothing itself: calling it runs the static constructor, which registers the effects for JSON.</summary>
    public static void EnsureRegistered() { }

    private static void Add<T>(string typeName, string displayName, string family) where T : Effect, new()
    {
        EffectJson.Register<T>(typeName);
        Infos.Add(new EffectInfo(typeName, displayName, family, () => new T()));
    }
}
