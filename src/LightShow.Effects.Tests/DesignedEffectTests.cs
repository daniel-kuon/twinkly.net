using LightShow.Core;

namespace LightShow.Effects.Tests;

public class DesignedEffectTests
{
    private const string Refused = "A designed effect cannot contain group copies or other designed effects; take them out first.";

    /// <summary>Remembers the scope it was rendered with.</summary>
    private sealed class ScopeProbe : Effect
    {
        public static readonly List<ParamScope?> Seen = [];
        public static readonly List<ScopeProbe> Selves = [];
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
        {
            Seen.Add(c.Design?.Scope);
            Selves.Add(this);
        }
    }

    private static DesignParam Speed() => new() { Name = "speed", Default = 0.25f, Min = 0, Max = 1 };
    private static DesignParam Tint() => new() { Name = "tint", Type = DesignParamType.Color, Color = new Rgb(0, 0.5f, 0) };
    private static DesignParam Glow() => new() { Name = "glow", Type = DesignParamType.Palette, Palette = "Ice" };

    /// <summary>Red = speed, green = tint.g.</summary>
    private static DesignedEffect Design(params DesignParam[] parameters) => new()
    {
        Name = "Mine",
        Layers = [new Layer { Content = new ExpressionEffect { Mode = ExpressionMode.Rgb, Channel1 = "speed", Channel2 = "tint.g", Channel3 = "0" } }],
        Params = [.. parameters.Length > 0 ? parameters : [Speed(), Tint()]],
    };

    private static DesignedEffect Of(params Effect[] layers) => new() { Layers = [.. layers.Select(e => new Layer { Content = e })] };

    private static Show ShowOf(params DesignedEffect[] designs) => new() { Designs = [.. designs] };

    private static DesignedEffectInstance Use(DesignedEffect design) => new() { DefinitionId = design.Id };

    private static Timeline Tracks(params Effect[] effects) => Kit.Timeline([.. effects.Select((e, i) => Kit.Track(i, Kit.Clip(e)))]);

    private static Track Masked(int priority, Effect effect, int from, int to)
    {
        var track = Kit.Track(priority, Kit.Clip(effect));
        track.Mask = new ChainRangeMask("a", from, to);
        return track;
    }

    private static Rgb[] Render(Show show, Effect effect, double t) => Render(show, [effect], t);

    private static Rgb[] Render(Show show, Effect[] effects, double t) =>
        new ShowRenderer(show, Kit.Line()).At(Tracks(effects), t, Kit.Line());

    [Fact]
    public void An_instance_draws_the_design_with_its_own_values()
    {
        var design = Design();
        var show = ShowOf(design);
        var plain = new DesignedEffectInstance { DefinitionId = design.Id };
        Assert.Equal(new Rgb(0.25f, 0.5f, 0), Render(show, plain, 0)[0]);
        var own = new DesignedEffectInstance { DefinitionId = design.Id };
        own.Params["speed"] = new ConstantParam(0.75f);
        own.Colors["tint"] = new Rgb(0, 1, 0);
        Assert.Equal(new Rgb(0.75f, 1, 0), Render(show, own, 0)[0]);
    }

    [Fact]
    public void A_missing_design_draws_nothing_and_says_so()
    {
        var g = Kit.Line();
        var renderer = new ShowRenderer(new Show(), g);
        var frame = renderer.At(Tracks(Kit.Solid(Kit.Red), new DesignedEffectInstance { DefinitionId = "gone" }), 0, g);
        Assert.All(frame, px => Assert.Equal(Kit.Red, px));
        Assert.Contains(DesignedEffectInstance.MissingDesign, renderer.Warnings);
    }

