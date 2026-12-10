using AgentFactory.Core.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentFactory.Core.Processes;

/// <summary>
/// Schemas for tools that take a file (<c>agy --json-schema</c>, <c>codex --output-schema</c>). They go to the temp
/// folder, named by content hash, so asking a question never writes into the user's repository.
/// </summary>
public static class JsonSchemaFile
{
    public static string Write(string schema)
    {
        var compact = Compact(schema);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(compact)))[..16].ToLowerInvariant();
        // A private folder, and an existing file is used only when its content is ours: a predictable name in a
        // shared temp folder could be prepared by another local user (audit GEM-12).
        var dir = PrivateTemp.Folder("schemas");
        var path = Path.Combine(dir, $"schema-{hash}.json");
        try
        {
            if (File.Exists(path) && File.ReadAllText(path) == compact) return path;
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* an unreadable existing file is rewritten below */ }

        // Parallel reviews write the same file: each writes its own temp file and moves it into place, so no
        // reader ever sees a half-written schema and two writers never hold the same file open.
        var temp = Path.Combine(dir, $"schema-{hash}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, compact);
            File.Move(temp, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another writer got there first; its content is identical (the name is the content's hash).
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover temp file in the private folder is harmless */ }
        }
        return path;
    }

    /// <summary>The schema on one line, for tools that take it as a command-line argument.</summary>
    public static string Compact(string schema) =>
        JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(schema));
}
