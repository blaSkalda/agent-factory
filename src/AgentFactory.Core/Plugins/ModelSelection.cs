namespace AgentFactory.Core.Plugins;

/// <summary>
/// Pure selection and loading state behind the UI's model picker. Keeps a remembered model across overlapping
/// reloads (when a reload starts before the initial <c>agy models</c> / <c>codex debug models</c> call finishes)
/// and returns that pending model from <see cref="Value"/> until the load applies, so saving settings or starting
/// a run during loading never silently switches a node to the tool's default model.
/// </summary>
public sealed class ModelSelection
{
    public static readonly ModelOption Default = new("", "Výchozí model");

    private int _loadGeneration;
    private bool _hasPending;
    private string? _pendingPreferred;

    public IReadOnlyList<ModelOption> Options { get; private set; } = [Default];
    public ModelOption Selected { get; private set; } = Default;

    /// <summary>The effective model id to pass to the tool or save; null = the tool's default.</summary>
    public string? Value => NullIfBlank(_hasPending ? _pendingPreferred : Selected.Id);

    private static string? NullIfBlank(string? id) => string.IsNullOrWhiteSpace(id) ? null : id;

    /// <summary>Clears any pending model (used when switching a node to a different plugin).</summary>
    public void Reset()
    {
        _loadGeneration++;
        _hasPending = false;
        _pendingPreferred = null;
        Selected = Default;
    }

    /// <summary>Records a user selection; if a load is still in flight, this choice wins when it finishes.</summary>
    public void Select(ModelOption? option)
    {
        Selected = option ?? Default;
        if (_hasPending)
            _pendingPreferred = string.IsNullOrEmpty(Selected.Id) ? null : Selected.Id;
    }

    /// <summary>
    /// Loads models asynchronously and applies them via <paramref name="dispatch"/> only if this call is still
    /// the latest generation. Passing <paramref name="preferredId"/> as <c>null</c> while an earlier load is still
    /// pending preserves the pending model instead of dropping it to default.
    /// </summary>
    public async Task LoadAsync(
        Func<Task<IReadOnlyList<ModelOption>>>? loader,
        string? preferredId,
        Action<Action> dispatch,
        Action? onChanged = null)
    {
        var pending = _hasPending ? _pendingPreferred : null;
        var effectivePreferred = string.IsNullOrWhiteSpace(preferredId) ? pending : preferredId;
        var generation = ++_loadGeneration;
        _hasPending = true;
        _pendingPreferred = effectivePreferred;
        onChanged?.Invoke();

        IReadOnlyList<ModelOption> models = [];
        if (loader is not null)
        {
            try
            {
                models = await loader();
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
            {
                models = [];
            }
        }

        dispatch(() =>
        {
            if (generation != _loadGeneration) return; // a newer load won the race
            Apply(models, _pendingPreferred);
            onChanged?.Invoke();
        });
    }

    /// <summary>Replaces <see cref="Options"/> and selects <paramref name="preferredId"/> (adding "(uložený)" if unlisted).</summary>
    public void Apply(IReadOnlyList<ModelOption> models, string? preferredId)
    {
        var list = new List<ModelOption> { Default };
        foreach (var model in models.Where(m => !string.IsNullOrWhiteSpace(m.Id)).DistinctBy(m => m.Id))
            list.Add(model);

        if (!string.IsNullOrWhiteSpace(preferredId) && list.All(o => o.Id != preferredId))
            list.Add(new ModelOption(preferredId, $"{preferredId} (uložený)"));

        Options = list;
        _hasPending = false;
        _pendingPreferred = null;
        Selected = list.FirstOrDefault(o => o.Id == (preferredId ?? "")) ?? Default;
    }
}
