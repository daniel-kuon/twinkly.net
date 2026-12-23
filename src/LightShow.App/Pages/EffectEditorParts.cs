using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>What a number means in space, for converting it between meters and percent.</summary>
public enum Dim
{
    /// <summary>Not a coordinate: never converted.</summary>
    None,
    X, Y, Z,
    /// <summary>A length along one axis (percent = share of the bounding box on that axis).</summary>
    SizeX, SizeY, SizeZ,
    /// <summary>A length in any direction (percent = share of the longest side, as <see cref="SphereEffect"/> counts it).</summary>
    Length,
}

/// <summary>What the parts of the effect editor share: the show and installation being edited, how to change something
/// that may be playing, and the conversion between stored coordinates and the unit they are shown in
/// (<see cref="AppSettings.DisplayUnit"/>). Percent is shown as 0..100.</summary>
public sealed class EditorContext(AppSettings settings, Action<Action> edit)
{
    public Show Show { get; set; } = new();
    /// <summary>The designed effect whose layers are edited (the designer); null for the layers of a scene or a clip. Its
    /// parameters are names the formulas of those layers may read.</summary>
    public DesignedEffect? Design
    {
        get;
        set
        {
            field = value;
            ForgetCatalogs();
        }
    }

    private (ExpressionCatalog PerLed, ExpressionCatalog Formula)? _catalogs;
    private (ExpressionCatalog PerLed, ExpressionCatalog Formula) Catalogs =>
        _catalogs ??= (ExpressionCatalog.For(true, Design?.Params), ExpressionCatalog.For(false, Design?.Params));

    /// <summary>The names the channels and the base of a formula layer may use: everything, and in the designer the
    /// design's parameters. Built once, for every layer, until <see cref="ForgetCatalogs"/>: not per formula or key typed.</summary>
    public ExpressionCatalog ChannelCatalog => Catalogs.PerLed;
    /// <summary>The names a formula parameter may use: <c>t</c>, the music, and in the designer the design's parameters.</summary>
    public ExpressionCatalog FormulaCatalog => Catalogs.Formula;

    /// <summary>The parameters of <see cref="Design"/> changed (a name, a type, a description): the next catalogue asked
    /// for lists them as they are now.</summary>
    public void ForgetCatalogs() => _catalogs = null;
    public Installation? Installation { get; set; }
    /// <summary>Null without an installation or while it has no size (not scanned): then nothing can be converted and
    /// numbers are shown in the unit they are stored in.</summary>
    public LedGeometry? Geometry { get; set; }
    /// <summary>How long the edited effect plays: the clip's length, or the preview's. The key strips span it.</summary>
    public double ClipSeconds { get; set; } = 4;
    /// <summary>What is edited is a clip, which can be made longer: its keys stretch with it.</summary>
    public bool HasLength { get; init; }

    /// <summary>Runs a change to the show while no frame is being rendered.</summary>
    /// <param name="what">The value that changes, if changing it again shortly after belongs to the same undo step
    /// (a slider drag): it is <see cref="Editing"/> meanwhile.</param>
    public void Edit(Action change, object? what = null)
    {
        var before = Editing;
        Editing = what;
        try { edit(change); }
        finally { Editing = before; }
    }

    /// <summary>What the edit that is running changes; null outside one and for a change that stands alone.</summary>
    public object? Editing { get; private set; }

    /// <summary>Called after a layer's masks changed, e.g. to check again which devices the show refers to.</summary>
    public Action? MasksChanged { get; set; }

    /// <summary>Called after an effect got or lost parameters (a ball was added or removed).</summary>
    public Action? ParamsChanged { get; set; }

    /// <summary>Opens the designed effect of that <see cref="DesignedEffect.Id"/> in the designer ("Edit effect…" on a use).</summary>
    public Action<string>? EditDesign { get; set; }

    /// <summary>The show's palettes, then the built-in ones a show palette does not replace.</summary>
    public IReadOnlyList<PaletteChoice> Palettes =>
        [.. Show.Palettes.Concat(Palette.BuiltIn).DistinctBy(p => p.Name).Select(p => new PaletteChoice(p.Name, p.Stops))];

    public CoordinateUnit DisplayUnit(CoordinateUnit stored) => Geometry == null ? stored : settings.DisplayUnit;

    public string UnitLabel(CoordinateUnit stored, Dim dim) =>
        dim == Dim.None ? "" : DisplayUnit(stored) == CoordinateUnit.Percent ? "%" : "m";

    public double ToDisplay(float value, CoordinateUnit stored, Dim dim)
    {
        if (dim == Dim.None) return Math.Round(value, 5);
        var shown = DisplayUnit(stored);
        double v = shown == stored ? value : Convert(value, stored, dim);
        return Math.Round(shown == CoordinateUnit.Percent ? v * 100 : v, 4);
    }

    public float FromDisplay(double value, CoordinateUnit stored, Dim dim)
    {
        if (dim == Dim.None) return (float)value;
        var shown = DisplayUnit(stored);
        double v = shown == CoordinateUnit.Percent ? value / 100 : value;
        return (float)(shown == stored ? v : Convert(v, shown, dim));
    }

    /// <summary>The slider range for a coordinate in the unit it is shown in; null if there is nothing to go by.</summary>
    public (double Min, double Max)? Range(CoordinateUnit stored, Dim dim)
    {
        if (dim == Dim.None) return null;
        if (DisplayUnit(stored) == CoordinateUnit.Percent) return (0, 100);
        if (Geometry == null) return null;
        var (offset, scale) = Span(dim);
        return (Math.Round(offset, 4), Math.Round(offset + scale, 4));
    }

    /// <summary>From <paramref name="from"/> to the other unit (0..1 for percent). An axis without extent maps to the
    /// middle, as <see cref="LedGeometry.Normalized"/> does.</summary>
    private double Convert(double v, CoordinateUnit from, Dim dim)
    {
        var (offset, scale) = Span(dim);
        if (from == CoordinateUnit.Percent) return offset + v * scale;
        return scale > 0 ? (v - offset) / scale : dim is Dim.X or Dim.Y or Dim.Z ? 0.5 : 0;
    }

    private (double Offset, double Scale) Span(Dim dim)
    {
        var g = Geometry!;
        var size = g.Max - g.Min;
        return dim switch
        {
            Dim.X => (g.Min.X, size.X),
            Dim.Y => (g.Min.Y, size.Y),
            Dim.Z => (g.Min.Z, size.Z),
            Dim.SizeX => (0, size.X),
            Dim.SizeY => (0, size.Y),
            Dim.SizeZ => (0, size.Z),
            _ => (0, MathF.Max(size.X, MathF.Max(size.Y, size.Z))),
        };
    }
}

/// <summary>A palette to pick, with its colors to show beside the name.</summary>
/// <param name="Stops">Empty for a name the show has no palette for.</param>
public sealed record PaletteChoice(string Name, IReadOnlyList<Rgb> Stops)
{
    /// <summary>The stops from left to right, evenly spaced as <see cref="Palette.Sample"/> spaces them; null without stops.</summary>
    public IBrush? Swatch => Stops.Count switch
    {
        0 => null,
        1 => new ImmutableSolidColorBrush(ColorText.Of(Stops[0])),
        _ => new ImmutableLinearGradientBrush(
            [.. Stops.Select((stop, i) => new ImmutableGradientStop(i / (Stops.Count - 1.0), ColorText.Of(stop)))],
            startPoint: new RelativePoint(0, 0.5, RelativeUnit.Relative), endPoint: new RelativePoint(1, 0.5, RelativeUnit.Relative)),
    };

    /// <summary>What to show instead of <see cref="Name"/>: "parameter: glow" for the name "param:glow".</summary>
    public string? Display { get; init; }
    public string Shown => Display ?? Name;

    public override string ToString() => Shown;
}

public enum ParamKind { Constant, Keyframes, Music, Formula }

public sealed partial class KeyframeViewModel(double time, double value, Action changed, Easing easing = Easing.Linear) : ObservableObject
{
    /// <summary>The choices in the order they are offered.</summary>
    public static IReadOnlyList<Easing> Easings { get; } = [Easing.Hold, Easing.Linear, Easing.EaseIn, Easing.EaseOut, Easing.EaseInOut];
    public static FuncValueConverter<Easing, string> EasingLabel { get; } = new(Label);

