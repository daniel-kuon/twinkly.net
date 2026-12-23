using LightShow.Core;

namespace LightShow.Effects.Tests;

public class DesignScopeTests
{
    private static readonly ParamScope scope = new(
    [
        new() { Name = "speed" },
        new() { Name = "tint", Type = DesignParamType.Color },
        new() { Name = "glow", Type = DesignParamType.Palette },
    ]);

    private static DesignValues Values(params float[] slots) => new(scope, slots, new Dictionary<string, string>());

    [Fact]
    public void Number_and_color_parameters_compile_to_slots()
    {
        Assert.Equal(["speed", "tint.r", "tint.g", "tint.b"], scope.Slots);
        Assert.Equal(["glow"], scope.PaletteNames);
        Assert.Equal(2, scope.SlotOf("tint.g"));
        Assert.Equal(-1, scope.SlotOf("tint"));
        Assert.Equal(-1, scope.SlotOf("Speed"));
        Assert.Equal(1.25f, ExpressionCompiler.Compile("speed * 2 + tint.g", scope)(new ExprVars { Slots = [0.5f, 0f, 0.25f, 0f] }), 6);
    }

    [Fact]
    public void Unknown_names_are_errors_with_their_position()
    {
        Assert.Equal("Unknown variable 'speed' at position 0.", ExpressionCompiler.Check("speed", null)!.Message);
        Assert.Equal("Unknown variable 'tint.x' at position 4.", ExpressionCompiler.Check("1 + tint.x", scope)!.Message);
        Assert.Equal(4, ExpressionCompiler.Check("1 + tint.x", scope)!.Position);
        Assert.Equal("Unknown variable 'glow' at position 0.", ExpressionCompiler.Check("glow", scope)!.Message); // palettes are no formula names
        Assert.Equal(4, ExpressionCompiler.Check("1 + * 2", null)!.Position);
        Assert.Null(ExpressionCompiler.Check("sin(t) * speed", scope));
    }

    [Fact]
    public void A_name_that_differs_only_in_case_gets_a_hint()
    {
        Assert.Equal("Unknown variable 'Speed' (names are case-sensitive: did you mean 'speed'?) at position 4.", ExpressionCompiler.Check("1 + Speed", scope)!.Message);
        Assert.Equal("Unknown variable 'Tint.R' (names are case-sensitive: did you mean 'tint.r'?) at position 0.", ExpressionCompiler.Check("Tint.R", scope)!.Message);
        Assert.Equal("Unknown variable 'T' (names are case-sensitive: did you mean 't'?) at position 0.", ExpressionCompiler.Check("T", null)!.Message);
        Assert.Equal("Unknown variable 'PI' (names are case-sensitive: did you mean 'pi'?) at position 0.", ExpressionCompiler.Check("PI", null)!.Message);
        Assert.Equal(0, ExpressionCompiler.Check("Speed", scope)!.Position);
    }

    [Fact]
    public void Check_reports_missing_and_over_long_input_at_position_0()
    {
        Assert.Equal(0, ExpressionCompiler.Check(null, scope)!.Position);
        Assert.Equal("Expression is missing.", ExpressionCompiler.Check(null, scope)!.Message);
        var tooLong = ExpressionCompiler.Check(new string('1', ExpressionCompiler.MaxLength + 1), null)!;
        Assert.Equal(0, tooLong.Position);
        Assert.Equal($"Expression is longer than {ExpressionCompiler.MaxLength} characters.", tooLong.Message);
    }

    [Fact]
    public void Built_in_names_win_over_parameters_and_slots_are_not_callable()
    {
        var shadow = new ParamScope([new() { Name = "t" }]);
        Assert.Equal(3f, ExpressionCompiler.Compile("t", shadow)(new ExprVars { t = 3f, Slots = [9f] }));
        Assert.Equal("Unknown function 'Slot' at position 0.", ExpressionCompiler.Check("Slot(1, 2)", scope)!.Message);
        Assert.Equal("Unknown variable 'Slots' at position 0.", ExpressionCompiler.Check("Slots", scope)!.Message);
    }

