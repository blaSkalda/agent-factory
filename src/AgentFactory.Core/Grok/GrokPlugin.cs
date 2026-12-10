using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Grok;

/// <summary>
/// xAI's Grok Build CLI (<c>grok</c>) on an xAI plan (SuperGrok, X Premium+, Heavy) or with an xAI API key: implements,
/// reviews and plans (owner, 2026-11-23). Experimental: verified live with the owner signed in (plan, implement, resume,
/// read-only reviewer), not yet in a whole flow in the app. Measured on 1.0.92: the npm package <c>@xai-official/grok</c> installs a native <c>~/.grok/bin/grok.exe</c> (not
/// Authenticode-signed) behind a Node shim; <c>grok models</c> works without sign-in; there is no auth-status command,
/// so the probe reads <c>~/.grok/auth.json</c> (the documented credential store) or an API key.
/// </summary>
public sealed class GrokPlugin(PluginContext context) : IPlugin
{
    public const string Id = "grok";
    public const string NpmPackage = "@xai-official/grok";
    public const string ApiKeyName = "XAI_API_KEY";
    public const string SetupUrl = "https://docs.x.ai/build/overview";

    public PluginInfo Info { get; } = new(
        Id,
        "Grok (xAI)",
        "xAI",
        "Grok Build CLI (grok) v headless režimu. Implementuje v repozitáři (navazuje ve stejné session), dělá review a návrh flow jen pro čtení (jen nástroje pro čtení, odpověď podle schématu). Čte i CLAUDE.md a AGENTS.md. Experimentální: ověřené naostro jednotlivě, celý flow zatím ne.",
        "Předplatné xAI (SuperGrok, X Premium+, Heavy) přihlášením, nebo API klíč xAI placený za tokeny.",
        [Capability.Implement, Capability.Review, Capability.Plan],
        GrokCodeAgent.Modes,
        Experimental: true);

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// The native exe first: the npm shim <c>grok.cmd</c> runs Node, so arguments would go through cmd.exe, which the
    /// factory refuses for a schema with quotes (BatBadBut guard). PATH second (a native install elsewhere).
    /// </summary>
    public static string NativeDirectory => Path.Combine(Home, ".grok", "bin");

    /// <summary>The native exe the npm install puts in <c>~/.grok/bin</c>, or null.</summary>
    public static string? NativeExecutable()
    {
        var native = Path.Combine(NativeDirectory, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        return File.Exists(native) ? native : null;
    }

    /// <summary>What the lookup found (PATH, then <c>~/.grok/bin</c>); a Node shim is swapped for the native exe beside it.</summary>
    private string? Found() => context.FindExecutable("grok", [NativeDirectory]);

    private string? Executable() => Found() switch
    {
        null => null,
        var shim when shim.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) => NativeExecutable(),
        var exe => exe,
    };

    private string? ApiKey() => context.GetSecret(ApiKeyName);

    /// <summary>Where grok keeps its sign-in (docs: <c>~/.grok/auth.json</c>, 0600).</summary>
    public static string AuthFile => Path.Combine(Home, ".grok", "auth.json");

    public Task<PluginStatus> ProbeAsync(CancellationToken ct)
    {
        if (Executable() is null)
            return Task.FromResult(Found() is not null
                ? new PluginStatus(ConnectionState.Error, "grok je nainstalovaný jen jako skript .cmd (Node); chybí ~/.grok/bin/grok.exe. Spusť grok jednou v terminálu, nebo ho nainstaluj znovu.")
                : new PluginStatus(ConnectionState.NotInstalled, "grok (Grok Build CLI) není nainstalovaný."));
        if (File.Exists(AuthFile))
            return Task.FromResult(new PluginStatus(ConnectionState.Ready, "Přihlášeno (~/.grok/auth.json). Experimentální plugin."));
        if (!string.IsNullOrWhiteSpace(ApiKey()))
            return Task.FromResult(new PluginStatus(ConnectionState.Ready, "API klíč xAI je zadaný (platba za tokeny). Experimentální plugin."));
        return Task.FromResult(new PluginStatus(ConnectionState.NotConnected, "Nainstalováno, ale nepřihlášeno: přihlas se účtem xAI s předplatným, nebo zadej API klíč."));
    }

