using AgentFactory.Core.Flow;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// The spending estimate (owner, 2026-11-25: "Šlo by udělat cost estimation? Nebo 5 hour limit estimation pro každý
/// uzel?"): each node's probable move of its plan's 5-hour window, tokens and price equivalent, from the nodes of earlier
/// runs (<see cref="SpendEstimates"/>), and over the whole flow where each window ends and which node would reach the
/// limit pause's threshold. Shown before a run; history reloads after each run.
/// </summary>
public sealed partial class MainViewModel
{
    private IReadOnlyList<SpendSample> _spendSamples = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSpendForecast))] private string _spendForecastText = "";
    [ObservableProperty] private bool _spendForecastWaits;
    public bool HasSpendForecast => SpendForecastText.Length > 0;

    /// <summary>Reads the run history in the background, then estimates the current graph.</summary>
    private void LoadSpendHistory()
    {
        _ = Task.Run(() =>
        {
            IReadOnlyList<SpendSample> samples;
            try { samples = SpendEstimates.FromRuns(_runStore.List()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // no history: no estimate
            Dispatcher.UIThread.Post(() =>
            {
                _spendSamples = samples;
                RefreshEstimates();
            });
        });
    }

    /// <summary>Estimates every node and the flow; cheap (history is in memory), so it runs on every relevant change.</summary>
    private void RefreshEstimates()
    {
        foreach (var node in Nodes)
            node.Estimate = SpendEstimates.For(node.ToStep(), _spendSamples, ToolNameOf);
        if (!IsIdle || Limits is null)
        {
            (SpendForecastText, SpendForecastWaits) = ("", false);
            return;
        }
        // A node a continued run takes over (shown as done) spends nothing again.
        var pending = Nodes.Where(n => _resumeRun is null || n.State != StepState.Done).Select(n => (n.ToStep(), n.Estimate));
        var threshold = Limits.IsEnabled ? Limits.Threshold / 100.0 : 1.0;
        var forecast = SpendEstimates.Forecast(pending, Limits.Monitor.Latest,
            key => Limits.Rows.FirstOrDefault(r => r.PluginId == key)?.Name ?? ToolNameOf(key), threshold, DateTimeOffset.Now);
        SpendForecastText = forecast.IsEmpty ? "" : forecast.Describe();
        SpendForecastWaits = forecast.Waits;
    }

    private string ToolNameOf(string pluginId) => Plugins.FirstOrDefault(p => p.Info.Id == pluginId)?.Name ?? pluginId;
}