    [Fact]
    public void Keyframed_and_formula_values_follow_the_clip_time()
    {
        var design = Design();
        var keyed = Use(design);
        keyed.Params["speed"] = new KeyframeParam([new(0, 0), new(2, 1)]);
        Assert.Equal(0.5f, Render(ShowOf(design), keyed, 1)[0].R, 5);

        var formula = Use(design);
        formula.Params["speed"] = new ExpressionParam("t / 4");
        Assert.Equal(0.5f, Render(ShowOf(design), formula, 2)[0].R, 5);
    }

    [Fact]
    public void Numbers_are_kept_between_min_and_max()
    {
        var design = Design();
        var high = Use(design).With(("speed", 3f));
        var low = Use(design).With(("speed", -1f));
        Assert.Equal(1f, Render(ShowOf(design), high, 0)[0].R);
        Assert.Equal(0f, Render(ShowOf(design), low, 0)[0].R);
    }

    [Fact]
    public void A_number_without_a_range_is_not_clamped()
    {
        var design = Design(new DesignParam { Name = "speed", Min = 0, Max = 0 }, Tint());
        ((ExpressionEffect)design.Layers[0].Content).Channel1 = "speed / 10";
        Assert.Equal(0.5f, Render(ShowOf(design), Use(design).With(("speed", 5f)), 0)[0].R, 5);
    }

    [Fact]
    public void A_palette_parameter_picks_the_palette()
    {
        var design = Of(new HeightGradient { PaletteName = "param:glow" });
        design.Params.Add(Glow());
        var show = ShowOf(design);

        var fire = Use(design);
        fire.Palettes["glow"] = "Fire";
        Kit.AssertClose(Render(show, new HeightGradient { PaletteName = "Fire" }, 0), Render(show, fire, 0), 1e-5f);
        Kit.AssertClose(Render(show, new HeightGradient { PaletteName = "Ice" }, 0), Render(show, Use(design), 0), 1e-5f);
        Assert.NotEqual(Render(show, fire, 0), Render(show, Use(design), 0));
    }

    [Fact]
    public void A_palette_parameter_name_outside_a_design_falls_back_to_the_first_palette()
    {
        var show = new Show();
        Kit.AssertClose(Render(show, new HeightGradient { PaletteName = Palette.BuiltIn[0].Name }, 0),
            Render(show, new HeightGradient { PaletteName = "param:glow" }, 0), 1e-5f);
    }

    [Fact]
    public void Editing_the_design_changes_every_instance()
    {
        var design = Design();
        var g = Kit.Line();
        var renderer = new ShowRenderer(ShowOf(design), g);
        var timeline = Kit.Timeline(
            Masked(0, Use(design), 0, 15),
            Masked(1, Use(design), 16, 30));

        var before = renderer.At(timeline, 0, g);
        Assert.Equal(0.25f, before[0].R);
        Assert.Equal(0.25f, before[30].R);

        ((ExpressionEffect)design.Layers[0].Content).Channel1 = "1 - speed";
        var after = renderer.At(timeline, 0.1, g);
        Assert.Equal(0.75f, after[0].R);
        Assert.Equal(0.75f, after[30].R);
    }

    [Fact]
    public void Instances_keep_their_own_state()
    {
        var wheel = new RainbowAngle();
        wheel.Params["speed"] = new ExpressionParam("speed");
        var design = Of(wheel);
        design.Params.Add(new DesignParam { Name = "speed", Min = 0, Max = 5 });
        var show = ShowOf(design);
        var g = Kit.Line();

        Track A() => Masked(0, Use(design).With(("speed", 0.5f)), 0, 15);
        Track B() => Masked(1, Use(design).With(("speed", 2f)), 16, 30);

        var both = new ShowRenderer(show, g).Play(Kit.Timeline(A(), B()), 3, 30, g);
        var alone = new ShowRenderer(show, g).Play(Kit.Timeline(A()), 3, 30, g);
        Kit.AssertClose(alone[..16], both[..16], 1e-4f);
        Assert.NotEqual(alone[0], new ShowRenderer(show, g).Play(Kit.Timeline(Masked(0, Use(design).With(("speed", 2f)), 0, 15)), 3, 30, g)[0]);
    }

