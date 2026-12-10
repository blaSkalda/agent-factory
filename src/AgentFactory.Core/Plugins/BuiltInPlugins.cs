using System.Net;
using AgentFactory.Core.Antigravity;
using AgentFactory.Core.Claude;
using AgentFactory.Core.Images;
using AgentFactory.Core.Processes;
using AgentFactory.Core.Updates;

namespace AgentFactory.Core.Plugins;

public static class PluginCatalog
{
    /// <summary>All built-in plugins, in the order the UI lists them.</summary>
    public static IReadOnlyList<IPlugin> Create(PluginContext context) =>
    [
        new ClaudeCodePlugin(context),
        new AntigravityPlugin(context),
        new CodexPlugin(context),
        new Grok.GrokPlugin(context),
        new GeminiImagesPlugin(context),
        new OpenAiImagesPlugin(context),
    ];
}

/// <summary>Claude Code CLI on the Claude Max plan: implements and reviews.</summary>
public sealed class ClaudeCodePlugin(PluginContext context) : IPlugin
{
    public const string Id = "claude-code";
    public const string SetupUrl = "https://docs.claude.com/en/docs/claude-code/setup";

    public PluginInfo Info { get; } = new(
        Id,
        "Claude Code",
        "Anthropic",
        "Claude Code CLI v headless režimu. Implementuje v repozitáři (navazuje ve stejné session), dělá review jen pro čtení (Read/Grep/Glob) a umí navrhnout flow.",
        "Limity Claude Max plánu; přihlášení, ne API klíč.",
        [Capability.Implement, Capability.Review, Capability.Plan],
        ["acceptEdits", "auto", "bypassPermissions"]);

    private string? Executable() => context.FindExecutable("claude", [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
    ]);

    public async Task<PluginStatus> ProbeAsync(CancellationToken ct)
    {
        if (Executable() is not { } exe)
            return new(ConnectionState.NotInstalled, "claude není nainstalované (není na PATH).");
        bool? signedIn;
        try { signedIn = await ClaudeCli.IsSignedInAsync(context.Runner, exe, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new(ConnectionState.Error, ex.Message);
        }
        return signedIn switch
        {
            true => new(ConnectionState.Ready, "Přihlášeno (claude auth status)."),
            false => new(ConnectionState.NotConnected, "Nainstalováno, ale CLI není přihlášené. Desktopová aplikace Claude má vlastní přihlášení."),
            null => new(ConnectionState.Ready, "Nainstalováno; stav přihlášení nejde přečíst, ověří se při prvním běhu."),
        };
    }

    public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) => status.State switch
    {
        ConnectionState.NotInstalled => NativeInstall.Supported
            ?
            [
                new(ConnectActionKind.PluginTask, "Nainstalovat", NativeInstall.TaskId, "Stáhne Claude Code od Anthropicu, ověří kontrolní součet a spustí jeho instalaci."),
                new(ConnectActionKind.OpenUrl, "Návod", SetupUrl),
            ]
            : [new(ConnectActionKind.OpenUrl, "Návod k instalaci", SetupUrl)],
        ConnectionState.Ready =>
        [
            new(ConnectActionKind.RunCommand, "Přihlásit jiný účet", LoginCommand(), LoginHint),
            new(ConnectActionKind.RunCommand, "Odhlásit", Executable() is { } exe ? SystemShell.Invoke(exe, "auth logout") : "claude auth logout", null,
                "Odhlásit Claude Code CLI? Uzly s Claudem pak nepoběží, dokud se znovu nepřihlásíš. Desktopová aplikace Claude má vlastní přihlášení a zůstane přihlášená."),
        ],
        _ => [new(ConnectActionKind.RunCommand, "Přihlásit (Claude Max)", LoginCommand(), LoginHint)],
    };

