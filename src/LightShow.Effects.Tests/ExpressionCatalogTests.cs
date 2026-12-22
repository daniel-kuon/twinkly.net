namespace LightShow.Effects.Tests;

public class ExpressionCatalogTests
{
    private static readonly ExpressionCatalog c = ExpressionCatalog.For(true,
    [
        new() { Name = "speed", Description = "How fast" },
        new() { Name = "tint", Type = DesignParamType.Color },
    ]);

    private static ExpressionName Named(string name) => c.Names.Single(n => n.Name == name);

    [Fact]
    public void Every_function_in_the_catalogue_compiles_with_its_arguments()
    {
        var functions = ExpressionCatalog.PerLed.Names.Where(n => n.Kind == ExpressionNameKind.Function).ToList();
        Assert.Equal(17, functions.Count);
        foreach (var f in functions)
        {
            int arity = f.Signature.Count(ch => ch == ',') + 1;
            Assert.Null(ExpressionCompiler.Check($"{f.Name}({string.Join(",", Enumerable.Repeat("1", arity))})", null));
            Assert.Equal(f.Name + "(", f.Insert);
            Assert.StartsWith(f.Name + "(", f.Signature);
        }
    }

    [Fact]
    public void Every_name_of_the_language_is_listed()
    {
        var listed = ExpressionCatalog.PerLed.Names.Select(n => n.Name).ToHashSet();
        Assert.Superset(ExpressionCompiler.ReservedNames.ToHashSet(), listed); // every built-in name is listed
        Assert.Subset(ExpressionCompiler.ReservedNames.ToHashSet(), listed);   // and nothing the compiler does not know
        Assert.Equal(listed.Count, ExpressionCatalog.PerLed.Names.Count);      // once each
        Assert.Equal(["t"], ExpressionCatalog.Formula.Names.Where(n => n.Kind == ExpressionNameKind.Variable).Select(n => n.Name));
    }

    [Fact]
    public void Every_name_that_is_no_function_compiles_as_it_is_inserted()
    {
        foreach (var n in c.Names.Where(n => n.Kind != ExpressionNameKind.Function))
        {
            Assert.Equal(n.Name, n.Insert);
            Assert.Equal(n.Name, n.Signature);
            Assert.Null(ExpressionCompiler.Check(n.Insert, c.Scope));
        }
    }

    [Fact]
    public void Names_come_by_kind_in_catalogue_order_with_their_descriptions()
    {
        var names = ExpressionCatalog.PerLed.Names;
        Assert.Equal(
            ["x", "y", "z", "r", "a", "h", "i", "b", "t", "bass", "mid", "treble", "level", "beat",
                "sin", "cos", "tan", "abs", "min", "max", "pow", "sqrt", "floor", "frac", "clamp", "mix", "noise", "step",
                "smoothstep", "atan2", "hypot", "pi"],
            names.Select(n => n.Name));
        Assert.Equal(["t", "bass", "mid", "treble", "level", "beat"],
            ExpressionCatalog.Formula.Names.TakeWhile(n => n.Kind != ExpressionNameKind.Function).Select(n => n.Name));
        Assert.Equal(names.Where(n => n.Kind is ExpressionNameKind.Function or ExpressionNameKind.Constant),
            ExpressionCatalog.Formula.Names.Where(n => n.Kind is ExpressionNameKind.Function or ExpressionNameKind.Constant));

        string Text(string name) => names.Single(n => n.Name == name).Description;
        Assert.Equal("Angle around the vertical axis, −π..π", Text("a"));
        Assert.Equal("Value of the base formula for this LED; 0 without one", Text("b"));
        Assert.Equal("Mid loudness now, 0..1", Text("mid"));
        Assert.Equal("1 on a beat, fading to 0 before the next", Text("beat"));
        Assert.Equal("π = 3.14159…", Text("pi"));
        Assert.Equal("0 below e0, 1 above e1, smooth between", Text("smoothstep"));
        Assert.Equal(["clamp(x, lo, hi)", "mix(a, b, t)", "noise(x, y, z)", "step(edge, x)", "smoothstep(e0, e1, x)", "atan2(y, x)", "hypot(x, y)"],
            names.Where(n => n.Signature.Contains(',')).Select(n => n.Signature).Skip(3));
        Assert.Equal(ExpressionNameKind.Music, names.Single(n => n.Name == "level").Kind);
        Assert.Equal(ExpressionNameKind.Constant, names.Single(n => n.Name == "pi").Kind);
    }

    [Fact]
    public void Completion_lists_parameters_first_then_by_kind()
    {
        Assert.Equal(["speed", "sin", "sqrt", "step", "smoothstep"], c.Complete("s").Select(n => n.Name));
        Assert.Equal(["speed", "sin", "sqrt", "step", "smoothstep"], c.Complete("S").Select(n => n.Name));
        Assert.Equal(["tint.r", "tint.g", "tint.b"], c.Complete("tint.").Select(n => n.Name));
        Assert.Equal("How fast", c.Names[0].Description);
        Assert.Equal(c.Names, c.Complete(""));
        Assert.Empty(c.Complete("nothing"));
    }

