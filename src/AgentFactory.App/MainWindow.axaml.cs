using System.Collections.Specialized;
using AgentFactory.App.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgentFactory.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "A Window is not disposable; the view model is disposed in Closed.")]
public partial class MainWindow : Window, IUiServices
{
    private readonly FactoryShell _shell = new();
    /// <summary>The workspace on screen (<see cref="FactoryShell.Current"/>); the window follows it from task to task.</summary>
    private MainViewModel _viewModel;

    /// <summary>"Otevřít" next to a handoff: the inspector's (node) or a past run's (history) in its own window.</summary>
    private void OnOpenMarkdown(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var (title, markdown) = (sender as Control)?.DataContext switch
        {
            FlowNodeViewModel node => ($"{node.Title} · {node.HandoffFile}", node.HandoffText),
            Core.Sessions.HandoffFile file => (file.Name, file.Text),
            MainViewModel main => ("Upřesněné zadání", $"## Tvoje zadání\n\n{main.TaskText.Trim()}\n\n---\n\n{main.Brief}"),
            _ => ("", ""),
        };
        if (markdown.Length > 0) new Controls.MarkdownWindow(title, markdown).Show(this);
    }

    /// <summary>"Kopírovat log" in Průběh: the selected session's events, one line each, as on screen.</summary>
    private async void OnCopyLog(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboardAsync(string.Join(Environment.NewLine,
            _viewModel.RunSessions.Events.Select(row => $"{row.Time}  [{row.Label}]  {row.Text}")), "Log zkopírován do schránky.");

    /// <summary>The copy button above the node browser's console.</summary>
    private async void OnCopyConsole(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await CopyToClipboardAsync(string.Join(Environment.NewLine,
            _viewModel.RunSessions.ConsoleLines.Select(row => row.Text)), "Konzole zkopírována do schránky.");

    private async Task CopyToClipboardAsync(string text, string done)
    {
        if (text.Length == 0 || Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(text);
            _viewModel.StatusText = done;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _viewModel.StatusText = $"Kopírování selhalo: {ex.Message}";
        }
    }

    /// <summary>Ctrl+Enter in a message box (<c>TextBox.composer</c>) runs the command in its Tag: the consultation, the refinement.</summary>
    private static void OnComposerKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter || !e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control)) return;
        var box = (e.Source as Control)?.FindAncestorOfType<TextBox>(includeSelf: true);
        if (box is null || !box.Classes.Contains("composer") || box.Tag is not System.Windows.Input.ICommand command) return;
        e.Handled = true;
        if (command.CanExecute(null)) command.Execute(null);
    }

    public MainWindow()
    {
        _viewModel = _shell.Current;
        InitializeComponent();
        Graph.LinkRequested += (from, to) => _viewModel.LinkNodes(from, to);
        // Tunnel: a TextBox that accepts Return inserts the newline and handles the key before a bubbling handler runs.
        AddHandler(KeyDownEvent, OnComposerKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Title = $"Agent Factory {AppVersion}";
        // The header lives in the title bar; keep clear of the caption buttons (Windows/Linux: minimise/maximise/
        // close on the right, macOS: traffic lights on the left). Measured on Windows 11 with UI Automation,
        // 2026-11-20: three 45-px buttons whose right end sits 55 px inside the window rect while the client
        // content starts 9 px in, i.e. ~186 px of the client's right edge are theirs. 150 was not enough.
        HeaderGrid.Margin = OperatingSystem.IsMacOS() ? new Avalonia.Thickness(80, 0, 12, 0) : new Avalonia.Thickness(12, 0, 200, 0);
        _shell.Ui = this;
        DataContext = _viewModel;
        _shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FactoryShell.Current)) ShowWorkspace(_shell.Current);
        };

        // The log follows new lines while it is scrolled to the bottom; scrolling up to read stops that until
        // the user scrolls back down. ScrollIntoView was not enough: with virtualised, wrapped rows it stopped
        // short, and it did nothing while the Průběh tab was hidden.
        EventsList.TemplateApplied += (_, _) => Dispatcher.UIThread.Post(AttachLogScroll, DispatcherPriority.Loaded);
        _viewModel.RunSessions.Events.CollectionChanged += OnLogChanged;
        Opened += async (_, _) => await _shell.StartupAsync();
        Closing += (_, _) =>
        {
            _shell.SaveSettings();
            _shell.Shutdown(); // no orphaned claude/agy/codex left editing the repository
            _shell.Updates.InstallOnExit();
        };
        // After Closing has stopped the runs and the tools; the process ends right after.
        Closed += (_, _) => _shell.Dispose();
        _shell.Updates.RestartRequested += Close;

        // The node inspector: its width follows the splitter and is remembered.
        var inspectorColumn = FlowGrid.ColumnDefinitions[2];
        inspectorColumn.Width = new GridLength(_viewModel.InspectorWidth);
        inspectorColumn.MinWidth = MainViewModel.MinInspectorWidth;
        inspectorColumn.PropertyChanged += (_, e) =>
        {
            if (e.Property == ColumnDefinition.WidthProperty && !_viewModel.IsInspectorFloating
                && inspectorColumn.Width is { IsAbsolute: true, Value: > 0 } width)
                _viewModel.InspectorWidth = width.Value;
        };
        WireFloatingInspector();
    }

    public MainViewModel ViewModel => _viewModel;
    public FactoryShell Shell => _shell;

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) _followLog = true;
        if (_followLog) Dispatcher.UIThread.Post(() => _logScroll?.ScrollToEnd(), DispatcherPriority.Background);
    }

    /// <summary>
    /// Another task's workspace comes on screen (<see cref="FactoryShell.Show"/>): the whole window binds to it, and what
    /// the code here wired to the old one (the log's scrolling, the inspector while an approval waits) moves over.
    /// </summary>
    private void ShowWorkspace(MainViewModel workspace)
    {
        var old = _viewModel;
        if (old == workspace) return;
        old.RunSessions.Events.CollectionChanged -= OnLogChanged;
        old.PropertyChanged -= OnWorkspacePropertyChanged;
        if (_inspectorMaximized) RestoreInspector(); // the old task's approval is not on screen any more
        _viewModel = workspace;
        DataContext = workspace;
        workspace.RunSessions.Events.CollectionChanged += OnLogChanged;
        workspace.PropertyChanged += OnWorkspacePropertyChanged;
        _followLog = true;
        Dispatcher.UIThread.Post(() =>
        {
            _logScroll?.ScrollToEnd();
            if (_viewModel.IsAwaitingApproval) MaximizeInspector();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// An approval is waiting: the panel takes the whole graph area; decided or canceled: back where it was.
    /// Posted, because the view model switches to the Flow tab right after it sets the pending approval.
    /// </summary>
    private void OnWorkspacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.IsAwaitingApproval)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel.IsAwaitingApproval) MaximizeInspector();
            else RestoreInspector();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Docks the node inspector beside the graph or floats it over the graph, inside this window (owner, 2026-11-20:
    /// "floatable a měnitelné velikosti", then "floating v kontextu toho okna, ne standalone okno"). The same controls
    /// move between the dock and the overlay, so a half-typed plan survives. Floating, it is dragged by its header and
    /// resized by the corner grip, always kept inside the graph area; place and size are remembered.
    /// </summary>
    private void OnToggleInspectorFloat(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_inspectorMaximized) { RestoreInspector(); return; } // the user wants the graph back while the gate waits
        if (_viewModel.IsInspectorFloating) DockInspector();
        else FloatInspector();
    }

    private const double MinFloatHeight = 240;
    private const double FloatMargin = 8;

    private void FloatInspector()
    {
        var layer = InspectorLayer.Bounds.Size;
        InspectorHost.Child = null;
        FloatingInspectorHost.Child = InspectorPanel;
        FlowGrid.ColumnDefinitions[2].MinWidth = 0;
        FlowGrid.ColumnDefinitions[2].Width = new GridLength(0);
        InspectorSplitter.IsVisible = false;
        InspectorHost.IsVisible = false;

        // First time: where the docked panel was, as tall as the graph area.
        var width = _viewModel.InspectorFloatWidth > 0 ? _viewModel.InspectorFloatWidth : Math.Max(380, _viewModel.InspectorWidth);
        var height = _viewModel.InspectorFloatHeight > 0 ? _viewModel.InspectorFloatHeight : layer.Height - 2 * FloatMargin;
        var left = _viewModel.InspectorFloatWidth > 0 ? _viewModel.InspectorFloatLeft : layer.Width - width - FloatMargin;
        var top = _viewModel.InspectorFloatWidth > 0 ? _viewModel.InspectorFloatTop : FloatMargin;
        PlaceFloating(left, top, width, height);
        FloatingInspector.IsVisible = true;
        InspectorHeader.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeAll);
        _viewModel.IsInspectorFloating = true;
    }

    private void DockInspector()
    {
        FloatingInspector.IsVisible = false;
        FloatingInspectorHost.Child = null;
        InspectorHost.Child = InspectorPanel;
        InspectorHost.IsVisible = true;
        InspectorSplitter.IsVisible = true;
        InspectorHeader.Cursor = null;
        _viewModel.IsInspectorFloating = false;
        FlowGrid.ColumnDefinitions[2].Width = new GridLength(_viewModel.InspectorWidth);
        FlowGrid.ColumnDefinitions[2].MinWidth = MainViewModel.MinInspectorWidth;
    }

    private bool _inspectorMaximized;

    /// <summary>
    /// While an approval waits, the inspector covers the whole graph area, and goes back where it was (docked, or
    /// floating at its remembered place) once the user has decided (owner, 2026-11-20: "když je potřeba user input,
    /// ať se to maximalizuje přes flow a pak vrátí doprava po schválení"). The remembered place, size and the
    /// docked/floating choice are not touched, so nothing of this reaches the settings.
    /// </summary>
    private void MaximizeInspector()
    {
        if (_inspectorMaximized || !_viewModel.IsAwaitingApproval) return;
        _inspectorMaximized = true;
        if (!_viewModel.IsInspectorFloating)
        {
            InspectorHost.Child = null;
            FloatingInspectorHost.Child = InspectorPanel;
            FlowGrid.ColumnDefinitions[2].MinWidth = 0;
            FlowGrid.ColumnDefinitions[2].Width = new GridLength(0);
            InspectorSplitter.IsVisible = false;
            InspectorHost.IsVisible = false;
            FloatingInspector.IsVisible = true;
        }
        InspectorHeader.Cursor = null;
        SetResizeThumbs(false);
        FillLayer();
    }

    private void RestoreInspector()
    {
        if (!_inspectorMaximized) return;
        _inspectorMaximized = false;
        SetResizeThumbs(true);
        if (_viewModel.IsInspectorFloating)
        {
            InspectorHeader.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeAll);
            PlaceFloating(_viewModel.InspectorFloatLeft, _viewModel.InspectorFloatTop, _viewModel.InspectorFloatWidth, _viewModel.InspectorFloatHeight);
        }
        else DockInspector();
    }

    private void FillLayer()
    {
        var layer = InspectorLayer.Bounds.Size;
        if (layer.Width <= 0 || layer.Height <= 0) return; // the tab is hidden: filled when the layer gets its size
        FloatingInspector.Width = layer.Width;
        FloatingInspector.Height = layer.Height;
        Canvas.SetLeft(FloatingInspector, 0);
        Canvas.SetTop(FloatingInspector, 0);
    }

    private void SetResizeThumbs(bool visible)
    {
        foreach (var thumb in new[] { InspectorResizeLeft, InspectorResizeRight, InspectorResizeBottom, InspectorResizeBottomLeft, InspectorResizeGrip })
            thumb.IsVisible = visible;
    }

    /// <summary>Sets the floating panel's place and size, kept inside the graph area, and remembers them.</summary>
    private void PlaceFloating(double left, double top, double width, double height)
    {
        var layer = InspectorLayer.Bounds.Size;
        if (layer.Width <= 0 || layer.Height <= 0) return; // not laid out yet (tab hidden): keep what was remembered
        width = Math.Clamp(width, MainViewModel.MinInspectorWidth, Math.Max(MainViewModel.MinInspectorWidth, layer.Width - 2 * FloatMargin));
        height = Math.Clamp(height, MinFloatHeight, Math.Max(MinFloatHeight, layer.Height - 2 * FloatMargin));
        left = Math.Clamp(left, 0, Math.Max(0, layer.Width - width));
        top = Math.Clamp(top, 0, Math.Max(0, layer.Height - height));
        FloatingInspector.Width = width;
        FloatingInspector.Height = height;
        Canvas.SetLeft(FloatingInspector, left);
        Canvas.SetTop(FloatingInspector, top);
        (_viewModel.InspectorFloatLeft, _viewModel.InspectorFloatTop) = (left, top);
        (_viewModel.InspectorFloatWidth, _viewModel.InspectorFloatHeight) = (width, height);
    }

    /// <summary>Moves the left edge by <paramref name="left"/>, the right by <paramref name="right"/>, the bottom by <paramref name="bottom"/>.</summary>
    private void ResizeFloating(double left, double right, double bottom)
    {
        var x = Canvas.GetLeft(FloatingInspector);
        var edge = x + FloatingInspector.Width;
        if (left != 0)
        {
            // The right edge stays put; the left one stops at the area's edge and at the minimum width.
            var newX = Math.Clamp(x + left, 0, Math.Max(0, edge - MainViewModel.MinInspectorWidth));
            PlaceFloating(newX, Canvas.GetTop(FloatingInspector), edge - newX, FloatingInspector.Height + bottom);
            return;
        }
        var maxWidth = InspectorLayer.Bounds.Width - x; // widening to the right never pushes the panel left
        PlaceFloating(x, Canvas.GetTop(FloatingInspector),
            Math.Min(FloatingInspector.Width + right, Math.Max(MainViewModel.MinInspectorWidth, maxWidth)),
            FloatingInspector.Height + bottom);
    }

    private Point? _dragFrom;

    private void WireFloatingInspector()
    {
        InspectorHeader.PointerPressed += (_, e) =>
        {
            if (_inspectorMaximized || !_viewModel.IsInspectorFloating || !e.GetCurrentPoint(InspectorHeader).Properties.IsLeftButtonPressed) return;
            // The dock button sits in the header: a press on it is a click, not a drag.
            if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
            _dragFrom = e.GetPosition(InspectorLayer) - new Point(Canvas.GetLeft(FloatingInspector), Canvas.GetTop(FloatingInspector));
            e.Pointer.Capture(InspectorHeader);
            e.Handled = true;
        };
        InspectorHeader.PointerMoved += (_, e) =>
        {
            if (_dragFrom is not { } from) return;
            var at = e.GetPosition(InspectorLayer) - from;
            PlaceFloating(at.X, at.Y, FloatingInspector.Width, FloatingInspector.Height);
        };
        InspectorHeader.PointerReleased += (_, e) =>
        {
            if (_dragFrom is null) return;
            _dragFrom = null;
            e.Pointer.Capture(null);
        };
        InspectorHeader.PointerCaptureLost += (_, _) => _dragFrom = null;
        // Edges and corners: left ones move the left edge and keep the right one in place.
        InspectorResizeGrip.DragDelta += (_, e) => ResizeFloating(0, e.Vector.X, e.Vector.Y);
        InspectorResizeRight.DragDelta += (_, e) => ResizeFloating(0, e.Vector.X, 0);
        InspectorResizeBottom.DragDelta += (_, e) => ResizeFloating(0, 0, e.Vector.Y);
        InspectorResizeLeft.DragDelta += (_, e) => ResizeFloating(e.Vector.X, 0, 0);
        InspectorResizeBottomLeft.DragDelta += (_, e) => ResizeFloating(e.Vector.X, 0, e.Vector.Y);
        // A smaller window pulls the panel back inside.
        InspectorLayer.PropertyChanged += (_, e) =>
        {
            if (e.Property != BoundsProperty) return;
            if (_inspectorMaximized) FillLayer();
            else if (_viewModel.IsInspectorFloating)
                PlaceFloating(Canvas.GetLeft(FloatingInspector), Canvas.GetTop(FloatingInspector), FloatingInspector.Width, FloatingInspector.Height);
        };
        _viewModel.PropertyChanged += OnWorkspacePropertyChanged;
    }

    private ScrollViewer? _logScroll;
    private bool _followLog = true;

    private void AttachLogScroll()
    {
        if (_logScroll is not null) return;
        _logScroll = EventsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_logScroll is null) return;
        _logScroll.ScrollChanged += (_, e) =>
        {
            var sv = _logScroll;
            // Content grew (new lines, rows realised, tab shown): stay at the end if we were following.
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0)
            {
                if (_followLog) sv.ScrollToEnd();
                return;
            }
            // The user moved: follow again only once they are back at the bottom.
            if (e.OffsetDelta.Y != 0)
                _followLog = sv.Offset.Y >= sv.Extent.Height - sv.Viewport.Height - 24;
        };
    }

    /// <summary>The project's &lt;Version&gt;, without the "+commit" suffix the SDK appends.</summary>
    public static string AppVersion { get; } =
        (System.Reflection.Assembly.GetExecutingAssembly()
             .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
             .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
         ?? "0.0.0").Split('+')[0];

    /// <summary>Historie: "Všechny běhy" clears the task filter (the command then reloads the list).</summary>
    /// <summary>Clearing the task filter reloads the list by itself; already clear, it is reloaded once (one load, not two: agy review M-37).</summary>
    private void ShowAllRuns(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.History.SelectedTask is null) _viewModel.History.Refresh();
        else _viewModel.History.SelectedTask = null;
    }

    /// <summary>"Nová úloha" on the Úlohy page opens the new task in Továrna.</summary>
    private void ShowFactoryAfterNewTask(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.SelectedTabIndex = 0;

    /// <summary>A small modal yes/no window; "Ne" is the default (Enter / Esc never delete anything by accident).</summary>
    public async Task<bool> ConfirmAsync(string title, string message, string yes = "Ano, smazat")
    {
        var yesButton = new Button { Content = yes, Classes = { "accent" }, Padding = new Avalonia.Thickness(14, 6) };
        var no = new Button { Content = "Ne", IsDefault = true, IsCancel = true, Padding = new Avalonia.Thickness(14, 6) };
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 16,
                Children =
                {
                    new SelectableTextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { no, yesButton },
                    },
                },
            },
        };
        yesButton.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(this);
    }

    public async Task<IReadOnlyList<string>> PickImagesAsync(string? startFolder)
    {
        var options = new FilePickerOpenOptions
        {
            Title = "Vyber předlohy v repozitáři",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Obrázky") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }],
        };
        if (startFolder is not null)
            options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startFolder);
        var files = await StorageProvider.OpenFilePickerAsync(options);
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> SaveFlowFileAsync(string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Exportovat flow",
            SuggestedFileName = suggestedName,
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("Flow Agent Factory") { Patterns = ["*.flow.json", "*.json"] }],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> OpenFlowFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Importovat flow",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Flow Agent Factory") { Patterns = ["*.flow.json", "*.json"] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string? startFolder)
    {
        var options = new FolderPickerOpenOptions
        {
            Title = "Vyber repozitář, ve kterém má továrna pracovat",
            AllowMultiple = false,
        };
        if (startFolder is not null)
            options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startFolder);

        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