    /// <summary>The native install (<see cref="NativeInstall.ClaudeAsync"/>), the app's own code instead of a piped script.</summary>
    public Task<string?> RunTaskAsync(string taskId, Action<string> output, CancellationToken ct) =>
        taskId == NativeInstall.TaskId
            ? NativeInstall.ClaudeAsync(NativeInstall.DownloadClient, context.Runner,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "downloads"), output, ct)
            : throw new NotSupportedException($"{Info.Name} nemá úlohu {taskId}.");

    private const string LoginHint = "Otevře se prohlížeč; po přihlášení se stav ověří sám.";

    /// <summary><c>--claudeai</c> picks the subscription sign-in, so no menu needs a keyboard.</summary>
    private string LoginCommand() =>
        Executable() is { } exe ? SystemShell.Invoke(exe, "auth login --claudeai") : "claude auth login --claudeai";

    public const string NpmPackage = "@anthropic-ai/claude-code";

    /// <summary>
    /// New models need a new CLI (2.1.239 refused <c>claude-opus-5-5</c> on 2026-11-19), so the app keeps it current
    /// through <see cref="ToolUpdater"/>; the user never has to.
    /// </summary>

    public async Task<ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct) =>
        Executable() is { } exe
            ? await CliUpdate.RunAsync(context.EffectiveUpdateRunner, exe, NpmPackage, context.FindExecutable("npm", null), output, ct,
                // `claude --version` / `claude update` must not inherit a parent Claude Code session either.
                ClaudeCli.EnvironmentOverrides(Environment.GetEnvironmentVariables().Keys.Cast<string>()))
            : null;

    public Sessions.InteractiveCommand? InteractiveSession(string sessionId, string? model) =>
        Executable() is { } exe
            ? new(exe, Sessions.InteractiveSessions.ClaudeArguments(sessionId, model),
                Security.AgentEnvironment.Merge(ClaudeCli.EnvironmentOverrides(Environment.GetEnvironmentVariables().Keys.Cast<string>())))
            : null;

    public ICodeAgent CreateImplementer() => new ClaudeCodeAgent(context.Runner, RequireExecutable());
    public IReviewer CreateReviewer() => new ClaudeCodeReviewer(context.Runner, RequireExecutable());
    public IJsonAgent CreatePlanner() => new ClaudeJsonAgent(context.Runner, RequireExecutable());

    /// <summary>
    /// Claude Code has no command that lists models, so the list is kept here: the current generation by full id
    /// (what <c>--model</c> pins), then the aliases that always follow the newest model of a tier. Update it when
    /// Anthropic ships a model; ids from the Claude API model table, 2026-11-19.
    /// </summary>
    public static IReadOnlyList<ModelOption> Models { get; } =
    [
        new("claude-fable-5-2", "Claude Fable 5.2", "Nejschopnější model Anthropicu: nejtěžší uvažování a dlouhé agentní úlohy. Čerpá limity nejrychleji."),
        new("claude-opus-5-5", "Claude Opus 5.5", "Špičkový model pro složitou implementaci, architekturu a důkladné review."),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", "Rychlost a schopnosti pro běžné kódování a agentní práci; šetří limity."),
        new("claude-haiku-5-5", "Claude Haiku 5.5", "Nejrychlejší a nejlevnější: jednoduché úpravy, rychlé kontroly."),
        new("fable", "fable (vždy nejnovější Fable)", "Alias na nejnovější Fable."),
        new("opus", "opus (vždy nejnovější Opus)", "Alias na nejnovější Opus."),
        new("sonnet", "sonnet (vždy nejnovější Sonnet)", "Alias na nejnovější Sonnet."),
        new("haiku", "haiku (vždy nejnovější Haiku)", "Alias na nejnovější Haiku."),
    ];

    public Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct) => Task.FromResult(Models);

    private string RequireExecutable() =>
        Executable() ?? throw new InvalidOperationException("Claude Code (claude) není nainstalované.");
}

/// <summary>Antigravity CLI (agy) on the Google AI Pro plan: Gemini implements and reviews.</summary>
public sealed class AntigravityPlugin(PluginContext context) : IPlugin
{
    public const string Id = "antigravity";
    public const string SignInTask = "acp-google-sign-in";
    public const string SetupUrl = "https://antigravity.google/docs/getting-started?tab=cli";

    public PluginInfo Info { get; } = new(
        Id,
        "Antigravity (Gemini)",
        "Google",
        "Antigravity CLI (agy), nástupce Gemini CLI. Gemini implementuje (navazuje ve stejné konverzaci), dělá review jen pro čtení (zápis a příkazy zakázané pravidly), umí navrhnout flow a kreslí obrázky vestavěným generátorem (bez API klíče). "
        + "Režimy implementace: default = úpravy i build/testy; skip-permissions = schválí vše; accept-edits = jen úpravy, příkazy zamítnuty; auto = na Google AI Pro nedostupné.",
        "Předplatné Google AI Pro; přihlášení Googlem. Obrázky také z předplatného, ne z API.",
        [Capability.Implement, Capability.Review, Capability.Plan, Capability.Images],
        AntigravityCodeAgent.Modes);

