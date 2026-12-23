using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace LightShow.Effects;

/// <summary>Inputs of a compiled expression, for one LED at one instant.</summary>
public struct ExprVars
{
    /// <summary>Position inside the bounding box, 0..1.</summary>
    public float x, y, z;
    /// <summary>Distance from the vertical axis, 0..1.</summary>
    public float r;
    /// <summary>Angle around the vertical axis, radians, -π..π.</summary>
    public float a;
    /// <summary>Height, 0..1.</summary>
    public float h;
    /// <summary>Seconds since the effect started.</summary>
    public float t;
    /// <summary>Index of the LED within its own device chain.</summary>
    public float i;
    /// <summary>Music analysis, 0..1.</summary>
    public float bass, mid, treble, level, beat;
    /// <summary>Value of the effect's base expression for this LED (<see cref="ExpressionEffect.Base"/>); 0 without one.</summary>
    public float b;
    /// <summary>Values of the parameters of the designed effect being rendered, by slot of its <see cref="ParamScope"/>;
    /// null outside one. A property, so it is no variable of the language (those are the fields).</summary>
    public float[]? Slots { get; set; }
}

/// <summary>A malformed expression. <see cref="Position"/> is the character the message points at (0 if it names none).</summary>
public sealed class ExpressionException(string message, int position) : FormatException(message)
{
    public int Position { get; } = position;
}

/// <summary>Compiles math expressions over <see cref="ExprVars"/> to delegates.
/// Operators, loosest first: comparisons (<c>&lt; &gt; &lt;= &gt;= == !=</c>, giving 0 or 1), <c>+ -</c>, <c>* / %</c>,
/// unary <c>-</c>, <c>^</c> (right-associative). Constant <c>pi</c>. Functions: sin cos tan abs min max pow sqrt floor frac
/// clamp(x,lo,hi) mix(a,b,t) noise(x,y,z) step(edge,x) smoothstep(edge0,edge1,x) atan2(y,x) (the angle of the point
/// (x, y), -π..π) hypot(x,y) (its distance from 0).</summary>
public static class ExpressionCompiler
{
    public const int MaxLength = 4096;
    private const int MaxDepth = 64;

    private static readonly MethodInfo SlotMethod = typeof(ExpressionCompiler).GetMethod(nameof(Slot), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly PropertyInfo SlotsProperty = typeof(ExprVars).GetProperty(nameof(ExprVars.Slots))!;

    /// <summary>The names the language itself defines (variables, <c>pi</c>, functions), which a parameter may not take.</summary>
    public static IReadOnlySet<string> ReservedNames { get; } = new HashSet<string>(
    [
        .. typeof(ExprVars).GetFields().Where(f => f.FieldType == typeof(float)).Select(f => f.Name),
        "pi",
        .. typeof(Functions).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name),
    ]);

    /// <param name="scope">The parameters of the designed effect the expression belongs to, readable by name; null outside one.</param>
    /// <exception cref="ExpressionException">The expression is malformed (the message ends with the character position),
    /// longer than <see cref="MaxLength"/> or nested more than 64 levels deep.</exception>
    public static Func<ExprVars, float> Compile(string expression, ParamScope? scope = null)
    {
        var (body, vars) = Parse(expression, scope);
        return Expression.Lambda<Func<ExprVars, float>>(body, vars).Compile();
    }

    /// <summary>Like <see cref="Compile"/>, but reports a malformed expression instead of throwing.</summary>
    public static bool TryCompile(string? expression, out Func<ExprVars, float>? fn, out string? error) =>
        TryCompile(expression, null, out fn, out error);

