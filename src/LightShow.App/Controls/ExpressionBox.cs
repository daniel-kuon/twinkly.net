using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using LightShow.Effects;

namespace LightShow.App.Controls;

/// <summary>A text box for one formula: the names are colored by what they are (<see cref="ExpressionPresenter"/>), and a
/// list of the names that fit opens under it while a name is typed; Ctrl+Space lists them all. Up/Down pick, Enter, Tab
/// or a tap accept, Esc closes. While the list is closed every key is the text box's as usual. Its template is in
/// App.axaml.</summary>
public class ExpressionBox : TextBox
{
    /// <summary>The names the formula may use; null is <see cref="ExpressionCatalog.Formula"/>.</summary>
    public static readonly StyledProperty<ExpressionCatalog?> CatalogProperty =
        AvaloniaProperty.Register<ExpressionBox, ExpressionCatalog?>(nameof(Catalog));

    private Popup? _popup;
    private ListBox? _list;
    private ExpressionPresenter? _presenter;
    private bool _accepting;
    private bool _ctrlSpace; // Ctrl+Space is down: the space it may type is not text

    public ExpressionBox()
    {
        Classes.Add("mono");
        // Before the text box, and before anything that takes Enter as "commit": the keys of an open list never get there.
        AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
    }

    public ExpressionCatalog? Catalog
    {
        get => GetValue(CatalogProperty);
        set => SetValue(CatalogProperty, value);
    }

    private ExpressionCatalog Names => Catalog ?? ExpressionCatalog.Formula;

