using System.Collections.ObjectModel;
using AgentFactory.Core;
using AgentFactory.Core.Flow;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentFactory.App.ViewModels;

/// <summary>A checkbox in the inspector: does the selected node wait for this earlier node?</summary>
public sealed partial class DependencyChoice(FlowNodeViewModel node, bool isChecked, Action changed) : ObservableObject
{
    public FlowNodeViewModel Node { get; } = node;
    [ObservableProperty] private bool _isChecked = isChecked;
    partial void OnIsCheckedChanged(bool value) => changed();
}

/// <summary>
/// One node of the flow graph as the UI edits it: kind, plan, tool and model, what it waits for, and its live
/// state during a run. <see cref="ToStep"/> turns it into the Core <see cref="FlowStep"/>.
/// </summary>
public sealed partial class FlowNodeViewModel : ObservableObject
{
    private static readonly IBrush UserBadge = new SolidColorBrush(Color.Parse("#8E6CD9"));
    private static readonly IBrush NoBadge = new SolidColorBrush(Color.Parse("#8A8F98"));

    public FlowNodeViewModel(string id, StepKind kind, IReadOnlyList<PluginViewModel> pluginOptions)
    {
        Id = id;
        Kind = kind;
        PluginOptions = pluginOptions;
        Models.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModelPickerViewModel.Value)) OnPropertyChanged(nameof(Subtitle));
        };
    }

    public string Id { get; }
    public StepKind Kind { get; }
    /// <summary>Plugins that can carry out this kind of node (empty for an approval).</summary>
    public IReadOnlyList<PluginViewModel> PluginOptions { get; }
    public ModelPickerViewModel Models { get; } = new();

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Header))] private string _title = "";
    [ObservableProperty] private string _instruction = "";
    [ObservableProperty] private string _reason = "";
    /// <summary>What must be true when the node went as planned (<see cref="FlowStep.Expected"/>).</summary>
    [ObservableProperty] private string _expected = "";
    /// <summary>Only sketched so far (step-by-step runs): planned in detail once the nodes before it have run.</summary>
    [ObservableProperty] private bool _sketch;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Subtitle), nameof(Badge), nameof(Modes), nameof(HasModes), nameof(IsDangerousMode))]
    private PluginViewModel? _plugin;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDangerousMode))] private string? _mode;

    /// <summary>
    /// Modes that switch off every permission check of the tool (audit C-01, GEM-11): the inspector warns, and a
    /// run with such a node asks first.
    /// </summary>
    public static readonly string[] DangerousModes = ["bypassPermissions", "skip-permissions", "danger-full-access"];
    public bool IsDangerousMode => (Mode is { } m && DangerousModes.Contains(m)) || IsAgyUnattended || IsGrokUnattended;

    /// <summary>Grok's default <c>auto</c> runs edits and commands without asking (measured 2026-11-23).</summary>
    private bool IsGrokUnattended =>
        Kind == StepKind.Implement && Plugin?.Info.Id == Core.Grok.GrokPlugin.Id && Core.Grok.GrokCodeAgent.IsApprovalFree(Mode);

    /// <summary>
    /// agy's default mode (no <c>--mode</c>) was measured to run edits and commands without approval (2026-11-19),
    /// so an Antigravity implement node in it is as unattended as <c>skip-permissions</c> (audit OPR-06).
    /// </summary>
    private bool IsAgyUnattended =>
        Kind == StepKind.Implement && Plugin?.Info.Id == Core.Plugins.AntigravityPlugin.Id && (Mode is null or "" or "default");
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LoopLabel), nameof(RejectLabel))] private FlowNodeViewModel? _loopTo;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StateLabel), nameof(IsWaiting), nameof(StateBrush), nameof(StateText))] private StepState _state = StepState.Pending;
    [ObservableProperty] private bool _isSelected;
    /// <summary>Implement only: give the node the factory's muted, watchable browser; null = decided from the plan text.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsesBrowser))] private bool? _browser;
    public bool UsesBrowser
    {
        get => ToStep().UsesBrowser;
        set => Browser = value;
    }

    /// <summary>
    /// While a past run is set to continue: the node finished in it and could be taken over. <see cref="Rerun"/> is the
    /// user's choice to run it (and everything after it) again instead.
    /// </summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RerunText), nameof(RerunButton))] private bool _canRerun;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RerunText), nameof(RerunButton))] private bool _rerun;
    public string RerunText => Rerun
        ? "Při pokračování poběží znovu (i všechno, co na něm stojí)."
        : "Hotovo v předchozím běhu: při pokračování se přeskočí a jeho předávka se převezme.";
    public string RerunButton => Rerun ? "Převzít výsledek" : "Spustit znovu";

    /// <summary>What the node's tools reported spending in the current (or last loaded) run; null = nothing reported.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UsageText), nameof(HasUsage), nameof(UsageShort), nameof(CardSpend))] private TokenUsage? _usage;

    /// <summary>What the node will probably spend, from earlier runs (<see cref="SpendEstimates"/>); null = no history.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(EstimateText), nameof(HasEstimate), nameof(CardSpend))] private NodeEstimate? _estimate;
    public string EstimateText => Estimate?.Describe() ?? (Kind == StepKind.Approval ? "" : "Bez dat z minulých běhů s tímto nástrojem.");
    public bool HasEstimate => EstimateText.Length > 0;
    /// <summary>The graph card's corner: what the node spent once it has, before that the estimate.</summary>
    public string CardSpend => UsageShort.Length > 0 ? UsageShort : Estimate?.CardText ?? "";
    public string UsageText => Usage?.Describe() ?? "";
    public bool HasUsage => UsageText.Length > 0;
    /// <summary>For the graph card: tokens and the price equivalent, when reported.</summary>
    public string UsageShort
    {
        get
        {
            if (Usage is not { IsEmpty: false } u) return "";
            var tokens = u.Total > 0 ? TokenUsage.Tokens(u.Total) : "";
            var price = u.CostUsd is { } c ? $" · ${c.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}" : "";
            return tokens + price;
        }
    }

    /// <summary>What the node starts with (cold session + which handoffs) and who reads its own handoff.</summary>
    [ObservableProperty] private string _contextIn = "";
    [ObservableProperty] private string _contextOut = "";
    /// <summary>The node's handoff file from the last run, if any (<c>.agent-factory/context/&lt;id&gt;.md</c>).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasHandoff))] private string _handoffText = "";
    public bool HasHandoff => HandoffText.Length > 0;
    public string HandoffFile => FlowContext.RelativeFile(Id);

    /// <summary>Ids of the nodes this one waits for. Replaced as a whole, so the graph redraws on one change.</summary>
    [ObservableProperty] private IReadOnlyList<string> _dependsOn = [];

    public ObservableCollection<ImageRowViewModel> ImageRows { get; } = [];
    /// <summary>Filled by the main view model when the node is selected.</summary>
    public ObservableCollection<DependencyChoice> DependencyChoices { get; } = [];
    public ObservableCollection<FlowNodeViewModel> LoopOptions { get; } = [];

    public bool IsImplement => Kind == StepKind.Implement;

    /// <summary>The node's tool session in the run on screen (live, finished or opened from Historie); null = none yet.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSession), nameof(SessionText))] private string? _sessionId;
    public bool HasSession => IsImplement && !string.IsNullOrWhiteSpace(SessionId);
    public string SessionText => HasSession ? $"Session {SessionId}" : "";
    public bool IsImages => Kind == StepKind.Images;
    public bool IsApproval => Kind == StepKind.Approval;
    public bool HasTool => Kind != StepKind.Approval;
    public bool HasLoop => Kind is StepKind.Review or StepKind.Approval;
    public bool IsWaiting => State == StepState.Waiting;
    public IReadOnlyList<string> Modes => Plugin?.Info.ImplementModes ?? [];
    public bool HasModes => IsImplement && Modes.Count > 0;

    public string KindLabel => FlowValidator.KindLabel(Kind);
    /// <summary>Fluent UI System Icons glyph for the node's kind (graph and add buttons use the same ones).</summary>
    public FluentIcons.Common.Symbol Icon => IconFor(Kind);
    public static FluentIcons.Common.Symbol IconFor(StepKind kind) => kind switch
    {
        StepKind.Implement => FluentIcons.Common.Symbol.Code,
        StepKind.Review => FluentIcons.Common.Symbol.DocumentSearch,
        StepKind.Approval => FluentIcons.Common.Symbol.HandRight,
        StepKind.Analysis => FluentIcons.Common.Symbol.Microscope,
        _ => FluentIcons.Common.Symbol.Image,
    };
    public string Header => Title;
    /// <summary>The approval panel's second button: send back to the fixing node, or (a plain gate) do not go on.</summary>
    public string RejectLabel => LoopTo is null ? "Neschválit (nepokračovat)" : "Vrátit k opravě";
    /// <summary>A review asks only when it ran out of rounds: approving then means going on despite its findings.</summary>
    public string ApproveLabel => Kind == StepKind.Review ? "Přijmout a pokračovat" : "Schválit";
    public string Subtitle => Kind == StepKind.Approval
        ? "Ty"
        : $"{Plugin?.Name ?? "—"} · {Models.Selected?.Label ?? "Výchozí model"}";
    public IBrush Badge => Kind == StepKind.Approval ? UserBadge : Plugin?.Badge ?? NoBadge;
    public string LoopLabel => LoopTo is null ? "" : $"opravuje {LoopTo.Title}";

    /// <summary>The state as a colour (the graph's dot colours); grey while pending.</summary>
    public IBrush StateBrush => State switch
    {
        StepState.Running => RunningBrush,
        StepState.Waiting or StepState.WaitingForLimit => WaitingBrush,
        StepState.Done => DoneBrush,
        StepState.Failed => FailedBrush,
        _ => PendingBrush,
    };
    /// <summary>The state for the session list, "čeká na start" while pending.</summary>
    public string StateText => StateLabel.Length > 0 ? StateLabel : "čeká na start";
    private static readonly IBrush RunningBrush = new SolidColorBrush(Color.Parse("#4A86E8"));
    private static readonly IBrush WaitingBrush = new SolidColorBrush(Color.Parse("#D99A1E"));
    private static readonly IBrush DoneBrush = new SolidColorBrush(Color.Parse("#2E9E6B"));
    private static readonly IBrush FailedBrush = new SolidColorBrush(Color.Parse("#E5534B"));
    private static readonly IBrush PendingBrush = new SolidColorBrush(Color.Parse("#8A8F98"));

    public string StateLabel => State switch
    {
        StepState.Running => "běží",
        StepState.Waiting => "čeká na tebe",
        StepState.WaitingForLimit => "čeká na reset limitu",
        StepState.Done => "hotovo",
        StepState.Failed => "selhalo",
        StepState.Skipped => "přeskočeno",
        _ => "",
    };

    partial void OnPluginChanged(PluginViewModel? value)
    {
        if (Mode is not null && !Modes.Contains(Mode)) Mode = null;
    }

    public FlowStep ToStep() => new()
    {
        Id = Id,
        Kind = Kind,
        PluginId = Plugin?.Info.Id ?? "",
        Model = Kind == StepKind.Approval ? null : Models.Value,
        Title = Title,
        Instruction = Instruction,
        DependsOn = DependsOn,
        Mode = IsImplement ? Mode : null,
        LoopTo = HasLoop ? LoopTo?.Id : null,
        Images = IsImages
            ? ImageRows.Where(r => !string.IsNullOrWhiteSpace(r.Prompt) && !string.IsNullOrWhiteSpace(r.OutputPath))
                .Select(r => new ImageRequest(r.Prompt.Trim(), r.OutputPath.Trim())
                {
                    References = Core.Images.ImageReferences.Split(r.References),
                }).ToList()
            : [],
        Reason = Reason,
        Browser = IsImplement ? Browser : null,
        Expected = Expected,
        Sketch = Sketch,
    };
}
