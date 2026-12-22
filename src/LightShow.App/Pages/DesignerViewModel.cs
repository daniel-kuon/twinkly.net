using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>One parameter of a designed effect in the designer. Every edit goes to the <see cref="DesignParam"/> at once,
/// as an edit of the show; what cannot be stored (a name that is taken, a range without room) is said and left out.</summary>
public sealed partial class DesignParamViewModel : ObservableObject
{
    private readonly DesignParam _param;
    private readonly DesignedEffect _design;
    private readonly Show _show;
    private readonly Action<object?, Action> _operation;
    private readonly Action<bool> _changed;
    private readonly Action? _described;
    private readonly bool _loading = true;

    public DesignParamViewModel(DesignParam param, DesignedEffect design, Show show, Action<object?, Action> operation, Action<bool> changed,
        IReadOnlyList<PaletteChoice> palettes, Action? described = null)
    {
        (_param, _design, _show, _operation, _changed, _described) = (param, design, show, operation, changed, described);
        (Name, Label, Description, Type, Unit) = (param.Name ?? "", param.Label ?? "", param.Description ?? "", param.Type, param.Unit ?? "");
        (Default, Min, Max, Step) = (Math.Round(param.Default, 5), Math.Round(param.Min, 5), Math.Round(param.Max, 5), Math.Round(param.Step, 5));
        Palettes = [.. palettes.Append(new PaletteChoice(param.Palette ?? "", [])).DistinctBy(p => p.Name)];
        NameError = ParamScope.CheckName(Name, Others); // a name from a damaged file is shown with what is wrong with it
        RangeError = Min < Max ? null : NoRoom;
        _loading = false;
    }

    private const string NoRoom = "Min must be below max.";

    public DesignParam Param => _param;
    private IEnumerable<string> Others => _design.Params.Where(p => p != null && p != _param).Select(p => p.Name ?? "");

    /// <summary>The name formulas use. One that is not allowed is not stored: <see cref="NameError"/> says why.</summary>
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string? NameError { get; private set; }

    partial void OnNameChanged(string value)
    {
        if (_loading) return;
        value ??= "";
        NameError = ParamScope.CheckName(value, Others);
        if (NameError != null || value == _param.Name) return;
        // Formulas and uses can only refer to a name that is one and is the first of its spelling: then they are carried along.
        string from = _param.Name ?? "";
        bool referable = ParamScope.CheckName(from, []) == null && _design.Params.Find(p => p?.Name == from) == _param;
        _operation(null, () =>
        {
            if (referable) _show.RenameDesignParam(_design, from, value);
            else _param.Name = value;
        });
        _changed(true);
    }

    /// <summary>The name the uses show; empty shows <see cref="Name"/>.</summary>
    [ObservableProperty] public partial string Label { get; set; }
    partial void OnLabelChanged(string value) => Describe(() => _param.Label = value ?? "", nameof(Label));
    [ObservableProperty] public partial string Description { get; set; }
    partial void OnDescriptionChanged(string value) => Describe(() => _param.Description = value ?? "", nameof(Description));

    /// <summary>Stores what the formula boxes show beside the parameter's name in their lists (the description, or the
    /// label while there is none), and has them read it again. The view sets both when the box is left or Enter is
    /// pressed, not per key.</summary>
    private void Describe(Action change, string what)
    {
        Store(change, what);
        if (!_loading) _described?.Invoke();
    }

    public IReadOnlyList<DesignParamType> Types { get; } = Enum.GetValues<DesignParamType>();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsNumber), nameof(IsColor), nameof(IsPalette))] public partial DesignParamType Type { get; set; }
    public bool IsNumber => Type == DesignParamType.Number;
    public bool IsColor => Type == DesignParamType.Color;
    public bool IsPalette => Type == DesignParamType.Palette;

    partial void OnTypeChanged(DesignParamType value)
    {
        if (_loading) return;
        _operation(null, () => _param.Type = value);
        _changed(true); // formulas that read it as the other type show its name as unknown
    }

    // ----- number -----

    [ObservableProperty] public partial double Default { get; set; }
    [ObservableProperty] public partial double Min { get; set; }
    [ObservableProperty] public partial double Max { get; set; }
    [ObservableProperty] public partial double Step { get; set; }
    [ObservableProperty] public partial string Unit { get; set; }
    /// <summary>Why <see cref="Min"/> and <see cref="Max"/> as typed are not stored; null when they are.</summary>
    [ObservableProperty] public partial string? RangeError { get; private set; }

    partial void OnMinChanged(double value) => StoreRange();
    partial void OnMaxChanged(double value) => StoreRange();

    private void StoreRange()
    {
        if (_loading) return;
        RangeError = Min < Max ? null : NoRoom; // also when one is no number
        if (RangeError != null) return;
        // A default the new range leaves outside moves with it, in the same undo step.
        double inside = double.IsFinite(Default) ? Math.Clamp(Default, Min, Max) : Math.Clamp(_param.Default, Min, Max);
        Store(() => (_param.Min, _param.Max, _param.Default) = ((float)Min, (float)Max, (float)inside), "Range");
        Default = inside; // stored already: only shown
    }

    partial void OnDefaultChanged(double value) => StoreDefault();

    private void StoreDefault()
    {
        if (_loading || !double.IsFinite(Default)) return;
        double inside = RangeError == null ? Math.Clamp(Default, Min, Max) : Default;
        if (inside != Default) Default = inside; // comes back here
        else if ((float)inside != _param.Default) Store(() => _param.Default = (float)inside, nameof(Default));
    }

    partial void OnStepChanged(double value)
    {
        if (double.IsFinite(value) && value > 0) Store(() => _param.Step = (float)value, nameof(Step));
    }

    partial void OnUnitChanged(string value) => Store(() => _param.Unit = value ?? "", nameof(Unit));

    // ----- color, palette -----

    /// <summary>The default color as #RRGGBB; text that is not such a color is ignored.</summary>
    public string ColorHex
    {
        get => ColorText.Hex(_param.Color.R, _param.Color.G, _param.Color.B);
        set
        {
            if (ColorText.TryParse(value, out var c)) Store(() => _param.Color = new Rgb((float)c.R, (float)c.G, (float)c.B), nameof(ColorHex));
            OnPropertyChanged();
        }
    }

    /// <summary>The show's palettes, then the built-in ones.</summary>
    public IReadOnlyList<PaletteChoice> Palettes { get; }

    public PaletteChoice? DefaultPalette
    {
        get => Palettes.FirstOrDefault(p => p.Name == _param.Palette);
        set
        {
            if (value != null) Store(() => _param.Palette = value.Name, nameof(DefaultPalette)); // null: the list is being rebuilt
            OnPropertyChanged();
        }
    }

    /// <param name="what">Changing the same value again shortly after is the same undo step.</param>
    private void Store(Action change, string what)
    {
        if (!_loading) _operation((_param, what), change);
    }
}

