using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    public Installation? Installation { get; set; }
    /// <summary>Null without an installation or while it has no size (not scanned): then nothing can be converted and
    /// numbers are shown in the unit they are stored in.</summary>
    public LedGeometry? Geometry { get; set; }

    /// <summary>Runs a change to the show while no frame is being rendered.</summary>
    public void Edit(Action change) => edit(change);

    /// <summary>Called after a layer's masks changed, e.g. to check again which devices the show refers to.</summary>
    public Action? MasksChanged { get; set; }

    public IReadOnlyList<string> PaletteNames =>
        [.. Show.Palettes.Select(p => p.Name).Concat(Palette.BuiltIn.Select(p => p.Name)).Distinct()];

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

public enum ParamKind { Constant, Keyframes, Music }

public sealed partial class KeyframeViewModel(double time, double value, Action changed) : ObservableObject
{
    /// <summary>Seconds since the effect started.</summary>
    [ObservableProperty] public partial double Time { get; set; } = time;
    [ObservableProperty] public partial double Value { get; set; } = value;
    partial void OnTimeChanged(double value) => changed();
    partial void OnValueChanged(double value) => changed();
}

/// <summary>One effect parameter: a constant (slider), keyframes, or a music input mapped to a range. All numbers are
/// in the displayed unit; every edit is converted and handed to <c>store</c>.</summary>
public sealed partial class ParamViewModel : ObservableObject
{
    private readonly Action<ParamValue> _store;
    private readonly Func<float, double> _toDisplay;
    private readonly Func<double, float> _fromDisplay;
    private readonly bool _loading = true;

