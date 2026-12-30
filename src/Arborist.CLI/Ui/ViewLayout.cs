using System.Text;

using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Geometry;
using XenoAtom.Terminal.UI.Scrolling;
using XenoAtom.Terminal.UI.Templating;

namespace Arborist.CLI.Ui;

/// <summary>How a row segment gives way when the row is wider than the terminal.</summary>
internal enum Fit
{
    /// <summary>Never dropped or trimmed (counts, state, LOCKED).</summary>
    Keep,

    /// <summary>Dropped first (paths).</summary>
    DropFirst,

    /// <summary>Dropped once the paths are gone (slugs).</summary>
    DropSecond,

    /// <summary>Trimmed with an ellipsis once everything droppable above is gone (branches).</summary>
    Trim,

    /// <summary>Dropped only when trimming was not enough (PR state, prune reason).</summary>
    DropLast,

    /// <summary>The row's name: trimmed only as the last resort.</summary>
    Name,
}

/// <summary>One piece of a list row. Color is a markup style and never the only signal.</summary>
internal readonly record struct Segment(string Text, Fit Fit = Fit.Keep, string? Color = null);

/// <summary>
/// The layout every interactive view shares: a header, a scrolling list, and a footer that is
/// always on screen. The list's height is capped to what the terminal has left, so a long list
/// scrolls instead of pushing the key help out of view. Everything is computed from the terminal
/// size, which <see cref="Tick"/> re-reads every frame, so views adapt while being resized.
/// </summary>
internal sealed class ViewLayout
{
    private const int CompactColumns = 40;
    private const int CompactRows = 10;
    private const int RoomyRows = 18;
    private const int MinTrimmed = 8;

    private readonly State<int> _columns = new(80);
    private readonly State<int> _rows = new(24);
    private readonly State<int> _version = new(0);
    private readonly State<bool> _allKeys = new(false);
    private readonly State<string?> _popup = new(null);

    private ScrollModel? _scroll;
    private Func<int>? _selected;
    private int _viewport;

    public ViewLayout(bool color = true)
    {
        Color = color;
        Tick();
    }

    public bool Color { get; }

    public int Rows => _rows.Value;

    /// <summary>Too small for a border, padding, and blank lines.</summary>
    public bool Compact => _columns.Value < CompactColumns || _rows.Value < CompactRows;

    /// <summary>Tall enough for blank lines between the header, the list, and the footer.</summary>
    public bool Roomy => !Compact && _rows.Value >= RoomyRows;

    /// <summary>Cells available for text inside the frame.</summary>
    public int Width => Math.Max(1, _columns.Value - (Compact ? 0 : 4));

    /// <summary>Re-reads the terminal size. Runs on the UI thread, once per frame.</summary>
    public void Tick()
    {
        TerminalSize size = Terminal.Size;
        if (size.Columns > 0 && size.Columns != _columns.Value)
        {
            _columns.Value = size.Columns;
        }

        if (size.Rows > 0 && size.Rows != _rows.Value)
        {
            _rows.Value = size.Rows;
        }

        // The list keeps its offset when it gets shorter, which can leave the selected row below
        // the fold. Only a changed height corrects it, so the wheel can still scroll away.
        if (_scroll is { ViewportHeight: > 0 } scroll && _selected is not null && scroll.ViewportHeight != _viewport)
        {
            _viewport = scroll.ViewportHeight;
            int row = _selected();
            if (row >= 0 && (row < scroll.OffsetY || row >= scroll.OffsetY + _viewport))
            {
                scroll.SetOffset(scroll.OffsetX, row < scroll.OffsetY ? row : row - _viewport + 1);
            }
        }
    }

    /// <summary>Re-renders text and rows after a plain (non-State) model changed.</summary>
    public void Changed() => _version.Value++;

    public bool PopupOpen => _popup.Value is not null;

    /// <summary>Shows a warning over the view until a key or click closes it (AC-Q12). The
    /// view's <see cref="ArbUi.ArbInputRoot"/> keeps every key from the view meanwhile.</summary>
    public void Warn(string text) => _popup.Value = text;

    public void ClosePopup() => _popup.Value = null;

    public void ToggleAllKeys() => _allKeys.Value = !_allKeys.Value;

    /// <summary>
    /// The framed view. Header and footer produce already wrapped lines, so their height is known
    /// and the list gets exactly the rest.
    /// </summary>
    public Visual Frame<TList>(
        string title,
        Func<List<string>> header,
        TList list,
        ScrollModel scroll,
        Func<int> selected,
        Func<List<string>> footer)
        where TList : Visual
    {
        _scroll = scroll;
        _selected = selected;

        List<string> HeaderLines()
        {
            _ = _version.Value;
            return Limit(header(), Math.Max(1, _rows.Value / 4));
        }

        // The list keeps at least three rows, or one while a small screen shows every key.
        List<string> FooterLines()
        {
            _ = _version.Value;
            return Limit(footer(), Math.Max(1, _rows.Value - Chrome - HeaderLines().Count - (_allKeys.Value && !Roomy ? 1 : 3)));
        }

        list.MaxHeight(() => Math.Max(1, _rows.Value - Chrome - HeaderLines().Count - FooterLines().Count));
        VStack body = new VStack(
            Text(HeaderLines),
            list,
            Text(FooterLines))
            .Spacing(() => Roomy ? 1 : 0);
        return new ZStack(Border(title, body), Popup());
    }