    /// <inheritdoc cref="TryCompile(string?, out Func{ExprVars, float}?, out string?)"/>
    public static bool TryCompile(string? expression, ParamScope? scope, out Func<ExprVars, float>? fn, out string? error)
    {
        (fn, error) = (null, null);
        try
        {
            fn = Compile(expression!, scope);
            return true;
        }
        catch (FormatException e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>What is wrong with <paramref name="expression"/> and where, or null if it would compile. Only parses.</summary>
    public static ExpressionException? Check(string? expression, ParamScope? scope)
    {
        try
        {
            Parse(expression, scope);
            return null;
        }
        catch (ExpressionException e)
        {
            return e;
        }
    }

    private static (Expression Body, ParameterExpression Vars) Parse(string? expression, ParamScope? scope)
    {
        if (expression == null) throw new ExpressionException("Expression is missing.", 0);
        if (expression.Length > MaxLength) throw new ExpressionException($"Expression is longer than {MaxLength} characters.", 0);
        var p = new Parser(expression, scope);
        var body = p.Comparison();
        if (p.Peek() != '\0') throw p.Error($"Unexpected '{p.Peek()}'");
        return (body, p.Vars);
    }

    /// <summary>End of the number starting at <paramref name="pos"/>: digits and points, then an exponent if one follows.
    /// Shared with <see cref="ExpressionCatalog.Tokenize"/>, so both read the same characters.</summary>
    internal static int NumberEnd(string s, int pos)
    {
        while (pos < s.Length && (char.IsAsciiDigit(s[pos]) || s[pos] == '.')) pos++;
        if (pos + 1 < s.Length && s[pos] is 'e' or 'E' && (char.IsAsciiDigit(s[pos + 1]) || s[pos + 1] is '-' or '+'))
        {
            pos += 2;
            while (pos < s.Length && char.IsAsciiDigit(s[pos])) pos++;
        }
        return pos;
    }

    /// <summary>End of the name starting at <paramref name="pos"/>: letters and digits, then one member (<c>tint.g</c>).</summary>
    internal static int NameEnd(string s, int pos)
    {
        while (pos < s.Length && char.IsAsciiLetterOrDigit(s[pos])) pos++;
        if (pos + 1 < s.Length && s[pos] == '.' && char.IsAsciiLetter(s[pos + 1]))
        {
            pos++;
            while (pos < s.Length && char.IsAsciiLetterOrDigit(s[pos])) pos++;
        }
        return pos;
    }

    /// <summary>The function called <paramref name="name"/> in expressions, or null.</summary>
    internal static MethodInfo? FindFunction(string name) =>
        typeof(Functions).GetMethod(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);

    // Not in Functions, so no expression can call it. A scope that no longer fits the values reads 0 instead of throwing.
    private static float Slot(float[]? s, int k) => s != null && (uint)k < (uint)s.Length ? s[k] : 0f;

    private sealed class Parser(string s, ParamScope? scope)
    {
        private static readonly Expression Zero = Expression.Constant(0f), One = Expression.Constant(1f);
        private static readonly (string Text, ExpressionType Op)[] Comparisons =
        [
            ("<=", ExpressionType.LessThanOrEqual), (">=", ExpressionType.GreaterThanOrEqual), ("==", ExpressionType.Equal),
            ("!=", ExpressionType.NotEqual), ("<", ExpressionType.LessThan), (">", ExpressionType.GreaterThan),
        ];

        private int _pos, _depth;
        public ParameterExpression Vars { get; } = Expression.Parameter(typeof(ExprVars), "v");

        public ExpressionException Error(string message, int? at = null) => new($"{message} at position {at ?? _pos}.", at ?? _pos);

        /// <summary>Next non-blank character, or '\0' at the end.</summary>
        public char Peek()
        {
            while (_pos < s.Length && char.IsWhiteSpace(s[_pos])) _pos++;
            return _pos < s.Length ? s[_pos] : '\0';
        }

        private bool Eat(string text)
        {
            Peek();
            if (string.CompareOrdinal(s, _pos, text, 0, text.Length) != 0) return false;
            _pos += text.Length;
            return true;
        }

        private void Expect(string text)
        {
            if (!Eat(text)) throw Error($"Expected '{text}'");
        }

        public Expression Comparison()
        {
            var left = Additive();
            while (true)
            {
                var (text, op) = Comparisons.FirstOrDefault(c => Eat(c.Text));
                if (text is null) return left;
                left = Expression.Condition(Expression.MakeBinary(op, left, Additive()), One, Zero);
            }
        }

        private Expression Additive()
        {
            var left = Term();
            while (true)
            {
                if (Eat("+")) left = Expression.Add(left, Term());
                else if (Eat("-")) left = Expression.Subtract(left, Term());
                else return left;
            }
        }

        private Expression Term()
        {
            var left = Unary();
            while (true)
            {
                if (Eat("*")) left = Expression.Multiply(left, Unary());
                else if (Eat("/")) left = Expression.Divide(left, Unary());
                else if (Eat("%")) left = Expression.Modulo(left, Unary());
                else return left;
            }
        }

        // Parentheses, function arguments, unary minus and ^ all recurse through here, so this one counter bounds the stack.
        private Expression Unary()
        {
            if (++_depth > MaxDepth) throw Error("Expression nested too deeply");
            var result = Eat("-") ? Expression.Negate(Unary()) : Power();
            _depth--;
            return result;
        }

        private Expression Power()
        {
            var b = Primary();
            return Eat("^") ? Expression.Call(Function("pow", 2, _pos), b, Unary()) : b;
        }

        private Expression Primary()
        {
            char c = Peek();
            int start = _pos;
            if (c == '(')
            {
                _pos++;
                var inner = Comparison();
                Expect(")");
                return inner;
            }
            if (char.IsAsciiDigit(c) || c == '.')
            {
                _pos = NumberEnd(s, _pos);
                return float.TryParse(s.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out float number)
                    ? Expression.Constant(number)
                    : throw Error($"Invalid number '{s[start.._pos]}'", start);
            }
            if (char.IsAsciiLetter(c))
            {
                _pos = NameEnd(s, _pos);
                string name = s[start.._pos];
                if (Eat("("))
                {
                    var args = new List<Expression>();
                    if (!Eat(")"))
                    {
                        do args.Add(Comparison()); while (Eat(","));
                        Expect(")");
                    }
                    return Expression.Call(Function(name, args.Count, start), args);
                }
                if (name == "pi") return Expression.Constant(MathF.PI);
                if (typeof(ExprVars).GetField(name) is { } field) return Expression.Field(Vars, field);
                return scope?.SlotOf(name) is >= 0 and var slot
                    ? Expression.Call(SlotMethod, Expression.Property(Vars, SlotsProperty), Expression.Constant(slot))
                    : throw Error($"Unknown variable '{name}'{CaseHint(name)}", start);
            }
            throw Error(c == '\0' ? "Unexpected end of expression" : $"Unexpected '{c}'");
        }

        /// <summary>Names are case-sensitive: says so if <paramref name="name"/> is a known name written in another case.</summary>
        private string CaseHint(string name)
        {
            var known = typeof(ExprVars).GetFields().Where(f => f.FieldType == typeof(float)).Select(f => f.Name).Append("pi").Concat(scope?.Slots ?? []);
            return known.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } meant
                ? $" (names are case-sensitive: did you mean '{meant}'?)"
                : "";
        }

        private MethodInfo Function(string name, int argCount, int at)
        {
            var m = FindFunction(name) ?? throw Error($"Unknown function '{name}'", at);
            int expected = m.GetParameters().Length;
            return expected == argCount ? m : throw Error($"'{name}' takes {expected} argument(s), got {argCount}", at);
        }
    }

    /// <summary>The callable functions: the method name is the name used in expressions, and the parameter names are the
    /// ones <see cref="ExpressionCatalog"/> shows (<c>clamp(x, lo, hi)</c>).</summary>
    private static class Functions
    {
        public static float sin(float x) => MathF.Sin(x);
        public static float cos(float x) => MathF.Cos(x);
        public static float tan(float x) => MathF.Tan(x);
        public static float abs(float x) => MathF.Abs(x);
        public static float min(float a, float b) => MathF.Min(a, b);
        public static float max(float a, float b) => MathF.Max(a, b);
        public static float pow(float x, float y) => MathF.Pow(x, y);
        public static float sqrt(float x) => MathF.Sqrt(x);
        public static float atan2(float y, float x) => MathF.Atan2(y, x);
        public static float hypot(float x, float y) => MathF.Sqrt(x * x + y * y);
        public static float floor(float x) => MathF.Floor(x);
        public static float frac(float x) => x - MathF.Floor(x);
        public static float clamp(float x, float lo, float hi) => MathF.Min(MathF.Max(x, lo), hi);
        public static float mix(float a, float b, float t) => a + (b - a) * t;
        public static float noise(float x, float y, float z) => Fx.Noise(x, y, z, 0);
        public static float step(float edge, float x) => x < edge ? 0f : 1f;
        public static float smoothstep(float e0, float e1, float x) => Fx.Smooth((x - e0) / (e1 - e0));
    }
}
