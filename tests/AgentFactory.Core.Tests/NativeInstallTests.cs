using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgentFactory.Core.Plugins;
using AgentFactory.Core.Processes;

namespace AgentFactory.Core.Tests;

/// <summary>Answers by URL; records every request.</summary>
internal sealed class RoutedHttp(Dictionary<string, byte[]> routes) : HttpMessageHandler
{
    public List<string> Requested { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requested.Add(url);
        return Task.FromResult(routes.TryGetValue(url, out var body)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

public class NativeInstallTests
{
    private const string Base = "https://example.test/releases";
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
    private static string Sha256(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));
    private static string Sha512(byte[] b) => Convert.ToHexStringLower(SHA512.HashData(b));
    private static string ClaudeManifest(string checksum) => "{\"platforms\":{\"win32-x64\":{\"checksum\":\"" + checksum + "\"}}}";

    [Fact]
    public async Task Claude_is_downloaded_verified_installed_and_the_download_removed()
    {
        var exe = Utf8("claude binary");
        var http = new RoutedHttp(new()
        {
            [$"{Base}/latest"] = Utf8("2.1.329\n"),
            [$"{Base}/2.1.329/manifest.json"] = Utf8(ClaudeManifest(Sha256(exe))),
            [$"{Base}/2.1.329/win32-x64/claude.exe"] = exe,
        });
        var runner = new UpdateRunner(_ => new ProcessResult(0, "Installed", ""));
        using var dir = new TempDir();
        var output = new List<string>();

        var error = await NativeInstall.ClaudeAsync(new HttpClient(http), runner, dir.Path, output.Add, default, Base, arm64: false, verifySigner: _ => null);

        Assert.Null(error);
        var call = Assert.Single(runner.Calls);
        Assert.EndsWith("claude-2.1.329-win32-x64.exe", call.FileName);
        Assert.Equal(["install", "latest"], call.Arguments);
        Assert.False(File.Exists(call.FileName)); // the downloaded installer is cleaned up
        Assert.Contains(output, l => l.Contains("Kontrolní součet i podpis Anthropicu sedí"));
    }

    [Fact]
    public async Task A_binary_that_does_not_match_the_manifest_is_deleted_and_never_run()
    {
        var http = new RoutedHttp(new()
        {
            [$"{Base}/latest"] = Utf8("2.1.329"),
            [$"{Base}/2.1.329/manifest.json"] = Utf8(ClaudeManifest(new string('0', 64))),
            [$"{Base}/2.1.329/win32-x64/claude.exe"] = Utf8("tampered"),
        });
        var runner = new UpdateRunner(_ => new ProcessResult(0, "", ""));
        using var dir = new TempDir();

        var error = await NativeInstall.ClaudeAsync(new HttpClient(http), runner, dir.Path, _ => { }, default, Base, arm64: false, verifySigner: _ => null);

        Assert.Contains("Kontrolní součet", error);
        Assert.Empty(runner.Calls);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task Claude_rejects_an_html_error_page_instead_of_a_version()
    {
        var http = new RoutedHttp(new() { [$"{Base}/latest"] = Utf8("<html>not available</html>") });
        using var dir = new TempDir();
        var error = await NativeInstall.ClaudeAsync(new HttpClient(http), new UpdateRunner(_ => new ProcessResult(0, "", "")), dir.Path, _ => { }, default, Base, arm64: false, verifySigner: _ => null);
        Assert.Contains("platnou verzi", error);
        Assert.Single(http.Requested);

        var missing = new RoutedHttp(new() { [$"{Base}/latest"] = Utf8("2.1.329"), [$"{Base}/2.1.329/manifest.json"] = Utf8("""{"platforms":{}}""") });
        Assert.Contains("win32-arm64", await NativeInstall.ClaudeAsync(new HttpClient(missing), new UpdateRunner(_ => new ProcessResult(0, "", "")), dir.Path, _ => { }, default, Base, arm64: true, verifySigner: _ => null));
    }

    [Fact]
    public async Task Agy_lands_in_its_bin_folder_and_a_failed_agy_install_is_only_a_warning()
    {
        var exe = Utf8("agy binary");
        var http = new RoutedHttp(new()
        {
            [$"{Base}/manifests/windows_amd64.json"] = Utf8($$"""{"version":"1.5.13","url":"https://storage.googleapis.com/agy/agy.exe","sha512":"{{Sha512(exe)}}"}"""),
            ["https://storage.googleapis.com/agy/agy.exe"] = exe,
        });
        var runner = new UpdateRunner(_ => new ProcessResult(2, "", "PATH not changed"));
        using var dir = new TempDir();
        var bin = Path.Combine(dir.Path, "agy", "bin");
        var output = new List<string>();

        var error = await NativeInstall.AgyAsync(new HttpClient(http), runner, bin, Path.Combine(dir.Path, "staging"), output.Add, default, Base, arm64: false, verifySigner: _ => null);

        Assert.Null(error);
        Assert.Equal(exe, await File.ReadAllBytesAsync(Path.Combine(bin, "agy.exe")));
        Assert.Equal(["install"], Assert.Single(runner.Calls).Arguments);
        Assert.Contains(output, l => l.Contains("agy samotné je nainstalované"));

        // Already there: nothing is downloaded (agy updates itself).
        var again = new RoutedHttp([]);
        Assert.Null(await NativeInstall.AgyAsync(new HttpClient(again), runner, bin, Path.Combine(dir.Path, "staging"), _ => { }, default, Base, verifySigner: _ => null));
        Assert.Empty(again.Requested);
    }

    [Fact]
    public async Task Agy_refuses_a_manifest_without_an_https_url_or_hash()
    {
        using var dir = new TempDir();
        foreach (var manifest in new[] { """{"url":"http://plain.test/agy.exe","sha512":"ab"}""", """{"url":"https://x.test/agy.exe"}""", "[]" })
        {
            var http = new RoutedHttp(new() { [$"{Base}/manifests/windows_arm64.json"] = Utf8(manifest) });
            var error = await NativeInstall.AgyAsync(new HttpClient(http), new UpdateRunner(_ => new ProcessResult(0, "", "")),
                Path.Combine(dir.Path, "bin"), Path.Combine(dir.Path, "staging"), _ => { }, default, Base, arm64: true, verifySigner: _ => null);
            Assert.Contains("neúplný", error);
        }
    }
}
