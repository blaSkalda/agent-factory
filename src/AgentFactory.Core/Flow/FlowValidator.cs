using AgentFactory.Core.Plugins;

namespace AgentFactory.Core.Flow;

/// <summary>
/// Turns any plan (from the planner, from settings, from the user's edits) into one that can run: known, connected
/// plugins that have the node's capability, models the plugin lists, unique ids, dependencies only on earlier
/// nodes (so the graph has no cycles), and review/approval loops that point back to an implement node they wait
/// for. Every repair that changes what the user or planner chose is reported as a note; filling in what was left
/// empty (a review's missing dependency or loop target, a mode the node kind does not use) is not.
/// </summary>
public static class FlowValidator
{
    /// <param name="defaultTool">The user's default tool: the first replacement for an unusable plugin.</param>
    public static (FlowPlan Plan, IReadOnlyList<string> Notes) Normalize(
        FlowPlan plan,
        IReadOnlyList<ToolOffer> offers,
        string? defaultTool)
    {
        var notes = new List<string>();
        var steps = new List<FlowStep>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var raw in plan.Steps)
        {
            // A hand-edited or damaged settings.json can deserialize null ids and lists despite the non-null types.
            var original = raw with
            {
                Id = raw.Id ?? "",
                PluginId = raw.PluginId ?? "",
                Title = raw.Title ?? "",
                Instruction = raw.Instruction ?? "",
                Reason = raw.Reason ?? "",
                DependsOn = raw.DependsOn ?? [],
                Images = raw.Images ?? [],
            };
            var step = original;
            var label = string.IsNullOrWhiteSpace(step.Title) ? KindLabel(step.Kind) : step.Title.Trim();

            if (FlowStep.CapabilityFor(step.Kind) is { } capability)
            {
                var offer = offers.FirstOrDefault(o => o.PluginId == step.PluginId);
                if (offer is null || !offer.Can(capability) || !offer.Ready)
                {
                    var replacement = Replacement(offers, capability, defaultTool);
                    if (replacement is null)
                    {
                        notes.Add($"Uzel „{label}“ vynechán: žádný připojený nástroj neumí {KindLabel(step.Kind).ToLowerInvariant()}.");
                        continue;
                    }
                    string why;
                    if (offer is null) why = $"neznámý nástroj „{step.PluginId}“";
                    else why = offer.Can(capability) ? $"{offer.Name} není připojený" : $"{offer.Name} to neumí";
                    notes.Add($"Uzel „{label}“: {why}, použit {replacement.Name}.");
                    step = step with { PluginId = replacement.PluginId, Model = null, Mode = null };
                    offer = replacement;
                }

                if (step.Model is { } model && offer.Models.Count > 0 && offer.Models.All(m => m.Id != model))
                {
                    notes.Add($"Uzel „{label}“: {offer.Name} nemá model „{model}“, použit výchozí.");
                    step = step with { Model = null };
                }
                if (step.Mode is { } mode && !offer.Modes.Contains(mode)) step = step with { Mode = null };
                // Model and mode end up as CLI arguments: unsafe characters are dropped even when the tool listed no
                // models to compare against (audit C-03, GEM-01).
                if (step.Model is { } unsafeModel && !Security.CliArgs.IsSafe(unsafeModel))
                {
                    notes.Add($"Uzel „{label}“: model „{unsafeModel}“ obsahuje nepovolené znaky, použit výchozí.");
                    step = step with { Model = null };
                }
                if (step.Mode is { } unsafeMode && !Security.CliArgs.IsSafe(unsafeMode)) step = step with { Mode = null };
            }
            else
            {
                step = step with { PluginId = "", Model = null };
            }
            if (step.Kind != StepKind.Implement) step = step with { Mode = null };

            var id = Slug(step.Id);
            if (id.Length == 0 || ids.Contains(id))
            {
                var n = steps.Count + 1;
                while (ids.Contains($"s{n}")) n++;
                id = $"s{n}";
            }

            // Dependencies: only nodes already accepted (earlier in the list), which also rules out cycles.
            var deps = new List<string>();
            foreach (var dep in step.DependsOn)
            {
                if (dep is null) continue; // a damaged settings.json can hold [null]
                var mapped = renamed.TryGetValue(dep, out var m) ? m : dep;
                if (ids.Contains(mapped)) { if (!deps.Contains(mapped)) deps.Add(mapped); }
                else notes.Add($"Uzel „{label}“: závislost „{dep}“ neexistuje dřív v grafu, vynechána.");
            }

            step = step with
            {
                Id = id,
                Title = label,
                DependsOn = deps,
                Images = step.Kind == StepKind.Images ? step.Images : [],
            };

            var gateOnly = false;
            if (step.HasLoop)
            {
                var implementers = steps.Where(s => s.Kind == StepKind.Implement).ToList();
                if (implementers.Count == 0 && step.Kind == StepKind.Approval)
                {
                    // Nothing before it changes code (an analysis-only flow): a plain gate, approve = continue.
                    gateOnly = true;
                    if (step.DependsOn.Count == 0 && steps.Count > 0) step = step with { DependsOn = [steps[^1].Id] };
                }
                else if (implementers.Count == 0)
                {
                    notes.Add($"Uzel „{label}“ vynechán: review posuzuje změny kódu a před ním žádná implementace není. "
                              + "Na kontrolu existujícího kódu je uzel Analýza.");
                    continue;
                }
            }
            if (step.HasLoop && !gateOnly)
            {
                var implementers = steps.Where(s => s.Kind == StepKind.Implement).ToList();
                if (step.DependsOn.Count == 0) step = step with { DependsOn = [implementers[^1].Id] };

                var ancestors = new FlowPlan("", [.. steps, step]).Ancestors(step.Id);
                var candidates = implementers.Where(s => ancestors.Contains(s.Id)).ToList();
                if (candidates.Count == 0)
                {
                    step = step with { DependsOn = [.. step.DependsOn, implementers[^1].Id] };
                    candidates = [implementers[^1]];
                }
                var target = step.LoopTo is { } loop && renamed.TryGetValue(loop, out var mappedLoop) ? mappedLoop : step.LoopTo;
                if (target is null || candidates.All(s => s.Id != target))
                {
                    if (step.LoopTo is not null)
                        notes.Add($"Uzel „{label}“: opravy vrací uzlu „{candidates[^1].Title}“.");
                    target = candidates[^1].Id;
                }
                step = step with { LoopTo = target };
            }
            else
            {
                step = step with { LoopTo = null };
            }

            if (original.Id.Length > 0 && !renamed.ContainsKey(original.Id)) renamed[original.Id] = id;
            ids.Add(id);
            steps.Add(step);
        }

