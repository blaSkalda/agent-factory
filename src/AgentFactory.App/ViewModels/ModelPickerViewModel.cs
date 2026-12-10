using System.Collections.ObjectModel;
using AgentFactory.Core.Plugins;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// The model picker of a flow node or of the default tool. Options come from the plugin; "výchozí model" (empty id,
/// i.e. no <c>--model</c> flag) is always first. A remembered model the plugin no longer lists stays selectable as
/// "(uložený)", so a reload never silently switches the model.
/// </summary>
public sealed partial class ModelPickerViewModel : ObservableObject
{
    public static readonly ModelOption Default = ModelSelection.Default;
    private readonly ModelSelection _state = new();
    private bool _applying;

    public ObservableCollection<ModelOption> Options { get; } = [Default];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Value))] private ModelOption? _selected = Default;

    /// <summary>The model id to pass to the tool; null = the tool's default.</summary>
    public string? Value => _state.Value;

    partial void OnSelectedChanged(ModelOption? value)
    {
        if (_applying) return;
        _state.Select(value);
        OnPropertyChanged(nameof(Value));
    }

    /// <summary>Clears any pending preferred model (used when a node switches to a different plugin).</summary>
    public void Reset()
    {
        _state.Reset();
        SyncFromState();
    }

    /// <param name="loader">Where the list comes from (the main view model caches it per plugin); null = no plugin.</param>
    public Task LoadAsync(Func<Task<IReadOnlyList<ModelOption>>>? loader, string? preferredId) =>
        _state.LoadAsync(loader, preferredId, action => Dispatcher.UIThread.Post(action), SyncFromState);

    /// <summary>Replaces the options and re-selects <paramref name="preferredId"/> when possible.</summary>
    public void Apply(IReadOnlyList<ModelOption> models, string? preferredId)
    {
        _state.Apply(models, preferredId);
        SyncFromState();
    }

    private void SyncFromState()
    {
        _applying = true;
        try
        {
            if (!Options.SequenceEqual(_state.Options))
            {
                Options.Clear();
                foreach (var option in _state.Options) Options.Add(option);
            }
            if (!Equals(Selected, _state.Selected)) Selected = _state.Selected;
        }
        finally
        {
            _applying = false;
        }
        OnPropertyChanged(nameof(Value));
    }
}