    [Fact]
    public void A_design_with_a_modifier_renders_the_same_at_any_frame_rate()
    {
        var g = Kit.Line();
        Rgb[] At(double fps)
        {
            var design = Of(new Sparkle { Color = Rgb.White }.With(("density", 0.5f)), new Trail());
            return new ShowRenderer(ShowOf(design), g).Play(Tracks(Use(design)), 2, fps, g);
        }

        var slow = At(15);
        Assert.Contains(slow, px => px.R > 0.05f);
        Kit.AssertClose(slow, At(60), 1e-4f);
    }

    [Fact]
    public void A_seek_into_a_design_with_a_modifier_matches_straight_play()
    {
        var g = Kit.Line();
        DesignedEffect Trailing() => Of(new Sparkle { Color = Rgb.White }.With(("density", 0.5f)), new Trail().With(("decay", 0.3f)));

        var played = Trailing();
        var straight = new ShowRenderer(ShowOf(played), g).Play(Tracks(Use(played)), 12, 30, g);

        var sought = Trailing();
        var renderer = new ShowRenderer(ShowOf(sought), g);
        var timeline = Tracks(Use(sought));
        renderer.At(timeline, 0, g);
        Kit.AssertClose(straight, renderer.At(timeline, 12, g), 1f / 255f);
    }

    [Fact]
    public void A_designed_effect_inside_a_design_draws_nothing()
    {
        var design = Of(Kit.Solid(Kit.Red));
        design.Layers.Add(new Layer { Content = Use(design) });
        var g = Kit.Line();
        var renderer = new ShowRenderer(ShowOf(design), g);

        var frame = renderer.At(Tracks(Use(design)), 0, g);
        Assert.All(frame, px => Assert.Equal(Kit.Red, px));
        Assert.Contains(DesignedEffectInstance.NestedDesign, renderer.Warnings);
    }

    [Fact]
    public void An_instance_without_a_renderer_draws_nothing()
    {
        var g = Kit.Line();
        var output = new Rgba[g.Count];
        new DesignedEffectInstance { DefinitionId = "x" }.Render(new EffectContext { Geometry = g }, 0, new Rgb[g.Count], output);
        Assert.All(output, px => Assert.Equal(0f, px.A));
    }

    [Fact]
    public void The_scope_is_one_object_until_a_name_or_type_changes()
    {
        EffectJson.Register<ScopeProbe>("testScopeProbe");
        ScopeProbe.Seen.Clear();
        var design = Of(new ScopeProbe());
        design.Params.AddRange([Speed(), Tint()]);
        var g = Kit.Line();
        var renderer = new ShowRenderer(ShowOf(design), g);
        var timeline = Tracks(Use(design), Use(design).With(("speed", 1f)));

        var scope = design.Scope;
        Assert.Equal(["speed", "tint.r", "tint.g", "tint.b"], scope.Slots);
        renderer.At(timeline, 0, g);
        design.Params[0].Default = 0.5f; // a value, not a name: formulas stay compiled
        design.Params[0].Label = "Speed";
        renderer.At(timeline, 1, g);
        Assert.Equal(4, ScopeProbe.Seen.Count);
        Assert.All(ScopeProbe.Seen, seen => Assert.Same(scope, seen));
        Assert.Same(scope, design.Scope);

        design.Params[0].Name = "pace";
        Assert.NotSame(scope, design.Scope);
        Assert.Equal("pace", design.Scope.Slots[0]);
        var renamed = design.Scope;
        design.Params[0].Type = DesignParamType.Palette;
        Assert.NotSame(renamed, design.Scope);
        Assert.Equal(["tint.r", "tint.g", "tint.b"], design.Scope.Slots);
        var retyped = design.Scope;
        design.Params.RemoveAt(1);
        Assert.NotSame(retyped, design.Scope);
    }

