namespace LightShow.Effects;

public enum ExpressionNameKind { Parameter, Variable, Music, Function, Constant }

/// <summary>A name a formula may use. <see cref="Insert"/> is what accepting it puts in (<c>sin(</c> for a function, else
/// <see cref="Name"/>); <see cref="Signature"/> is <c>clamp(x, lo, hi)</c> for a function, else <see cref="Name"/>.</summary>
public sealed record ExpressionName(string Name, ExpressionNameKind Kind, string Signature, string Description, string Insert);

public enum TokenKind { Number, Variable, Music, Function, Constant, Parameter, Operator, Unknown, Error }

public readonly record struct ExprToken(int Start, int Length, TokenKind Kind);

/// <summary>The names usable in the formulas of one kind of field, with what to show about each, and the coloring of a
/// formula's text. What a name means is the compiler's business (<see cref="ExpressionCompiler"/>); this lists and
/// describes it.</summary>
public sealed class ExpressionCatalog
{
    private const string Operators = "+-*/%^(),<>=!";

    // A description of a function the compiler does not have throws here, on first use of the catalogue (see Function);
    // a function of the compiler without a description fails ExpressionCatalogTests.Every_name_of_the_language_is_listed.
    private static readonly ExpressionName[] BuiltIn =
    [
        Plain("x", ExpressionNameKind.Variable, "Position across, 0..1 of the bounding box"),
        Plain("y", ExpressionNameKind.Variable, "Position up, 0..1 of the bounding box"),
        Plain("z", ExpressionNameKind.Variable, "Position in depth, 0..1 of the bounding box"),
        Plain("r", ExpressionNameKind.Variable, "Distance from the vertical axis, 0..1"),
        Plain("a", ExpressionNameKind.Variable, "Angle around the vertical axis, −π..π"),
        Plain("h", ExpressionNameKind.Variable, "Height, 0 at the bottom to 1 at the top"),
        Plain("i", ExpressionNameKind.Variable, "Number of the LED along its chain: 0, 1, 2, …"),
        Plain("b", ExpressionNameKind.Variable, "Value of the base formula for this LED; 0 without one"),
        Plain(Time, ExpressionNameKind.Variable, "Seconds since the effect started"),
        Plain("bass", ExpressionNameKind.Music, "Bass loudness now, 0..1"),
        Plain("mid", ExpressionNameKind.Music, "Mid loudness now, 0..1"),
        Plain("treble", ExpressionNameKind.Music, "Treble loudness now, 0..1"),
        Plain("level", ExpressionNameKind.Music, "Overall loudness now, 0..1"),
        Plain("beat", ExpressionNameKind.Music, "1 on a beat, fading to 0 before the next"),
        Function("sin", "Sine of x (radians)"),
        Function("cos", "Cosine of x (radians)"),
        Function("tan", "Tangent of x (radians)"),
        Function("abs", "x without its sign"),
        Function("min", "The smaller of a and b"),
        Function("max", "The larger of a and b"),
        Function("pow", "x to the power y; also x ^ y"),
        Function("sqrt", "Square root of x"),
        Function("floor", "x rounded down"),
        Function("frac", "The part of x after the point"),
        Function("clamp", "x kept between lo and hi"),
        Function("mix", "From a (t = 0) to b (t = 1)"),
        Function("noise", "Smooth 3D noise, 0..1"),
        Function("step", "0 below edge, 1 from edge on"),
        Function("smoothstep", "0 below e0, 1 above e1, smooth between"),
        Function("atan2", "Angle of the point (x, y), −π..π"),
        Function("hypot", "Distance of the point (x, y) from 0"),
        Plain("pi", ExpressionNameKind.Constant, "π = 3.14159…"),
    ];

    private const string Time = "t";

    private readonly Dictionary<string, TokenKind> _kinds = new(StringComparer.Ordinal);

    private ExpressionCatalog(bool perLed, IReadOnlyList<DesignParam>? parameters)
    {
        var names = new List<ExpressionName>();
        if (parameters != null)
        {
            // The parameters DesignedEffect.Scope counts, so Scope here knows the names the design's own scope knows.
            var usable = parameters.Where(p => p?.Name != null).Take(DesignedEffect.MaxParams).ToList();
            Scope = new ParamScope(usable);
            foreach (var p in usable)
            {
                if (p.Type == DesignParamType.Number)
                    Add(p.Name, string.IsNullOrEmpty(p.Description) ? p.Shown : p.Description);
                else if (p.Type == DesignParamType.Color)
                {
                    Add(p.Name + ".r", $"Red of {p.Shown}, 0..1");
                    Add(p.Name + ".g", $"Green of {p.Shown}, 0..1");
                    Add(p.Name + ".b", $"Blue of {p.Shown}, 0..1");
                }
            }
        }
        // Formula parameters are worked out once per frame, not per LED: only t and the music are worth offering there.
        names.AddRange(BuiltIn.Where(n => perLed || n.Kind != ExpressionNameKind.Variable || n.Name == Time));
        Names = names;
        // Only the listed names have a color: x in a formula parameter compiles, but reads 0 there, so it shows as unknown.
        foreach (var n in names) _kinds[n.Name] = TokenOf(n.Kind);

        // Only what the compiler would read as this parameter: a name it reads whole, no built-in (those win), the first of a name.
        void Add(string name, string description)
        {
            bool readable = name.Length > 0 && char.IsAsciiLetter(name[0]) && ExpressionCompiler.NameEnd(name, 0) == name.Length;
            if (!readable || BuiltIn.Any(n => n.Name == name) || !_kinds.TryAdd(name, TokenKind.Parameter)) return;
            names.Add(new(name, ExpressionNameKind.Parameter, name, description, name));
        }
    }