    public static string Label(Easing easing) => easing switch
    {
        Easing.Hold => "Hard cut",
        Easing.EaseIn => "Ease in",
        Easing.EaseOut => "Ease out",
        Easing.EaseInOut => "Ease in-out",
        _ => "Linear",
    };

    /// <summary>Seconds since the effect started, or percent of the clip's length (<see cref="ParamViewModel.KeyUnit"/>).</summary>
    [ObservableProperty] public partial double Time { get; set; } = time;
    [ObservableProperty] public partial double Value { get; set; } = value;
    /// <summary>How the value gets from this key to the next one.</summary>
    [ObservableProperty] public partial Easing Easing { get; set; } = easing;
    /// <summary>A later key follows, so <see cref="Easing"/> has something to shape.</summary>
    [ObservableProperty] public partial bool HasNext { get; set; }
    partial void OnTimeChanged(double value) => changed();
    partial void OnValueChanged(double value) => changed();
    partial void OnEasingChanged(Easing value) => changed();
}

/// <summary>One effect parameter: a constant (slider), keyframes, a music input mapped to a range, or a formula. All numbers
/// are in the displayed unit; every edit is converted and handed to <c>store</c>. A formula is not converted: its result is
/// the stored value.</summary>
public sealed partial class ParamViewModel : ObservableObject
{
    private readonly Action<ParamValue> _store;
    private readonly Func<float, double> _toDisplay;
    private readonly Func<double, float> _fromDisplay;
    private readonly bool _loading = true;
    private float? _exact; // the constant to store instead of the rounded number shown, while SetAt sets it
    private readonly Func<ParamScope?>? _scope;
    private readonly bool _inClip; // the keys' times are percent of the clip's length
    private readonly double? _keysLength; // KeyframeParam.Length outside a clip, where it changes nothing: it is kept