    [Fact]
    public void Parameters_are_described_by_their_description_or_label()
    {
        var cat = ExpressionCatalog.For(false,
        [
            new() { Name = "speed", Label = "Speed" },
            new() { Name = "tint", Label = "Tint", Type = DesignParamType.Color },
            new() { Name = "glow", Type = DesignParamType.Palette },
            new() { Name = "speed", Description = "Second of the name" },
            new() { Name = "sin" },
            new() { Name = "" },
            new() { Name = "my speed" },
            null!,
        ]);
        var parameters = cat.Names.Where(n => n.Kind == ExpressionNameKind.Parameter).ToList();
        Assert.Equal(["speed", "tint.r", "tint.g", "tint.b"], parameters.Select(n => n.Name)); // no palette, nothing twice, no built-in, nothing a formula cannot spell
        Assert.Equal(["Speed", "Red of Tint, 0..1", "Green of Tint, 0..1", "Blue of Tint, 0..1"], parameters.Select(n => n.Description));
        Assert.Equal(ExpressionNameKind.Function, cat.Names.Single(n => n.Name == "sin").Kind);
        Assert.Equal("t", cat.Names[4].Name);
        Assert.Null(ExpressionCatalog.For(true, null).Scope);
        Assert.Equal(ExpressionCatalog.PerLed.Names, ExpressionCatalog.For(true, null).Names);
        Assert.Null(ExpressionCompiler.Check("speed + tint.g", cat.Scope));
    }

    [Fact]
    public void Accepting_replaces_the_word_at_the_caret()
    {
        var (sin, speed, tintG) = (Named("sin"), Named("speed"), Named("tint.g"));
        Assert.Equal((4, "si"), ExpressionCatalog.WordAt("1 + si", 6));
        Assert.Equal(("1 + sin(", 8), ExpressionCatalog.Accept("1 + si", 6, sin));
        Assert.Equal(("a + speed * 2", 9), ExpressionCatalog.Accept("a + sp * 2", 6, speed));
        Assert.Equal(("tint.g", 6), ExpressionCatalog.Accept("tint.", 5, tintG));
    }

    [Fact]
    public void A_word_starts_with_a_letter_and_ends_at_the_caret()
    {
        Assert.Equal((0, "tint."), ExpressionCatalog.WordAt("tint.", 5));
        Assert.Equal((0, "sp"), ExpressionCatalog.WordAt("speed", 2));
        Assert.Equal((3, ""), ExpressionCatalog.WordAt("2.5", 3));   // a number is no word
        Assert.Equal((2, ""), ExpressionCatalog.WordAt("1 + ", 2));
        Assert.Equal((0, ""), ExpressionCatalog.WordAt("", 0));
        Assert.Equal((0, "ab"), ExpressionCatalog.WordAt("ab", 99)); // a caret outside the text is taken to its end
        Assert.Equal((0, ""), ExpressionCatalog.WordAt("ab", -5));
    }

    [Fact]
    public void Accepting_takes_the_rest_of_the_word_along_and_keeps_an_opening_bracket()
    {
        var (sin, speed) = (Named("sin"), Named("speed"));
        Assert.Equal(("speed + 1", 5), ExpressionCatalog.Accept("spxyz + 1", 2, speed));   // the letters right of the caret go too
        Assert.Equal(("1 + speed", 9), ExpressionCatalog.Accept("1 + ", 4, speed));        // nothing typed yet (Ctrl+Space)
        Assert.Equal(("sin(t)", 4), ExpressionCatalog.Accept("si(t)", 2, sin));            // no second bracket
        Assert.Equal(("speed", 5), ExpressionCatalog.Accept("", 7, speed));
        var tintR = Named("tint.r");
        Assert.Equal(("tint.r + 1", 6), ExpressionCatalog.Accept("tint.g + 1", 2, tintR));   // the caret inside a dotted name: all of it
        Assert.Equal(("tint.r + 1", 6), ExpressionCatalog.Accept("tint.g + 1", 5, tintR));
        Assert.Equal(("speed.5", 5), ExpressionCatalog.Accept("sp.5", 2, speed));            // a point that starts no member stays
    }

    [Fact]
    public void Tokens_tell_names_numbers_operators_and_unknown_names_apart()
    {
        var kinds = c.Tokenize("sin(t) * speed + foo + 2.5").Select(k => k.Kind);
        Assert.Equal([TokenKind.Function, TokenKind.Operator, TokenKind.Variable, TokenKind.Operator, TokenKind.Operator,
            TokenKind.Parameter, TokenKind.Operator, TokenKind.Unknown, TokenKind.Operator, TokenKind.Number], kinds);
    }