    /// <summary>For the channels and the base of a formula layer: everything.</summary>
    public static ExpressionCatalog PerLed { get; } = new(true, null);

    /// <summary>For formula parameters: <c>t</c>, the music, functions and constants.</summary>
    public static ExpressionCatalog Formula { get; } = new(false, null);

    /// <summary><see cref="PerLed"/> or <see cref="Formula"/> plus the parameters of a designed effect: its numbers and the
    /// channels of its colors. Palette parameters are no formula names.</summary>
    public static ExpressionCatalog For(bool perLed, IReadOnlyList<DesignParam>? parameters) =>
        parameters == null ? perLed ? PerLed : Formula : new(perLed, parameters);

    /// <summary>Parameters, variables, music, functions, constants; in catalogue order within each.</summary>
    public IReadOnlyList<ExpressionName> Names { get; }

    /// <summary>What to compile the formulas of this catalogue against; null without parameters.</summary>
    public ParamScope? Scope { get; }

    /// <summary>The names starting with <paramref name="prefix"/> (case ignored), in the order of <see cref="Names"/>.</summary>
    public IReadOnlyList<ExpressionName> Complete(string prefix) =>
        [.. Names.Where(n => n.Name.StartsWith(prefix ?? "", StringComparison.OrdinalIgnoreCase))];

    /// <summary>The colored parts of <paramref name="text"/>, in order; blanks are in none. A name this catalogue's formulas
    /// cannot read is <see cref="TokenKind.Unknown"/>, a character the language has no use for <see cref="TokenKind.Error"/>,
    /// and so is the part the compiler stops at (the last one if it stops at the end), unless that is an unknown name.
    /// What lies beyond <see cref="ExpressionCompiler.MaxLength"/> is one <see cref="TokenKind.Error"/>: the compiler
    /// takes no longer text, and the list stays short whatever is pasted.</summary>
    public IReadOnlyList<ExprToken> Tokenize(string? text)
    {
        if (text == null) return [];
        var tokens = new List<ExprToken>();
        int length = text.Length;
        if (length > ExpressionCompiler.MaxLength) text = text[..ExpressionCompiler.MaxLength];
        for (int pos = 0; pos < text.Length;)
        {
            char c = text[pos];
            int start = pos;
            if (char.IsWhiteSpace(c))
            {
                pos++;
                continue;
            }
            TokenKind kind;
            if (char.IsAsciiDigit(c) || c == '.')
            {
                pos = ExpressionCompiler.NumberEnd(text, pos);
                kind = TokenKind.Number;
            }
            else if (char.IsAsciiLetter(c))
            {
                pos = ExpressionCompiler.NameEnd(text, pos);
                kind = _kinds.GetValueOrDefault(text[start..pos], TokenKind.Unknown);
            }
            else
            {
                pos++;
                kind = Operators.Contains(c) ? TokenKind.Operator : TokenKind.Error;
            }
            tokens.Add(new(start, pos - start, kind));
        }

        if (length > text.Length) tokens.Add(new(text.Length, length - text.Length, TokenKind.Error));
        else if (ExpressionCompiler.Check(text, Scope) is { } error)
        {
            // The token the position is in; between tokens or at the end, the one before.
            int at = tokens.FindLastIndex(k => k.Start <= error.Position);
            if (at >= 0 && tokens[at].Kind != TokenKind.Unknown) tokens[at] = tokens[at] with { Kind = TokenKind.Error };
        }
        return tokens;
    }

    /// <summary>The name being typed left of <paramref name="caret"/>: letters, digits and points, starting with a letter.
    /// Without one, the caret and "".</summary>
    public static (int Start, string Prefix) WordAt(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        int start = caret;
        while (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] == '.')) start--;
        return start < caret && char.IsAsciiLetter(text[start]) ? (start, text[start..caret]) : (caret, "");
    }

    /// <summary>Puts <paramref name="name"/> in place of the word at <paramref name="caret"/>: <see cref="WordAt"/> plus the
    /// letters and digits right of the caret, and the rest of a dotted name the caret is in (<c>ti|nt.g</c>). The caret
    /// ends up behind what was put in.</summary>
    public static (string Text, int Caret) Accept(string text, int caret, ExpressionName name)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        int start = WordAt(text, caret).Start, end = caret;
        while (end < text.Length && char.IsAsciiLetterOrDigit(text[end])) end++;
        end = Math.Max(end, ExpressionCompiler.NameEnd(text, start));
        if (name.Insert.EndsWith('(') && end < text.Length && text[end] == '(') end++; // renaming a call: no second bracket
        return (text[..start] + name.Insert + text[end..], start + name.Insert.Length);
    }

    private static TokenKind TokenOf(ExpressionNameKind kind) => kind switch
    {
        ExpressionNameKind.Parameter => TokenKind.Parameter,
        ExpressionNameKind.Variable => TokenKind.Variable,
        ExpressionNameKind.Music => TokenKind.Music,
        ExpressionNameKind.Function => TokenKind.Function,
        _ => TokenKind.Constant,
    };

    private static ExpressionName Plain(string name, ExpressionNameKind kind, string description) => new(name, kind, name, description, name);

    /// <summary>The signature is the compiler's own: the function's name and the names of its arguments.</summary>
    private static ExpressionName Function(string name, string description)
    {
        var method = ExpressionCompiler.FindFunction(name) ?? throw new InvalidOperationException($"The language has no function '{name}'.");
        return new(name, ExpressionNameKind.Function, $"{name}({string.Join(", ", method.GetParameters().Select(p => p.Name))})", description, name + "(");
    }
}