    /// <summary>A key made readable: "innerRadius" and "inner_radius" are "Inner radius", "x" is "X".</summary>
    internal static string Humanize(string key)
    {
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c is '_' or '-' or ' ')
            {
                if (text.Length > 0 && text[^1] != ' ') text.Append(' ');
                continue;
            }
            if (char.IsUpper(c) && i > 0 && !char.IsUpper(key[i - 1]) && text.Length > 0 && text[^1] != ' ') text.Append(' '); // a new word in camelCase
            text.Append(char.ToLowerInvariant(c));
        }
        string words = text.ToString().Trim();
        return words.Length == 0 ? "" : char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <param name="range">Slider range in the displayed unit; null guesses one from the value.</param>
    /// <param name="label">The name to show, if it is not <paramref name="name"/>.</param>
    /// <param name="fallback">The stored value to start a constant from when <paramref name="value"/> is a formula that
    /// gives no number (it is broken); only asked for then.</param>
    /// <param name="scope">The parameters of the designed effect the value belongs to, which a formula may read by name;
    /// null outside one.</param>
    /// <param name="clipSeconds">The length of the clip the effect plays in: its keys stretch with it
    /// (<see cref="KeyframeParam.Length"/>) and their times are percent of it. 0 outside a clip: seconds.</param>
    public ParamViewModel(string name, ParamValue? value, Action<ParamValue> store, Func<float, double>? toDisplay = null,
        Func<double, float>? fromDisplay = null, (double Min, double Max)? range = null, string unit = "", string? label = null,
        Func<float>? fallback = null, Func<ParamScope?>? scope = null, double clipSeconds = 0)
    {
        _scope = scope;
        _inClip = clipSeconds > 0;
        Name = name;
        Label = label is { Length: > 0 } ? label : Humanize(name);
        Help = ParamHelp.For(label is { Length: > 0 } ? label : name); // by the key, not by the words made of it
        Unit = unit;
        _store = store;
        _toDisplay = toDisplay ?? (v => Math.Round(v, 5));
        _fromDisplay = fromDisplay ?? (v => (float)v);
        switch (value)
        {
            case KeyframeParam k:
                Kind = ParamKind.Keyframes;
                _keysLength = k.Length;
                double made = k.Length is > 0 and < double.PositiveInfinity and var length ? length : clipSeconds;
                foreach (var key in k.Keys) Keys.Add(new KeyframeViewModel(_inClip ? key.Time / made * 100 : key.Time, _toDisplay(key.Value), Store, key.Easing));
                MarkLast();
                Value = Keys.FirstOrDefault()?.Value ?? 0;
                break;
            case MusicParam m:
                Kind = ParamKind.Music;
                Input = m.Input;
                MusicMin = _toDisplay(m.Min);
                MusicMax = _toDisplay(m.Max);
                Value = MusicMax;
                break;
            case ExpressionParam e:
                Kind = ParamKind.Formula;
                Formula = e.Expression;
                FormulaError = e.ErrorIn(_scope?.Invoke());
                // What the formula gives at the start in silence (a design's parameters at 0), so switching to a constant or to keys starts from there.
                float start = ExpressionCompiler.TryCompile(e.Expression, _scope?.Invoke(), out var fn, out _) && fn!(default) is var v && float.IsFinite(v)
                    ? v : fallback?.Invoke() ?? 0f;
                Value = _toDisplay(start);
                break;
            default:
                Value = _toDisplay((value as ConstantParam)?.Value ?? 0);
                break;
        }
        // ponytail: effects do not declare parameter ranges; twice the value is a guess. The number box takes any value.
        var (lo, hi) = range ?? (Math.Min(0, 2 * Value), Math.Max(1, 2 * Value));
        Min = Math.Min(lo, Value);
        Max = Math.Max(hi, Value);
        _loading = false;
    }

    /// <summary>The key in the effect's parameters.</summary>
    public string Name { get; }
    /// <summary>The name as shown: a ball's "2.x" is "x" under "Ball 2".</summary>
    public string Label { get; }
    /// <summary>"m", "%" or empty.</summary>
    public string Unit { get; }
    /// <summary>What the parameter does, for the "?" beside it; null if nothing is known about it.</summary>
    public string? Help { get; init; }
    /// <summary>How far an arrow key moves the slider.</summary>
    public double Step { get; init; } = 0.01;
    /// <summary>Seconds the key strip stands for: how long the effect plays.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StripSpan))] public partial double Span { get; set; }
    /// <summary>What the key strip stands for, in the unit of the keys' times.</summary>
    public double StripSpan => _inClip ? 100 : Span;
    public string KeyUnit => _inClip ? "%" : "s";
    /// <summary>One second in the unit of the keys' times.</summary>
    private double PerSecond => _inClip ? 100 / Seconds : 1;
    private double Seconds => Span > 0 ? Span : 1;

    /// <summary>The list of keys with their times, values and easings shows under the strip. It starts closed and stays as the
    /// user left it, by parameter.</summary>
    public bool KeysOpen
    {
        get => Controls.SectionMemory.IsOpen("Keys " + Name) ?? false;
        set
        {
            Controls.SectionMemory.Remember("Keys " + Name, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(KeysArrow));
        }
    }
    public string KeysArrow => KeysOpen ? "▴" : "▾";
    [RelayCommand] private void ToggleKeys() => KeysOpen = !KeysOpen;

    private void MarkLast()
    {
        var last = Keys.OrderBy(k => k.Time).LastOrDefault(); // of several at the same time the last in the list, as they are played
        foreach (var key in Keys) key.HasNext = !ReferenceEquals(key, last);
    }

    /// <summary>What a formula's result is counted in: "m", "0–1" (percent is saved as a share), or empty for a plain number.
    /// Not <see cref="Unit"/>: a formula gives the value as it is saved, not as it is shown.</summary>
    public string FormulaUnit { get; init; } = "";
    /// <summary>The names <see cref="Formula"/> may use, for the box it is typed in.</summary>
    [ObservableProperty] public partial ExpressionCatalog FormulaCatalog { get; set; } = ExpressionCatalog.Formula;
    /// <summary>The key picked on the key strip or in the list of keys.</summary>
    [ObservableProperty] public partial KeyframeViewModel? SelectedKey { get; set; }
    /// <summary>The kinds as the mode switch shows them.</summary>
    public static FuncValueConverter<ParamKind, string> KindGlyph { get; } = new(kind => kind switch
    {
        ParamKind.Keyframes => "◆",
        ParamKind.Music => "♫",
        ParamKind.Formula => "f(x)",
        _ => "=",
    });
    public static FuncValueConverter<ParamKind, string> KindName { get; } = new(kind => kind switch
    {
        ParamKind.Keyframes => "Keys",
        ParamKind.Music => "Music",
        ParamKind.Formula => "Formula",
        _ => "Fixed",
    });
    /// <summary>The slider's range. It grows to hold <see cref="Value"/>, so a slider never cuts a value off.</summary>
    [ObservableProperty] public partial double Min { get; private set; }
    [ObservableProperty] public partial double Max { get; private set; }
    public IReadOnlyList<ParamKind> Kinds => Enum.GetValues<ParamKind>();
    public IReadOnlyList<MusicInput> Inputs => Enum.GetValues<MusicInput>();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsConstant), nameof(IsKeyframes), nameof(IsMusic), nameof(IsFormula))]
    public partial ParamKind Kind { get; set; }
    public bool IsConstant => Kind == ParamKind.Constant;
    public bool IsKeyframes => Kind == ParamKind.Keyframes;
    public bool IsMusic => Kind == ParamKind.Music;
    public bool IsFormula => Kind == ParamKind.Formula;

    /// <summary>The constant value.</summary>
    [ObservableProperty] public partial double Value { get; set; }
    /// <summary>The lowest value allowed (constant, keyframes and both ends of the music range); anything below is
    /// raised to it when it is stored. A formula's result is not checked.</summary>
    public double Floor { get; set; } = double.NegativeInfinity;
    /// <summary>The highest value allowed, as <see cref="Floor"/> is the lowest.</summary>
    public double Ceiling { get; init; } = double.PositiveInfinity;

    public ObservableCollection<KeyframeViewModel> Keys { get; } = [];

    [ObservableProperty] public partial MusicInput Input { get; set; }
    /// <summary>The value while the music input is silent.</summary>
    [ObservableProperty] public partial double MusicMin { get; set; }
    /// <summary>The value at full music input.</summary>
    [ObservableProperty] public partial double MusicMax { get; set; }

    /// <summary>The formula as written; it is stored even when it is broken (it then gives 0).</summary>
    [ObservableProperty] public partial string Formula { get; set; } = "";
    /// <summary>What is wrong with <see cref="Formula"/>, or null.</summary>
    [ObservableProperty] public partial string? FormulaError { get; private set; }
    public string FormulaHint => "Use t (seconds since the start), bass, mid, treble, level, beat."
        + (Unit.Length > 0 ? " The result is the value as it is saved: 0 to 1 across the installation, or meters if the effect is saved in meters." : "")
        + " Ctrl+Space lists every name.";

    // Runs before the slider hears of the new value, so the range is wide enough when it does.
    partial void OnValueChanged(double value)
    {
        if (value < Min) Min = value;
        if (value > Max) Max = value;
        Store();
    }

    partial void OnKindChanged(ParamKind value)
    {
        if (_loading) return;
        if (value == ParamKind.Keyframes && Keys.Count == 0)
            Keys.Add(new KeyframeViewModel(0, Value, Store));
        if (value == ParamKind.Music && MusicMin == MusicMax) (MusicMin, MusicMax) = (Min, Value);
        if (value == ParamKind.Formula && string.IsNullOrWhiteSpace(Formula))
            Formula = _fromDisplay(Value).ToString("0.######", CultureInfo.InvariantCulture); // the constant, so nothing jumps
        Store();
    }

    partial void OnInputChanged(MusicInput value) => Store();
    partial void OnMusicMinChanged(double value) => Store();
    partial void OnMusicMaxChanged(double value) => Store();
    partial void OnFormulaChanged(string value) => Store();

    [RelayCommand]
    private void AddKey()
    {
        var last = Keys.MaxBy(k => k.Time);
        if (_inClip && last?.Time >= 100) // the end has one: between the last two
        {
            AddKeyAt((last.Time + Keys.Where(k => k.Time < last.Time).Select(k => k.Time).DefaultIfEmpty().Max()) / 2);
            return;
        }
        Keys.Add(new KeyframeViewModel(last == null ? 0 : _inClip ? 100 : last.Time + 1, last?.Value ?? Value, Store));
        Store();
    }

    /// <summary>A new key at <paramref name="time"/> (in the unit of the keys' times) with the value there is at that moment, going on as the key
    /// before it does; it becomes the picked one.</summary>
    [RelayCommand]
    private void AddKeyAt(double time)
    {
        if (!IsKeyframes || !double.IsFinite(time)) return;
        var before = Keys.Where(k => k.Time <= time).MaxBy(k => k.Time);
        float value = Keys.Count == 0 ? _fromDisplay(Value)
            : new KeyframeParam([.. Keys.Select(k => new Keyframe(k.Time, _fromDisplay(k.Value), k.Easing))]).Eval(new EffectContext { Geometry = null! }, time);
        SetKey(time, _toDisplay(value));
        var key = Keys.MinBy(k => Math.Abs(k.Time - time))!;
        if (before != null) key.Easing = before.Easing;
        SelectedKey = key;
    }

    /// <summary>Puts the list in time order (typing or dragging times can leave it in any other; the effect plays the keys
    /// by time, same times in list order).</summary>
    [RelayCommand]
    private void SortKeys()
    {
        var (sorted, selected) = (Keys.OrderBy(k => k.Time).ToList(), SelectedKey);
        for (int i = 0; i < sorted.Count; i++)
            if (!ReferenceEquals(Keys[i], sorted[i])) Keys.Move(Keys.IndexOf(sorted[i]), i);
        SelectedKey = selected; // a list that shows them lets go of one that moves
    }

    [RelayCommand]
    private void RemoveKey(KeyframeViewModel key)
    {
        if (Keys.Remove(key)) Store();
    }

    /// <summary>Gives the parameter <paramref name="value"/> (as it is stored, not as it is shown) at
    /// <paramref name="localTime"/> seconds since the effect started: a constant becomes that value; keyframes get it in the
    /// key at that time (within a millisecond) or in a new linear key there. A constant is stored exactly, not rounded
    /// as it is shown. Keys are put in time order.</summary>
    /// <returns>False for a formula or a music input: those are left alone.</returns>
    public bool SetAt(double localTime, float value)
    {
        if (!float.IsFinite(value) || !double.IsFinite(localTime)) return false;
        double shown = _toDisplay(value);
        switch (Kind)
        {
            case ParamKind.Constant:
                _exact = shown < Floor ? null : value;
                if (Value == shown) Store();
                else Value = shown;
                _exact = null;
                return true;
            case ParamKind.Keyframes:
                SetKey(localTime * PerSecond, shown);
                return true;
            default:
                return false;
        }
    }

    private void SetKey(double time, double shown)
    {
        if (Keys.FirstOrDefault(k => Math.Abs(k.Time - time) <= 0.001 * PerSecond) is { } key) key.Value = shown;
        else
        {
            Keys.Add(new KeyframeViewModel(time, shown, Store));
            SortKeys();
            Store();
        }
    }

    /// <summary>Writes the value as shown to the effect, e.g. after the unit it is stored in changed.</summary>
    public void Store()
    {
        if (_loading) return;
        MarkLast();
        // Raising a number comes back here and stores; the store below then repeats it with everything raised.
        if (Value < Floor) Value = Floor;
        foreach (var key in Keys)
            if (key.Value < Floor) key.Value = Floor;
        if (MusicMin < Floor) MusicMin = Floor;
        if (MusicMax < Floor) MusicMax = Floor;
        if (Value > Ceiling) Value = Ceiling;
        foreach (var key in Keys)
            if (key.Value > Ceiling) key.Value = Ceiling;
        if (MusicMin > Ceiling) MusicMin = Ceiling;
        if (MusicMax > Ceiling) MusicMax = Ceiling;
        var formula = Kind == ParamKind.Formula ? new ExpressionParam(Formula ?? "") : null;
        FormulaError = formula?.ErrorIn(_scope?.Invoke());
        ParamValue param = Kind switch
        {
            ParamKind.Keyframes => new KeyframeParam([.. Keys.Select(k => new Keyframe(k.Time / PerSecond, _fromDisplay(k.Value), k.Easing))],
                _inClip ? Seconds : _keysLength),
            ParamKind.Music => new MusicParam(Input, _fromDisplay(MusicMin), _fromDisplay(MusicMax)),
            ParamKind.Formula => formula!,
            _ => new ConstantParam(_exact ?? _fromDisplay(Value)),
        };
        // Not a number a show can hold: saving it and capturing it for undo would fail from then on. The show keeps what it had.
        if (param is ConstantParam { Value: var c } && !float.IsFinite(c) || param is MusicParam m && !(float.IsFinite(m.Min) && float.IsFinite(m.Max))) return;
        _store(param);
    }
}