    /// <summary>
    /// Where the installer puts the binary. It also edits PATH, which an already-running app does not see.
    /// Windows: %LOCALAPPDATA%\agy\bin; macOS/Linux installer default: ~/.local/bin.
    /// </summary>
    public static IReadOnlyList<string> InstallDirectories() =>
        OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin")]
            : [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin")];

    private string? Executable() => context.FindExecutable("agy", InstallDirectories());

    /// <summary>The account's real model list from <c>agy models</c> (needs a signed-in agy; empty otherwise).</summary>
    public async Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct)
    {
        // Images: --model picks the agent that hands the picture to its image generator, not the model that draws.
        if (role == Capability.Images || Executable() is not { } exe) return [];
        try
        {
            var models = await AgyCli.ListModelsAsync(context.Runner, exe, ct);
            return models.Select(m => new ModelOption(m.Slug, m.Name)).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    public async Task<PluginStatus> ProbeAsync(CancellationToken ct)
    {
        if (Executable() is not { } exe)
            return new(ConnectionState.NotInstalled, "agy není nainstalované.");
        try
        {
            var (ready, detail) = await AgyCli.ProbeAsync(context.Runner, exe, ct);
            return ready
                ? new(ConnectionState.Ready, $"Přihlášeno, {detail}.")
                : new(ConnectionState.NotConnected, $"Nainstalováno, ale nepřihlášeno: {detail}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new(ConnectionState.Error, ex.Message);
        }
    }

    public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) => status.State switch
    {
        ConnectionState.NotInstalled => NativeInstall.Supported
            ?
            [
                new(ConnectActionKind.PluginTask, "Nainstalovat", NativeInstall.TaskId, "Stáhne agy od Googlu, ověří kontrolní součet a spustí jeho instalaci."),
                new(ConnectActionKind.OpenUrl, "Návod", SetupUrl),
            ]
            : [new(ConnectActionKind.OpenUrl, "Návod k instalaci", SetupUrl)],
        ConnectionState.Ready => OperatingSystem.IsWindows()
            ? [new(ConnectActionKind.RunCommand, "Odhlásit", SignOutCommand, null, SignOutQuestion)]
            : [],
        _ => [new(ConnectActionKind.PluginTask, "Přihlásit Googlem", SignInTask, "Otevře se prohlížeč; přihlas se účtem s Google AI Pro.")],
    };

    /// <summary>
    /// agy has no logout command (1.5.x). Its token lives in the Windows Credential Manager under the generic target
    /// <c>gemini:antigravity</c> (its log, 2026-11-23: "keyringAuth: loaded token … authenticated via keyring"), so signing
    /// out deletes that entry. Not run here: it would sign the owner out.
    /// </summary>
    public const string CredentialTarget = "gemini:antigravity";
    public static string SignOutCommand => $"cmdkey /delete:{CredentialTarget}";
    private const string SignOutQuestion =
        "Odhlásit Antigravity CLI? Smaže jeho přihlášení ze Správce pověření Windows (gemini:antigravity). Pokud ho sdílí i desktopová aplikace Antigravity, odhlásí se i ta.";

    /// <summary>
    /// Sign-in without agy's full-screen TUI: <c>agy acp</c> + ACP <c>authenticate</c> with <c>oauth-personal</c>
    /// (see <see cref="AgyAcp"/>). Waits up to 10 minutes for the browser step.
    /// </summary>
    public Task<string?> RunTaskAsync(string taskId, Action<string> output, CancellationToken ct) => taskId switch
    {
        SignInTask => AgyAcp.SignInAsync(RequireExecutable(), AgyAcp.GoogleSignIn, output, TimeSpan.FromMinutes(10), ct),
        NativeInstall.TaskId => NativeInstall.AgyAsync(NativeInstall.DownloadClient, context.Runner, InstallDirectories()[0],
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "antigravity", "staging"), output, ct),
        _ => throw new NotSupportedException($"{Info.Name} nemá úlohu {taskId}."),
    };

    /// <summary>agy comes from Google's own installer, never npm: <c>agy update</c>.</summary>
    public async Task<ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct) =>
        Executable() is { } exe ? await CliUpdate.RunAsync(context.EffectiveUpdateRunner, exe, null, null, output, ct, Security.AgentEnvironment.ForOtherTool()) : null;

