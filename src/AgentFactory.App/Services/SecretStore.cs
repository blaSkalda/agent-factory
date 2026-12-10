using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentFactory.App.Services;

/// <summary>
/// API keys entered in the app. On Windows each value is encrypted with DPAPI for the current user
/// (%APPDATA%\AgentFactory\secrets.json holds only ciphertext). Lookup order: stored key, process environment,
/// then the user's registry environment, so a key set with <c>setx</c> also works without a restart.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = "AgentFactory.SecretStore.v1"u8.ToArray();
    private static string FilePath => Path.Combine(AppSettings.Folder, "secrets.json");

    public static bool CanStore => OperatingSystem.IsWindows();

    public static string? Get(string name)
    {
        if (CanStore && Load().TryGetValue(name, out var cipher))
        {
            // An empty stored value does not hide a key set in the environment (agy code review L-19).
            try { if (Unprotect(cipher) is { Length: > 0 } stored) return stored; }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { /* fall through to env */ }
        }
        return ReadEnv(name);
    }

    /// <summary>Where a value currently comes from, for the UI.</summary>
    public static string? SourceOf(string name)
    {
        if (CanStore && Load().ContainsKey(name)) return "uložen v aplikaci (šifrovaně)";
        return ReadEnv(name) is not null ? "z proměnné prostředí" : null;
    }

    public static void Set(string name, string value)
    {
        if (!CanStore) throw new PlatformNotSupportedException("Šifrované ukládání klíčů je jen na Windows; nastav proměnnou prostředí.");
        var cipher = Protect(value.Trim());
        lock (FileLock)
        {
            var all = LoadUnlocked(forWrite: true);
            all[name] = cipher;
            SaveUnlocked(all);
        }
    }

    public static void Remove(string name)
    {
        if (!CanStore) return;
        lock (FileLock)
        {
            var all = LoadUnlocked(forWrite: true);
            if (all.Remove(name)) SaveUnlocked(all);
        }
    }

    public static string? ReadEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value) && OperatingSystem.IsWindows())
            value = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    // Image nodes read keys on worker threads while the UI may be saving one: Set/Remove hold the lock for the whole
    // read-modify-write, and a write replaces the file in one move, so a reader never sees it half-written.
    // A read that fails on I/O (file locked by an antivirus, another instance) makes Set/Remove throw instead of
    // saving a store holding only the new key over every other key; readers fall back to the environment.
    private static readonly object FileLock = new();

    private static Dictionary<string, string> Load()
    {
        lock (FileLock) return LoadUnlocked(forWrite: false);
    }

    private static Dictionary<string, string> LoadUnlocked(bool forWrite)
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        // Unparseable JSON holds nothing recoverable, so a write may start over; an unreadable file may hold keys.
        catch (JsonException) { return []; }
        catch (Exception ex) when (!forWrite && ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static void SaveUnlocked(Dictionary<string, string> all)
    {
        Directory.CreateDirectory(AppSettings.Folder);
        var temp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(all));
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover temp file is harmless; the keys file was not changed */ }
        }
    }

    private static string Protect(string plain)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));
    }

    private static string Unprotect(string cipher)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser));
    }
}
