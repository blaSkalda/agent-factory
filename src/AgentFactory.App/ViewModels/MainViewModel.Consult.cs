using System.Collections.ObjectModel;
using AgentFactory.Core;
using AgentFactory.Core.Flow;
using AgentFactory.Core.Plugins;
using AgentFactory.App.Services;
using AgentFactory.Core.Updates;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentFactory.App.ViewModels;

/// <summary>One adviser's answer on screen: pending while the tool writes, then its text or its error.</summary>
public sealed partial class ConsultAnswerRow(string member, IBrush badge) : ObservableObject
{
    public string Member { get; } = member;
    public IBrush Badge { get; } = badge;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDone))] private bool _isPending = true;
    [ObservableProperty] private string _text = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Failed))] private string? _error;
    public bool Failed => Error is not null;
    public bool IsDone => !IsPending;

    public ConsultAnswer ToAnswer() => new(Member, Text, Error);
}

/// <summary>
/// One tool in the consultation's line-up (owner, 2026-11-24: "dej uživateli možnost agenta, modelu a effort"): asked or
/// not, the model it answers with and its reasoning effort (<see cref="Effort"/>; tools without one show no picker).
/// </summary>
public sealed partial class ConsultChoice : ObservableObject
{
    public const string DefaultEffort = "výchozí";

    public ConsultChoice(PluginViewModel plugin, bool asked, string? effort)
    {
        Plugin = plugin;
        EffortOptions = [DefaultEffort, .. AgentFactory.Core.Plugins.Effort.Levels(plugin.Info.Id)];
        _isAsked = asked;
        _effort = effort is not null && EffortOptions.Contains(effort) ? effort : DefaultEffort;
        Models.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ModelPickerViewModel.Value)) OnPropertyChanged(nameof(Label)); };
    }

    public PluginViewModel Plugin { get; }
    public string Name => Plugin.Name;
    public IBrush Badge => Plugin.Badge;
    public ModelPickerViewModel Models { get; } = new();
    public IReadOnlyList<string> EffortOptions { get; }
    public bool HasEffort => EffortOptions.Count > 1;

    [ObservableProperty] private bool _isAsked;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Label))] private string _effort;

    /// <summary>The effort to pass to the tool; null = its default.</summary>
    public string? EffortValue => Effort == DefaultEffort ? null : Effort;

    /// <summary>The adviser's name in answers, the prompt and the handoff: the tool, plus the model and effort when chosen.</summary>
    public string Label => string.Join(" · ", new[] { Name, Models.Value, EffortValue }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public ConsultChoiceSetting ToSetting() => new(Plugin.Info.Id, IsAsked, Models.Value, EffortValue);
}

/// <summary>A question the user asked and the advisers' answers, side by side.</summary>
public sealed class ConsultRoundRow(string question, IEnumerable<ConsultAnswerRow> answers)
{
    public string Question { get; } = question;
    public ObservableCollection<ConsultAnswerRow> Answers { get; } = [.. answers];
    public ConsultRound ToRound() => new(Question, [.. Answers.Select(a => a.ToAnswer())]);
}