    public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) => status.State switch
    {
        ConnectionState.NotInstalled or ConnectionState.Error =>
        [
            new(ConnectActionKind.RunCommand, "Nainstalovat", InstallCommand, "Nainstaluje oficiální balíček xAI přes npm (potřebuje Node.js)."),
            new(ConnectActionKind.OpenUrl, "Návod", SetupUrl),
        ],
        ConnectionState.Ready =>
        [
            new(ConnectActionKind.RunCommand, "Přihlásit jiný účet", LoginCommand(), LoginHint),
            new(ConnectActionKind.EnterSecret, "API klíč xAI", ApiKeyName),
            new(ConnectActionKind.RunCommand, "Odhlásit", Executable() is { } exe ? SystemShell.Invoke(exe, "logout") : "grok logout", null,
                "Odhlásit Grok CLI (grok logout)? Smaže přihlášení v ~/.grok/auth.json."),
            new(ConnectActionKind.ForgetSecret, "Odebrat klíč xAI", ApiKeyName, null,
                "Smazat API klíč xAI uložený v aplikaci? Klíč v proměnné prostředí Windows aplikace nemění."),
        ],
        _ =>
        [
            new(ConnectActionKind.RunCommand, "Přihlásit (předplatné xAI)", LoginCommand(), LoginHint),
            new(ConnectActionKind.EnterSecret, "Zadat API klíč xAI", ApiKeyName),
            new(ConnectActionKind.OpenUrl, "Předplatné a ceny", "https://x.ai/pricing"),
        ],
    };

    public static string InstallCommand => SystemShell.ForThisOs($"npm.cmd i -g {NpmPackage}", $"npm i -g {NpmPackage}");

    private const string LoginHint = "Otevře se prohlížeč (auth.x.ai); po přihlášení se stav ověří sám.";

    /// <summary><c>--oauth</c>: the browser loopback login, not the device code that waits for a code typed elsewhere.</summary>
    private string LoginCommand() => Executable() is { } exe ? SystemShell.Invoke(exe, "login --oauth") : "grok login --oauth";

    /// <summary><c>grok models</c> (works without sign-in; measured 2026-11-23: grok-4.6 default, grok-4.5).</summary>
    public async Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct)
    {
        if (Executable() is not { } exe) return [];
        try
        {
            var result = await context.Runner.RunAsync(
                new ProcessSpec(exe, ["models"], Security.PrivateTemp.Folder("probe"), null, GrokCli.Environment(ApiKey())), null, null, ct);
            return GrokCli.ParseModels(result.StdOut);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return [];
        }
    }

    /// <summary>
    /// grok updates itself (<c>grok update</c>; its config records the installer, npm here). The exe sits in
    /// <c>~/.grok/bin</c>, outside node_modules, so <see cref="CliUpdate"/> picks <c>grok update</c>.
    /// </summary>
    public async Task<ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct) =>
        Executable() is { } exe
            ? await CliUpdate.RunAsync(context.EffectiveUpdateRunner, exe, NpmPackage, context.FindExecutable("npm", null), output, ct, GrokCli.Environment(ApiKey()))
            : null;

    public Sessions.InteractiveCommand? InteractiveSession(string sessionId, string? model) =>
        Executable() is { } exe ? new(exe, Sessions.InteractiveSessions.GrokArguments(sessionId, model), GrokCli.Environment(ApiKey())) : null;

    public ICodeAgent CreateImplementer() => new GrokCodeAgent(context.Runner, RequireExecutable(), ApiKey());
    public IReviewer CreateReviewer() => new GrokReviewer(context.Runner, RequireExecutable(), ApiKey());
    public IJsonAgent CreatePlanner() => new GrokJsonAgent(context.Runner, RequireExecutable(), ApiKey());

    private string RequireExecutable() =>
        Executable() ?? throw new InvalidOperationException("Grok Build CLI (grok) není nainstalovaný.");
}