    /// <summary>A framed text-only view (the confirm step), wrapped to the terminal width. What
    /// does not fit is cut off at the end, and the last line says so.</summary>
    public Visual Message(string title, Func<IReadOnlyList<string>> paragraphs)
    {
        List<string> Lines()
        {
            List<string> lines = [.. paragraphs().SelectMany((p, i) => i > 0 && Roomy
                ? [string.Empty, .. Wrap(p, Width)]
                : Wrap(p, Width))];
            int max = Math.Max(1, _rows.Value - Chrome);
            return lines.Count <= max || max < 2
                ? Limit(lines, max)
                : [.. lines[..(max - 1)], TrimEnd("… enlarge the window to see the rest", Width)];
        }

        // The stack carries the border's margin, which a computed visual ignores.
        return Border(title, new VStack(Text(Lines)));
    }

    private Visual Popup()
    {
        // Every line is padded, so the view underneath does not show through.
        List<string> Lines()
        {
            int width = Math.Max(1, Math.Min(Width - 4, 72));
            List<string> lines = [.. (_popup.Value ?? string.Empty).Split('\n').SelectMany(l => Wrap(l, width))];
            lines = [.. Limit(lines, Math.Max(1, _rows.Value - 5)), string.Empty, "Enter closes"];
            int widest = lines.Max(CellWidth);
            return [.. lines.Select(l => $" {l}{new string(' ', widest - CellWidth(l))} ")];
        }

        return new Group("Warning", Text(Lines))
            .HorizontalAlignment(Align.Center)
            .VerticalAlignment(Align.Center)
            .IsVisible(() => PopupOpen);
    }

    /// <summary>One text block per line: a single block would reflow the line breaks away.</summary>
    private static ComputedVisual Text(Func<List<string>> lines)
        => new(() => new VStack([.. lines().Select(line => (Visual)new TextBlock(line))]));

    /// <summary>Rows taken by the border, its vertical padding, and the gaps around the list.</summary>
    private int Chrome => Compact ? 0 : 2 + (Roomy ? 4 : 0);

    /// <summary>
    /// The border sits behind the body and hides on tiny terminals; the body's margin makes room
    /// for it. Moving the body between two parents instead would break while resizing.
    /// </summary>
    private Visual Border(string title, Visual body)
        => new ZStack(
            new Group(title)
                .HorizontalAlignment(Align.Stretch)
                .VerticalAlignment(Align.Stretch)
                .IsVisible(() => !Compact),
            body.Margin(() => Compact
                ? new Thickness(0)
                : new Thickness(2, Roomy ? 2 : 1, 2, Roomy ? 2 : 1)));

    /// <summary>Key help: every key when it fits in two lines or was asked for with '?', else the main ones.</summary>
    public List<string> Keys(string[] main, string[] rest, bool canToggle = true)
    {
        List<string> all = WrapItems([.. main, .. rest], Width);
        if (_allKeys.Value)
        {
            return WrapItems([.. main, .. rest, "? fewer keys"], Width);
        }

        if (all.Count <= (Roomy ? 2 : 1))
        {
            return all;
        }

        return Limit(WrapItems(canToggle ? ["? all keys", .. main] : main, Width), Compact ? 1 : 2);
    }

    /// <summary>
    /// The selected row's detail (a full path, a lock reason). The height is the tallest detail
    /// in the list, capped, so the footer does not jump while the selection moves.
    /// </summary>
    public List<string> Detail(string selected, IEnumerable<string> all, bool keepEnd)
    {
        if (_allKeys.Value && !Roomy)
        {
            return [];
        }

        int cap = Compact ? 1 : Roomy ? 3 : 2;
        int height = 1;
        foreach (string text in all)
        {
            height = Math.Max(height, Math.Min(cap, Wrap(text, Width).Count));
            if (height == cap)
            {
                break;
            }
        }

        // A path that still does not fit keeps its end, which is the part that tells rows apart.
        if (keepEnd && CellWidth(selected) > Width * height)
        {
            selected = TrimStart(selected, Width * height);
        }

        List<string> lines = Limit(Wrap(selected, Width), height);
        while (lines.Count < height)
        {
            lines.Add(string.Empty);
        }

        return lines;
    }

    /// <summary>A row template: the label is re-fitted whenever the width or the model changes.</summary>
    public DataTemplate<T> RowTemplate<T>(int prefix, Func<T, List<Segment>> segments)
        => new(
            (DataTemplateValue<T> value, in DataTemplateContext context) =>
            {
                T row = value.GetValue();
                return new Markup(() =>
                {
                    _ = _version.Value;
                    return Render(segments(row), Width - prefix, Color);
                }).Wrap(false);
            },
            null,
            null,
            null);