/// <summary>#RRGGBB text for a color of three 0..1 channels.</summary>
public static class ColorText
{
    /// <summary>The brush for a swatch of a color written as #RRGGBB; none for other text.</summary>
    public static FuncValueConverter<string?, IBrush?> ToBrush { get; } = new(text =>
        TryParse(text, out var c) ? new ImmutableSolidColorBrush(Color.FromRgb((byte)Byte(c.R), (byte)Byte(c.G), (byte)Byte(c.B))) : null);

    /// <summary>The color as the screen shows it.</summary>
    public static Color Of(Rgb c) => Color.FromRgb((byte)Byte(c.R), (byte)Byte(c.G), (byte)Byte(c.B));

    public static string Hex(double r, double g, double b) => $"#{Byte(r):X2}{Byte(g):X2}{Byte(b):X2}";

    /// <summary>False for text that is not such a color.</summary>
    public static bool TryParse(string? text, out (double R, double G, double B) color)
    {
        color = default;
        if (text?.TrimStart('#') is not { Length: 6 } hex || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb)) return false;
        color = ((rgb >> 16) / 255.0, (rgb >> 8 & 255) / 255.0, (rgb & 255) / 255.0);
        return true;
    }

    private static int Byte(double channel) => (int)Math.Round(Math.Clamp(channel, 0, 1) * 255);
}

/// <summary>A color to set: three channels of 0..1, also as #RRGGBB. Every change goes to <c>store</c>.</summary>
public partial class ColorValueViewModel(string label, string? help, Rgb color, Action<Rgb> store) : ObservableObject
{
    public string Label => label;
    /// <summary>What the color is for, for the "?" beside it; null without.</summary>
    public string? Help => help;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Red { get; set; } = Math.Round(color.R, 3);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Green { get; set; } = Math.Round(color.G, 3);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Blue { get; set; } = Math.Round(color.B, 3);
    partial void OnRedChanged(double value) => StoreColor();
    partial void OnGreenChanged(double value) => StoreColor();
    partial void OnBlueChanged(double value) => StoreColor();

    /// <summary>The color as #RRGGBB; text that is not such a color is ignored.</summary>
    public string ColorHex
    {
        get => ColorText.Hex(Red, Green, Blue);
        set
        {
            if (ColorText.TryParse(value, out var c)) (Red, Green, Blue) = c;
        }
    }

    private void StoreColor()
    {
        // A channel typed outside 0..1 is brought back in; that comes back here.
        (Red, Green, Blue) = (NumberText.Clamp(Red, 0, 1), NumberText.Clamp(Green, 0, 1), NumberText.Clamp(Blue, 0, 1));
        store(new Rgb((float)Red, (float)Green, (float)Blue));
    }
}

/// <summary>One ball of a <see cref="Balls"/> effect: its color and its parameters.</summary>
public sealed class BallViewModel(int number, Rgb color, Action<Rgb> store) : ColorValueViewModel($"Ball {number}", null, color, store)
{
    /// <summary>"Ball 2 x" for a ball's parameter "2.x"; other names as they are.</summary>
    public static string ParamLabel(string name) =>
        name.IndexOf('.') is > 0 and var dot && int.TryParse(name.AsSpan(0, dot), out int k) && Balls.ParamNames.Contains(name[(dot + 1)..])
            ? $"Ball {k} {name[(dot + 1)..]}" : name;

    public static FuncValueConverter<string, string> ParamLabelConverter { get; } = new(name => ParamLabel(name ?? ""));

    /// <summary>Counted from 1, as in the parameter names.</summary>
    public int Number => number;
    public string Title => Label;
    /// <summary>x, y, z, radius, inner, softness, brightness.</summary>
    public List<ParamViewModel> Params { get; } = [];
}

/// <summary>The palette a use of a designed effect picks for one of the design's palette parameters.</summary>
public sealed class PaletteParamViewModel(string label, string? help, IReadOnlyList<PaletteChoice> choices, string name, Action<string> store) : ObservableObject
{
    private string _name = name;

    public string Label => label;
    public string? Help => help;
    public IReadOnlyList<PaletteChoice> Choices => choices;

    public PaletteChoice? SelectedPalette
    {
        get => choices.FirstOrDefault(p => p.Name == _name);
        set
        {
            if (value == null || value.Name == _name) return; // null: the list is being rebuilt
            _name = value.Name;
            store(_name);
            OnPropertyChanged();
        }
    }
}

public enum MaskKind { Slice, Box, Sphere, HeightBand, AngleSector, ChainRange, DeviceSet, Capability, DeviceGroup }

