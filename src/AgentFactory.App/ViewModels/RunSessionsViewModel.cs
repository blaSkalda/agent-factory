using System.Collections.ObjectModel;
using AgentFactory.Core;
using AgentFactory.Core.Browser;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>A console line of the watched page; warnings and errors are coloured.</summary>
public sealed record ConsoleRow(string Text)
{
    public bool IsError => Text.StartsWith("[error]", StringComparison.Ordinal) || Text.StartsWith("[výjimka]", StringComparison.Ordinal);
    public bool IsWarning => Text.StartsWith("[warning]", StringComparison.Ordinal);
}

/// <summary>One row of Průběh's session list: the whole run, or one node's session.</summary>
public sealed partial class SessionRow(string? stepId, string title, FlowNodeViewModel? node) : ObservableObject
{
    public string? StepId { get; } = stepId;
    public string Title { get; } = title;
    public FlowNodeViewModel? Node { get; } = node;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasBrowser))] private string? _browserUrl;
    /// <summary>The node's browser can be unmuted (<see cref="BrowserSound"/>); false = it runs with <c>--mute-audio</c>.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsMutedBadge))] private bool _canSwitchSound;
    /// <summary>Every factory browser starts muted; the user turns the sound on per node.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SoundLabel))] private bool _isMuted = true;
    [ObservableProperty] private bool _isSwitchingSound;
    [ObservableProperty] private string _soundNote = "";
    public bool HasBrowser => BrowserUrl is not null;
    public bool ShowsMutedBadge => !CanSwitchSound;
    public string SoundLabel => IsMuted ? "Zapnout zvuk" : "Ztlumit";
    public bool IsWholeRun => StepId is null;
}

