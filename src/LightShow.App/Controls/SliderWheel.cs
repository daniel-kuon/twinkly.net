using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;

namespace LightShow.App.Controls;

/// <summary>The mouse wheel over any slider of the app changes its value, instead of scrolling the page it is on.</summary>
public static class SliderWheel
{
    private static bool _registered;

    /// <summary>When the app starts: from then on every slider does it. Also, Enter in a text box commits what was typed
    /// (the number boxes beside sliders take their value when the focus leaves them), and a box that is committed or
    /// left shows the value as it was taken, e.g. brought into the slider's range. Calling it again does nothing.</summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        InputElement.PointerWheelChangedEvent.AddClassHandler<Slider>((slider, e) => e.Handled = Turn(slider, e.Delta));
        InputElement.KeyDownEvent.AddClassHandler<TextBox>((box, e) =>
        {
            if (e.Key == Key.Enter && !box.AcceptsReturn) Commit(box);
        });
        InputElement.LostFocusEvent.AddClassHandler<TextBox>((box, _) => Commit(box));

        static void Commit(TextBox box)
        {
            var binding = BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty);
            binding?.UpdateSource();
            binding?.UpdateTarget();
        }
    }

    /// <summary>Moves the slider by the notches the wheel turned: up, or the tilt wheel to the right (a negative X, as
    /// on the timeline), raises the value. A notch is the slider's SmallChange if it has one, else a hundredth of its
    /// range, and at least a tick on a slider that snaps to ticks. The value stays in the slider's range.</summary>
    /// <returns>False if the value did not change (the wheel did not turn, the slider has no range or is at its end):
    /// the page may scroll then.</returns>
    public static bool Turn(Slider slider, Vector delta)
    {
        double notches = Math.Abs(delta.X) > Math.Abs(delta.Y) ? -delta.X : delta.Y;
        double range = slider.Maximum - slider.Minimum;
        if (notches == 0 || !(range > 0)) return false;
        double step = slider.IsSet(RangeBase.SmallChangeProperty) ? slider.SmallChange : range / 100;
        if (slider.IsSnapToTickEnabled) step = Math.Max(step, slider.TickFrequency);
        // Rounded, so that a hundred steps of 0.01 end at 1 and not a hair beside it.
        double value = Math.Clamp(Math.Round(slider.Value + notches * step, 10), slider.Minimum, slider.Maximum);
        if (value == slider.Value) return false;
        slider.SetCurrentValue(RangeBase.ValueProperty, value);
        return true;
    }
}

/// <summary>The number in the box beside a slider: shown with a few decimals, and what is typed there is the value.
/// A point is read as a decimal point in every language.</summary>
public sealed class NumberText(string format) : IValueConverter
{
    public static NumberText Whole { get; } = new("0");
    public static NumberText Two { get; } = new("0.##");
    public static NumberText Three { get; } = new("0.###");
    /// <summary>As many decimals as an effect parameter is shown with.</summary>
    public static NumberText Five { get; } = new("0.#####");

    /// <summary>What a slider's property takes of a number typed beside it: inside the slider's range.</summary>
    public static double Clamp(double value, double min, double max) => double.IsNaN(value) || max < min ? min : Math.Clamp(value, min, max);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IConvertible number ? number.ToDouble(culture).ToString(format, culture) : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string? text = value as string;
        if (!double.TryParse(text, NumberStyles.Float, culture, out double number)
            && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return NoNumber();
        // NaN, infinity, and what no float holds (1e40): stored, a show could not be saved or captured for undo any more.
        if (!float.IsFinite((float)number)) return NoNumber();
        var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
        return type == typeof(int) ? (object)(int)Math.Round(number) : number;

        static BindingNotification NoNumber() => new(new FormatException("Enter a number."), BindingErrorType.DataValidationError);
    }
}