    /// <param name="range">Slider range in the displayed unit; null guesses one from the value.</param>
    public ParamViewModel(string name, ParamValue? value, Action<ParamValue> store, Func<float, double>? toDisplay = null,
        Func<double, float>? fromDisplay = null, (double Min, double Max)? range = null, string unit = "")
    {
        Name = name;
        Unit = unit;
        _store = store;
        _toDisplay = toDisplay ?? (v => Math.Round(v, 5));
        _fromDisplay = fromDisplay ?? (v => (float)v);
        switch (value)
        {
            case KeyframeParam k:
                Kind = ParamKind.Keyframes;
                foreach (var key in k.Keys) Keys.Add(new KeyframeViewModel(key.Time, _toDisplay(key.Value), Store));
                Value = Keys.FirstOrDefault()?.Value ?? 0;
                break;
            case MusicParam m:
                Kind = ParamKind.Music;
                Input = m.Input;
                MusicMin = _toDisplay(m.Min);
                MusicMax = _toDisplay(m.Max);
                Value = MusicMax;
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

    public string Name { get; }
    /// <summary>"m", "%" or empty.</summary>
    public string Unit { get; }
    public double Min { get; }
    public double Max { get; }
    public IReadOnlyList<ParamKind> Kinds => Enum.GetValues<ParamKind>();
    public IReadOnlyList<MusicInput> Inputs => Enum.GetValues<MusicInput>();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsConstant), nameof(IsKeyframes), nameof(IsMusic))]
    public partial ParamKind Kind { get; set; }
    public bool IsConstant => Kind == ParamKind.Constant;
    public bool IsKeyframes => Kind == ParamKind.Keyframes;
    public bool IsMusic => Kind == ParamKind.Music;

    /// <summary>The constant value.</summary>
    [ObservableProperty] public partial double Value { get; set; }
    /// <summary>The lowest value allowed (constant, keyframes and both ends of the music range); anything below is
    /// raised to it when it is stored.</summary>
    public double Floor { get; set; } = double.NegativeInfinity;

    public ObservableCollection<KeyframeViewModel> Keys { get; } = [];

    [ObservableProperty] public partial MusicInput Input { get; set; }
    /// <summary>The value while the music input is silent.</summary>
    [ObservableProperty] public partial double MusicMin { get; set; }
    /// <summary>The value at full music input.</summary>
    [ObservableProperty] public partial double MusicMax { get; set; }

    partial void OnValueChanged(double value) => Store();

    partial void OnKindChanged(ParamKind value)
    {
        if (_loading) return;
        if (value == ParamKind.Keyframes && Keys.Count == 0) Keys.Add(new KeyframeViewModel(0, Value, Store));
        if (value == ParamKind.Music && MusicMin == MusicMax) (MusicMin, MusicMax) = (Min, Value);
        Store();
    }

    partial void OnInputChanged(MusicInput value) => Store();
    partial void OnMusicMinChanged(double value) => Store();
    partial void OnMusicMaxChanged(double value) => Store();

    [RelayCommand]
    private void AddKey()
    {
        var last = Keys.LastOrDefault();
        Keys.Add(new KeyframeViewModel((last?.Time ?? -1) + 1, last?.Value ?? Value, Store));
        Store();
    }

    [RelayCommand]
    private void RemoveKey(KeyframeViewModel key)
    {
        if (Keys.Remove(key)) Store();
    }

    /// <summary>Writes the value as shown to the effect, e.g. after the unit it is stored in changed.</summary>
    public void Store()
    {
        if (_loading) return;
        // Raising a number comes back here and stores; the store below then repeats it with everything raised.
        if (Value < Floor) Value = Floor;
        foreach (var key in Keys)
            if (key.Value < Floor) key.Value = Floor;
        if (MusicMin < Floor) MusicMin = Floor;
        if (MusicMax < Floor) MusicMax = Floor;
        _store(Kind switch
        {
            ParamKind.Keyframes => new KeyframeParam([.. Keys.Select(k => new Keyframe(k.Time, _fromDisplay(k.Value)))]),
            ParamKind.Music => new MusicParam(Input, _fromDisplay(MusicMin), _fromDisplay(MusicMax)),
            _ => new ConstantParam(_fromDisplay(Value)),
        });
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
        Title = Names.GetValueOrDefault(effect.GetType(), effect is GroupInstanceEffect ? "Group copy" : effect.GetType().Name);
        (Priority, Blend, Opacity, Enabled, WhiteLight) = (layer.Priority, layer.Blend, Math.Round(layer.Opacity, 3), layer.Enabled, layer.WhiteLight);
        if (effect is ColorEffect color) (Red, Green, Blue) = (Math.Round(color.Color.R, 3), Math.Round(color.Color.G, 3), Math.Round(color.Color.B, 3));
        if (effect is PaletteEffect palette)
        {
            Palettes = [.. ctx.PaletteNames.Append(palette.PaletteName).Distinct()];
            PaletteName = palette.PaletteName;
        }
        if (effect is SphereEffect sphere) (Shell, StoredUnit) = (sphere.Shell, sphere.Unit);
        if (effect is PlaneSweep sweep) Axis = sweep.Axis;
        if (CenterOf(effect) is { } center)
        {
            _center = [center.X, center.Y, center.Z];
            CenterFields = [.. "XYZ".Select(axis => new NumberField($"Center {axis}", CenterChanged))];
            for (int i = 0; i < 3; i++)
                (CenterFields[i].Value, CenterFields[i].Unit) = (ctx.ToDisplay(_center[i], CoordinateUnit.Percent, Dim.X + i), ctx.UnitLabel(CoordinateUnit.Percent, Dim.X + i));
        }
        if (effect is ExpressionEffect expression)
            (Mode, Base, Channel1, Channel2, Channel3) = (expression.Mode, expression.Base ?? "", expression.Channel1, expression.Channel2, expression.Channel3);
        foreach (var mask in Flatten(layer.Mask)) Masks.Add(new MaskItemViewModel(mask, ctx, MasksChanged));
        _loading = false;
        BuildParams();

        static IEnumerable<Mask> Flatten(Mask? mask) =>
            mask is AllMask all ? (all.Masks ?? []).SelectMany(Flatten) : mask == null ? [] : [mask];
    }

    public Layer Layer { get; }
    public string Title { get; }
    public IReadOnlyList<BlendMode> Blends => Enum.GetValues<BlendMode>();
    public IReadOnlyList<CoordinateUnit> Units => Enum.GetValues<CoordinateUnit>();
    public IReadOnlyList<ExpressionMode> Modes => Enum.GetValues<ExpressionMode>();
    public IReadOnlyList<MaskKind> MaskKinds => Enum.GetValues<MaskKind>();

    /// <summary>Higher draws on top; list order on ties.</summary>
    [ObservableProperty] public partial int Priority { get; set; }
    [ObservableProperty] public partial BlendMode Blend { get; set; }
    [ObservableProperty] public partial double Opacity { get; set; }
    [ObservableProperty] public partial bool Enabled { get; set; }
    partial void OnPriorityChanged(int value) => Set(() => Layer.Priority = value);
    partial void OnBlendChanged(BlendMode value) => Set(() => Layer.Blend = value);
    partial void OnOpacityChanged(double value) => Set(() => Layer.Opacity = (float)Math.Clamp(value, 0, 1));
    partial void OnEnabledChanged(bool value) => Set(() => Layer.Enabled = value);
    /// <summary>White light instead of colors: every LED keeps its brightness, and devices with white LEDs use those.</summary>
    [ObservableProperty] public partial bool WhiteLight { get; set; }
    partial void OnWhiteLightChanged(bool value) => Set(() => Layer.WhiteLight = value);

    public ObservableCollection<ParamViewModel> Params { get; } = [];

    public bool HasColor => Layer.Content is ColorEffect;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Red { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Green { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ColorHex))] public partial double Blue { get; set; }
    partial void OnRedChanged(double value) => StoreColor();
    partial void OnGreenChanged(double value) => StoreColor();
    partial void OnBlueChanged(double value) => StoreColor();

    /// <summary>The color as #RRGGBB; text that is not such a color is ignored.</summary>
    public string ColorHex
    {
        get => $"#{Byte(Red):X2}{Byte(Green):X2}{Byte(Blue):X2}";
        set
        {
            if (value?.TrimStart('#') is { Length: 6 } hex && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                (Red, Green, Blue) = ((rgb >> 16) / 255.0, (rgb >> 8 & 255) / 255.0, (rgb & 255) / 255.0);
        }
    }

    private static int Byte(double channel) => (int)Math.Round(Math.Clamp(channel, 0, 1) * 255);

    private void StoreColor() => Set(() => ((ColorEffect)Layer.Content).Color = new Rgb((float)Red, (float)Green, (float)Blue));

    /// <summary>The show's palettes, then the built-in ones; null if the effect takes no palette.</summary>
    public IReadOnlyList<string>? Palettes { get; }
    [ObservableProperty] public partial string? PaletteName { get; set; }
    partial void OnPaletteNameChanged(string? value)
    {
        if (value != null) Set(() => ((PaletteEffect)Layer.Content).PaletteName = value); // null: the list is being rebuilt
    }

    public bool IsSphere => Layer.Content is SphereEffect;
    /// <summary>Light only a shell around the surface. Its thickness is the softness, so that is kept above zero.</summary>
    [ObservableProperty] public partial bool Shell { get; set; }
    /// <summary>The unit center and radius are saved in (percent carries over to other installations).</summary>
    [ObservableProperty] public partial CoordinateUnit StoredUnit { get; set; }

    partial void OnShellChanged(bool value)
    {
        if (_loading) return;
        _ctx.Edit(() => ((SphereEffect)Layer.Content).Shell = value);
        FloorSoftness();
    }

    /// <summary>The numbers stay as shown, so the sphere stays where it is: they are stored in the new unit.</summary>
    partial void OnStoredUnitChanged(CoordinateUnit value)
    {
        if (_loading) return;
        _ctx.Edit(() => ((SphereEffect)Layer.Content).Unit = value);
        foreach (var p in Params) p.Store();
        BuildParams(); // unit labels
    }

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

    /// <summary>Where Sphere Pulse, Ripples and Beat Burst start from, in the display unit; null for other effects.
    /// It is saved in percent, so only the number that was edited is converted.</summary>
    public List<NumberField>? CenterFields { get; }
    private readonly float[] _center = [];

    // The center is the effect's parameters x, y, z; shown here as plain numbers until they get their own editor.
    private static Vector3? CenterOf(Effect effect)
    {
        if (effect is not (SpherePulse or Ripples or BeatBurst)) return null;
        float At(string name) => (effect.Params.GetValueOrDefault(name) as ConstantParam)?.Value ?? 0.5f;
        return new Vector3(At("x"), At("y"), At("z"));
    }

    private void CenterChanged(NumberField field)
    {
        if (_loading) return;
        int i = CenterFields!.IndexOf(field);
        _center[i] = _ctx.FromDisplay(field.Value, CoordinateUnit.Percent, Dim.X + i);
        _ctx.Edit(() => Layer.Content.Params["xyz"[i].ToString()] = new ConstantParam(_center[i]));
    }

    public bool IsExpression => Layer.Content is ExpressionEffect;
    [ObservableProperty] public partial ExpressionMode Mode { get; set; }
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
        _ctx.Edit(() => set((ExpressionEffect)Layer.Content));
        OnPropertyChanged(error);
    }

    public ObservableCollection<MaskItemViewModel> Masks { get; } = [];
    [ObservableProperty] public partial MaskKind NewMaskKind { get; set; }

    /// <summary>Adds a mask of <see cref="NewMaskKind"/>. Several masks combine: an LED must pass all of them.</summary>
    [RelayCommand]
    private void AddMask()
    {
        Masks.Add(new MaskItemViewModel(MaskItemViewModel.Default(NewMaskKind, _ctx.Installation), _ctx, MasksChanged));
        MasksChanged();
    }

    [RelayCommand]
    private void RemoveMask(MaskItemViewModel mask)
    {
        if (Masks.Remove(mask)) MasksChanged();
    }

    private void MasksChanged()
    {
        Mask[] masks = [.. Masks.Select(m => m.Build())];
        Set(() => Layer.Mask = masks.Length switch { 0 => null, 1 => masks[0], _ => new AllMask(masks) });
        if (!_loading) _ctx.MasksChanged?.Invoke();
    }

    private void Set(Action change)
    {
        if (!_loading) _ctx.Edit(change);
    }

    private void BuildParams()
    {
        var effect = Layer.Content;
        Params.Clear();
        foreach (var (name, value) in effect.Params.OrderBy(p => p.Key))
        {
            if (CenterFields != null && name is "x" or "y" or "z") continue; // edited as the center
            // A sphere's center and radius are coordinates, stored in the sphere's own unit.
            var dim = effect is not SphereEffect ? Dim.None : name switch { "x" => Dim.X, "y" => Dim.Y, "z" => Dim.Z, "radius" => Dim.Length, _ => Dim.None };
            CoordinateUnit Stored() => (effect as SphereEffect)?.Unit ?? CoordinateUnit.Percent;
            Params.Add(new ParamViewModel(name, value, v => _ctx.Edit(() => effect.Params[name] = v),
                v => _ctx.ToDisplay(v, Stored(), dim), v => _ctx.FromDisplay(v, Stored(), dim), _ctx.Range(Stored(), dim), _ctx.UnitLabel(Stored(), dim)));
        }
        FloorSoftness();
    }
}