    public bool IsCompletionOpen => _popup is { IsOpen: true };
    /// <summary>The names in the list; empty while it is closed.</summary>
    public IReadOnlyList<ExpressionName> Completions { get; private set; } = [];
    public ExpressionName? SelectedCompletion => IsCompletionOpen ? _list?.SelectedItem as ExpressionName : null;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        Close();
        _presenter = e.NameScope.Find<ExpressionPresenter>("PART_TextPresenter");
        _popup = e.NameScope.Find<Popup>("PART_Completions");
        _list = e.NameScope.Find<ListBox>("PART_CompletionList");
        if (_popup != null) _popup.PlacementTarget = this;
        // A tap picks the row and takes it (touch has no Enter beside the list).
        if (_list != null)
            _list.Tapped += (_, tap) =>
            {
                if (tap.Source is not StyledElement { DataContext: ExpressionName name }) return;
                _list.SelectedItem = name;
                Accept();
            };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CatalogProperty)
        {
            _presenter?.Recolor();
            Close();
        }
        // What is typed arrives as a new text, whatever it was typed with (keys, a soft keyboard, paste).
        else if (change.Property == TextProperty && IsFocused && !_accepting)
            Suggest(EditEnd(change.GetOldValue<string?>() ?? "", change.GetNewValue<string?>() ?? ""));
        else if (change.Property == CaretIndexProperty && IsCompletionOpen && !_accepting)
            Suggest(CaretIndex);
    }

    /// <summary>Where the caret is after an edit that made <paramref name="now"/> of <paramref name="old"/>: behind what
    /// changed. Not CaretIndex: the text box moves that only after the text.</summary>
    private static int EditEnd(string old, string now)
    {
        int most = Math.Min(old.Length, now.Length), same = 0, tail = 0;
        while (same < most && old[same] == now[same]) same++;
        while (tail < most - same && old[^(tail + 1)] == now[^(tail + 1)]) tail++;
        return now.Length - tail;
    }

    /// <summary>Lists the names that start with the word left of <paramref name="caret"/>; none, or only that very word:
    /// closes the list.</summary>
    private void Suggest(int caret)
    {
        string prefix = ExpressionCatalog.WordAt(Text ?? "", caret).Prefix;
        var fits = prefix.Length == 0 ? [] : Names.Complete(prefix);
        if (fits.Count == 0 || (fits.Count == 1 && fits[0].Name == prefix)) Close();
        else Open(fits, 0);
    }

    private void Open(IReadOnlyList<ExpressionName> names, int selected)
    {
        if (_popup == null || _list == null) return;
        Completions = names;
        _list.ItemsSource = names;
        _list.SelectedIndex = selected;
        _popup.IsOpen = true;
    }

    private void Close()
    {
        Completions = [];
        if (_popup != null) _popup.IsOpen = false;
        if (_list != null) _list.ItemsSource = null;
    }

    private void Accept()
    {
        if (SelectedCompletion is { } name)
        {
            _accepting = true;
            try
            {
                var (text, caret) = ExpressionCatalog.Accept(Text ?? "", CaretIndex, name);
                SetCurrentValue(TextProperty, text);
                SetCurrentValue(CaretIndexProperty, caret);
            }
            finally { _accepting = false; }
        }
        Close();
    }

    private void OnListKey(object? sender, KeyEventArgs e)
    {
        _ctrlSpace = false;
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
        {
            _ctrlSpace = true;
            string prefix = ExpressionCatalog.WordAt(Text ?? "", CaretIndex).Prefix;
            var all = Names.Names;
            int first = prefix.Length == 0 ? 0 : all.TakeWhile(n => !n.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Count();
            Open(all, first < all.Count ? first : 0);
            e.Handled = true;
            return;
        }
        if (!IsCompletionOpen || e.KeyModifiers != KeyModifiers.None || _list == null) return;
        switch (e.Key)
        {
            case Key.Up or Key.Down:
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, Completions.Count - 1);
                break;
            case Key.Enter or Key.Tab:
                Accept();
                break;
            case Key.Escape:
                Close();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        _ctrlSpace = false;
        base.OnKeyUp(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (_ctrlSpace && e.Text == " ")
        {
            _ctrlSpace = false;
            e.Handled = true;
            return;
        }
        base.OnTextInput(e);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        Close();
    }
}

/// <summary>Draws the text of an <see cref="ExpressionBox"/> with each name, number and mistake in its color (the
/// Expr…Brush resources of App.axaml); operators keep the text's color. Caret, selection and input are the text box's own.</summary>
public class ExpressionPresenter : TextPresenter
{
    private IReadOnlyList<ExprToken> _tokens = [];
    private string? _tokenized;
    private ExpressionCatalog? _catalog;

    /// <summary>The catalogue changed: the same text may read differently now.</summary>
    public void Recolor() => InvalidateTextLayout();

    protected override TextLayout CreateTextLayout()
    {
        string? text = Text;
        // ponytail: colors only for what the box is (one line from the left; then no width is needed to lay it out) and
        // while nothing else styles the text (a composition, a password, a selection color). Otherwise the plain text.
        if (TemplatedParent is not ExpressionBox box || string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(PreeditText)
            || (PasswordChar != default && !RevealPassword) || TextWrapping != TextWrapping.NoWrap
            || TextAlignment is not (TextAlignment.Left or TextAlignment.Start) || FlowDirection != FlowDirection.LeftToRight
            || (SelectionForegroundBrush != null && SelectionStart != SelectionEnd))
            return base.CreateTextLayout();

        var catalog = box.Catalog ?? ExpressionCatalog.Formula;
        // Only a new text or catalogue is read again: the layout is also made anew when the caret or the selection moves.
        if (text != _tokenized || catalog != _catalog) (_tokens, _tokenized, _catalog) = (catalog.Tokenize(text), text, catalog);

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        var looks = new List<ValueSpan<TextRunProperties>>(_tokens.Count);
        foreach (var token in _tokens)
        {
            bool wrong = token.Kind is TokenKind.Unknown or TokenKind.Error;
            string? key = token.Kind switch
            {
                TokenKind.Number => "ExprNumberBrush",
                TokenKind.Variable => "ExprVariableBrush",
                TokenKind.Music => "ExprMusicBrush",
                TokenKind.Function => "ExprFunctionBrush",
                TokenKind.Parameter => "ExprParameterBrush",
                TokenKind.Constant => "ExprConstantBrush",
                TokenKind.Unknown or TokenKind.Error => "ExprErrorBrush",
                _ => null,
            };
            if (key == null || !this.TryFindResource(key, ActualThemeVariant, out object? found) || found is not IBrush brush) continue;
            looks.Add(new(token.Start, token.Length, new GenericTextRunProperties(typeface, FontSize,
                wrong ? TextDecorations.Underline : null, brush, fontFeatures: FontFeatures)));
        }
        return new TextLayout(text, typeface, FontSize, Foreground, TextAlignment, TextWrapping, null, null, FlowDirection,
            double.PositiveInfinity, double.PositiveInfinity, LineHeight, LetterSpacing, 0, FontFeatures, looks);
    }
}
