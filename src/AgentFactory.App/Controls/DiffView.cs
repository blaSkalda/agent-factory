using AgentFactory.Core;
using AgentFactory.Core.Git;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace AgentFactory.App.Controls;

/// <summary>
/// The run's diff by file (owner, 2026-11-20: "Diff by měl mít MD viewer taky"): changed files on the left with their
/// +/− counts, the selected one on the right. A markdown file opens rendered (<see cref="MarkdownView"/>), with
/// "Změny" switching to its coloured diff; everything else shows the coloured diff. The rendered page is the file as
/// it is in the repository now, or, for a new file the repository no longer has, its content rebuilt from the diff.
/// </summary>
public sealed class DiffView : UserControl
{
    public static readonly StyledProperty<string?> DiffProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(Diff));
    public static readonly StyledProperty<string?> RepoPathProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(RepoPath));

    public string? Diff { get => GetValue(DiffProperty); set => SetValue(DiffProperty, value); }
    public string? RepoPath { get => GetValue(RepoPathProperty); set => SetValue(RepoPathProperty, value); }

    private const long MaxPreviewBytes = 2 * 1024 * 1024;
    private static readonly FontFamily Mono = new("Cascadia Mono,Consolas,Menlo,monospace");
    private static readonly IBrush AddedBack = new SolidColorBrush(Color.FromArgb(0x33, 0x2E, 0xA0, 0x43));
    private static readonly IBrush RemovedBack = new SolidColorBrush(Color.FromArgb(0x33, 0xD7, 0x3A, 0x49));
    private static readonly IBrush HunkBack = new SolidColorBrush(Color.FromArgb(0x22, 0x3D, 0x8B, 0xFD));
    private static readonly IBrush AddedText = new SolidColorBrush(Color.Parse("#2EA043"));
    private static readonly IBrush RemovedText = new SolidColorBrush(Color.Parse("#D73A49"));

    private readonly ListBox _files = new() { Background = Brushes.Transparent };
    private readonly TextBlock _title = new() { FontFamily = Mono, FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _source = new() { FontSize = 11.5, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    // One group per instance: Továrna and Historie each have a DiffView, and a shared group name unchecks the other's.
    private readonly string _group = "diffmode-" + Guid.NewGuid().ToString("N");
    private readonly RadioButton _previewButton = new() { Content = "Náhled", IsChecked = true, Margin = new Thickness(0, 0, 8, 0) };
    private readonly RadioButton _changesButton = new() { Content = "Změny" };
    private readonly StackPanel _modes;
    private readonly MarkdownView _markdown = new() { FontSize = 13.5, Margin = new Thickness(4, 0, 14, 0) };
    private readonly ScrollViewer _markdownScroll;
    private readonly ListBox _lines = new() { Background = Brushes.Transparent };
    private readonly TextBlock _empty = new()
    {
        Text = "Zatím žádné změny. Diff se ukáže, až uzly něco změní (vůči stavu na začátku běhu).",
        Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
    };
    private readonly Grid _body;

    public DiffView()
    {
        _files.ItemTemplate = new FuncDataTemplate<DiffFile>((file, _) => file is null ? new Panel() : FileRow(file), supportsRecycling: false);
        _files.SelectionChanged += (_, _) => ShowSelected();
        _lines.ItemTemplate = new FuncDataTemplate<DiffLine>((line, _) => line is null ? new Panel() : LineRow(line), supportsRecycling: false);
        _lines.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(0)), new Setter(MinHeightProperty, 0d) },
        });
        _previewButton.GroupName = _changesButton.GroupName = _group;
        _previewButton.IsCheckedChanged += (_, _) => ShowSelected();
        _markdownScroll = new ScrollViewer { Content = _markdown, Padding = new Thickness(8) };
        _modes = new StackPanel { Orientation = Orientation.Horizontal, Children = { _previewButton, _changesButton } };

        var header = new DockPanel { Margin = new Thickness(8, 4, 8, 6) };
        DockPanel.SetDock(_modes, Dock.Right);
        header.Children.Add(_modes);
        var titles = new StackPanel { Orientation = Orientation.Horizontal, Children = { _title, _source } };
        header.Children.Add(titles);

        var right = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        right.Children.Add(header);
        right.Children.Add(new Panel { Children = { _markdownScroll, _lines } });

        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent, Width = 6 };
        _body = new Grid { ColumnDefinitions = new ColumnDefinitions("260,6,*") };
        Grid.SetColumn(_files, 0);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(right, 2);
        _body.Children.Add(_files);
        _body.Children.Add(splitter);
        _body.Children.Add(right);

        Content = new Panel { Children = { _body, _empty } };
        Render();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DiffProperty) Render();
        else if (change.Property == RepoPathProperty) ShowSelected();
    }

    private void Render()
    {
        var keep = (_files.SelectedItem as DiffFile)?.Path;
        var files = DiffFiles.Parse(Diff);
        _files.ItemsSource = files;
        _empty.IsVisible = files.Count == 0;
        _body.IsVisible = files.Count > 0;
        // Keep the file the user was reading; otherwise start with a markdown file, the reason for this view.
        _files.SelectedItem = files.FirstOrDefault(f => f.Path == keep) ?? files.FirstOrDefault(f => f.IsMarkdown && f.Status != DiffFileStatus.Deleted) ?? (files.Count > 0 ? files[0] : null);
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (_files.SelectedItem is not DiffFile file)
        {
            _title.Text = _source.Text = "";
            _modes.IsVisible = _markdownScroll.IsVisible = false;
            _lines.ItemsSource = null;
            return;
        }
        _title.Text = file.Path;
        var preview = file.IsMarkdown && file.Status != DiffFileStatus.Deleted ? Preview(file) : null;
        _modes.IsVisible = preview is not null;
        var rendered = preview is not null && _previewButton.IsChecked == true;
        _markdownScroll.IsVisible = rendered;
        _lines.IsVisible = !rendered;
        _source.Text = rendered ? preview!.Value.Source : Counts(file);
        if (rendered)
        {
            _markdown.Markdown = preview!.Value.Text;
            _lines.ItemsSource = null;
        }
        else
        {
            _lines.ItemsSource = file.IsBinary && file.Lines.Count == 0
                ? [new DiffLine("Binární soubor: změnu nejde zobrazit jako text.", DiffLineKind.Meta)]
                : file.Lines;
        }
    }

    /// <summary>The file as it is in the repository now; a new file the repository no longer has, from the diff.</summary>
    private (string Text, string Source)? Preview(DiffFile file)
    {
        if (!string.IsNullOrWhiteSpace(RepoPath))
        {
            try
            {
                var full = RepoPaths.ResolveInside(RepoPath, file.Path);
                var info = new FileInfo(full);
                if (info.Exists && info.Length <= MaxPreviewBytes)
                    return (File.ReadAllText(full), $"aktuální obsah v repozitáři · {Counts(file)}");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { /* unreadable now: fall back to the content rebuilt from the diff */ }
        }
        return file.NewFileContent is { } content ? (content, $"obsah z diffu · {Counts(file)}") : null;
    }

    private static string Counts(DiffFile file) => file.Status switch
    {
        DiffFileStatus.Added => $"nový soubor, +{file.AddedCount}",
        DiffFileStatus.Deleted => $"smazaný soubor, −{file.RemovedCount}",
        DiffFileStatus.Renamed => $"přejmenovaný, +{file.AddedCount} −{file.RemovedCount}",
        _ => $"+{file.AddedCount} −{file.RemovedCount}",
    } + (file.IsBinary ? " (binární)" : "");

    private static DockPanel FileRow(DiffFile file)
    {
        var mark = file.Status switch { DiffFileStatus.Added => "A", DiffFileStatus.Deleted => "D", DiffFileStatus.Renamed => "R", _ => "M" };
        var name = Path.GetFileName(file.Path);
        var folder = Path.GetDirectoryName(file.Path)?.Replace('\\', '/') ?? "";
        var counts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (file.AddedCount > 0) counts.Children.Add(new TextBlock { Text = $"+{file.AddedCount}", Foreground = AddedText, FontSize = 11 });
        if (file.RemovedCount > 0) counts.Children.Add(new TextBlock { Text = $"−{file.RemovedCount}", Foreground = RemovedText, FontSize = 11 });
        if (file.IsBinary) counts.Children.Add(new TextBlock { Text = "bin", Opacity = 0.6, FontSize = 11 });
        var text = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = name, FontWeight = file.IsMarkdown ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = folder, FontSize = 10.5, Opacity = 0.55, TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = folder.Length > 0 },
                counts,
            },
        };
        var badge = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = file.Status switch { DiffFileStatus.Added => AddedBack, DiffFileStatus.Deleted => RemovedBack, _ => HunkBack },
            Child = new TextBlock { Text = mark, FontSize = 11, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var row = new DockPanel();
        ToolTip.SetTip(row, file.Path);
        DockPanel.SetDock(badge, Dock.Left);
        row.Children.Add(badge);
        row.Children.Add(text);
        return row;
    }

    private static Border LineRow(DiffLine line) => new Border
    {
        Background = line.Kind switch
        {
            DiffLineKind.Added => AddedBack,
            DiffLineKind.Removed => RemovedBack,
            DiffLineKind.Hunk => HunkBack,
            _ => Brushes.Transparent,
        },
        Padding = new Thickness(8, 0),
        Child = new SelectableTextBlock
        {
            Text = line.Text.Length == 0 ? " " : line.Text,
            FontFamily = Mono,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = line.Kind is DiffLineKind.Meta or DiffLineKind.Hunk ? 0.7 : 1,
        },
    };
}
