using System.Text.Json;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Plugins;

namespace AgentFactory.App.Services;

/// <summary>
/// UI choices remembered between launches, in %APPDATA%\AgentFactory\settings.json: the repository, the default
/// tool and model, and the last flow, update state. API keys never go here; see <see cref="SecretStore"/>.
/// </summary>
public sealed record AppSettings
{
    public string RepoPath { get; init; } = "";
    public string TaskText { get; init; } = "";
    /// <summary>The tool that proposes flows and is preselected for new nodes.</summary>
    public string DefaultToolId { get; init; } = ClaudeCodePlugin.Id;
    public string DefaultModel { get; init; } = "claude-opus-5-5";
    public string FlowSummary { get; init; } = "";
    public List<FlowStep> Flow { get; init; } = [];
    /// <summary>Update the CLI tools and the app itself behind the scenes.</summary>
    public bool AutoUpdate { get; init; } = true;
    /// <summary>
    /// The task open in Továrna (tasks live in <c>tasks/</c>, see <see cref="Core.Sessions.TaskStore"/>). The task
    /// fields above are read once to create the first task from a settings file older than session management.
    /// </summary>
    public string CurrentTaskId { get; init; } = "";
    public DateTimeOffset? LastToolUpdate { get; init; }
    /// <summary>Width of the node inspector beside the graph (the splitter between them moves it).</summary>
    public double InspectorWidth { get; init; } = 360;
    /// <summary>Position and size of the inspector floating over the graph; 0 until it was first placed.</summary>
    public double InspectorFloatLeft { get; init; }
    public double InspectorFloatTop { get; init; }
    public double InspectorFloatWidth { get; init; }
    public double InspectorFloatHeight { get; init; }
    /// <summary>Remote control (phone): the server runs while this is on; see <c>Core/Remote</c>.</summary>
    public bool RemoteEnabled { get; init; }
    /// <summary>Also listen on the home network's private addresses, not only Tailscale and this PC.</summary>
    public bool RemoteAllowLan { get; init; }
    public int RemotePort { get; init; } = 8787;

    /// <summary>Wait for a plan window to reset before a tool goes over <see cref="LimitPauseThreshold"/> (LimitsViewModel).</summary>
    public bool LimitPauseEnabled { get; init; } = true;
    /// <summary>Percent of a window at which nodes wait (90 = stop 10 % before the limit).</summary>
    public int LimitPauseThreshold { get; init; } = 90;

    /// <summary>Plugin ids the user switched off (2026-11-23): not probed, offered, consulted or updated.</summary>
    public List<string> DisabledPlugins { get; init; } = [];

    /// <summary>Who the consultation asks and with which model and effort (2026-11-24); a tool missing here is asked with its defaults.</summary>
    public List<ConsultChoiceSetting> ConsultChoices { get; init; } = [];

    /// <summary>
    /// %APPDATA%\AgentFactory, or <c>AGENTFACTORY_DATA_DIR</c> when set: a headless render or a test then never touches
    /// the owner's settings, tasks and runs (a render once overwrote the owner's repository path).
    /// </summary>
    public static string Folder { get; } =
        Environment.GetEnvironmentVariable("AGENTFACTORY_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentFactory");

    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings()
                : new AppSettings();
        }
        catch (JsonException)
        {
            // Damaged: kept aside for a look, then defaults (the next Save writes a good file).
            try { File.Copy(FilePath, FilePath + ".corrupt", overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nothing more to save */ }
            return new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            // Through a temporary file: a crash in the middle of the write used to leave a cut settings.json, which the
            // next start silently replaced with defaults (agy code review H-16).
            var tmp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
                File.Move(tmp, FilePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing remembered settings is not worth interrupting the user.
        }
    }
}

/// <summary>One tool's consultation choice: asked or not, its model and effort (null = the tool's default).</summary>
public sealed record ConsultChoiceSetting(string PluginId, bool Asked, string? Model, string? Effort);