    [Fact]
    public void Tokens_cover_what_the_compiler_reads()
    {
        Assert.Equal(
            [new(0, 6, TokenKind.Parameter), new(7, 1, TokenKind.Operator), new(8, 1, TokenKind.Operator), new(10, 4, TokenKind.Number),
                new(15, 1, TokenKind.Operator), new(17, 4, TokenKind.Music), new(22, 1, TokenKind.Operator), new(24, 2, TokenKind.Constant)],
            c.Tokenize("tint.g <= 1e-3 * bass + pi"));
        Assert.Equal([new ExprToken(0, 3, TokenKind.Number), new(3, 1, TokenKind.Error)], c.Tokenize("2e3x")); // the number ends where the compiler ends it
        Assert.Equal([new ExprToken(0, 2, TokenKind.Number), new(2, 2, TokenKind.Unknown)], c.Tokenize(".5ex"));
        Assert.Empty(c.Tokenize(null));
        Assert.Empty(c.Tokenize("   "));
    }

    [Fact]
    public void A_formula_parameter_knows_the_design_parameters_but_no_led_variables()
    {
        var formula = ExpressionCatalog.For(false, [new() { Name = "speed" }, new() { Name = "tint", Type = DesignParamType.Color }]);
        Assert.Equal(
            [TokenKind.Variable, TokenKind.Operator, TokenKind.Parameter, TokenKind.Operator, TokenKind.Parameter, TokenKind.Operator,
                TokenKind.Unknown, TokenKind.Operator, TokenKind.Music, TokenKind.Operator, TokenKind.Function, TokenKind.Operator,
                TokenKind.Unknown, TokenKind.Operator],
            formula.Tokenize("t * speed + tint.g + x + bass + sin(h)").Select(k => k.Kind));
        foreach (string led in (string[])["x", "y", "z", "r", "a", "h", "i", "b"])
            Assert.Equal([TokenKind.Unknown], ExpressionCatalog.Formula.Tokenize(led).Select(k => k.Kind));
        Assert.Equal([TokenKind.Variable], ExpressionCatalog.Formula.Tokenize("t").Select(k => k.Kind));
    }

    [Fact]
    public void Text_beyond_the_longest_formula_is_one_error()
    {
        string longest = string.Join("+", Enumerable.Repeat("1", ExpressionCompiler.MaxLength / 2)) + "+"; // 4096 characters
        Assert.Equal(ExpressionCompiler.MaxLength, longest.Length);
        var tokens = c.Tokenize(longest + new string('1', 1_000_000));
        Assert.Equal(ExpressionCompiler.MaxLength + 1, tokens.Count);
        Assert.Equal(new ExprToken(ExpressionCompiler.MaxLength, 1_000_000, TokenKind.Error), tokens[^1]);
        Assert.DoesNotContain(TokenKind.Error, tokens.SkipLast(1).Select(k => k.Kind));
        Assert.DoesNotContain(TokenKind.Error, c.Tokenize(longest + "1").SkipLast(1).Select(k => k.Kind));
        Assert.Equal(new ExprToken(ExpressionCompiler.MaxLength - 1, 1, TokenKind.Error), c.Tokenize(longest)[^1]); // fits: the compiler's word
    }

    [Fact]
    public void Tokens_mark_where_a_formula_breaks()
    {
        var star = ExpressionCatalog.Formula.Tokenize("1 + * 2").Single(k => k.Start == 4);
        Assert.Equal(TokenKind.Error, star.Kind);
        Assert.Equal(TokenKind.Error, ExpressionCatalog.Formula.Tokenize("1 + #").Last().Kind);
    }

    [Fact]
    public void Only_the_token_the_compiler_stops_at_turns_red()
    {
        static TokenKind[] Kinds(ExpressionCatalog cat, string text) => [.. cat.Tokenize(text).Select(k => k.Kind)];

        Assert.Equal([TokenKind.Number, TokenKind.Error], Kinds(c, "1 +"));                                   // stops at the end: the last token
        Assert.Equal([TokenKind.Number, TokenKind.Error], Kinds(c, "1 +  "));
        Assert.Equal([TokenKind.Unknown, TokenKind.Operator, TokenKind.Unknown], Kinds(c, "foo + bar"));       // unknown stays unknown, also the second
        Assert.Equal([TokenKind.Error, TokenKind.Operator, TokenKind.Number], Kinds(c, "sin + 1"));            // a function without its bracket
        Assert.Equal([TokenKind.Error, TokenKind.Operator, TokenKind.Number, TokenKind.Operator], Kinds(c, "min(1)")); // wrong count: the name
        Assert.Equal([TokenKind.Error], Kinds(c, "1.2.3"));
        Assert.Equal([TokenKind.Unknown], Kinds(c, "Speed"));                                                  // names are case-sensitive
        Assert.Equal([TokenKind.Unknown], Kinds(ExpressionCatalog.PerLed, "speed"));                           // no design, no parameter
        Assert.Equal([TokenKind.Unknown], Kinds(ExpressionCatalog.Formula, "x"));                              // reads 0 in a formula parameter: not a name there
        Assert.DoesNotContain(TokenKind.Error, Kinds(c, "clamp(sin(t * speed) ^ 2, 0, tint.r) >= -pi % 3"));
    }
}
