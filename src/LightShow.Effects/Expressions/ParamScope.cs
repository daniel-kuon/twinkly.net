namespace LightShow.Effects;

/// <summary>The names a designed effect's formulas may read besides the built-in ones: a snapshot of the names and types of
/// its parameters. A number parameter <c>speed</c> is one slot, a color parameter <c>tint</c> the three slots
/// <c>tint.r</c>, <c>tint.g</c>, <c>tint.b</c>; palette parameters are no formula names. Formulas are compiled against one
/// scope object and read slot values by index (<see cref="ExprVars.Slots"/>).</summary>
public sealed class ParamScope
{
    public const int MaxNameLength = 24;

    private readonly List<string> _slots = [], _palettes = [];
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);

    public ParamScope(IEnumerable<DesignParam> parameters)
    {
        foreach (var p in parameters)
        {
            switch (p.Type)
            {
                case DesignParamType.Number: Add(p.Name); break;
                case DesignParamType.Color: Add(p.Name + ".r"); Add(p.Name + ".g"); Add(p.Name + ".b"); break;
                default: _palettes.Add(p.Name); break;
            }
        }

        // A name used twice still takes its slots, so slot numbers follow the parameter list; the first one is found by name.
        void Add(string slot)
        {
            _index.TryAdd(slot, _slots.Count);
            _slots.Add(slot);
        }
    }

    /// <summary>The slot names, in parameter order.</summary>
    public IReadOnlyList<string> Slots => _slots;
    public IReadOnlyList<string> PaletteNames => _palettes;

    /// <summary>Index of the slot called <paramref name="name"/> (case matters); -1 if there is none.</summary>
    public int SlotOf(string name) => _index.GetValueOrDefault(name, -1);

    /// <summary>Whether <paramref name="name"/> may name a parameter beside the ones called <paramref name="taken"/>:
    /// null if fine, else the message to show.</summary>
    public static string? CheckName(string name, IEnumerable<string> taken)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Give the parameter a name.";
        if (name.Length > MaxNameLength || !char.IsAsciiLetter(name[0]) || !name.All(char.IsAsciiLetterOrDigit))
            return $"Use letters and digits only, starting with a letter (at most {MaxNameLength}).";
        if (ExpressionCompiler.ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            return $"'{name}' is a built-in name of formulas; pick another.";
        if (taken.Contains(name, StringComparer.OrdinalIgnoreCase)) return $"Another parameter is already called '{name}'.";
        return null;
    }
}

/// <summary>What the layers of a designed effect read while one use of it renders: the scope their formulas are compiled
/// against, the current value of every slot of it and the palette name chosen for every palette parameter.</summary>
public sealed record DesignValues(ParamScope Scope, float[] Slots, IReadOnlyDictionary<string, string> Palettes);