/// <summary>The designer's own part of a designed effect: its name, its description and the parameters its uses may
/// set. The layers are edited by the scene editor around it (<see cref="EffectTestViewModel"/>).</summary>
public sealed partial class DesignerViewModel : ObservableObject
{
    private readonly DesignedEffect _design;
    private readonly Show _show;
    private readonly Action<object?, Action> _operation;
    private readonly Action<bool> _changed;
    private readonly Action? _described;
    private readonly IReadOnlyList<PaletteChoice> _palettes;
    private readonly bool _loading = true;

    /// <param name="operation">Runs a change to the show as one undo step; changes with the same first argument that
    /// follow each other closely join (null: always a step of its own).</param>
    /// <param name="changed">Called after a change: with true if names or types of parameters changed (the formulas
    /// of the layers are to be shown again), with false if the effect list is to be read again.</param>
    /// <param name="palettes">The palettes a palette parameter's default is picked from.</param>
    /// <param name="described">Called after the label or the description of a parameter changed: the formula boxes
    /// list them. Nothing else follows those.</param>
    public DesignerViewModel(DesignedEffect design, Show show, Action<object?, Action> operation, Action<bool> changed, IReadOnlyList<PaletteChoice> palettes,
        Action? described = null)
    {
        (_design, _show, _operation, _changed, _palettes, _described) = (design, show, operation, changed, palettes, described);
        (Name, Description) = (design.Name ?? "", design.Description ?? "");
        design.Params ??= [];
        foreach (var p in design.Params.Where(p => p != null)) Params.Add(Item(p));
        _loading = false;
    }

    /// <summary>The name in the effect list. An empty one, or one another effect of the show has (case ignored), is not
    /// stored: <see cref="NameError"/> says why.</summary>
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string? NameError { get; private set; }

    partial void OnNameChanged(string value)
    {
        if (_loading) return;
        string name = (value ?? "").Trim();
        NameError = name.Length == 0 ? "Give the effect a name."
            : _show.Designs.Any(d => d != null && d != _design && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) ? $"Another effect is already called '{name}'."
            : null;
        if (NameError == null && name != _design.Name) Store(() => _design.Name = name, nameof(Name)); // the name it has is no undo step
    }

    [ObservableProperty] public partial string Description { get; set; }
    partial void OnDescriptionChanged(string value) => Store(() => _design.Description = value ?? "", nameof(Description));

    private void Store(Action change, string what)
    {
        if (_loading) return;
        _operation((_design, what), change);
        _changed(false);
    }

    public ObservableCollection<DesignParamViewModel> Params { get; } = [];

    private DesignParamViewModel Item(DesignParam p) => new(p, _design, _show, _operation, _changed, _palettes, _described);

    /// <summary>Adds a parameter of that type, named "value", "color" or "palette", or the first free of "value2", "value3", …</summary>
    [RelayCommand(CanExecute = nameof(CanAddParam))]
    private void AddParam(DesignParamType type)
    {
        string stem = type switch { DesignParamType.Number => "value", DesignParamType.Color => "color", _ => "palette" }, name = stem;
        for (int n = 2; ParamScope.CheckName(name, _design.Params.Where(p => p != null).Select(p => p.Name ?? "")) != null; n++) name = $"{stem}{n}";
        var param = new DesignParam { Name = name, Type = type, Default = 0.5f, Min = 0, Max = 1, Step = 0.01f };
        _operation(null, () => _design.Params.Add(param));
        Params.Add(Item(param));
        AddParamCommand.NotifyCanExecuteChanged();
        _changed(true);
    }

    private bool CanAddParam(DesignParamType type) => _design.Params.Count < DesignedEffect.MaxParams;

    [RelayCommand]
    private void RemoveParam(DesignParamViewModel p)
    {
        if (!Params.Remove(p)) return;
        _operation(null, () => _design.Params.Remove(p.Param));
        AddParamCommand.NotifyCanExecuteChanged();
        _changed(true); // formulas that read it show its name as unknown
    }
}
