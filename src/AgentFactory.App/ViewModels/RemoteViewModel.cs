using System.Diagnostics;
using System.Globalization;
using System.Net;
using AgentFactory.App.Services;
using AgentFactory.Core.Remote;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;

namespace AgentFactory.App.ViewModels;

/// <summary>
/// Pluginy → Vzdálené ovládání: switches the phone server on and off, shows where it listens and the pairing QR code.
/// The token lives in <see cref="SecretStore"/> (DPAPI), never in settings.json; a new token unpairs every phone.
/// </summary>
public sealed partial class RemoteViewModel : ObservableObject, IDisposable
{
    public const string TokenName = "AGENTFACTORY_REMOTE_TOKEN";

    private readonly IRemoteHost _host;
    private readonly SemaphoreSlim _switch = new(1, 1);
    private RemoteServer? _server;
    private bool _loading;

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _allowLan;
    [ObservableProperty] private int _port;
    [ObservableProperty] private bool _isServerRunning;
    [ObservableProperty] private string _statusText = "Vypnuto.";
    [ObservableProperty] private string _addressesText = "";
    [ObservableProperty] private string _pairUrl = "";
    [ObservableProperty] private Bitmap? _qrImage;
    [ObservableProperty] private bool _hasTailscale;

    public RemoteViewModel(IRemoteHost host, AppSettings settings)
    {
        _host = host;
        _loading = true;
        _isEnabled = settings.RemoteEnabled;
        _allowLan = settings.RemoteAllowLan;
        _port = settings.RemotePort is > 0 and < 65536 ? settings.RemotePort : 8787;
        _hasTailscale = RemoteNetwork.LocalAddresses().Any(RemoteNetwork.IsTailnet);
        _loading = false;
        if (_isEnabled) _ = RestartSafeAsync();
    }

    partial void OnIsEnabledChanged(bool value) { if (!_loading) _ = RestartSafeAsync(); }
    partial void OnAllowLanChanged(bool value) { if (!_loading && IsEnabled) _ = RestartSafeAsync(); }

    /// <summary>For fire-and-forget callers: an unexpected failure becomes the status line, never a lost exception.</summary>
    private async Task RestartSafeAsync()
    {
        try { await RestartAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            IsServerRunning = false;
            StatusText = $"Server se nepodařilo spustit: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task ApplyPortAsync() => IsEnabled ? RestartAsync() : Task.CompletedTask;

    /// <summary>Unpairs every phone: a new token, the server restarted with it, a new QR code.</summary>
    [RelayCommand]
    private async Task NewTokenAsync()
    {
        var token = RemoteToken.New();
        if (SecretStore.CanStore) SecretStore.Set(TokenName, token);
        _sessionToken = token;
        if (IsEnabled) await RestartAsync();
        StatusText = "Nový klíč: dřív spárované telefony už nefungují, naskenuj nový QR kód.";
    }

    /// <summary>Opens the page on this PC (loopback, with the token), to try it without a phone.</summary>
    [RelayCommand]
    private void OpenHere()
    {
        if (!IsServerRunning) return;
        try { Process.Start(new ProcessStartInfo(LocalUrl()) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText = $"Prohlížeč se nepodařilo otevřít: {ex.Message}";
        }
    }

    private string LocalUrl() => string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}/#t={Token()}");

    /// <summary>
    /// The pairing token: the stored one, else a new one kept for this app session too, so the QR code and "Vyzkoušet na
    /// tomto PC" agree where nothing can be stored (no DPAPI outside Windows; agy code review H-15).
    /// </summary>
    private string Token()
    {
        if (SecretStore.CanStore && SecretStore.Get(TokenName) is { Length: > 0 } stored) return stored;
        if (_sessionToken is { } kept) return kept;
        var token = RemoteToken.New();
        if (SecretStore.CanStore) SecretStore.Set(TokenName, token);
        return _sessionToken = token;
    }

    private string? _sessionToken;

    /// <summary>The old QR picture is released once the new one is shown.</summary>
    partial void OnQrImageChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        if (oldValue is not null && !ReferenceEquals(oldValue, newValue)) oldValue.Dispose();
    }

    private async Task RestartAsync()
    {
        await _switch.WaitAsync();
        try
        {
            await StopServerAsync();
            if (!IsEnabled)
            {
                StatusText = "Vypnuto.";
                return;
            }
            var local = RemoteNetwork.LocalAddresses();
            HasTailscale = local.Any(RemoteNetwork.IsTailnet);
            var addresses = RemoteNetwork.ListenAddresses(local, AllowLan);
            var token = Token();
            try
            {
                _server = await RemoteServer.StartAsync(_host, token, addresses, Port);
            }
            catch (IOException ex)
            {
                StatusText = ex.Message + " Zkus jiný port.";
                return;
            }
            IsServerRunning = true;
            var outside = addresses.Where(a => !IPAddress.IsLoopback(a)).ToList();
            AddressesText = string.Join("  ·  ", addresses.Select(a => string.Create(CultureInfo.InvariantCulture, $"{a}:{Port}")));
            // The phone gets the Tailscale address when there is one, else the home network's, else nothing reachable.
            var forPhone = outside.FirstOrDefault(RemoteNetwork.IsTailnet) ?? outside.FirstOrDefault();
            if (forPhone is null)
            {
                PairUrl = "";
                QrImage = null;
                StatusText = HasTailscale
                    ? "Běží jen pro tento počítač."
                    : "Běží jen pro tento počítač: nainstaluj Tailscale (počítač i telefon, stejný účet), nebo povol domácí síť.";
                return;
            }
            // Plain http on purpose: over Tailscale the link is WireGuard-encrypted end to end, and a certificate for a
            // 100.x address cannot be had; on the home network the UI says it is unencrypted. The token guards the API.
#pragma warning disable S5332
            PairUrl = string.Create(CultureInfo.InvariantCulture, $"http://{forPhone}:{Port}/#t={token}");
#pragma warning restore S5332
            QrImage = Qr(PairUrl);
            StatusText = RemoteNetwork.IsTailnet(forPhone)
                ? "Běží. Naskenuj QR kód telefonem připojeným k Tailscale."
                : "Běží v domácí síti (bez šifrování na Wi-Fi). Naskenuj QR kód telefonem ve stejné síti.";
        }
        finally
        {
            // The window may have closed and disposed it meanwhile (agy code review H-14).
            try { _switch.Release(); }
            catch (ObjectDisposedException) { /* closing */ }
        }
    }

    private async Task StopServerAsync()
    {
        IsServerRunning = false;
        AddressesText = "";
        PairUrl = "";
        QrImage = null;
        if (_server is null) return;
        var server = _server;
        _server = null;
        await server.DisposeAsync();
    }

    private static Bitmap Qr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(8);
        using var stream = new MemoryStream(png);
        return new Bitmap(stream);
    }

    public void Dispose()
    {
        var server = _server;
        _server = null;
        // Stopping Kestrel is async; the window is closing, so wait briefly rather than leave a listening socket.
        if (server is not null)
            Task.Run(async () => await server.DisposeAsync()).Wait(TimeSpan.FromSeconds(3));
        QrImage?.Dispose();
        _switch.Dispose();
        GC.SuppressFinalize(this);
    }
}