/// <summary>
/// Průběh by session (owner, 2026-11-21: "v tabu Průběh bych dal sekce sessions a po kliku na ně by měl být inbuilt
/// browser, obrázky a log"): the whole run or one node, and for a node its log, its images and, when the factory gave it
/// a browser, a live view of that browser with its console (<see cref="CdpWatcher"/>).
/// </summary>
public sealed partial class RunSessionsViewModel : ObservableObject, IDisposable
{
    private const int MaxConsoleLines = 2000;
    /// <summary>About 30 pictures a second in the live view.</summary>
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);
    private readonly ObservableCollection<EventRow> _all;
    private readonly ObservableCollection<GeneratedImage> _allImages;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private CdpWatcher? _watcher;
    private int _watchGeneration;

    public RunSessionsViewModel(ObservableCollection<EventRow> all, ObservableCollection<GeneratedImage> allImages)
    {
        _all = all;
        _allImages = allImages;
        // "Celý běh" (StepId null) shows every row; a node shows its own. Rows trimmed from the full log (it keeps the
        // newest 5000) go here too, so this copy never grows past it (agy code review C-1, 2026-11-22: the whole-run
        // view used to take no live rows at all).
        _all.CollectionChanged += (_, e) =>
        {
            if (SelectedSession is not { } session) return;
            switch (e.Action)
            {
                case System.Collections.Specialized.NotifyCollectionChangedAction.Add:
                    foreach (var row in e.NewItems?.OfType<EventRow>() ?? [])
                        if (session.StepId is null || row.StepId == session.StepId) Events.Add(row);
                    break;
                case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
                    foreach (var row in e.OldItems?.OfType<EventRow>() ?? []) Events.Remove(row);
                    break;
                default:
                    RebuildEvents();
                    break;
            }
        };
        _allImages.CollectionChanged += (_, _) => RebuildImages();
    }

    public ObservableCollection<SessionRow> Sessions { get; } = [];
    /// <summary>The log of the selected session (the whole run's log for "Celý běh").</summary>
    public ObservableCollection<EventRow> Events { get; } = [];
    public ObservableCollection<GeneratedImage> Images { get; } = [];
    public ObservableCollection<ConsoleRow> ConsoleLines { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsBrowser), nameof(SessionTitle), nameof(SessionSubtitle))] private SessionRow? _selectedSession;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsLive))] private Bitmap? _browserFrame;
    [ObservableProperty] private string _browserStatus = "";
    [ObservableProperty] private string _browserPage = "";

    /// <summary>The running flow's browsers (sound switch); null between runs.</summary>
    public INodeBrowsers? Browsers { get; set; }

    public bool ShowsBrowser => SelectedSession?.HasBrowser == true;
    public string SessionTitle => SelectedSession?.Title ?? "";
    /// <summary>Under the title: what the node is and who plays it, or a note for the whole run.</summary>
    public string SessionSubtitle => SelectedSession?.Node is { } node ? $"{node.KindLabel} · {node.Subtitle}" : "všechny uzly běhu";
    public bool IsLive => BrowserFrame is not null;

    /// <summary>The run's nodes as sessions; "Celý běh" first. Browsers already known stay attached to their node.</summary>
    public void Load(IEnumerable<FlowNodeViewModel> nodes)
    {
        var browsers = Sessions.Where(s => s.BrowserUrl is not null).ToDictionary(s => s.StepId!, s => s.BrowserUrl);
        Sessions.Clear();
        Sessions.Add(new SessionRow(null, "Celý běh", null));
        foreach (var node in nodes)
            Sessions.Add(new SessionRow(node.Id, node.Title, node) { BrowserUrl = browsers.GetValueOrDefault(node.Id) });
        SelectedSession = Sessions[0];
    }

    /// <summary>
    /// The graph changed mid-run (a step-by-step run re-planned it): rows of nodes that stay keep their log, browser and
    /// selection; new nodes get a row, removed ones lose theirs.
    /// </summary>
    public void Sync(IEnumerable<FlowNodeViewModel> nodes)
    {
        var list = nodes.ToList();
        var ids = list.Select(n => n.Id).ToHashSet();
        foreach (var gone in Sessions.Where(s => s.StepId is { } id && !ids.Contains(id)).ToList()) Sessions.Remove(gone);
        foreach (var node in list.Where(n => Sessions.All(s => s.StepId != n.Id)))
            Sessions.Add(new SessionRow(node.Id, node.Title, node));
        SelectedSession ??= Sessions.FirstOrDefault();
    }

    /// <summary>A new run: no browsers yet.</summary>
    public void Reset(IEnumerable<FlowNodeViewModel> nodes)
    {
        foreach (var s in Sessions) ForgetBrowser(s);
        Load(nodes);
    }

    private static void ForgetBrowser(SessionRow row)
    {
        row.BrowserUrl = null;
        row.CanSwitchSound = false;
        row.IsMuted = true;
        row.SoundNote = "";
    }

    public void BrowserStarted(string stepId, string url)
    {
        if (Sessions.FirstOrDefault(s => s.StepId == stepId) is not { } row) return;
        row.BrowserUrl = url;
        row.IsMuted = true;
        row.CanSwitchSound = Browsers?.HasSoundSwitch(stepId) == true;
        if (row == SelectedSession) _ = WatchAsync(row);
        OnPropertyChanged(nameof(ShowsBrowser));
    }

    /// <summary>The run ended: its browsers are gone.</summary>
    public void BrowsersEnded()
    {
        Browsers = null;
        foreach (var s in Sessions) ForgetBrowser(s);
        _ = StopWatchingAsync("Prohlížeč skončil s během.");
        OnPropertyChanged(nameof(ShowsBrowser));
    }

    /// <summary>
    /// Turns the selected node's sound on or off (owner, 2026-11-22: "abys uměl pouštět hudbu a přehrát video"). It plays
    /// on this PC's speakers; the other nodes' browsers keep their own setting.
    /// </summary>
    [RelayCommand]
    private async Task ToggleSoundAsync()
    {
        if (SelectedSession is not { StepId: { } id, CanSwitchSound: true } row || Browsers is not { } browsers || row.IsSwitchingSound) return;
        row.IsSwitchingSound = true;
        try
        {
            var muted = await browsers.SetMutedAsync(id, !row.IsMuted, CancellationToken.None);
            if (muted is { } state) { row.IsMuted = state; row.SoundNote = ""; }
            else row.SoundNote = "Prohlížeč uzlu už neběží.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
        {
            row.SoundNote = $"Zvuk se nepodařilo přepnout: {ex.Message}";
        }
        finally
        {
            row.IsSwitchingSound = false;
        }
    }

    partial void OnSelectedSessionChanged(SessionRow? value)
    {
        RebuildEvents();
        RebuildImages();
        if (value?.HasBrowser == true) _ = WatchAsync(value);
        else _ = StopWatchingAsync("");
    }

    private void RebuildEvents()
    {
        Events.Clear();
        var id = SelectedSession?.StepId;
        foreach (var row in id is null ? _all : _all.Where(r => r.StepId == id)) Events.Add(row);
    }

    private void RebuildImages()
    {
        Images.Clear();
        var id = SelectedSession?.StepId;
        foreach (var image in id is null ? _allImages : _allImages.Where(i => i.StepId == id)) Images.Add(image);
    }

    private async Task WatchAsync(SessionRow row)
    {
        var generation = await StopWatchingAsync("Připojuji se k prohlížeči uzlu…");
        // Another selection may have started while the old watcher was being disposed: then this one is stale and must
        // not replace (and leak) the newer watcher (agy code review H-13).
        if (generation != _watchGeneration || row.BrowserUrl is not { } url) return;
        var watcher = new CdpWatcher();
        // A moving page (a game, a video) sends ~100 frames a second (measured 2026-11-22); only the newest frame of every
        // FrameInterval is decoded and shown, so the view stays smooth without decoding pictures nobody sees.
        byte[]? pending = null;
        var scheduled = 0;
        watcher.Frame += bytes =>
        {
            Volatile.Write(ref pending, bytes);
            if (Interlocked.Exchange(ref scheduled, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                do
                {
                    await Task.Delay(FrameInterval);
                    if (Interlocked.Exchange(ref pending, null) is { } latest) Show(latest, generation);
                    Volatile.Write(ref scheduled, 0);
                }
                while (Volatile.Read(ref pending) is not null && Interlocked.Exchange(ref scheduled, 1) == 0);
            });
        };
        watcher.Console += line => Dispatcher.UIThread.Post(() =>
        {
            if (generation != _watchGeneration) return;
            ConsoleLines.Add(new ConsoleRow(line));
            while (ConsoleLines.Count > MaxConsoleLines) ConsoleLines.RemoveAt(0);
        });
        watcher.PageChanged += page => Dispatcher.UIThread.Post(() => { if (generation == _watchGeneration) BrowserPage = page; });
        watcher.Closed += () => Dispatcher.UIThread.Post(() => { if (generation == _watchGeneration) BrowserStatus = "Prohlížeč se zavřel."; });
        _watcher = watcher;
        try
        {
            await watcher.StartAsync(url, _http, CancellationToken.None);
            if (generation == _watchGeneration) BrowserStatus = "Živě: prohlížeč uzlu. Obraz se ukáže, jakmile agent otevře stránku.";
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.WebSockets.WebSocketException or InvalidOperationException
                                       or ArgumentException or TaskCanceledException or System.Text.Json.JsonException or ObjectDisposedException)
        {
            if (generation == _watchGeneration) BrowserStatus = $"K prohlížeči se nejde připojit: {ex.Message}";
        }
    }

    private void Show(byte[] bytes, int generation)
    {
        Bitmap frame;
        try { frame = new Bitmap(new MemoryStream(bytes)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return; } // a frame that does not decode is skipped
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _watchGeneration) { frame.Dispose(); return; }
            var old = BrowserFrame;
            BrowserFrame = frame;
            old?.Dispose();
        });
    }

    /// <summary>Ends the current live view; returns the generation the next one starts with.</summary>
    private async Task<int> StopWatchingAsync(string status)
    {
        var generation = ++_watchGeneration;
        var watcher = _watcher;
        _watcher = null;
        BrowserStatus = status;
        BrowserPage = "";
        ConsoleLines.Clear();
        var frame = BrowserFrame;
        BrowserFrame = null;
        frame?.Dispose();
        if (watcher is not null) await watcher.DisposeAsync();
        return generation;
    }

    /// <summary>The HTTP client goes only after the watcher has stopped, never under a connect in progress (agy review H-13).</summary>
    public void Dispose() => _ = DisposeAsync();

    private async Task DisposeAsync()
    {
        try { await StopWatchingAsync(""); }
        finally { _http.Dispose(); }
    }
}