/// <summary>
/// "Porada s modely" in the approval panel (<see cref="Consultation"/>; owner, 2026-11-22): the question goes to every
/// connected tool that can plan (read-only), each answer shows as soon as its tool is done, and the rounds go with the
/// decision into the gate's handoff.
/// </summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<ConsultRoundRow> ConsultRounds { get; } = [];

    /// <summary>The line-up: every connected tool that can plan, with the user's choice of asking it, model and effort.</summary>
    public ObservableCollection<ConsultChoice> ConsultChoices { get; } = [];

    /// <summary>Shared by every workspace (<see cref="FactoryShell.ConsultSaved"/>): the choice is the user's, not a task's.</summary>
    private readonly Dictionary<string, ConsultChoiceSetting> _consultSaved;

    /// <summary>
    /// Keeps <see cref="ConsultChoices"/> in step with the connected tools: a tool that connected gets a row (its saved
    /// choice, otherwise asked, and the default tool with the chosen default model), one that left loses it. With
    /// <paramref name="reloadModels"/> the model lists load again (a sign-in can change them).
    /// </summary>
    private void SyncConsultChoices(bool reloadModels = false)
    {
        var ready = Planners.Where(p => p.IsReady).ToList();
        foreach (var gone in ConsultChoices.Where(c => !ready.Contains(c.Plugin)).ToList())
        {
            _consultSaved[gone.Plugin.Info.Id] = gone.ToSetting();
            ConsultChoices.Remove(gone);
        }
        foreach (var (plugin, index) in ready.Select((p, i) => (p, i)))
        {
            var row = ConsultChoices.FirstOrDefault(c => c.Plugin == plugin);
            if (row is null)
            {
                var saved = _consultSaved.GetValueOrDefault(plugin.Info.Id);
                row = new ConsultChoice(plugin, saved?.Asked ?? true, saved?.Effort);
                row.PropertyChanged += OnConsultChoiceChanged;
                row.Models.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ModelPickerViewModel.Value)) OnConsultChoiceChanged(row, e); };
                ConsultChoices.Insert(Math.Min(index, ConsultChoices.Count), row);
                var model = saved?.Model;
                if (saved is null && plugin == DefaultTool) model = DefaultModels.Value;
                _ = row.Models.LoadAsync(() => ModelsFor(plugin, Capability.Plan), model);
            }
            else if (reloadModels)
            {
                _ = row.Models.LoadAsync(() => ModelsFor(plugin, Capability.Plan), row.Models.Value);
            }
        }
        OnPropertyChanged(nameof(ConsultMembersText));
    }

    private void OnConsultChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs _)
    {
        if (sender is ConsultChoice row) _consultSaved[row.Plugin.Info.Id] = row.ToSetting();
        OnPropertyChanged(nameof(ConsultMembersText));
        ConsultCommand.NotifyCanExecuteChanged(); // kept in settings.json when the window closes (SaveSettings)
    }

    /// <summary>What settings.json keeps: the rows on screen and the saved choices of tools not connected now.</summary>
    internal List<ConsultChoiceSetting> SavedConsultChoices()
    {
        foreach (var row in ConsultChoices) _consultSaved[row.Plugin.Info.Id] = row.ToSetting();
        return [.. _consultSaved.Values.OrderBy(c => c.PluginId, StringComparer.Ordinal)];
    }
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ConsultCommand))] private string _consultQuestion = "";
    [ObservableProperty] private string _consultStatus = "";

    /// <summary>Who will be asked: the chosen connected tools, with model and effort.</summary>
    public string ConsultMembersText
    {
        get
        {
            if (ConsultChoices.Count == 0) return "Není připojený žádný nástroj, který by mohl radit.";
            var names = ConsultChoices.Where(c => c.IsAsked).Select(c => c.Label).ToList();
            return names.Count == 0 ? "Vyber aspoň jeden nástroj." : "Zeptá se: " + string.Join(", ", names);
        }
    }

    private bool CanConsult() => !string.IsNullOrWhiteSpace(ConsultQuestion) && ConsultChoices.Any(c => c.IsAsked);

    [RelayCommand(CanExecute = nameof(CanConsult), IncludeCancelCommand = true)]
    private async Task ConsultAsync(CancellationToken token)
    {
        if (PendingApproval is not { } waiting || _activeRun?.Plan is not { } plan || plan.Steps.FirstOrDefault(s => s.Id == waiting.Id) is not { } step)
        {
            ConsultStatus = "Porada jde jen ve chvíli, kdy flow čeká na tvoje rozhodnutí.";
            return;
        }
        SyncConsultChoices();
        var advisers = ConsultChoices.Where(c => c.IsAsked && c.Plugin.IsReady).ToList();
        if (advisers.Count == 0)
        {
            ConsultStatus = ConsultMembersText;
            return;
        }

        var question = ConsultQuestion.Trim();
        var (repo, task, diff, gateQuestion) = (WorkPath, TaskText, DiffText, ApprovalQuestion);
        var earlier = ConsultRounds.Select(r => r.ToRound()).ToList();
        var members = advisers.Select(c =>
        {
            var id = c.Plugin.Info.Id;
            var agent = UpdateRetry.Wrap(c.Plugin.Plugin.CreatePlanner(),
                (output, ct) => Updates.Tools.UpdateForRetryAsync(id, output, ct),
                ct => Updates.Tools.UseToolAsync(id, ct));
            return (Plugin: c.Plugin, Member: new ConsultMember(c.Label, agent, c.Models.Value, c.EffortValue));
        }).ToList();
        var round = new ConsultRoundRow(question, members.Select(m => new ConsultAnswerRow(m.Member.Name, m.Plugin.Badge)));
        ConsultRounds.Add(round);
        ConsultQuestion = "";
        ConsultStatus = $"Ptám se {members.Count} {(members.Count == 1 ? "nástroje" : "nástrojů")}…";

        var names = members.Select(m => m.Member.Name).ToList();
        var labels = new Dictionary<string, (string, IBrush)>();
        var (briefing, handoff) = await Task.Run(() => (FlowContext.Briefing(repo, plan, step), FlowContext.Read(repo, step.Id, attempts: 2)), CancellationToken.None);
        var folder = Directory.Exists(repo) ? repo : Path.GetTempPath();

        await Task.WhenAll(members.Select(async (m, i) =>
        {
            var row = round.Answers[i];
            var prompt = Consultation.Prompt(m.Member.Name, names, task, step, gateQuestion, briefing, handoff, diff, earlier, question);
            try
            {
                var answered = await Task.Run(() => Consultation.AskAsync([m.Member], folder, _ => prompt, question,
                    (_, e) => OnEvent(e, labels, ($"Porada · {m.Member.Name}", m.Plugin.Badge)), token), CancellationToken.None);
                row.Text = answered.Answers[0].Text;
                row.Error = answered.Answers[0].Error;
            }
            catch (OperationCanceledException)
            {
                row.Error = "porada zrušena";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                row.Error = ex.Message; // never left "přemýšlí…" for good (agy code review M-34)
            }
            row.IsPending = false;
        }));
        var failed = round.Answers.Count(a => a.Failed);
        if (token.IsCancellationRequested) ConsultStatus = "Porada zrušena.";
        else if (failed == 0) ConsultStatus = "Odpověděli všichni. Můžeš se doptat, nebo rozhodnout; porada půjde do předávky.";
        else ConsultStatus = $"Odpovědělo {round.Answers.Count - failed} z {round.Answers.Count}. Porada půjde do předávky.";
    }

    /// <summary>The consultation for the decision (<see cref="GateDecision.Consultation"/>); finished answers only.</summary>
    private string ConsultationMarkdown() => Consultation.Markdown([.. ConsultRounds.Select(r => r.ToRound())
        .Select(r => r with { Answers = [.. r.Answers.Where(a => a.Failed || !string.IsNullOrWhiteSpace(a.Text))] })]);

    /// <summary>A new gate, a decision or a canceled run: the consultation belongs to the gate that is gone.</summary>
    private void ResetConsultation()
    {
        if (ConsultCommand.IsRunning) ConsultCancelCommand.Execute(null);
        ConsultRounds.Clear();
        ConsultQuestion = "";
        ConsultStatus = "";
        SyncConsultChoices();
    }
}