    /// <summary>Where a navigation key takes the selection, or null for any other key.</summary>
    public static int? Move(TerminalKey key, int index, int count, ScrollModel scroll)
    {
        int page = Math.Max(1, scroll.ViewportHeight);
        int? target = key switch
        {
            TerminalKey.Up => index - 1,
            TerminalKey.Down => index + 1,
            TerminalKey.PageUp => index - page,
            TerminalKey.PageDown => index + page,
            TerminalKey.Home => 0,
            TerminalKey.End => count - 1,
            _ => null,
        };
        return target is int row && count > 0 ? Math.Clamp(row, 0, count - 1) : null;
    }

    /// <summary>The list row under a screen coordinate, or null when the point is outside it.</summary>
    public static int? RowAt(Visual list, ScrollModel scroll, int count, int x, int y)
    {
        if (x < list.Bounds.X || x >= list.Bounds.X + list.Bounds.Width
            || y < list.Bounds.Y || y >= list.Bounds.Y + list.Bounds.Height)
        {
            return null;
        }

        int index = scroll.OffsetY + (y - list.Bounds.Y);
        return (uint)index < (uint)count ? index : null;
    }

    /// <summary>Fits segments into a width by priority and renders them as markup.</summary>
    internal static string Render(List<Segment> segments, int width, bool color)
    {
        width = Math.Max(1, width);
        List<Segment> row = segments.Where(s => s.Text.Length > 0).ToList();
        int Total() => row.Sum(s => CellWidth(s.Text));

        void Drop(Fit fit)
        {
            for (int i = row.Count - 1; i >= 0 && Total() > width; i--)
            {
                if (row[i].Fit == fit)
                {
                    row.RemoveAt(i);
                }
            }
        }

        void Shorten(Fit fit, int min)
        {
            for (int i = row.Count - 1; i >= 0; i--)
            {
                int excess = Total() - width;
                if (excess <= 0)
                {
                    return;
                }

                if (row[i].Fit == fit)
                {
                    int now = CellWidth(row[i].Text);
                    row[i] = row[i] with { Text = TrimEnd(row[i].Text, Math.Min(now, Math.Max(min, now - excess))) };
                }
            }
        }

        Drop(Fit.DropFirst);
        Drop(Fit.DropSecond);
        Shorten(Fit.Trim, MinTrimmed);
        Drop(Fit.DropLast);
        Shorten(Fit.Trim, 0);
        Shorten(Fit.Name, 3);

        StringBuilder markup = new();
        int left = width;
        foreach (Segment segment in row)
        {
            string text = TrimEnd(segment.Text, left);
            left -= CellWidth(text);
            string escaped = AnsiMarkup.Escape(text);
            markup.Append(color && segment.Color is { } style && text.Length > 0
                ? $"[{style}]{escaped}[/]"
                : escaped);
        }

        return markup.ToString();
    }

    internal static int CellWidth(string text) => TerminalTextUtility.GetWidth(text);

    internal static string TrimEnd(string text, int width)
    {
        if (CellWidth(text) <= width)
        {
            return text;
        }

        return width <= 0 ? string.Empty : Take(text, width - 1) + "…";
    }

    internal static string TrimStart(string text, int width)
    {
        if (CellWidth(text) <= width)
        {
            return text;
        }

        int start = 0;
        while (start < text.Length && CellWidth(text[start..]) > width - 1)
        {
            start = TerminalTextUtility.GetNextTextElementIndex(text, start);
        }

        return "…" + text[start..];
    }

    /// <summary>Wraps at spaces; a word longer than the line (a path) is split.</summary>
    internal static List<string> Wrap(string text, int width)
    {
        width = Math.Max(1, width);
        List<string> lines = [];
        string rest = text;
        while (CellWidth(rest) > width)
        {
            string head = Take(rest, width);
            if (head.Length == 0)
            {
                // A single glyph wider than the line: nothing sensible fits.
                break;
            }

            int cut = head.Length;
            if (rest[cut] != ' ')
            {
                int space = head.LastIndexOf(' ');
                if (space > 0)
                {
                    cut = space;
                }
            }

            lines.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }

        lines.Add(rest);
        return lines;
    }

    /// <summary>Joins items with " · ", breaking lines only between items.</summary>
    private static List<string> WrapItems(string[] items, int width)
    {
        List<string> lines = [];
        string line = string.Empty;
        foreach (string item in items)
        {
            string joined = line.Length == 0 ? item : $"{line} · {item}";
            if (line.Length > 0 && CellWidth(joined) > width)
            {
                lines.Add(line);
                line = item;
            }
            else
            {
                line = joined;
            }
        }

        lines.Add(line);
        return lines.Select(l => TrimEnd(l, width)).ToList();
    }

    private static List<string> Limit(List<string> lines, int max)
        => lines.Count <= max ? lines : lines[..max];

    private static string Take(string text, int width)
    {
        int end = 0;
        while (end < text.Length)
        {
            int next = TerminalTextUtility.GetNextTextElementIndex(text, end);
            if (CellWidth(text[..next]) > width)
            {
                break;
            }

            end = next;
        }

        return text[..end];
    }
}