    [Fact]
    public void Missing_slot_values_read_as_zero()
    {
        Assert.Equal(1f, ExpressionCompiler.Compile("speed + 1", scope)(default));
        Assert.Equal(0f, ExpressionCompiler.Compile("tint.b", scope)(new ExprVars { Slots = [1f] }));
    }

    [Theory]
    [InlineData("speed", null)]
    [InlineData("", "Give the parameter a name.")]
    [InlineData("  ", "Give the parameter a name.")]
    [InlineData("2fast", "Use letters and digits only, starting with a letter (at most 24).")]
    [InlineData("my speed", "Use letters and digits only, starting with a letter (at most 24).")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaa", "Use letters and digits only, starting with a letter (at most 24).")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaa", null)]
    [InlineData("sin", "'sin' is a built-in name of formulas; pick another.")]
    [InlineData("PI", "'PI' is a built-in name of formulas; pick another.")]
    [InlineData("beat", "'beat' is a built-in name of formulas; pick another.")]
    [InlineData("Glow", "Another parameter is already called 'Glow'.")]
    public void Parameter_names_are_checked(string name, string? error) => Assert.Equal(error, ParamScope.CheckName(name, ["glow"]));

    [Fact]
    public void Expression_effect_reads_parameters_from_the_context()
    {
        var e = new ExpressionEffect { Mode = ExpressionMode.Rgb, Channel1 = "speed", Channel2 = "tint.g", Channel3 = "0", Base = "speed" };
        Assert.Equal("Unknown variable 'speed' at position 0.", e.Errors[0]);
        Assert.Equal("Unknown variable 'speed' at position 0.", e.BaseError);

        var g = Kit.Line();
        var output = new Rgba[g.Count];
        e.Render(new EffectContext { Geometry = g, Design = Values(0.5f, 0, 0.25f, 0) }, 0, new Rgb[g.Count], output);
        Assert.Equal(new Rgba(0.5f, 0.25f, 0f, 1f), output[0]);
        Assert.Null(e.Errors[0]);
        Assert.Null(e.BaseError);

        e.Channel2 = "speed"; // set while the scope is in use: compiled against it
        Assert.Null(e.Errors[1]);

        e.UseScope(null);
        Assert.Equal("Unknown variable 'speed' at position 0.", e.Errors[0]);
        Assert.Equal("Unknown variable 'speed' at position 0.", e.BaseError);
    }

    [Fact]
    public void Formula_params_read_parameters_from_the_context()
    {
        var p = new ExpressionParam("speed * 4");
        var g = Kit.Line();
        Assert.Equal(2f, p.Eval(new EffectContext { Geometry = g, Design = Values(0.5f, 0, 0.25f, 0) }, 0));
        Assert.Null(p.ErrorIn(scope));
        Assert.Equal("Unknown variable 'speed' at position 0.", p.Error);
        Assert.Equal(0f, p.Eval(new EffectContext { Geometry = g }, 0));
    }

    [Fact]
    public void A_formula_speed_inside_a_design_integrates_the_design_values()
    {
        var g = Kit.Line();
        Rgba[] Render(ParamValue speed, DesignValues? design)
        {
            var e = new RainbowAngle();
            e.Params["speed"] = speed;
            var output = new Rgba[g.Count];
            e.Render(new EffectContext { Geometry = g, Time = 1.5, Design = design }, 1.5, new Rgb[g.Count], output);
            return output;
        }

        var formula = Render(new ExpressionParam("speed"), Values(2f, 0, 0, 0));
        var constant = Render(new ConstantParam(2), null);
        for (int i = 0; i < g.Count; i++)
        {
            Assert.Equal(constant[i].R, formula[i].R, 1e-4f);
            Assert.Equal(constant[i].G, formula[i].G, 1e-4f);
            Assert.Equal(constant[i].B, formula[i].B, 1e-4f);
        }
    }
}