        steps = WaitForFixRounds(steps, notes);

        if (steps.All(s => s.Kind is not (StepKind.Implement or StepKind.Analysis)))
            notes.Add("Flow nemá žádný uzel implementace ani analýzy.");
        return (plan with { Steps = steps }, notes);
    }

    /// <summary>
    /// A node building on an implementer must also wait for every review/approval that loops back to it, otherwise
    /// it runs while fix rounds are still editing the shared working directory. This runs after all nodes are known,
    /// so it also covers a check listed after the node (impl, docs ← impl, review ← impl ↺ impl), and then reorders
    /// the nodes (stable topological order) so dependencies still point only to earlier nodes.
    /// A check that itself waits for the node is left alone: the node is finished before that check's fixes start.
    /// </summary>
    private static List<FlowStep> WaitForFixRounds(List<FlowStep> steps, List<string> notes)
    {
        var added = false;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].HasLoop || steps[i].DependsOn.Count == 0) continue;
            foreach (var check in steps.Where(s => s.HasLoop).ToList())
            {
                var step = steps[i];
                var current = new FlowPlan("", steps);
                var ancestors = current.Ancestors(step.Id);
                if (check.LoopTo is not { } target || !ancestors.Contains(target) || ancestors.Contains(check.Id)) continue;
                if (current.Ancestors(check.Id).Contains(step.Id)) continue; // would be a cycle; see the summary
                steps[i] = step with { DependsOn = [.. step.DependsOn, check.Id] };
                added = true;
                var targetTitle = steps.FirstOrDefault(s => s.Id == target)?.Title ?? target;
                notes.Add($"Uzel „{step.Title}“: čeká i na kontrolu „{check.Title}“, protože ta může „{targetTitle}“ vracet k opravě.");
            }
        }
        return added ? StableTopologicalOrder(steps) : steps;
    }

    /// <summary>Plan order, except that a node moves after everything it depends on. The graph has no cycles.</summary>
    private static List<FlowStep> StableTopologicalOrder(List<FlowStep> steps)
    {
        var ordered = new List<FlowStep>(steps.Count);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var remaining = steps.ToList();
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(s => s.DependsOn.All(placed.Contains)) ?? remaining[0];
            remaining.Remove(next);
            ordered.Add(next);
            placed.Add(next.Id);
        }
        return ordered;
    }

    /// <summary>The default tool when it can do this and is connected, otherwise the first connected tool that can.</summary>
    public static ToolOffer? Replacement(IReadOnlyList<ToolOffer> offers, Capability capability, string? defaultTool) =>
        offers.FirstOrDefault(o => o.PluginId == defaultTool && o.Ready && o.Can(capability))
        ?? offers.FirstOrDefault(o => o.Ready && o.Can(capability));

    public static string KindLabel(StepKind kind) => kind switch
    {
        StepKind.Implement => "Implementace",
        StepKind.Review => "Review",
        StepKind.Approval => "Schválení",
        StepKind.Analysis => "Analýza",
        _ => "Obrázky",
    };

    /// <summary>
    /// A node id that names files (handoffs, image requests): ASCII letters, digits, '-' and '_', at most 64 characters,
    /// as <see cref="FlowContext.IsSafeId"/> requires. Diacritics are dropped ("obrázky" → "obrazky"); until 2026-11-22 a
    /// Czech id passed here and failed at run time (agy code review H-2).
    /// </summary>
    internal static string Slug(string id)
    {
        var plain = new string([.. id.Trim().ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)]);
        var slug = new string([.. plain.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]).Trim('-');
        if (slug.Length > 64) slug = slug[..64].TrimEnd('-');
        return FlowContext.IsSafeId(slug) ? slug : "";
    }
}