public sealed record DeviceOption(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class DeviceCheck(DeviceOption option, bool isOn, Action changed) : ObservableObject
{
    public DeviceOption Option => option;
    [ObservableProperty] public partial bool IsOn { get; set; } = isOn;
    partial void OnIsOnChanged(bool value) => changed();
}

/// <summary>A track a modifier may apply to, with its tick.</summary>
public sealed partial class TrackCheck(TrackViewModel track, bool isOn, Action changed) : ObservableObject
{
    public TrackViewModel Track => track;
    [ObservableProperty] public partial bool IsOn { get; set; } = isOn;
    partial void OnIsOnChanged(bool value) => changed();
}

public sealed partial class NumberField(string label, Action<NumberField> changed) : ObservableObject
{
    public string Label => label;
    [ObservableProperty] public partial double Value { get; set; }
    [ObservableProperty] public partial string Unit { get; set; } = "";
    partial void OnValueChanged(double value) => changed(this);
}

/// <summary>One mask of a layer. Numbers are shown in the display unit and kept as stored, so an edit converts only the
/// number that was edited.</summary>
public sealed partial class MaskItemViewModel : ObservableObject
{
    private const string Missing = " (not in this installation)";
    private readonly EditorContext _ctx;
    private readonly Action _changed;
    private readonly float[] _stored;
    private bool _loading = true;

    public MaskItemViewModel(Mask mask, EditorContext ctx, Action changed)
    {
        _ctx = ctx;
        _changed = changed;
        var devices = ctx.Installation?.Devices.Select(d => new DeviceOption(d.Id, d.Name)).ToList() ?? [];
        DeviceOption Device(string id) => devices.Find(d => d.Id == id) ?? new DeviceOption(id, id + Missing);
        string[] labels = [];
        switch (mask)
        {
            case SliceMask m:
                (Kind, Axis, Unit, _stored, labels) = (MaskKind.Slice, m.Axis, m.Unit, [m.Position, m.Thickness], ["Position", "Thickness"]);
                break;
            case BoxMask m:
                (Kind, Unit, _stored) = (MaskKind.Box, m.Unit, [m.Min.X, m.Min.Y, m.Min.Z, m.Max.X, m.Max.Y, m.Max.Z]);
                labels = ["Min X", "Min Y", "Min Z", "Max X", "Max Y", "Max Z"];
                break;
            case SphereMask m:
                (Kind, Unit, _stored) = (MaskKind.Sphere, m.Unit, [m.Center.X, m.Center.Y, m.Center.Z, m.Radius]);
                labels = ["Center X", "Center Y", "Center Z", "Radius"];
                break;
            case HeightBandMask m:
                (Kind, _stored, labels) = (MaskKind.HeightBand, [m.From, m.To], ["From height", "To height"]);
                break;
            case AngleSectorMask m:
                (Kind, _stored, labels) = (MaskKind.AngleSector, [m.FromRad, m.ToRad], ["From (°)", "To (°)"]);
                break;
            case ChainRangeMask m:
                (Kind, _stored, labels) = (MaskKind.ChainRange, [m.From, m.To], ["First LED", "Last LED"]);
                if (m.DeviceId is { Length: > 0 } id && devices.TrueForAll(d => d.Id != id)) devices.Add(Device(id));
                DeviceOptions = devices;
                SelectedDevice = devices.Find(d => d.Id == m.DeviceId);
                break;
            case DeviceSetMask m:
                (Kind, _stored) = (MaskKind.DeviceSet, []);
                var ids = m.DeviceIds ?? [];
                Devices = [.. devices.Concat(ids.Where(i => devices.TrueForAll(d => d.Id != i)).Select(Device))
                    .Select(d => new DeviceCheck(d, ids.Contains(d.Id), Changed))];
                break;
            case DeviceCapabilityMask m:
                (Kind, _stored) = (MaskKind.Capability, []);
                WhiteChannel = m.Required.HasFlag(DeviceCapability.WhiteChannel);
                FullColor = m.Required.HasFlag(DeviceCapability.FullColor);
                break;
            case DeviceGroupMask m:
                (Kind, _stored) = (MaskKind.DeviceGroup, []);
                Groups = [.. (ctx.Installation?.DeviceGroups.Keys ?? Enumerable.Empty<string>()).Append(m.GroupName ?? "").Distinct()];
                GroupName = m.GroupName ?? "";
                break;
            default:
                throw new ArgumentException($"No editor for {mask.GetType().Name}.", nameof(mask));
        }
        Fields = [.. labels.Select(l => new NumberField(l, FieldChanged))];
        Load();
    }

    /// <summary>A new mask of that kind with values that select something on any installation.</summary>
    public static Mask Default(MaskKind kind, Installation? inst) => kind switch
    {
        MaskKind.Slice => new SliceMask(Axis.Y, 0.5f, 0.2f),
        MaskKind.Box => new BoxMask(Vector3.Zero, Vector3.One),
        MaskKind.Sphere => new SphereMask(new Vector3(0.5f), 0.3f),
        MaskKind.HeightBand => new HeightBandMask(0f, 0.5f),
        MaskKind.AngleSector => new AngleSectorMask(-MathF.PI / 2, MathF.PI / 2),
        MaskKind.ChainRange => new ChainRangeMask(inst?.Devices.FirstOrDefault()?.Id ?? "", 0, 49),
        MaskKind.DeviceSet => new DeviceSetMask([]),
        MaskKind.Capability => new DeviceCapabilityMask(DeviceCapability.WhiteChannel),
        _ => new DeviceGroupMask(inst?.DeviceGroups.Keys.FirstOrDefault() ?? ""),
    };

    public MaskKind Kind { get; }
    public List<NumberField> Fields { get; }
    public IReadOnlyList<Axis> Axes => Enum.GetValues<Axis>();
    public IReadOnlyList<CoordinateUnit> Units => Enum.GetValues<CoordinateUnit>();

    public bool HasAxis => Kind == MaskKind.Slice;
    [ObservableProperty] public partial Axis Axis { get; set; }
    /// <summary>Slice, box and sphere carry the unit their numbers are stored in.</summary>
    public bool HasUnit => Kind is MaskKind.Slice or MaskKind.Box or MaskKind.Sphere;
    [ObservableProperty] public partial CoordinateUnit Unit { get; set; }

    public IReadOnlyList<DeviceOption>? DeviceOptions { get; }
    [ObservableProperty] public partial DeviceOption? SelectedDevice { get; set; }
    public IReadOnlyList<DeviceCheck>? Devices { get; }
    public bool IsCapability => Kind == MaskKind.Capability;
    [ObservableProperty] public partial bool WhiteChannel { get; set; }
    [ObservableProperty] public partial bool FullColor { get; set; }
    public IReadOnlyList<string>? Groups { get; }
    [ObservableProperty] public partial string GroupName { get; set; } = "";

    /// <summary>Something the user should know about this mask, or null.</summary>
    [ObservableProperty] public partial string? Hint { get; private set; }

    public Mask Build()
    {
        var s = _stored;
        return Kind switch
        {
            MaskKind.Slice => new SliceMask(Axis, s[0], s[1], Unit),
            MaskKind.Box => new BoxMask(new Vector3(s[0], s[1], s[2]), new Vector3(s[3], s[4], s[5]), Unit),
            MaskKind.Sphere => new SphereMask(new Vector3(s[0], s[1], s[2]), s[3], Unit),
            MaskKind.HeightBand => new HeightBandMask(s[0], s[1]),
            MaskKind.AngleSector => new AngleSectorMask(s[0], s[1]),
            MaskKind.ChainRange => new ChainRangeMask(SelectedDevice?.Id ?? "", (int)MathF.Round(s[0]), (int)MathF.Round(s[1])),
            MaskKind.DeviceSet => new DeviceSetMask([.. Devices!.Where(d => d.IsOn).Select(d => d.Option.Id)]),
            MaskKind.Capability => new DeviceCapabilityMask(
                (WhiteChannel ? DeviceCapability.WhiteChannel : 0) | (FullColor ? DeviceCapability.FullColor : 0)),
            _ => new DeviceGroupMask(GroupName),
        };
    }

    private Dim DimOf(int field) => Kind switch
    {
        MaskKind.Slice => (field == 0 ? Dim.X : Dim.SizeX) + (int)Axis,
        MaskKind.Box => Dim.X + field % 3,
        MaskKind.Sphere => field < 3 ? Dim.X + field : Dim.Length,
        MaskKind.HeightBand => Dim.Y,
        _ => Dim.None,
    };

    /// <summary>Shows the stored numbers in the display unit.</summary>
    private void Load()
    {
        _loading = true;
        for (int i = 0; i < Fields.Count; i++)
        {
            Fields[i].Value = Kind == MaskKind.AngleSector ? Math.Round(_stored[i] * 180 / Math.PI, 2) : _ctx.ToDisplay(_stored[i], Unit, DimOf(i));
            Fields[i].Unit = _ctx.UnitLabel(Unit, DimOf(i));
        }
        _loading = false;
        Hint = Kind switch
        {
            MaskKind.Sphere when Unit == CoordinateUnit.Percent =>
                "In percent this mask is stretched like the installation (an ellipsoid in the room). Use meters, or the Sphere effect, for a round one.",
            MaskKind.DeviceGroup when _ctx.Installation?.DeviceGroups.ContainsKey(GroupName) != true =>
                $"This installation has no device group '{GroupName}': the layer lights nothing here.",
            MaskKind.DeviceSet when Devices!.Any(d => d.IsOn && d.Option.Name.EndsWith(Missing, StringComparison.Ordinal)) =>
                "Devices that are not in this installation light nothing here.",
            MaskKind.ChainRange when SelectedDevice?.Name.EndsWith(Missing, StringComparison.Ordinal) != false =>
                "Pick a device of this installation.",
            _ => null,
        };
    }

    private float StoredOf(int field) => Kind == MaskKind.AngleSector
        ? (float)(Fields[field].Value * Math.PI / 180)
        : _ctx.FromDisplay(Fields[field].Value, Unit, DimOf(field));

    private void FieldChanged(NumberField field)
    {
        if (_loading) return;
        int i = Fields.IndexOf(field);
        _stored[i] = StoredOf(i);
        _changed();
    }

    /// <summary>The numbers stay as shown, so the mask stays where it is: they are stored in the new unit.</summary>
    partial void OnUnitChanged(CoordinateUnit value)
    {
        if (_loading) return;
        for (int i = 0; i < Fields.Count; i++) _stored[i] = StoredOf(i);
        Changed();
    }

    partial void OnAxisChanged(Axis value) => Changed();
    partial void OnSelectedDeviceChanged(DeviceOption? value) => Changed();
    partial void OnWhiteChannelChanged(bool value) => Changed();
    partial void OnFullColorChanged(bool value) => Changed();
    partial void OnGroupNameChanged(string value)
    {
        if (value == null) GroupName = ""; // the list clears its selection while it is rebuilt
        else Changed();
    }

    private void Changed()
    {
        if (_loading) return;
        Load();
        _changed();
    }
}

/// <summary>One layer of a scene: how it is combined, its effect's settings and its masks. Every edit goes to the
/// <see cref="Layer"/> at once (through <see cref="EditorContext.Edit"/>), so a running preview shows it.</summary>
public sealed partial class LayerViewModel : ObservableObject
{
    private static readonly Dictionary<Type, string> Names = EffectRegistry.All.ToDictionary(i => i.Create().GetType(), i => i.DisplayName);
    private readonly EditorContext _ctx;
    private readonly bool _loading = true;

    public LayerViewModel(Layer layer, EditorContext ctx)
    {
        Layer = layer;
        _ctx = ctx;
        var effect = layer.Content;
        Title = effect is DesignedEffectInstance use
            ? Design(use)?.Name ?? "Missing effect"
            : Names.GetValueOrDefault(effect.GetType(), effect is GroupInstanceEffect ? "Group copy" : effect.GetType().Name);
        (Priority, Blend, Opacity, Enabled, WhiteLight) = (layer.Priority, layer.Blend, Math.Round(layer.Opacity, 3), layer.Enabled, layer.WhiteLight);
        if (effect is ColorEffect color) (Red, Green, Blue) = (Math.Round(color.Color.R, 3), Math.Round(color.Color.G, 3), Math.Round(color.Color.B, 3));
        if (effect is PaletteEffect palette)
        {
            var known = ctx.Palettes;
            // In the designer: the design's palette parameters first, each with the colors of its default.
            var ofDesign = (ctx.Design?.Params ?? []).Where(p => p is { Name: not null, Type: DesignParamType.Palette }).Take(DesignedEffect.MaxParams)
                .Select(p => new PaletteChoice(PaletteEffect.ParamPrefix + p.Name, known.FirstOrDefault(k => k.Name == p.Palette)?.Stops ?? []) { Display = "parameter: " + p.Name });
            Palettes = [.. ofDesign.Concat(known).Append(new PaletteChoice(palette.PaletteName, [])).DistinctBy(p => p.Name)];
            PaletteName = palette.PaletteName;
        }
        if (effect is SphereEffect sphere) (Shell, StoredUnit) = (sphere.Shell, sphere.Unit);
        if (effect is Balls balls) StoredUnit = balls.Unit;
        if (effect is PlaneSweep sweep) Axis = sweep.Axis;
        if (effect is ExpressionEffect expression)
        {
            expression.UseScope(ctx.Design?.Scope); // in the designer: the errors are those among the design's parameters
            (Mode, Base, Channel1, Channel2, Channel3) = (expression.Mode, expression.Base ?? "", expression.Channel1, expression.Channel2, expression.Channel3);
        }
        ChannelCatalog = ctx.ChannelCatalog;
        foreach (var mask in Flatten(layer.Mask)) Masks.Add(new MaskItemViewModel(mask, ctx, MasksChanged));
        _loading = false;
        BuildParams();

        static IEnumerable<Mask> Flatten(Mask? mask) =>
            mask is AllMask all ? (all.Masks ?? []).SelectMany(Flatten) : mask == null ? [] : [mask];
    }

    public Layer Layer { get; }
    public string Title { get; }

    /// <summary>A use of a designed effect: the panel shows the design's parameters and nothing of what is inside it.</summary>
    public bool IsDesign => Layer.Content is DesignedEffectInstance;
    /// <summary>The use points at a design the show does not have: it draws nothing.</summary>
    public bool IsMissingDesign => Layer.Content is DesignedEffectInstance use && Design(use) == null;
    /// <summary>The values of a use for the design's color parameters. Its numbers are in <see cref="Params"/>.</summary>
    public ObservableCollection<ColorValueViewModel> DesignColors { get; } = [];
    /// <summary>The palettes a use picked for the design's palette parameters.</summary>
    public ObservableCollection<PaletteParamViewModel> DesignPalettes { get; } = [];

    private DesignedEffect? Design(DesignedEffectInstance use) => _ctx.Show.Designs?.Find(d => d?.Id == use.DefinitionId);

    /// <summary>Opens the design of this use in the designer.</summary>
    [RelayCommand(CanExecute = nameof(CanEditDesign))]
    private void EditDesign() => _ctx.EditDesign?.Invoke(((DesignedEffectInstance)Layer.Content).DefinitionId);

    private bool CanEditDesign() => IsDesign && !IsMissingDesign;
    public IReadOnlyList<BlendMode> Blends => Enum.GetValues<BlendMode>();
    public IReadOnlyList<CoordinateUnit> Units => Enum.GetValues<CoordinateUnit>();
    public IReadOnlyList<ExpressionMode> Modes => Enum.GetValues<ExpressionMode>();
    public IReadOnlyList<MaskKind> MaskKinds => Enum.GetValues<MaskKind>();

    /// <summary>Higher draws on top; list order on ties.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PriorityText))] public partial int Priority { get; set; }
    /// <summary>Nothing for the usual 0, else "priority 3": the layer row shows only what is not the usual.</summary>
    public string PriorityText => Priority == 0 ? "" : $"priority {Priority}";
    [ObservableProperty] public partial BlendMode Blend { get; set; }
    [ObservableProperty] public partial double Opacity { get; set; }
    [ObservableProperty] public partial bool Enabled { get; set; }
    partial void OnPriorityChanged(int value) => Set(() => Layer.Priority = value);
    partial void OnBlendChanged(BlendMode value) => Set(() => Layer.Blend = value);
    partial void OnOpacityChanged(double value)
    {
        if (NumberText.Clamp(value, 0, 1) is var inRange && inRange != value) Opacity = inRange; // comes back here
        else Set(() => Layer.Opacity = (float)value);
    }
    partial void OnEnabledChanged(bool value) => Set(() => Layer.Enabled = value);
    /// <summary>White light instead of colors: every LED keeps its brightness, and devices with white LEDs use those.</summary>
    [ObservableProperty] public partial bool WhiteLight { get; set; }
    partial void OnWhiteLightChanged(bool value) => Set(() => Layer.WhiteLight = value);

    /// <summary>How long the clip lasts whose effect this is; 0 for a layer of a scene.</summary>
    public double Seconds => _ctx.HasLength ? _ctx.ClipSeconds : 0;

    /// <summary>What is edited plays for another length now (<see cref="EditorContext.ClipSeconds"/>): the key strips span it.</summary>
    public void SpanChanged()
    {
        foreach (var p in Params.Concat(Balls.SelectMany(b => b.Params))) p.Span = _ctx.ClipSeconds;
    }

    /// <summary>All parameters but a ball's; <see cref="ShapeParams"/> and <see cref="PositionParams"/> are these in two parts.</summary>
    public ObservableCollection<ParamViewModel> Params { get; } = [];
    /// <summary>The parameters that are not the position.</summary>
    [ObservableProperty] public partial IReadOnlyList<ParamViewModel> ShapeParams { get; private set; } = [];
    /// <summary>The center (x, y, z), where the effect has one. A ball's is with the ball.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPosition))] public partial IReadOnlyList<ParamViewModel> PositionParams { get; private set; } = [];
    public bool HasPosition => PositionParams.Count > 0;
    /// <summary>Whether there is anything about the effect itself to set.</summary>
    public bool HasEffectSection => HasUnit || HasAxis || ShapeParams.Count > 0;

    public bool HasColor => Layer.Content is ColorEffect;
    public bool HasColorSection => HasColor || Palettes != null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Red { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Green { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Blue { get; set; }
    partial void OnRedChanged(double value) => StoreColor();
    partial void OnGreenChanged(double value) => StoreColor();
    partial void OnBlueChanged(double value) => StoreColor();

    /// <summary>The color as #RRGGBB; text that is not such a color is ignored.</summary>
    public string ColorHex
    {
        get => ColorText.Hex(Red, Green, Blue);
        set
        {
            if (ColorText.TryParse(value, out var c)) (Red, Green, Blue) = c;
        }
    }

    private void StoreColor()
    {
        // A channel typed outside 0..1 is brought back in; that comes back here.
        (Red, Green, Blue) = (NumberText.Clamp(Red, 0, 1), NumberText.Clamp(Green, 0, 1), NumberText.Clamp(Blue, 0, 1));
        Set(() => ((ColorEffect)Layer.Content).Color = new Rgb((float)Red, (float)Green, (float)Blue));
    }

    /// <summary>The show's palettes, then the built-in ones; null if the effect takes no palette.</summary>
    public IReadOnlyList<PaletteChoice>? Palettes { get; }
    /// <summary>The name of the effect's palette, as it is saved.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedPalette))] public partial string? PaletteName { get; set; }
    /// <summary>The entry of <see cref="Palettes"/> for <see cref="PaletteName"/>.</summary>
    public PaletteChoice? SelectedPalette
    {
        get => Palettes?.FirstOrDefault(p => p.Name == PaletteName);
        set
        {
            if (value != null) PaletteName = value.Name; // null: the list is being rebuilt
        }
    }
    partial void OnPaletteNameChanged(string? value)
    {
        if (value != null) Set(() => ((PaletteEffect)Layer.Content).PaletteName = value); // null: the list is being rebuilt
    }

    public bool IsSphere => Layer.Content is SphereEffect;
    /// <summary>Light only a shell around the surface. Its thickness is the softness, so that is kept above zero.</summary>
    [ObservableProperty] public partial bool Shell { get; set; }
    /// <summary>A sphere and balls choose the unit their centers and radii are saved in.</summary>
    public bool HasUnit => Layer.Content is SphereEffect or Effects.Balls;
    /// <summary>The unit center and radius are saved in (percent carries over to other installations).</summary>
    [ObservableProperty] public partial CoordinateUnit StoredUnit { get; set; }

    partial void OnShellChanged(bool value)
    {
        if (_loading) return;
        _ctx.Edit(() =>
        {
            ((SphereEffect)Layer.Content).Shell = value;
            FloorSoftness(); // with the tick, one change to the show
        });
    }

    /// <summary>The numbers stay as shown, so the sphere or ball stays where it is: they are stored in the new unit.
    /// A formula is not a number to convert: it stays as written.</summary>
    partial void OnStoredUnitChanged(CoordinateUnit value)
    {
        if (_loading) return;
        // One change to the show, however many numbers there are (a full set of balls has hundreds).
        var changes = _batch = [];
        try
        {
            foreach (var p in Params.Concat(Balls.SelectMany(b => b.Params))) p.Store();
        }
        finally { _batch = null; }
        _ctx.Edit(() =>
        {
            if (Layer.Content is SphereEffect sphere) sphere.Unit = value;
            else ((Balls)Layer.Content).Unit = value;
            foreach (var change in changes) change();
            BuildParams(); // unit labels; what that stores (a shell's softness) is part of this change
        });
    }

    /// <summary>While set, parameter values are collected here instead of going to the show one by one.</summary>
    private List<Action>? _batch;

    public bool IsBalls => Layer.Content is Balls;
    /// <summary>The balls of a <see cref="Effects.Balls"/> effect; their parameters are here, not in <see cref="Params"/>.</summary>
    public ObservableCollection<BallViewModel> Balls { get; } = [];

    // What a new ball starts as, so it can be told from the ones before it.
    private static readonly Rgb[] BallColors = [new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), new(1, 1, 0), new(0, 1, 1), new(1, 0, 1)];

    [RelayCommand(CanExecute = nameof(CanAddBall))]
    private void AddBall()
    {
        var balls = (Balls)Layer.Content;
        _ctx.Edit(() => balls.AddBall(BallColors[Math.Max(0, balls.Colors.Count - 1) % BallColors.Length]));
        BuildParams();
        _ctx.ParamsChanged?.Invoke();
    }

    private bool CanAddBall() => Layer.Content is Balls { Colors.Count: < Effects.Balls.MaxBalls };

    /// <summary>Removes that ball, or the last one without a ball; the balls after it move up a number. One always stays.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveBall))]
    private void RemoveBall(BallViewModel? ball)
    {
        var balls = (Balls)Layer.Content;
        int k = ball?.Number ?? balls.Colors.Count;
        _ctx.Edit(() => balls.RemoveBall(k));
        BuildParams();
        _ctx.ParamsChanged?.Invoke();
    }

    private bool CanRemoveBall(BallViewModel? ball) => Layer.Content is Balls { Colors.Count: > 1 };

    private void FloorSoftness()
    {
        if (Params.FirstOrDefault(p => p.Name == "softness") is not { } softness) return;
        softness.Floor = Shell ? 0.05 : double.NegativeInfinity;
        if (Shell) softness.Store(); // raises what is below the floor, whatever kind of value it is
    }

    /// <summary>The direction a Plane Sweep moves along.</summary>
    public bool HasAxis => Layer.Content is PlaneSweep;
    public IReadOnlyList<Axis> Axes => Enum.GetValues<Axis>();
    [ObservableProperty] public partial Axis Axis { get; set; }
    partial void OnAxisChanged(Axis value) => Set(() => ((PlaneSweep)Layer.Content).Axis = value);

    public bool IsExpression => Layer.Content is ExpressionEffect;
    /// <summary>The names the base and the channels may use, for the boxes they are typed in. Kept here and only
    /// replaced by <see cref="UseCatalogs"/>, so typing a formula builds none.</summary>
    [ObservableProperty] public partial ExpressionCatalog ChannelCatalog { get; private set; }

    /// <summary>The design's parameters changed in a way that keeps the formulas as they are (a description): the boxes
    /// list them as they are now.</summary>
    public void UseCatalogs()
    {
        ChannelCatalog = _ctx.ChannelCatalog;
        if (IsDesign) return; // the values of a use are no formulas of the design
        foreach (var p in Params.Concat(Balls.SelectMany(b => b.Params))) p.FormulaCatalog = _ctx.FormulaCatalog;
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Channel1Label), nameof(Channel2Label), nameof(Channel3Label))]
    public partial ExpressionMode Mode { get; set; }
    /// <summary>"RGB" and "HSV": the modes as the combo shows them.</summary>
    public static FuncValueConverter<ExpressionMode, string> ModeText { get; } = new(m => m.ToString().ToUpperInvariant());
    /// <summary>"m" and "% of installation": the units a position is saved in, as the combos show them.</summary>
    public static FuncValueConverter<CoordinateUnit, string> UnitText { get; } = new(u => u == CoordinateUnit.Percent ? "% of installation" : "m");
    /// <summary>What each channel box is: the mode says it.</summary>
    public string Channel1Label => Mode == ExpressionMode.Hsv ? "Hue" : "Red";
    public string Channel2Label => Mode == ExpressionMode.Hsv ? "Saturation" : "Green";
    public string Channel3Label => Mode == ExpressionMode.Hsv ? "Brightness" : "Blue";
    /// <summary>Optional: evaluated first for every LED; the channels read its value as <c>b</c>. Empty for none.</summary>
    [ObservableProperty] public partial string Base { get; set; } = "";
    public string? BaseError => (Layer.Content as ExpressionEffect)?.BaseError;
    partial void OnBaseChanged(string value) => SetChannel(e => e.Base = value, nameof(BaseError));
    [ObservableProperty] public partial string Channel1 { get; set; } = "";
    [ObservableProperty] public partial string Channel2 { get; set; } = "";
    [ObservableProperty] public partial string Channel3 { get; set; } = "";
    /// <summary>What is wrong with each expression, or null. A broken channel renders as 0 and is saved as written.</summary>
    public string? Error1 => (Layer.Content as ExpressionEffect)?.Errors[0];
    public string? Error2 => (Layer.Content as ExpressionEffect)?.Errors[1];
    public string? Error3 => (Layer.Content as ExpressionEffect)?.Errors[2];
    partial void OnModeChanged(ExpressionMode value) => Set(() => ((ExpressionEffect)Layer.Content).Mode = value);
    partial void OnChannel1Changed(string value) => SetChannel(e => e.Channel1 = value, nameof(Error1));
    partial void OnChannel2Changed(string value) => SetChannel(e => e.Channel2 = value, nameof(Error2));
    partial void OnChannel3Changed(string value) => SetChannel(e => e.Channel3 = value, nameof(Error3));

    private void SetChannel(Action<ExpressionEffect> set, string error)
    {
        if (_loading) return;
        _ctx.Edit(() => set((ExpressionEffect)Layer.Content), (Layer, error));
        OnPropertyChanged(error);
    }

    public ObservableCollection<MaskItemViewModel> Masks { get; } = [];
    [ObservableProperty] public partial MaskKind NewMaskKind { get; set; }

    /// <summary>Adds a mask of <see cref="NewMaskKind"/>. Several masks combine: an LED must pass all of them.</summary>
    [RelayCommand]
    private void AddMask()
    {
        Masks.Add(new MaskItemViewModel(MaskItemViewModel.Default(NewMaskKind, _ctx.Installation), _ctx, MasksChanged));
        StoreMasks(null);
    }

    [RelayCommand]
    private void RemoveMask(MaskItemViewModel mask)
    {
        if (Masks.Remove(mask)) StoreMasks(null);
    }

    /// <summary>A mask was edited.</summary>
    private void MasksChanged() => StoreMasks(nameof(Masks));

    private void StoreMasks(string? what)
    {
        Mask[] masks = [.. Masks.Select(m => m.Build())];
        Set(() => Layer.Mask = masks.Length switch { 0 => null, 1 => masks[0], _ => new AllMask(masks) }, what);
        if (!_loading) _ctx.MasksChanged?.Invoke();
    }

    /// <param name="what">The property that changed: changing it again shortly after is the same undo step. Null for a
    /// change that is always a step of its own.</param>
    private void Set(Action change, [CallerMemberName] string? what = "")
    {
        if (!_loading) _ctx.Edit(change, what == null ? null : (Layer, what));
    }

    private void BuildParams()
    {
        var effect = Layer.Content;
        Params.Clear();
        Balls.Clear();
        if (effect is DesignedEffectInstance use)
        {
            BuildDesignParams(use);
            return;
        }
        var centers = new HashSet<string>(); // the parameters that are a coordinate of the center
        if (effect is Balls balls)
            for (int k = 1; k <= balls.Colors.Count; k++)
            {
                int index = k - 1;
                var ball = new BallViewModel(k, balls.Colors[index], color => _ctx.Edit(() => balls.Colors[index] = color, (balls, index)));
                foreach (string name in Effects.Balls.ParamNames) ball.Params.Add(Param($"{k}.{name}", name));
                Balls.Add(ball);
            }
        var ofBalls = Balls.SelectMany(b => b.Params).Select(p => p.Name).ToHashSet();
        foreach (string name in effect.Params.Keys.Where(n => !ofBalls.Contains(n)).Order()) Params.Add(Param(name, name));
        PositionParams = [.. Params.Where(p => centers.Contains(p.Name))];
        ShapeParams = [.. Params.Except(PositionParams)];
        OnPropertyChanged(nameof(HasEffectSection));
        FloorSoftness();
        AddBallCommand.NotifyCanExecuteChanged();
        RemoveBallCommand.NotifyCanExecuteChanged();

        ParamViewModel Param(string name, string label)
        {
            // Centers and radii are coordinates: a sphere's and a ball's in the effect's own unit, the center of a pulse,
            // ripples or burst always in percent.
            var dim = label switch { "x" => Dim.X, "y" => Dim.Y, "z" => Dim.Z, "radius" or "inner" => Dim.Length, _ => Dim.None };
            if (effect is not (SphereEffect or Effects.Balls) && (dim == Dim.Length || effect is not (SpherePulse or Ripples or BeatBurst))) dim = Dim.None;
            if (dim is Dim.X or Dim.Y or Dim.Z) centers.Add(name);
            // StoredUnit is the effect's unit, and already the new one while a change of unit is being stored.
            CoordinateUnit Stored() => HasUnit ? StoredUnit : CoordinateUnit.Percent;
            void Store(ParamValue v)
            {
                void Change() => effect.Params[name] = v;
                if (_batch is { } batch) batch.Add(Change);
                else _ctx.Edit(Change, (effect, name));
            }
            // What a new effect of this kind has there (a ball's: what the first ball of a new one has).
            float Default() => EffectRegistry.All.Select(i => i.Create()).FirstOrDefault(e => e.GetType() == effect.GetType())
                ?.Params.GetValueOrDefault(effect is Effects.Balls ? "1." + label : name) is ConstantParam c ? c.Value : 0f;
            return new ParamViewModel(name, effect.Params.GetValueOrDefault(name), Store,
                v => _ctx.ToDisplay(v, Stored(), dim), v => _ctx.FromDisplay(v, Stored(), dim), label == "brightness" ? (0, 1) : _ctx.Range(Stored(), dim), _ctx.UnitLabel(Stored(), dim), ParamViewModel.Humanize(label), Default,
                () => _ctx.Design?.Scope, Seconds)
            {
                Span = _ctx.ClipSeconds,
                Help = ParamHelp.For(label), // by the key: "colorSpeed", not the words made of it
                FormulaUnit = dim == Dim.None ? "" : Stored() == CoordinateUnit.Percent ? "0–1" : "m",
                FormulaCatalog = _ctx.FormulaCatalog,
            };
        }
    }

    /// <summary>The parameters the design defines, with the values of this use (the design's defaults where it has none).
    /// A value is stored with the use the first time it is set.</summary>
    private void BuildDesignParams(DesignedEffectInstance use)
    {
        static string Shown(DesignParam p) => p.Label.Length > 0 ? p.Label : ParamViewModel.Humanize(p.Name);
        DesignColors.Clear();
        DesignPalettes.Clear();
        var palettes = _ctx.Palettes;
        foreach (var p in (Design(use)?.Params ?? []).Where(p => p?.Name != null).Take(DesignedEffect.MaxParams))
        {
            string name = p.Name;
            string? help = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description;
            switch (p.Type)
            {
                case DesignParamType.Number:
                    bool ranged = p.Min < p.Max; // only then the use's value is kept inside (as it is rendered)
                    Params.Add(new ParamViewModel(name, Inside(use.Params.GetValueOrDefault(name) ?? new ConstantParam(p.Default), p),
                        v => _ctx.Edit(() => use.Params[name] = v, (use, name)), range: ranged ? (p.Min, p.Max) : null, unit: p.Unit ?? "", label: p.Label.Length > 0 ? p.Label : null,
                        fallback: () => p.Default, clipSeconds: Seconds)
                    {
                        Span = _ctx.ClipSeconds, Help = help, Step = p.Step > 0 ? p.Step : 0.01,
                        Floor = ranged ? p.Min : double.NegativeInfinity, Ceiling = ranged ? p.Max : double.PositiveInfinity,
                    });
                    break;
                case DesignParamType.Color:
                    DesignColors.Add(new ColorValueViewModel(Shown(p), help, use.Colors.TryGetValue(name, out var own) ? own : p.Color,
                        color => _ctx.Edit(() => use.Colors[name] = color, (use, name))));
                    break;
                default:
                    string chosen = use.Palettes.GetValueOrDefault(name) ?? p.Palette ?? "";
                    DesignPalettes.Add(new PaletteParamViewModel(Shown(p), help, [.. palettes.Append(new PaletteChoice(chosen, [])).DistinctBy(c => c.Name)], chosen,
                        palette => _ctx.Edit(() => use.Palettes[name] = palette, (use, name))));
                    break;
            }
        }
        PositionParams = [];
        ShapeParams = [];
        OnPropertyChanged(nameof(HasEffectSection));

        // What the editor shows for a value: brought into the parameter's range, as the use is rendered. The show keeps
        // what it holds until the value is edited.
        static ParamValue Inside(ParamValue value, DesignParam p)
        {
            if (!(p.Min < p.Max)) return value;
            float In(float v) => Math.Clamp(v, p.Min, p.Max);
            return value switch
            {
                ConstantParam c => new ConstantParam(In(c.Value)),
                KeyframeParam k => k with { Keys = [.. k.Keys.Select(key => key with { Value = In(key.Value) })] },
                MusicParam m => new MusicParam(m.Input, In(m.Min), In(m.Max)),
                _ => value,
            };
        }
    }
}
