using AgentFactory.Core.Flow;

namespace AgentFactory.Core.Tests;

/// <summary>"Porada s modely" before an approval (2026-11-22).</summary>
public class ConsultationTests
{
    private sealed class Adviser(string name, Func<JsonRequest, string> answer) : IJsonAgent
    {
        public List<JsonRequest> Requests { get; } = [];
        public string Name => name;
        public Task<string> AskAsync(JsonRequest request, Action<AgentEvent> log, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static readonly FlowStep Gate = new() { Id = "ok", Kind = StepKind.Approval, Title = "Kontrola návrhu" };

    [Fact]
    public async Task Every_member_answers_the_same_question_and_a_failing_one_does_not_sink_the_round()
    {
        var claude = new Adviser("Claude", _ => """{"answer":"Schválil bych to."}""");
        var gemini = new Adviser("Gemini", _ => throw new InvalidOperationException("limit vyčerpán"));
        var codex = new Adviser("Codex", _ => "Volný text bez JSON.");
        ConsultMember[] members = [new("Claude", claude, "claude-opus-5-5"), new("Gemini", gemini, null), new("Codex", codex, null)];

        var round = await Consultation.AskAsync(members, "C:\\repo", m => $"prompt pro {m.Name}", "Schválit?", (_, _) => { }, default);

        Assert.Equal("Schválit?", round.Question);
        Assert.Equal(["Claude", "Gemini", "Codex"], round.Answers.Select(a => a.Member));
        Assert.Equal("Schválil bych to.", round.Answers[0].Text);
        Assert.Contains("limit vyčerpán", round.Answers[1].Error);
        Assert.Equal("Volný text bez JSON.", round.Answers[2].Text);
        Assert.Equal("claude-opus-5-5", claude.Requests.Single().Model);
        Assert.Equal("prompt pro Claude", claude.Requests.Single().Prompt);
        Assert.Equal(Consultation.Schema, codex.Requests.Single().Schema);
    }

    [Fact]
    public void A_follow_up_shows_every_earlier_answer_and_marks_the_members_own()
    {
        ConsultRound[] earlier = [new("Je návrh v pořádku?", [new("Claude", "Ano."), new("Gemini", "Ne, chybí testy."), new("Codex", "", "spadl")])];

        var prompt = Consultation.Prompt("Gemini", ["Claude", "Gemini", "Codex"], "Postav hru", Gate, "Schválit návrh?",
            "## Context from the flow\nbriefing", "Moje zjištění", "diff --git a/x b/x\n+radek", earlier, "Co testy?");

        Assert.Contains("You are Gemini", prompt);
        Assert.Contains("Claude, Gemini, Codex", prompt);
        Assert.Contains("Schválit návrh?", prompt);
        Assert.Contains("briefing", prompt);
        Assert.Contains("Moje zjištění", prompt);
        Assert.Contains("+radek", prompt);
        Assert.Contains("Gemini (you) answered", prompt);
        Assert.Contains("Claude answered", prompt);
        Assert.DoesNotContain("spadl", prompt); // a failed answer adds nothing to the discussion
        Assert.EndsWith("instead of repeating them.", prompt.TrimEnd());
        Assert.Contains("Co testy?", prompt);
    }

    [Fact]
    public void A_long_diff_is_listed_by_file_instead_of_quoted()
    {
        var diff = "diff --git a/src/big.cs b/src/big.cs\n--- a/src/big.cs\n+++ b/src/big.cs\n@@ -1 +1 @@\n" + new string('+', Consultation.DiffLimit + 10);
        var prompt = Consultation.Prompt("Claude", ["Claude"], "t", Gate, "q", "b", null, diff, [], "?");
        Assert.Contains("too long to quote", prompt);
        Assert.Contains("`src/big.cs`", prompt);
        Assert.DoesNotContain(new string('+', 100), prompt);
    }

    [Fact]
    public void The_handoff_quotes_every_answer()
    {
        var markdown = Consultation.Markdown([new("Otázka?", [new("Claude", "První řádek\n\nKolo 2: **schváleno**"), new("Codex", "", "spadl")])]);
        Assert.StartsWith("## Porada s modely", markdown);
        Assert.Contains("> Otázka?", markdown);
        Assert.Contains("> Kolo 2: **schváleno**", markdown);
        Assert.Contains("neodpověděl: spadl", markdown);
        Assert.Equal("", Consultation.Markdown([]));

        var handoff = FlowContext.ApprovalMarkdown(Gate, new GateDecision(true, "", markdown), 1);
        Assert.Contains("## Porada s modely", handoff);
        Assert.True(FlowContext.WasApproved(handoff));
    }
}
