using System.Diagnostics;
using AgentFactory.Core.Security;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;

namespace AgentFactory.App.Controls;

/// <summary>
/// Renders markdown (handoffs, analysis reports) as native controls: headings, paragraphs with emphasis, inline
/// code and links, lists with task boxes, code blocks, quotes, tables and rules. Text stays selectable.
/// The markdown is written by agents and may quote a foreign repository, so it is never trusted: raw HTML shows as
/// text, images are never loaded (their alt text and address are shown instead: a remote image would let the text
/// make the app send a request), and only http(s) links open, in the browser, on a plain click.
/// </summary>
public sealed class MarkdownView : UserControl
{
    private static readonly Lazy<Cursor> HandCursor = new(() => new Cursor(StandardCursorType.Hand));

    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Markdown));

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseEmphasisExtras()
        .Build();

    private static readonly FontFamily Mono = new("Cascadia Mono,Consolas,Menlo,monospace");
    private static readonly IBrush CodeBackground = new SolidColorBrush(Color.FromArgb(0x24, 0x80, 0x80, 0x80));
    private static readonly IBrush RuleBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x80, 0x80, 0x80));
    private static readonly IBrush LinkBrush = new SolidColorBrush(Color.Parse("#3D8BFD"));
    private static readonly string[] Bullets = ["•", "◦", "▪"];

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarkdownProperty || change.Property == FontSizeProperty) Render();
        else if (change.Property == IsPointerOverProperty && _copy is not null) _copy.IsVisible = IsPointerOver;
    }

    private Button? _copy;

    /// <summary>
    /// The whole document as text (its markdown source). A selection never spans two paragraphs, because each is its
    /// own text block, so the view has a copy button (top right, while the pointer is over it) and the right-click
    /// menu offers "Kopírovat celý text" (owner, 2026-12-14: "tady se nedá kopírovat celý output").
    /// </summary>
    public async Task CopyAllAsync()
    {
        var text = Markdown;
        if (string.IsNullOrWhiteSpace(text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(text.Trim());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return; // The clipboard is held by another program: nothing copied, the icon does not confirm.
        }
        if (_copy?.Content is not SymbolIcon icon) return;
        icon.Symbol = Symbol.Checkmark;
        DispatcherTimer.RunOnce(() => icon.Symbol = Symbol.Copy, TimeSpan.FromSeconds(1.5));
    }

    private Button CopyButton()
    {
        var button = new Button
        {
            Content = new SymbolIcon { Symbol = Symbol.Copy, FontSize = 14 },
            Padding = new Thickness(6, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = IsPointerOver,
            Focusable = false,
        };
        button.Classes.Add("small");
        ToolTip.SetTip(button, "Kopírovat celý text");
        button.Click += async (_, _) => await CopyAllAsync();
        return button;
    }

    private void Render()
    {
        var text = Markdown;
        if (string.IsNullOrWhiteSpace(text))
        {
            Content = null;
            _copy = null;
            return;
        }
        var document = Markdig.Markdown.Parse(text, Pipeline);
        _copy = CopyButton();
        // A transparent background makes the gaps between paragraphs count as "pointer over" too.
        Content = new Panel { Background = Brushes.Transparent, Children = { Blocks(document, FontSize, depth: 0), _copy } };
    }

    private static StackPanel Blocks(ContainerBlock container, double size, int depth, bool tight = false)
    {
        var panel = new StackPanel { Spacing = tight ? size * 0.25 : size * 0.6 };
        foreach (var block in container)
            if (BlockControl(block, size, depth) is { } control) panel.Children.Add(control);
        return panel;
    }

    private static Control? BlockControl(MdBlock block, double size, int depth) => block switch
    {
        HeadingBlock heading => Heading(heading, size),
        ParagraphBlock paragraph => Text(paragraph.Inline, size),
        ListBlock list => List(list, size, depth),
        QuoteBlock quote => new Border
        {
            BorderBrush = RuleBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 2, 0, 2),
            Opacity = 0.85,
            Child = Blocks(quote, size, depth),
        },
        Table table => TableControl(table, size, depth),
        CodeBlock code => Code(code, size), // also FencedCodeBlock; HtmlBlock is a CodeBlock too and stays text
        ThematicBreakBlock => new Border { Height = 1, Background = RuleBrush, Margin = new Thickness(0, size * 0.4) },
        LinkReferenceDefinitionGroup or BlankLineBlock => null,
        ContainerBlock other => Blocks(other, size, depth),
        LeafBlock leaf when leaf.Inline is not null => Text(leaf.Inline, size),
        _ => null,
    };

    private static Control Heading(HeadingBlock heading, double size)
    {
        var scale = heading.Level switch { 1 => 1.55, 2 => 1.35, 3 => 1.18, _ => 1.05 };
        var text = Text(heading.Inline, size * scale);
        text.FontWeight = heading.Level <= 2 ? FontWeight.Bold : FontWeight.SemiBold;
        text.Margin = new Thickness(0, size * 0.5, 0, 0);
        if (heading.Level > 2) return text;
        return new Border
        {
            BorderBrush = RuleBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 0, size * 0.25),
            Child = text,
        };
    }

    private static Border List(ListBlock list, double size, int depth)
    {
        var panel = new StackPanel { Spacing = size * 0.3 };
        var number = list.IsOrdered && int.TryParse(list.OrderedStart, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            // A task item's box is its marker; a bullet beside it is noise.
            var isTask = item.FirstOrDefault() is ParagraphBlock { Inline.FirstChild: TaskList };
            string marker;
            if (list.IsOrdered) marker = $"{number++}.";
            else if (isTask) marker = "";
            else marker = Bullets[Math.Min(depth, Bullets.Length - 1)];
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            var bullet = new TextBlock
            {
                Text = marker,
                FontSize = size,
                MinWidth = size * 1.3,
                Margin = new Thickness(0, 0, size * 0.3, 0),
                TextAlignment = TextAlignment.Right,
                Opacity = 0.75,
            };
            var content = Blocks(item, size, depth + 1, tight: !list.IsLoose);
            Grid.SetColumn(content, 1);
            row.Children.Add(bullet);
            row.Children.Add(content);
            panel.Children.Add(row);
        }
        return new Border { Padding = new Thickness(depth == 0 ? size * 0.2 : 0, 0, 0, 0), Child = panel };
    }

    private static Border Code(CodeBlock code, double size)
    {
        var text = code.Lines.ToString().TrimEnd('\r', '\n');
        return new Border
        {
            Background = CodeBackground,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = new SelectableTextBlock { Text = text, FontFamily = Mono, FontSize = size * 0.92 },
            },
        };
    }

    private static ScrollViewer TableControl(Table table, double size, int depth)
    {
        var rows = table.OfType<TableRow>().ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var grid = new Grid();
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < rows[r].Count; c++)
            {
                var cell = (TableCell)rows[r][c];
                var content = Blocks(cell, size, depth, tight: true);
                content.MaxWidth = 420;
                content.HorizontalAlignment = (c < table.ColumnDefinitions.Count ? table.ColumnDefinitions[c].Alignment : null) switch
                {
                    TableColumnAlign.Center => HorizontalAlignment.Center,
                    TableColumnAlign.Right => HorizontalAlignment.Right,
                    _ => HorizontalAlignment.Left,
                };
                if (rows[r].IsHeader)
                    foreach (var tb in content.Children.OfType<TextBlock>()) tb.FontWeight = FontWeight.SemiBold;
                var border = new Border
                {
                    BorderBrush = RuleBrush,
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(8, 4),
                    Background = rows[r].IsHeader ? CodeBackground : null,
                    Child = content,
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, c);
                grid.Children.Add(border);
            }
        }
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border
            {
                BorderBrush = RuleBrush,
                BorderThickness = new Thickness(1, 1, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = grid,
            },
        };
    }

    // ---- inlines: flattened into styled runs, so a click's character offset maps straight to a link ----

    private sealed record RunStyle(bool Bold = false, bool Italic = false, bool Strike = false, bool Monospace = false, string? Link = null);

    private sealed record LinkSpan(int Start, int End, string Url);

    private static SelectableTextBlock Text(ContainerInline? inline, double size)
    {
        var block = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = size };
        var links = new List<LinkSpan>();
        var offset = 0;
        if (inline is not null) AddInlines(block.Inlines!, inline, new RunStyle(), links, ref offset);
        if (links.Count > 0) WireLinks(block, links);
        return block;
    }

    private static void AddInlines(InlineCollection target, ContainerInline container, RunStyle style, List<LinkSpan> links, ref int offset)
    {
        foreach (var inline in container) AddInline(target, inline, style, links, ref offset);
    }

    private static void AddInline(InlineCollection target, MdInline inline, RunStyle style, List<LinkSpan> links, ref int offset)
    {
        switch (inline)
        {
            case LiteralInline literal:
                AddRun(target, literal.Content.ToString(), style, links, ref offset);
                break;
            case CodeInline code:
                AddRun(target, code.Content, style with { Monospace = true }, links, ref offset);
                break;
            case LineBreakInline lineBreak:
                AddRun(target, lineBreak.IsHard ? "\n" : " ", style, links, ref offset);
                break;
            case TaskList task:
                // Geometric shapes, not ☑/☐: those fall back to the colour emoji font.
                AddRun(target, task.Checked ? "■ " : "□ ", style, links, ref offset);
                break;
            case EmphasisInline emphasis:
                var inner = (emphasis.DelimiterChar, emphasis.DelimiterCount) switch
                {
                    ('~', _) => style with { Strike = true },
                    (_, >= 2) => style with { Bold = true },
                    _ => style with { Italic = true },
                };
                AddInlines(target, emphasis, inner, links, ref offset);
                break;
            case LinkInline { IsImage: true } image:
                // Never loaded: see the class comment.
                var alt = string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
                AddRun(target, $"[obrázek: {(alt.Length > 0 ? alt : "bez popisu")} · {image.Url}]", style with { Italic = true }, links, ref offset);
                break;
            case LinkInline link:
                var linked = style with { Link = link.GetDynamicUrl?.Invoke() ?? link.Url };
                if (link.FirstChild is null) AddRun(target, link.Url ?? "", linked, links, ref offset);
                else AddInlines(target, link, linked, links, ref offset);
                break;
            case AutolinkInline auto:
                AddRun(target, auto.Url, auto.IsEmail ? style : style with { Link = auto.Url }, links, ref offset);
                break;
            case HtmlEntityInline entity:
                AddRun(target, entity.Transcoded.ToString(), style, links, ref offset);
                break;
            case HtmlInline html:
                AddRun(target, html.Tag, style with { Monospace = true }, links, ref offset);
                break;
            case ContainerInline container:
                AddInlines(target, container, style, links, ref offset);
                break;
            default:
                AddRun(target, inline.ToString() ?? "", style, links, ref offset);
                break;
        }
    }

    private static void AddRun(InlineCollection target, string text, RunStyle style, List<LinkSpan> links, ref int offset)
    {
        if (text.Length == 0) return;
        var run = new Run(text);
        if (style.Bold) run.FontWeight = FontWeight.SemiBold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Monospace)
        {
            run.FontFamily = Mono;
            run.Background = CodeBackground;
        }
        var decorations = new TextDecorationCollection();
        if (style.Strike) decorations.AddRange(TextDecorations.Strikethrough);
        if (style.Link is { } url && LinkGuard.IsWebLink(url))
        {
            run.Foreground = LinkBrush;
            decorations.AddRange(TextDecorations.Underline);
            links.Add(new LinkSpan(offset, offset + text.Length, url.Trim()));
        }
        if (decorations.Count > 0) run.TextDecorations = decorations;
        target.Add(run);
        offset += text.Length;
    }

    private static void WireLinks(SelectableTextBlock block, List<LinkSpan> links)
    {
        string? LinkAt(PointerEventArgs e)
        {
            var point = e.GetPosition(block);
            var hit = block.TextLayout.HitTestPoint(new Point(point.X - block.Padding.Left, point.Y - block.Padding.Top));
            if (!hit.IsInside) return null;
            var index = hit.TextPosition;
            return links.FirstOrDefault(l => index >= l.Start && index < l.End)?.Url;
        }

        block.PointerMoved += (_, e) =>
        {
            var url = LinkAt(e);
            // One shared cursor, not a new native one on every mouse move (agy code review M-35).
            block.Cursor = url is null ? null : HandCursor.Value;
            ToolTip.SetTip(block, url);
        };
        block.PointerReleased += (_, e) =>
        {
            // A drag that selected text is not a click.
            if (e.InitialPressMouseButton != MouseButton.Left || block.SelectionStart != block.SelectionEnd) return;
            if (LinkAt(e) is not { } url || !LinkGuard.IsWebLink(url)) return;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // No browser registered: nothing to do from a text view.
            }
        };
    }
}