    public Sessions.InteractiveCommand? InteractiveSession(string sessionId, string? model) =>
        Executable() is { } exe ? new(exe, Sessions.InteractiveSessions.AntigravityArguments(sessionId, model), Security.AgentEnvironment.ForOtherTool()) : null;

    public ICodeAgent CreateImplementer() => new AntigravityCodeAgent(context.Runner, RequireExecutable());
    public IReviewer CreateReviewer() => new AntigravityReviewer(context.Runner, RequireExecutable());
    public IJsonAgent CreatePlanner() => new AntigravityJsonAgent(context.Runner, RequireExecutable());

    /// <summary>The plan's windows per model group from <c>agy -p /usage</c> (see <see cref="AgyUsage"/>); null when unavailable.</summary>
    public async Task<IReadOnlyDictionary<string, PlanLimits>?> UsageAsync(CancellationToken ct)
    {
        if (Executable() is not { } exe) return null;
        try { return await AgyUsage.FetchAsync(context.Runner, exe, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    /// <summary>agy's built-in image generator on the Google AI Pro plan (see <see cref="AntigravityImageGenerator"/>).</summary>
    public Images.IImageGenerator CreateImageGenerator(string? model) =>
        new AntigravityImageGenerator(context.Runner,
            Executable() ?? throw new Images.ImageGenerationException("Antigravity CLI (agy) není nainstalované."),
            AntigravityImageGenerator.DefaultBrainFolder());

    private string RequireExecutable() =>
        Executable() ?? throw new InvalidOperationException("Antigravity CLI (agy) není nainstalované.");
}

/// <summary>OpenAI Codex CLI on a ChatGPT Plus/Pro plan: implements and reviews. Experimental (built from docs only).</summary>
public sealed class CodexPlugin(PluginContext context) : IPlugin
{
    public const string Id = "codex";
    /// <summary>
    /// <c>npm.cmd</c> on Windows: in PowerShell a bare <c>npm</c> resolves to <c>npm.ps1</c>, which the default
    /// Restricted execution policy blocks, and the shell no longer runs with <c>-ExecutionPolicy Bypass</c>.
    /// </summary>
    public static string InstallCommand => SystemShell.ForThisOs("npm.cmd i -g @openai/codex", "npm i -g @openai/codex");

    public PluginInfo Info { get; } = new(
        Id,
        "Codex (ChatGPT)",
        "OpenAI",
        "OpenAI Codex CLI (codex exec). Implementuje v sandboxu workspace-write, dělá review v read-only sandboxu se schématem, umí navrhnout flow a kreslí obrázky vestavěným nástrojem image_gen (bez API klíče). Experimentální: implementace a review naostro zatím neověřené.",
        "Předplatné ChatGPT (přihlášení účtem ChatGPT); obrázky také čerpají z limitů předplatného, ne z API.",
        [Capability.Implement, Capability.Review, Capability.Plan, Capability.Images],
        ["workspace-write", "danger-full-access"],
        Experimental: true);

    private string? Executable() => context.FindExecutable("codex", null);

    public async Task<PluginStatus> ProbeAsync(CancellationToken ct)
    {
        if (Executable() is not { } exe)
            return new(ConnectionState.NotInstalled, "codex není nainstalované.");
        try
        {
            var (ready, detail) = await Codex.CodexCli.ProbeAsync(context.Runner, exe, ct);
            return ready
                ? new(ConnectionState.Ready, $"{detail}. Experimentální plugin.")
                : new(ConnectionState.NotConnected, $"Nainstalováno, ale nepřihlášeno: {detail}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new(ConnectionState.Error, ex.Message);
        }
    }

    public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) => status.State switch
    {
        ConnectionState.NotInstalled =>
        [
            new(ConnectActionKind.RunCommand, "Nainstalovat", InstallCommand, "Potřebuje Node.js (npm)."),
            new(ConnectActionKind.OpenUrl, "Ceník a plány", "https://learn.chatgpt.com/docs/pricing"),
        ],
        ConnectionState.Ready =>
        [
            new(ConnectActionKind.RunCommand, "Přihlásit jiný účet", LoginCommand(), LoginHint),
            new(ConnectActionKind.RunCommand, "Odhlásit", Executable() is { } exe ? SystemShell.Invoke(exe, "logout") : "codex logout", null,
                "Odhlásit Codex CLI (codex logout)? Smaže přihlášení v ~/.codex, které sdílí i rozšíření Codex v editoru."),
        ],
        _ => [new(ConnectActionKind.RunCommand, "Přihlásit účtem ChatGPT", LoginCommand(), LoginHint)],
    };

    private const string LoginHint = "Otevře se prohlížeč; přihlas se účtem s Plus nebo Pro, stav se pak ověří sám.";

    private string LoginCommand() => Executable() is { } exe ? SystemShell.Invoke(exe, "login") : "codex login";

    public async Task<ToolUpdateResult?> UpdateAsync(Action<string>? output, CancellationToken ct) =>
        Executable() is { } exe
            ? await CliUpdate.RunAsync(context.EffectiveUpdateRunner, exe, "@openai/codex", context.FindExecutable("npm", null), output, ct, Security.AgentEnvironment.ForOtherTool())
            : null;

    public Sessions.InteractiveCommand? InteractiveSession(string sessionId, string? model) =>
        Executable() is { } exe ? new(exe, Sessions.InteractiveSessions.CodexArguments(sessionId, model), Security.AgentEnvironment.ForOtherTool()) : null;

    public ICodeAgent CreateImplementer() => new Codex.CodexCodeAgent(context.Runner, RequireExecutable());
    public IReviewer CreateReviewer() => new Codex.CodexReviewer(context.Runner, RequireExecutable());
    public IJsonAgent CreatePlanner() => new Codex.CodexJsonAgent(context.Runner, RequireExecutable());

    /// <summary>Codex's built-in image_gen tool on the ChatGPT plan (see <see cref="Codex.CodexImageGenerator"/>).</summary>
    public Images.IImageGenerator CreateImageGenerator(string? model) =>
        new Codex.CodexImageGenerator(context.Runner,
            Executable() ?? throw new Images.ImageGenerationException("Codex CLI (codex) není nainstalované."),
            Codex.CodexImageGenerator.DefaultCodexHome(), model);

    /// <summary>
    /// The account's catalog from <c>codex debug models</c>; empty when codex is missing or the call fails. Empty for
    /// images too: <c>--model</c> picks the agent that calls image_gen, not the model that draws, so the picker
    /// offers only "výchozí model" there.
    /// </summary>
    public async Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct)
    {
        if (role == Capability.Images || Executable() is not { } exe) return [];
        try { return await Codex.CodexCli.ListModelsAsync(context.Runner, exe, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    private string RequireExecutable() =>
        Executable() ?? throw new InvalidOperationException("Codex CLI (codex) není nainstalované.");
}

/// <summary>Shared shape of the two API-key image plugins: key lookup, a cheap authenticated probe, key actions.</summary>
public abstract class ApiKeyImagePlugin(PluginContext context) : IPlugin
{
    public abstract PluginInfo Info { get; }
    protected abstract IReadOnlyList<string> SecretNames { get; }
    protected abstract string KeyPageUrl { get; }
    protected abstract HttpRequestMessage ProbeRequest(string key);
    protected abstract IImageGenerator Create(string key, string? model);

    protected PluginContext Context => context;
    protected string? Key() => SecretNames.Select(context.GetSecret).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    public async Task<PluginStatus> ProbeAsync(CancellationToken ct)
    {
        if (Key() is not { } key)
            return new(ConnectionState.NotConnected, $"Chybí API klíč ({SecretNames[0]}).");
        try
        {
            using var request = ProbeRequest(key);
            using var response = await context.Http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return new(ConnectionState.Ready, "API klíč je platný.");
            var body = await response.Content.ReadAsStringAsync(ct);
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest
                ? new(ConnectionState.NotConnected, $"Klíč odmítnut: {GeminiImageGenerator.ApiErrorMessage(body)}")
                : new(ConnectionState.Error, $"HTTP {(int)response.StatusCode}: {GeminiImageGenerator.ApiErrorMessage(body)}");
        }
        catch (HttpRequestException ex)
        {
            return new(ConnectionState.Error, $"Nelze ověřit (síť): {ex.Message}");
        }
        catch (FormatException)
        {
            // A key pasted with a line break or another character a header cannot carry (agy code review M-27).
            return new(ConnectionState.NotConnected, "API klíč obsahuje neplatné znaky (mezeru, zalomení řádku); zadej ho znovu.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(ConnectionState.Error, "Nelze ověřit: vypršel časový limit.");
        }
    }

    public IReadOnlyList<ConnectAction> ConnectActions(PluginStatus status) =>
    [
        new(ConnectActionKind.EnterSecret, status.IsReady ? "Změnit API klíč" : "Zadat API klíč", SecretNames[0]),
        new(ConnectActionKind.OpenUrl, "Získat klíč", KeyPageUrl),
        .. status.IsReady
            ? (ConnectAction[])[new(ConnectActionKind.ForgetSecret, "Odebrat klíč", SecretNames[0], null,
                $"Smazat API klíč {SecretNames[0]} uložený v aplikaci? Klíč v proměnné prostředí Windows aplikace nemění.")]
            : [],
    ];

    public virtual Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelOption>>([]);

    public IImageGenerator CreateImageGenerator(string? model) =>
        Create(Key() ?? throw new ImageGenerationException($"{Info.Name}: chybí API klíč ({SecretNames[0]})."), model);
}

/// <summary>Gemini image models through the Gemini API; billed to the key's Cloud project (AI Pro credits land there).</summary>
public sealed class GeminiImagesPlugin(PluginContext context) : ApiKeyImagePlugin(context)
{
    public const string Id = "gemini-images";

    public override PluginInfo Info { get; } = new(
        Id,
        "Gemini obrázky",
        "Google",
        $"Gemini API, model {GeminiImageGenerator.DefaultModel} (fallback {GeminiImageGenerator.DefaultFallbackModel}).",
        "Účtuje se projektu klíče v Google Cloudu, kam chodí měsíční kredity z Google AI Pro.",
        [Capability.Images],
        []);

    protected override IReadOnlyList<string> SecretNames => ["GEMINI_API_KEY", "GOOGLE_API_KEY"];
    protected override string KeyPageUrl => "https://aistudio.google.com/apikey";

    protected override HttpRequestMessage ProbeRequest(string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1");
        request.Headers.Add("x-goog-api-key", key);
        return request;
    }

    protected override IImageGenerator Create(string key, string? model) =>
        new GeminiImageGenerator(Context.Http, key, string.IsNullOrWhiteSpace(model) ? GeminiImageGenerator.DefaultModel : model);

    public override Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelOption>>(
        [
            new(GeminiImageGenerator.DefaultModel, $"{GeminiImageGenerator.DefaultModel} (výchozí)"),
            new(GeminiImageGenerator.DefaultFallbackModel, GeminiImageGenerator.DefaultFallbackModel),
        ]);
}

/// <summary>OpenAI image models. The ChatGPT subscription does not include API access, so this is pay-as-you-go.</summary>
public sealed class OpenAiImagesPlugin(PluginContext context) : ApiKeyImagePlugin(context)
{
    public const string Id = "openai-images";

    public override PluginInfo Info { get; } = new(
        Id,
        "OpenAI obrázky (ChatGPT)",
        "OpenAI",
        $"OpenAI Images API, model {OpenAiImageGenerator.DefaultModel}.",
        "Platí se zvlášť na platform.openai.com; předplatné ChatGPT (Go/Plus) API nezahrnuje.",
        [Capability.Images],
        []);

    protected override IReadOnlyList<string> SecretNames => ["OPENAI_API_KEY"];
    protected override string KeyPageUrl => "https://platform.openai.com/api-keys";

    protected override HttpRequestMessage ProbeRequest(string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    protected override IImageGenerator Create(string key, string? model) =>
        new OpenAiImageGenerator(Context.Http, key, string.IsNullOrWhiteSpace(model) ? OpenAiImageGenerator.DefaultModel : model);

    public override Task<IReadOnlyList<ModelOption>> ListModelsAsync(Capability role, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelOption>>([new(OpenAiImageGenerator.DefaultModel, OpenAiImageGenerator.DefaultModel)]);
}