    [Fact]
    public void Designs_and_instances_survive_saving()
    {
        var design = Of(new HeightGradient { PaletteName = "param:glow" }, new Trail());
        design.Name = "Glow worm";
        design.Description = "Crawls.";
        design.Params.AddRange(
        [
            new DesignParam
            {
                Name = "speed", Label = "Speed", Description = "How fast.", Default = 0.3f, Min = -2, Max = 2, Unit = "turns/s", Step = 0.05f,
            },
            new DesignParam { Name = "tint", Type = DesignParamType.Color, Color = new Rgb(0.1f, 0.2f, 0.3f) },
            new DesignParam { Name = "glow", Type = DesignParamType.Palette, Palette = "Fire" },
        ]);
        var use = Use(design);
        use.Params["speed"] = new KeyframeParam([new(0, 0), new(2, 1)]);
        use.Colors["tint"] = new Rgb(0, 1, 0);
        use.Palettes["glow"] = "Ice";
        var show = ShowOf(design);
        show.Timelines.Add(Tracks(use));

        string path = Path.Combine(Path.GetTempPath(), $"designs-{Guid.NewGuid():N}.json");
        try
        {
            ShowStore.Save(show, path);
            Assert.Contains("\"$type\": \"designed\"", File.ReadAllText(path));
            var loaded = ShowStore.Load(path);

            var d = Assert.Single(loaded.Designs);
            Assert.Equal((design.Id, "Glow worm", "Crawls."), (d.Id, d.Name, d.Description));
            Assert.Equal([typeof(HeightGradient), typeof(Trail)], d.Layers.Select(l => l.Content.GetType()));
            Assert.Equal("param:glow", ((HeightGradient)d.Layers[0].Content).PaletteName);
            Assert.Equal(3, d.Params.Count);
            foreach (var (was, now) in design.Params.Zip(d.Params))
            {
                Assert.Equal(
                    (was.Name, was.Label, was.Description, was.Type, was.Default, was.Min, was.Max, was.Unit, was.Step, was.Color, was.Palette),
                    (now.Name, now.Label, now.Description, now.Type, now.Default, now.Min, now.Max, now.Unit, now.Step, now.Color, now.Palette));
            }

            var u = Assert.IsType<DesignedEffectInstance>(loaded.Timelines[0].Tracks[0].Clips[0].Content);
            Assert.Equal(design.Id, u.DefinitionId);
            var keys = Assert.IsType<KeyframeParam>(Assert.Single(u.Params).Value);
            Assert.Equal([new Keyframe(0, 0), new Keyframe(2, 1)], keys.Keys);
            Assert.Equal(new Rgb(0, 1, 0), Assert.Single(u.Colors).Value);
            Assert.Equal(new KeyValuePair<string, string>("glow", "Ice"), Assert.Single(u.Palettes));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Old_shows_load_without_designs()
    {
        string path = Path.Combine(Path.GetTempPath(), $"old-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"Version":1,"Scenes":[],"Timelines":[]}""");
            Assert.Empty(ShowStore.Load(path).Designs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void From_layers_copies_and_refuses_group_copies_and_designs()
    {
        var source = new List<Layer>
        {
            new() { Content = Kit.Solid(Kit.Red, 0.5f) },
            new() { Content = Kit.Solid(Kit.Green), Mask = new ChainRangeMask("a", 0, 9) },
        };
        var design = DesignedEffect.FromLayers("Two tone", source);

        Assert.Equal("Two tone", design.Name);
        Assert.Equal(2, design.Layers.Count);
        Assert.All(design.Layers.Zip(source), pair =>
        {
            Assert.NotSame(pair.First, pair.Second);
            Assert.NotSame(pair.First.Content, pair.Second.Content);
        });
        var g = Kit.Line();
        var expected = new Rgb[g.Count];
        new ShowRenderer(new Show(), g).RenderScene(new Scene { Layers = source }, 0, MusicFrame.Silent, expected);
        Kit.AssertClose(expected, Render(ShowOf(design), Use(design), 0), 1e-6f);
        Assert.Equal(Kit.Green, expected[0]);
        Assert.Equal(new Rgb(0.5f, 0, 0), expected[20]);

        foreach (Effect refused in new Effect[] { new GroupInstanceEffect { DefinitionId = "g" }, Use(design) })
        {
            var e = Assert.Throws<ArgumentException>(() => DesignedEffect.FromLayers("No", [source[0], new Layer { Content = refused }]));
            Assert.Equal(Refused, e.Message);
        }
    }

    [Fact]
    public void An_effect_list_entry_makes_instances()
    {
        var design = Design();
        var info = design.ToInfo();
        Assert.Equal(("design:" + design.Id, "Mine", "My effects", "Your own effect."), (info.TypeName, info.DisplayName, info.Family, info.Description));
        Assert.Equal(design.Id, Assert.IsType<DesignedEffectInstance>(info.Create()).DefinitionId);
        Assert.NotSame(info.Create(), info.Create());
        Assert.Equal(design.Id, DesignedEffect.IdOf(info));
        Assert.Null(DesignedEffect.IdOf(EffectRegistry.All[0]));

        design.Description = "Glows.";
        Assert.Equal("Glows.", design.ToInfo().Description);
        Assert.DoesNotContain(EffectRegistry.All, i => i.Create() is DesignedEffectInstance);
    }

    [Fact]
    public void Renaming_a_parameter_rewrites_formulas_palettes_and_instance_values()
    {
        var formulas = new ExpressionEffect { Base = "speed", Channel1 = "speed + speedy", Channel2 = "tint.r" };
        var gradient = new HeightGradient { PaletteName = "param:glow" };
        gradient.Params["speed"] = new ExpressionParam("speed * 2");
        var design = Of(formulas, gradient);
        design.Params.AddRange([Speed(), Tint(), Glow()]);

        var use = Use(design);
        use.Params["speed"] = new ConstantParam(0.5f);
        use.Colors["tint"] = Kit.Red;
        use.Palettes["glow"] = "Fire";
        var inScene = Use(design).With(("speed", 0.75f));
        var other = Design();
        var stranger = Use(other).With(("speed", 0.1f));
        var show = ShowOf(design, other);
        show.Timelines.Add(Tracks(use, stranger));
        show.Scenes.Add(new Scene { Layers = [new Layer { Content = inScene }] });

        show.RenameDesignParam(design, "speed", "pace");
        show.RenameDesignParam(design, "tint", "shade");
        show.RenameDesignParam(design, "glow", "ember");

        Assert.Equal(["pace", "shade", "ember"], design.Params.Select(p => p.Name));
        Assert.Equal("pace", formulas.Base);
        Assert.Equal("pace + speedy", formulas.Channel1);
        Assert.Equal("shade.r", formulas.Channel2);
        Assert.Equal(new ExpressionParam("pace * 2"), gradient.Params["speed"]);
        Assert.Equal("param:ember", gradient.PaletteName);
        Assert.Equal(new KeyValuePair<string, ParamValue>("pace", new ConstantParam(0.5f)), Assert.Single(use.Params));
        Assert.Equal(new KeyValuePair<string, Rgb>("shade", Kit.Red), Assert.Single(use.Colors));
        Assert.Equal(new KeyValuePair<string, string>("ember", "Fire"), Assert.Single(use.Palettes));
        Assert.Equal("pace", Assert.Single(inScene.Params).Key);
        Assert.Equal("speed", Assert.Single(stranger.Params).Key); // a use of another design
        Assert.Equal("speed", ((ExpressionEffect)other.Layers[0].Content).Channel1);

        string before = ShowStore.ToJson(show);
        var e = Assert.Throws<ArgumentException>(() => show.RenameDesignParam(design, "pace", "sin"));
        Assert.Equal(ParamScope.CheckName("sin", []), e.Message);
        Assert.Throws<ArgumentException>(() => show.RenameDesignParam(design, "pace", "Shade")); // another parameter's name
        Assert.Throws<ArgumentException>(() => show.RenameDesignParam(design, "nothing", "fine"));
        Assert.Equal(before, ShowStore.ToJson(show));
    }

    [Fact]
    public void Renaming_a_parameter_carries_what_groups_expose_of_it_along()
    {
        var design = Design(Speed());
        var show = ShowOf(design, Design(Speed()));
        var use = Kit.Clip(Use(design));
        var stranger = Kit.Clip(Use(show.Designs[1]));
        var exposed = new List<ExposedParam>
        {
            new("Pace", use.Id, "speed"), new("Other", use.Id, "other"), new("Theirs", stranger.Id, "speed"),
        };
        show.Groups.Add(new GroupDefinition { Content = Kit.Timeline(Kit.Track(0, use, stranger)), Exposed = exposed });

        show.RenameDesignParam(design, "speed", "pace");

        Assert.Same(exposed, show.Groups[0].Exposed);
        Assert.Equal(
            [new("Pace", use.Id, "pace"), new("Other", use.Id, "other"), new("Theirs", stranger.Id, "speed")], exposed);
    }

    [Fact]
    public void Renaming_a_parameter_to_another_case_of_its_own_name_works()
    {
        var design = Design();
        var show = ShowOf(design);
        var use = Use(design).With(("speed", 0.75f));
        show.Timelines.Add(Tracks(use));

        show.RenameDesignParam(design, "speed", "Speed");

        Assert.Equal("Speed", design.Params[0].Name);
        Assert.Equal("Speed", ((ExpressionEffect)design.Layers[0].Content).Channel1);
        Assert.Equal("Speed", Assert.Single(use.Params).Key);
        Assert.Equal(0.75f, Render(show, use, 0)[0].R);
    }

    [Fact]
    public void Removing_or_retyping_a_parameter_never_breaks_rendering()
    {
        var removed = Design();
        removed.Params.Clear();
        Assert.Equal(Rgb.Black, Render(ShowOf(removed), Use(removed).With(("speed", 1f)), 0)[0]);

        var retyped = Design();
        retyped.Params[0].Type = DesignParamType.Color;
        var px = Render(ShowOf(retyped), Use(retyped).With(("speed", 1f)), 0)[0];
        Assert.Equal(new Rgb(0, 0.5f, 0), px);

        // while it plays: the copy compiled against the old parameters must not read past the new values
        var live = Design();
        var g = Kit.Line();
        var renderer = new ShowRenderer(ShowOf(live), g);
        var timeline = Tracks(Use(live));
        Assert.Equal(new Rgb(0.25f, 0.5f, 0), renderer.At(timeline, 0, g)[0]);
        live.Params.RemoveAt(1);
        Assert.Equal(new Rgb(0.25f, 0, 0), renderer.At(timeline, 0.1, g)[0]);
        live.Params.Clear();
        Assert.Equal(Rgb.Black, renderer.At(timeline, 0.2, g)[0]);
    }

    [Fact]
    public void All_effects_lists_scenes_timelines_groups_and_designs()
    {
        Effect inScene = Kit.Solid(Kit.Red), inTimeline = Kit.Solid(Kit.Red), inGroup = Kit.Solid(Kit.Red), inDesign = Kit.Solid(Kit.Red);
        var show = ShowOf(Of(inDesign));
        show.Scenes.Add(new Scene { Layers = [new Layer { Content = inScene }] });
        show.Timelines.Add(Tracks(inTimeline));
        show.Groups.Add(new GroupDefinition { Content = Tracks(inGroup) });

        Assert.Equal([inScene, inTimeline, inGroup, inDesign], show.AllEffects());
    }

    [Fact]
    public void Unique_design_names()
    {
        var show = ShowOf(new DesignedEffect { Name = "Glow" });
        Assert.Equal("Fresh", show.UniqueDesignName("Fresh"));
        Assert.Equal("glow (2)", show.UniqueDesignName("glow"));
        show.Designs.Add(new DesignedEffect { Name = "glow (2)" });
        Assert.Equal("glow (3)", show.UniqueDesignName("glow"));
    }

    private const string Hostile = """
        {"Version":1,"Palettes":[null,{"Name":null,"Stops":null}],
         "Groups":[null,{"Id":"g","Content":null,"Exposed":null},{"Id":"h","Content":{"Tracks":[null,{"Clips":[null,{"Content":null}]}]}}],
         "Designs":[null,
           {"Id":"a","Name":null,"Description":null,"Layers":null,"Params":null},
           {"Id":"b","Layers":[null,{"Content":null},{"Content":{"$type":"solid","Color":{"R":1,"G":0,"B":0}}}],
            "Params":[null,{"Name":null,"Label":null,"Description":null,"Unit":null,"Palette":null,"Type":"Palette"},{"Name":"speed"}]}],
         "Scenes":[null,{"Layers":null},{"Layers":[null,{"Content":null}]}],
         "Timelines":[null,{"Tracks":null},{"Tracks":[null,{"Clips":null},{"Clips":[null,{"Content":null,"Duration":10},
           {"Duration":100,"Content":{"$type":"designed","DefinitionId":"b","Params":{"speed":null},"Palettes":{"x":null}}},
           {"Duration":100,"Content":{"$type":"designed","DefinitionId":"a"}},
           {"Duration":100,"Content":{"$type":"group","DefinitionId":"g"}},
           {"Duration":100,"Content":{"$type":"group","DefinitionId":"h"}}]}]}]}
        """;

    private static Show Load(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), $"hostile-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            return ShowStore.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_show_full_of_nulls_loads_cleaned_and_renders()
    {
        var show = Load(Hostile);

        Assert.Empty(show.Palettes);
        Assert.Equal(["g", "h"], show.Groups.Select(g => g.Id));
        Assert.Equal(["a", "b"], show.Designs.Select(d => d.Id));
        Assert.Equal(("", ""), (show.Designs[0].Name, show.Designs[0].Description));
        Assert.Empty(show.Designs[0].Layers);
        Assert.Empty(show.Designs[0].Params);
        Assert.IsType<Solid>(Assert.Single(show.Designs[1].Layers).Content);
        Assert.Equal(["", "speed"], show.Designs[1].Params.Select(p => p.Name));
        Assert.Equal(("", "", "", "Rainbow"), (show.Designs[1].Params[0].Label, show.Designs[1].Params[0].Description, show.Designs[1].Params[0].Unit, show.Designs[1].Params[0].Palette));
        Assert.Equal(2, show.Scenes.Count);
        Assert.All(show.Scenes, s => Assert.Empty(s.Layers));
        Assert.Equal(2, show.Timelines.Count);
        Assert.Equal(5, show.AllEffects().Count());
        Assert.All(show.AllEffects(), e => Assert.DoesNotContain(e.Params, p => p.Value == null));

        var g = Kit.Line();
        var renderer = new ShowRenderer(show, g);
        Assert.All(renderer.At(show.Timelines[1], 1, g), px => Assert.Equal(Kit.Red, px));
        var scene = new Rgb[g.Count];
        renderer.RenderScene(show.Scenes[1], 0, MusicFrame.Silent, scene);
        _ = show.Designs.Select(d => (d.Scope, d.ToInfo())).ToList();
        show.RenameDesignParam(show.Designs[1], "speed", "pace");
        Assert.Equal("My effect", show.UniqueDesignName("My effect"));
    }

    [Fact]
    public void A_show_built_in_memory_with_nulls_renders()
    {
        var broken = new DesignedEffect
        {
            Layers = [null!, new Layer { Content = null! }, new Layer { Content = Kit.Solid(Kit.Red) }],
            Params = [null!, new DesignParam { Name = null! }, Speed()],
        };
        var empty = new DesignedEffect { Layers = null!, Params = null! };
        var show = new Show { Designs = [null!, broken, empty] };
        var g = Kit.Line();
        var renderer = new ShowRenderer(show, g);

        Assert.Equal(["speed"], broken.Scope.Slots);
        Assert.Empty(empty.Scope.Slots);
        Assert.All(renderer.At(Tracks(Use(empty), Use(broken)), 0, g), px => Assert.Equal(Kit.Red, px));
        Assert.Single(show.AllEffects());
        show.RenameDesignParam(broken, "speed", "pace");
        Assert.Equal("pace", broken.Params[2].Name);

        var none = new ShowRenderer(new Show { Designs = null! }, g);
        none.At(Tracks(Use(broken)), 0, g);
        Assert.Contains(DesignedEffectInstance.MissingDesign, none.Warnings);
    }

    [Fact]
    public void A_design_has_at_most_64_parameters()
    {
        string many = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"Name":"p{{i}}","Default":{{i}}}"""));
        var show = Load($$"""{"Designs":[{"Id":"a","Layers":[],"Params":[{{many}}]}]}""");
        Assert.Equal(DesignedEffect.MaxParams, show.Designs[0].Params.Count);
        Assert.Equal(64, DesignedEffect.MaxParams);
        Assert.Equal("p63", show.Designs[0].Params[^1].Name);

        var design = Design([.. Enumerable.Range(0, 100).Select(i => new DesignParam { Name = "p" + i, Default = 0.5f })]);
        var formulas = (ExpressionEffect)design.Layers[0].Content;
        (formulas.Channel1, formulas.Channel2) = ("p63", "p64");
        Assert.Equal(64, design.Scope.Slots.Count);
        Assert.Equal(new Rgb(0.5f, 0, 0), Render(ShowOf(design), Use(design), 0)[0]);
    }

    [Fact]
    public void Editing_a_parameter_keeps_the_private_copy()
    {
        EffectJson.Register<ScopeProbe>("testScopeProbe");
        var design = Of(new ScopeProbe(), new Sparkle { Color = Rgb.White }.With(("density", 0.5f)), new Trail());
        design.Params.Add(Speed());
        var g = Kit.Line();
        var renderer = new ShowRenderer(ShowOf(design), g);
        var timeline = Tracks(Use(design));
        ScopeProbe.Selves.Clear();

        renderer.At(timeline, 0, g);
        (design.Params[0].Label, design.Params[0].Description, design.Params[0].Default, design.Params[0].Max) = ("Speed", "How fast.", 0.5f, 3);
        (design.Name, design.Description) = ("Renamed", "New words.");
        renderer.At(timeline, 0.1, g);
        Assert.Single(ScopeProbe.Selves.Distinct());

        design.Layers[1].Opacity = 0.5f;
        renderer.At(timeline, 0.2, g);
        Assert.Equal(2, ScopeProbe.Selves.Distinct().Count());
    }

    [Fact]
    public void A_renderer_can_look_for_edits_of_a_design_only_every_few_frames()
    {
        EffectJson.Register<ScopeProbe>("testScopeProbe");
        var design = Of(new ScopeProbe());
        var g = Kit.Line();
        var renderer = new ShowRenderer(ShowOf(design), g) { DesignCheckEvery = 4 };
        var timeline = Tracks(Use(design));
        ScopeProbe.Selves.Clear();

        renderer.At(timeline, 0, g); // the first frame always builds the copy
        design.Layers[0].Opacity = 0.5f;
        int frames = 0;
        do renderer.At(timeline, ++frames * 0.1, g);
        while (ScopeProbe.Selves.Distinct().Count() == 1 && frames < 10);
        Assert.InRange(frames, 2, 4); // not at once, but within four frames
    }
}
