using AgentFactory.App.ViewModels;
using AgentFactory.Core;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Images;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Updates;

namespace AgentFactory.App.Services;

/// <summary>
/// Resolves a flow node's plugin id to the plugin's adapters. Implementers and reviewers are wrapped so a tool that
/// refuses a call as too old gets updated and the call retried once (<see cref="UpdateRetry"/>).
/// </summary>
public sealed class AppFlowTools(IReadOnlyList<PluginViewModel> plugins, ToolUpdater updater) : IFlowTools
{
    private IPlugin Find(string pluginId) =>
        plugins.FirstOrDefault(p => p.Info.Id == pluginId)?.Plugin
        ?? throw new InvalidOperationException($"Plugin „{pluginId}“ neexistuje.");

    public string ToolName(string pluginId) => plugins.FirstOrDefault(p => p.Info.Id == pluginId)?.Name ?? pluginId;
    public ICodeAgent Implementer(FlowStep step) => UpdateRetry.Wrap(Find(step.PluginId).CreateImplementer(), Update(step.PluginId), Acquire(step.PluginId));
    public IReviewer Reviewer(FlowStep step) => UpdateRetry.Wrap(Find(step.PluginId).CreateReviewer(), Update(step.PluginId), Acquire(step.PluginId));
    /// <summary>The plugin's read-only JSON agent (the same one that plans flows) answers analysis nodes.</summary>
    public IJsonAgent Analyst(FlowStep step) => UpdateRetry.Wrap(Find(step.PluginId).CreatePlanner(), Update(step.PluginId), Acquire(step.PluginId));

    private UpdateTool Update(string pluginId) => (output, ct) => updater.UpdateForRetryAsync(pluginId, output, ct);
    private AcquireTool Acquire(string pluginId) => ct => updater.UseToolAsync(pluginId, ct);

    /// <summary>The node's plugin, or for requests outside any images node the first connected image plugin.</summary>
    public IImageGenerator Images(FlowStep? step)
    {
        if (step is not null) return Find(step.PluginId).CreateImageGenerator(step.Model);
        var plugin = plugins.FirstOrDefault(p => p.Info.Can(Capability.Images) && p.IsReady)
                     ?? throw new ImageGenerationException("Žádný generátor obrázků není připojený (Pluginy → Gemini nebo OpenAI obrázky).");
        return plugin.Plugin.CreateImageGenerator(null);
    }
}
