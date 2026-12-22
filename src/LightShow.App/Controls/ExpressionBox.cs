using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Utilities;
using LightShow.Effects;

namespace LightShow.App.Controls;

/// <summary>A text box for one formula: the names are colored by what they are (<see cref="ExpressionPresenter"/>), and a
/// list of the names that fit opens under it while a name is typed; Ctrl+Space or Alt+Down lists them all. Up/Down pick,
/// Enter, Tab or a tap accept, Esc closes. While the list is closed every key is the text box's as usual. Its template is in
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
    private bool _typing;    // the text box is handling a key or text: a change of the text now is the user's
    private bool _pasting;   // a paste was asked for: the clipboard's text arrives later
    private bool _pending;   // the list is to be looked at again once the edit is through

    public ExpressionBox()
    {
        Classes.Add("mono");
        // Before the text box, and before anything that takes Enter as "commit": the keys of an open list never get there.
        AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        AddHandler(PastingFromClipboardEvent, (_, _) => _pasting = true);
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
        // What the user types arrives as a new text, whatever it was typed with (keys, a soft keyboard, paste). A text
        // set from outside (a binding, undo of the show) opens nothing.
        else if (change.Property == TextProperty && (_typing || _pasting) && IsFocused && !_accepting)
        {
            _pasting = false;
            if (_pending) return;
            _pending = true;
            // Once the edit is through: the text box moves the caret only after the text. Before the next key (input
            // comes after normal jobs).
            Dispatcher.UIThread.Post(() =>
            {
                if (!_pending) return;
                _pending = false;
                if (IsFocused) Suggest();
            });
        }
        else if (change.Property == CaretIndexProperty && IsCompletionOpen && !_accepting && !_pending)
            Suggest();
    }

    /// <summary>Lists the names that start with the word left of the caret; none, or only that very word: closes the list.</summary>
    private void Suggest()
    {
        string prefix = ExpressionCatalog.WordAt(Text ?? "", CaretIndex).Prefix;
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

    /// <summary>Lists every name, with the first that starts with the word at the caret picked.</summary>
    private void OpenAll()
    {
        _pending = false;
        string prefix = ExpressionCatalog.WordAt(Text ?? "", CaretIndex).Prefix;
        var all = Names.Names;
        int first = prefix.Length == 0 ? 0 : all.TakeWhile(n => !n.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Count();
        Open(all, first < all.Count ? first : 0);
    }

    private void Close()
    {
        _pending = false;
        Completions = [];
        if (_popup != null) _popup.IsOpen = false;
        if (_list != null) _list.ItemsSource = null;
    }

    /// <summary>Puts the picked name in place of the word at the caret, as an edit of the text box (its own undo takes
    /// it back), and closes the list.</summary>
    /// <returns>False if nothing was picked or the name is there already as it would be put: the text is as it was.</returns>
    private bool Accept()
    {
        var name = SelectedCompletion;
        Close();
        string old = Text ?? "";
        if (name == null) return false;
        var (text, caret) = ExpressionCatalog.Accept(old, CaretIndex, name);
        if (text == old && caret == CaretIndex) return false;
        // What Accept replaced: from where the name starts to where the old text goes on.
        int start = caret - name.Insert.Length, end = old.Length - (text.Length - caret);
        _accepting = true;
        try
        {
            SetCurrentValue(CaretIndexProperty, end);
            SetCurrentValue(SelectionStartProperty, start);
            SetCurrentValue(SelectionEndProperty, end);
            SelectedText = name.Insert;
        }
        finally { _accepting = false; }
        return true;
    }

    private void OnListKey(object? sender, KeyEventArgs e)
    {
        _ctrlSpace = false;
        _pasting = false;
        // Alt+Down as on a drop-down: for keyboards where Ctrl+Space is taken (it switches the input language on some).
        bool ctrlSpace = e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control;
        if (ctrlSpace || (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.Alt))
        {
            _ctrlSpace = ctrlSpace;
            OpenAll();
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
                // Enter on a name that is fully there already is the Enter of a text box: it commits at once.
                if (!Accept() && e.Key == Key.Enter) return;
                break;
            case Key.Escape:
                Close();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Ctrl+Z, Ctrl+Y and Ctrl+X change the text without typing; what Ctrl+V brings is seen by _pasting.
        _typing = !e.KeyModifiers.HasFlag(KeyModifiers.Control);
        try { base.OnKeyDown(e); }
        finally { _typing = false; }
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
        _typing = true;
        try { base.OnTextInput(e); }
        finally { _typing = false; }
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
    private static readonly (TokenKind Kind, string Key)[] BrushKeys =
    [
        (TokenKind.Number, "ExprNumberBrush"), (TokenKind.Variable, "ExprVariableBrush"), (TokenKind.Music, "ExprMusicBrush"),
        (TokenKind.Function, "ExprFunctionBrush"), (TokenKind.Parameter, "ExprParameterBrush"), (TokenKind.Constant, "ExprConstantBrush"),
        (TokenKind.Unknown, "ExprErrorBrush"), (TokenKind.Error, "ExprErrorBrush"),
    ];

    private IReadOnlyList<ExprToken> _tokens = [];
    private string? _tokenized;
    private ExpressionCatalog? _catalog;
    private readonly Dictionary<TokenKind, IBrush> _brushes = [];
    private ThemeVariant? _brushesOf; // the theme _brushes were looked up for

    /// <summary>The catalogue changed: the same text may read differently now.</summary>
    public void Recolor() => InvalidateTextLayout();

    protected override TextLayout CreateTextLayout()
    {
        string? text = Text;
        // ponytail: colors only for what the box is (one line from the left; then no width is needed to lay it out) and
        // while nothing else styles the text (a composition, a password). Otherwise the plain text.
        if (TemplatedParent is not ExpressionBox box || string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(PreeditText)
            || (PasswordChar != default && !RevealPassword) || TextWrapping != TextWrapping.NoWrap
            || TextAlignment is not (TextAlignment.Left or TextAlignment.Start) || FlowDirection != FlowDirection.LeftToRight)
            return base.CreateTextLayout();

        var catalog = box.Catalog ?? ExpressionCatalog.Formula;
        // Only a new text or catalogue is read again: the layout is also made anew when the caret or the selection moves.
        if (text != _tokenized || catalog != _catalog) (_tokens, _tokenized, _catalog) = (catalog.Tokenize(text), text, catalog);

        // The brushes are looked up once per theme, not per token and layout.
        if (_brushesOf != ActualThemeVariant)
        {
            _brushes.Clear();
            foreach (var (kind, key) in BrushKeys)
                if (this.TryFindResource(key, ActualThemeVariant, out object? found) && found is IBrush brush) _brushes[kind] = brush;
            // Laid out before it is in the window, it finds none: then they are looked up again next time.
            if (_brushes.Count > 0) _brushesOf = ActualThemeVariant;
        }

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        var looks = new List<ValueSpan<TextRunProperties>>(_tokens.Count + 2);
        // Selected text in the selection's own color, if the theme has one: the names outside it keep theirs.
        int from = Math.Min(SelectionStart, SelectionEnd), to = Math.Max(SelectionStart, SelectionEnd);
        if (SelectionForegroundBrush == null || !ShowSelectionHighlight) to = from;
        foreach (var token in _tokens)
        {
            if (!_brushes.TryGetValue(token.Kind, out var brush)) continue;
            var look = new GenericTextRunProperties(typeface, FontSize,
                token.Kind is TokenKind.Unknown or TokenKind.Error ? TextDecorations.Underline : null, brush, fontFeatures: FontFeatures);
            int start = token.Start, end = token.Start + token.Length;
            if (to <= start || from >= end || from == to) looks.Add(new(start, end - start, look));
            else
            {
                if (start < from) looks.Add(new(start, from - start, look));
                if (end > to) looks.Add(new(to, end - to, look));
            }
        }
        if (from < to)
        {
            looks.Add(new(from, to - from, new GenericTextRunProperties(typeface, FontSize, foregroundBrush: SelectionForegroundBrush, fontFeatures: FontFeatures)));
            looks.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        return new TextLayout(text, typeface, FontSize, Foreground, TextAlignment, TextWrapping, null, null, FlowDirection,
            double.PositiveInfinity, double.PositiveInfinity, LineHeight, LetterSpacing, 0, FontFeatures, looks);
    }
}
