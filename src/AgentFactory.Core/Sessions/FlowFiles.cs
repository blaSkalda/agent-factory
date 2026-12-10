using System.Text.Json;
using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Sessions;

/// <summary>
/// A flow saved as a file (owner, 2026-11-22: "chybí mi tam management flows… mazání, edit atd.", then export and
/// import among the four parts): the task text, the default tool and model and the graph, without the repository path
/// (the file is a template another repository can use) and without any run state.
/// </summary>
public sealed record FlowFile
{
    /// <summary>Empty unless the file says it; a JSON without it is not a flow file.</summary>
    public string Format { get; init; } = "";
    public int Version { get; init; } = 1;
    public string Name { get; init; } = "";
    public string TaskText { get; init; } = "";
    public string DefaultToolId { get; init; } = "";
    public string DefaultModel { get; init; } = "";
    public string FlowSummary { get; init; } = "";
    public List<FlowStep> Flow { get; init; } = [];
    public DateTimeOffset ExportedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>Export, import and copy of a task's flow.</summary>
public static class FlowFiles
{
    public const string FormatName = "agent-factory-flow";
    public const string Extension = ".flow.json";
    /// <summary>A flow file is a few kilobytes; anything far larger is not one.</summary>
    public const long MaxBytes = 2_000_000;
    public const int MaxNodes = 200;

    /// <summary>camelCase out, any casing in: the file may be written by hand.</summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string Export(FactoryTask task) => JsonSerializer.Serialize(new FlowFile
    {
        Format = FormatName,
        Name = task.Name,
        TaskText = task.TaskText,
        DefaultToolId = task.DefaultToolId,
        DefaultModel = task.DefaultModel,
        FlowSummary = task.FlowSummary,
        Flow = task.Flow,
    }, Json);

    /// <summary>
    /// A new task from a flow file, in <paramref name="repoPath"/>. The file is foreign input: its format is checked and
    /// node ids must be safe file names (they name handoff files); tools, models and modes are checked again by
    /// <see cref="FlowValidator"/> before a run, like any plan.
    /// </summary>
    /// <exception cref="InvalidDataException">The text is not a flow file this version can read.</exception>
    public static FactoryTask Import(string json, string repoPath, IEnumerable<string> existingNames)
    {
        if (json.Length > MaxBytes) throw new InvalidDataException("Soubor je na flow příliš velký.");
        FlowFile? file;
        try { file = JsonSerializer.Deserialize<FlowFile>(json, Json); }
        catch (JsonException ex) { throw new InvalidDataException($"Soubor není platný JSON: {ex.Message}", ex); }
        if (file is null || file.Format != FormatName) throw new InvalidDataException("Soubor není flow z Agent Factory.");
        if (file.Version > 1) throw new InvalidDataException($"Flow je z novější verze aplikace (formát {file.Version}); aktualizuj aplikaci.");
        var steps = file.Flow ?? [];
        if (steps.Count > MaxNodes) throw new InvalidDataException($"Flow má {steps.Count} uzlů, víc než {MaxNodes}.");
        // A null entry or a null id is a damaged file, not a crash (agy code review M-25).
        if (steps.Any(s => s is null || s.Id is null)) throw new InvalidDataException("Soubor obsahuje prázdný uzel nebo uzel bez id.");
        if (steps.FirstOrDefault(s => !FlowContext.IsSafeId(s.Id)) is { } bad)
            throw new InvalidDataException($"Uzel má neplatné id „{bad.Id}“.");
        return new FactoryTask
        {
            Name = UniqueName(string.IsNullOrWhiteSpace(file.Name) ? "Importované flow" : file.Name.Trim(), existingNames),
            RepoPath = repoPath,
            TaskText = file.TaskText ?? "",
            DefaultToolId = file.DefaultToolId ?? "",
            DefaultModel = file.DefaultModel ?? "",
            FlowSummary = file.FlowSummary ?? "",
            Flow = [.. steps],
        };
    }

    /// <summary>A copy of the task under a new id and the name "X – kopie" (then "X – kopie 2", …); runs stay with the original.</summary>
    public static FactoryTask Duplicate(FactoryTask task, IEnumerable<string> existingNames) => task with
    {
        Id = StoreFiles.NewId(),
        Name = UniqueName($"{task.Name} – kopie", existingNames),
        Flow = [.. task.Flow],
        CreatedAt = DateTimeOffset.Now,
        UpdatedAt = DateTimeOffset.Now,
    };

    /// <summary>The file name a flow is offered under: the task's name without characters a file name cannot hold.</summary>
    public static string FileName(string taskName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string([.. taskName.Trim().Select(c => invalid.Contains(c) ? '-' : c)]).Trim('.', ' ');
        return (clean.Length == 0 ? "flow" : clean) + Extension;
    }

    private static string UniqueName(string wanted, IEnumerable<string> existing)
    {
        var taken = existing.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!taken.Contains(wanted)) return wanted;
        var n = 2;
        while (taken.Contains($"{wanted} {n}")) n++;
        return $"{wanted} {n}";
    }
}
