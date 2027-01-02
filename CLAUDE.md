# CLAUDE.md: agent-factory

Desktop orchestrator ("agent factory"): the user's **default tool** (say Claude Code with Opus 5.5)
splits a task into a **graph of plans**, gives each node the tool and model that fit it, marks what can
run at the same time and where the user wants to stop and approve; the user inspects and edits the graph,
then the factory executes it. The application is
built to run on subscriptions (CLI sign-in), not on pay-as-you-go APIs, wherever that is possible.

## Documentation that must stay current: `dokumentace/`

**At the start of a session read `dokumentace/stav.md`** (what is open, what waits on
whom). **Update the folder in the same change as the thing it describes**: the owner's rule
„Každý projekt po pushi musí updatovat dokumentaci“, register founded 2026-11-19. This file
stays the authority on *why the code is the way it is*; `dokumentace/` is the ledger beside
it: decisions with their date and reason (refused and postponed ones too), what is open and
on whom, what measurements said. The two must not duplicate each other: a decision gets one
dated line there and a pointer to the section here. `dokumentace/README.md` lists the files.

## Shape

- `src/AgentFactory.Core`: all pipeline logic, no UI types.
  - `Flow/`: the flow graph (`FlowPlan` of `FlowStep` nodes: kind, plugin, model, plan text,
    `DependsOn`, loop target), `FlowPlanner` (asks the default tool for a plan), `FlowValidator` (repairs
    any plan into a runnable one, with notes), `FlowTemplates.Basic` (no-AI fallback) and `FlowRunner`
    (executes the graph). The runner works against `IFlowTools` (node → `ICodeAgent` / `IReviewer` /
    `IImageGenerator`), `IGitWorkspace` and `IFlowGate` (the user's approval), so it is tested with fakes
    and never knows which vendor plays a node. `Orchestration/Prompts` holds every prompt.
  - `Plugins/`: `IPlugin` = what a tool can do (`Capability`: Implement / Review / Images / Plan), how it is
    billed, a `ProbeAsync` status check, `ConnectActions` (plain data: run a command in the app's
    shell, a plugin task, enter secret, open URL), `ListModelsAsync` for the model picker, and
    factories for its role adapters. `PluginCatalog` lists the built-ins. **Adding a tool = one
    adapter folder + one `IPlugin` class + a row in the catalog**; nothing else changes.
    Trap: plugins deriving from `ApiKeyImagePlugin` must `override` its virtual members. A same-named
    method on the derived class does not implement an `IPlugin` member that the base class declares,
    so the interface default (an empty model list) won silently until a test called it via `IPlugin`.
  - One folder per tool: `Claude/`, `Antigravity/`, `Codex/`, `Grok/`, `Images/`.
  - `Updates/`: keeping the tools and the app current behind the scenes (see "Updates" below).
- `src/AgentFactory.App`: Avalonia 12 UI (Fluent, follows system light/dark), MVVM via
  CommunityToolkit.Mvvm. The window extends into the title bar (`ExtendClientAreaToDecorationsHint`):
  a 40 px header with the icon, name, version, the **Továrna / Pluginy** switch and the flow summary;
  its background carries `WindowDecorationProperties.ElementRole="TitleBar"` (drag area), the OS draws
  the caption buttons (margin kept per OS in code-behind). **Pluginy**: a card per plugin with
  capabilities, billing, status, connect buttons and the output of a running install or sign-in, under
  an **Aktualizace** card (auto-update switch, last tool update, app update state). A downloaded new
  version shows as "⬆ Nová verze X · Restartovat" in the header.
  **Továrna**: repository, task, default tool + model and "Navrhnout flow" / "Základní flow" on
  the left; on the right the graph (`Controls/FlowGraphView`, custom-drawn: layers by dependency depth,
  solid dependency arrows, dashed loop arrows entering the fixing node from below, live state dots)
  beside the node inspector (plan, tool, model, mode, what it waits for, where fixes go, images, and the
  Schválit / Vrátit k opravě panel while an approval node waits), then Průběh / Review / Obrázky / Diff.
  On startup every plugin is probed, then the model lists load (agy lists models only once signed in);
  with no saved flow the basic flow is built; if a node's tool is not connected, the app opens Pluginy.
  **Historie** (header, between Továrna and Pluginy): tasks and their runs, a run's nodes with a box to continue
  each implement node's session, its log, diff and handoffs, and "Úklid sessions" (see "Sessions" below).
  Továrna's left column starts with the task switcher ("+ Nová úloha", name field).
  `FactoryShell` owns what the whole app shares and a `MainViewModel` **workspace** per task on screen or busy (see
  "Several tasks at once, a worktree per run"); the window's `DataContext` is `shell.Current`.
  View models only collect inputs and render; `IUiServices` gives them the folder picker and a yes/no dialog.
- `tests/AgentFactory.Core.Tests`: xUnit. `GitWorkspaceTests` run against the real git binary on
  purpose: the baseline trick below is the part worth proving.

Run: `dotnet run --project src/AgentFactory.App`. Test: `dotnet test`.

**Code analysis is part of the build** (owner, 2026-11-21: "používáš Sonar a best practices?" → "zapni to a oprav
nálezy"). `Directory.Build.props` turns on the .NET analyzers at `latest-recommended` and `SonarAnalyzer.CSharp` (the
Sonar C# rules inside the build, no server: SonarCloud is free only for public repositories), and
`TreatWarningsAsErrors`: a new finding fails the build. `.editorconfig` switches off only rules that do not fit here,
each with its reason (vendor endpoint URIs, VB keyword clashes, Win32 struct names, underscores in test names). The
first run found ~190 issues; the ones that mattered: the result of `WinVerifyTrust`'s close call ignored, cancellation
tokens not passed on, semaphores and token sources never disposed (view models and `RunContext` are `IDisposable` now),
a test whose `if` covered less than it looked, agy's sign-in started in the shared `%TEMP%`, culture-dependent
formatting in prompts and handoffs (now `InvariantCulture`), empty `catch` blocks (each says why now). Tests that run
flows collect logs in a `ConcurrentQueue`: parallel nodes log from their own threads, and a `List` lost entries (the
usage test failed one run in ~10).

## The flow

1. **Plan.** The default tool answers read-only with schema-enforced JSON (`FlowPlanParser.Schema`):
   nodes with a kind, plugin, model, plan, `depends_on`, `loop_to`, rounds, images and a reason. The
   prompt lists only connected tools with their real model lists and descriptions. `FlowValidator` then
   repairs it (unknown or disconnected tool → the default tool, unlisted model → default, dependencies
   only on earlier nodes so there are no cycles, loops only to an implement node the check waits for) and
   every repair is shown as a note. If planning fails, "Základní flow" needs no AI.
   **The refined task and the refinement chat** (`FlowPlanner.RefineAsync`, `App/ViewModels/MainViewModel.Brief.cs`;
   owner, 2026-11-26: "po tom co je flow vygenerovaná bych chtěl vidět originální prompt, vygenerovaný prompt a pak drive
   mode na upřesnění"; of the options offered, "upřesněné zadání" and "chat s plánovačem"). The plan's JSON also carries
   `brief` (the task restated in Czech markdown: Cíl, Rozsah, Kde, Hotovo když, Předpoklady with questions; never
   changing what the user asked) and `changes` (empty on a proposal). Továrna shows the brief under the user's own task,
   then a chat: each message asks the default tool cold, like the consultation (a read-only session can be resumed only by
   some CLIs), with the task, the current brief and graph in the planner's own JSON (`FlowPlanParser.ToJson`, so the
   user's manual edits are seen and kept), every earlier message with what it changed, and the new message last; it
   answers with the whole plan and 1–5 lines of what it changed, which go under the message. The graph is replaced through
   the validator and "Zpět" undoes it. Runs get `FlowPlanner.WithBrief`: the user's words first under "Zadání
   uživatele", the brief after them, marked as the planner's. A new proposal starts a new chat; editing the task after
   the brief shows a warning (`BriefStale`); "Zahodit" drops both. Brief, the task text it was made from and the chat
   are saved with the task (`FactoryTask.Brief`, `BriefTaskText`, `Refinements`); run records and flow files do not
   keep them. Live 2026-11-26 on a scratch repository: Claude Code proposed with a brief in 31 s and refined "přidej
   testy, review dej Codexu" in 29 s; Codex accepted the extended strict schema (27 s).
2. **Run.** Every node whose dependencies are done starts, so independent nodes run at the same time.
   - *implement*: the tool runs headless with the prompt on **stdin** (`claude -p --output-format
     stream-json`, `agy --input-format stream-json …`, `codex exec --json -`) and gets the task, the
     whole graph with its own node marked, and its plan. Its session is kept.
   - *images*: generates its listed images, and serves the images implementers ask for in
     `.agent-factory/image-requests-<node>.json` (one file per node, so parallel nodes never take each
     other's requests); the results go back to the asking session.
   - *review*: a read-only tool checks the whole diff so far with the node's focus. **There are no automatic fix
     rounds** (owner, 2026-11-21: "zrušíme kola… dáme uživateli možnost vrátit manuálně, pokud krok neuspěje
     automaticky"; the same day, a Codex review still wanted changes after 2 automatic rounds, and 0.0.24 had first
     made only the end of the rounds ask). On "changes requested" the review node waits at once like an approval
     (`IFlowGate.WaitAsync` with a question), its handoff with the findings is on screen, and "Přijmout a pokračovat"
     marks it done so the flow goes on, while "Vrátit k opravě" sends the findings plus the user's note to the `LoopTo`
     implementer (warm, its own session) and the review runs again (and asks again if it still wants changes). The
     decision goes into the review's handoff. Without a gate (headless use) it ends NotApproved, nothing fixed.
     `FlowStep.MaxRounds`, the planner's `max_rounds` and the inspector's "Max kol" are gone; an approval with a loop
     target also loops until the user approves or declines.
   - *analysis* (since 0.0.9): a read-only tool (the plugin's `IJsonAgent`, the same one that plans) studies
     the existing repository by the node's plan and answers `{summary, report}` (`Prompts.AnalysisSchema`); the
     report becomes the node's handoff. It needs no implement node before it, so audits, research and
     "evaluate these reports" flows run without touching code; a flow whose only output is analyses ends
     `Completed` with an empty diff. Added because review only judges this run's diff: the owner's security
     check planned with Codex had its three checks dropped as reviews without an implementation, while Claude
     worked around it with implement nodes told not to write (2026-11-20). Live: the Claude planner then built
     3 parallel analyses → an evaluating analysis → a plain approval → fixes, without validator notes, and a
     real analysis found both problems planted in a scratch repo.
   - *approval*: the flow waits in the UI (`IFlowGate`); "Vrátit k opravě" sends the user's text to the
     `LoopTo` node, then asks again. With no implement node before it, it is a plain gate (`LoopTo` null):
     approve = go on, decline ("Neschválit (nepokračovat)") = the node is done and nothing after it starts. The
     approval panel shows the handoffs of the nodes it waits for, so the user decides on the reports. What the user
     writes in the panel goes into the node's handoff on **approve too** (as "Poznámka uživatele ke schválení"), so a
     gate can collect answers for the nodes after it (0.0.17). Until then "Schválit" dropped the text: a flow whose first
     node asked the owner six questions handed on a bare "schváleno" (example-game, 2026-11-20). Parallel approval nodes are asked one after another (one shared gate
     on screen; the second used to replace the first, which then waited forever).
   - *Porada s modely* (`Flow/Consultation.cs`, `App/ViewModels/MainViewModel.Consult.cs`; owner, 2026-11-22: "možnost
     probrat se všemi modely současný problém před schválením"). While an approval or a review waits, the panel under
     the decision asks every connected tool that can plan (its `IJsonAgent`, read-only, the default tool with the
     chosen default model, the others with their own default) the user's question at once. Each member starts cold with
     the node's own briefing (`FlowContext.Briefing`), the gate's handoff so far, the diff (whole up to 30,000
     characters, otherwise listed by file) and **every earlier round with everyone's answers**, its own marked "(you)",
     so a follow-up is a discussion. Answers show one by one as each tool finishes; a failing tool (a usage limit) is an
     error in its column, not a failed round. On the decision (buttons or phone) the rounds go into
     `GateDecision.Consultation`: the gate's handoff gets a "## Porada s modely" section, a send-back also gives it to the
     fixer (`Prompts.Consulted`, marked as information; the user's note decides). Answers are quoted line by line, so a
     quoted "Kolo 2: **schváleno**" never reads as the decision (`FlowContext.WasApproved`). A new gate, a decision or a
     canceled run clears it. Live 2026-11-22 with Claude, Antigravity and Codex on a scratch repo with a planted bug
     (`discount(100, 20)` = −1900): all three found it and sent it back (30 s), and to "Shodnete se?" each answered about
     the others' answers (17 s). **Who, which model, which effort** (owner, 2026-11-24: "dej uživateli možnost agenta,
     modelu a effort"): above the question a row per connected planner (`ConsultChoice`): a checkbox, its model list
     (`Capability.Plan`) and its reasoning effort (`Plugins/Effort.cs`), remembered in settings (`ConsultChoices`, saved
     when the window closes; a tool without a saved choice is asked, the default tool with the default model). The
     member's name carries the choice ("Codex (ChatGPT) · gpt-6.2-sol · high"), so the answers, the prompt and the handoff
     say what answered. Effort goes through `JsonRequest.Effort` to every read-only answer: Claude Code and agy
     `--effort`, Codex `-c model_reasoning_effort=…`, Grok `--reasoning-effort` (flags from each CLI's `--help`;
     low…max offered, Grok only low…high because its help lists no values; Codex's `ultra` exists only for some models
     and is not offered). Live 2026-11-24: all four answered with effort `low` (9 s). Not done: the consultation from the
     phone, the same tool twice with different models, effort for implement and review nodes.
   - *Step by step, "mlha války"* (`Flow/Stepwise.cs`, `FlowPlanner.CheckAsync`, `FlowRunOptions.AfterLayer`,
     `App/ViewModels/MainViewModel.Stepwise.cs`; owner, 2026-12-10: "návrh flow → ideální flow path → no retry → fog of war
     → recreate next steps → když vše jde jak má → ideal flow execution → pokud ne, interaktivní tvorba dalších kroků →
     repeat"; of the options offered: a second mode beside the whole-graph run, the planner judges, the whole path visible
     as a sketch). A task switch "Postupně (mlha války)" (`FactoryTask.Stepwise`) changes proposal, refinement and run.
     Every node has `expected` (what must hold when it went as planned; in the schema for every plan) and `sketch`. In
     this mode the planner designs the ideal path, plans only the first layer in detail and sketches the rest (drawn
     faded with a dashed edge), with no `loop_to`. The runner starts the next layer only when every running node has
     ended and `AfterLayer` has answered; **nothing is retried**: a review that wants changes and a gate the user declines
     end their node as done and land in `StepwiseLayer.Problems`. The app's check asks the default tool cold, read-only,
     with the task, the plan JSON, the layer's handoffs quoted (or as summary cards), each node's `expected`, the factory's
     problems and the changed files (`CheckSchema` = plan schema + `verdict` + `deviation`). On track (and no problem): the
     returned plan, in which the nodes that can start now are planned from what really happened, runs on by itself. A
     deviation (or a failed check, or any problem): the run waits, the panel "Odchylka od plánu" shows what differs and the
     planner's proposal is already in the graph, the refinement chat works on the nodes that have not run (the planner is
     told which have; `StepwiseFlow.Merge` puts them back as they ran whatever comes back), then "Pokračovat podle grafu"
     (the graph as it then is, through the validator) or "Ukončit běh" (the run ends Completed, nothing more starts). A
     re-planned graph keeps the finished nodes' view models (state, spending, session); `flow.md` is rewritten
     (`FlowContext.WriteFlowAsync`) and the run record follows the new plan. Live 2026-12-10 with Claude Code on a scratch
     repository: proposal with expectations 26 s; two checks (25 s, 21 s) each caught a real deviation (the implementer was
     not allowed to run `node`) and added steps, ending with an approval. A technical failure (exception, limit) still stops
     the run as before ("Pokračovat od chyby"). Not done: deciding a deviation from the phone.
3. A failed node stops new nodes from starting; running ones finish, while waiting approval gates are canceled
   immediately so the user is not asked to approve a failed run. Canceling waits until every running node has ended
   before the run reports "stopped"; `ProcessRunner` bounds post-exit stdout/stderr pipe draining (5 s) so a
   detached grandchild holding a pipe cannot hang a node or shutdown. Closing the window cancels everything and
   kills running agents (`MainViewModel.Shutdown`) without killing an in-progress CLI self-update. Nodes whose
   dependencies can never finish fail the run. Nothing is ever committed; the human commits.

### Context between nodes: cold start, markdown handoffs, warm fixes and subagents

Owner, 2026-11-20: "ja bych preferoval MD files a zacit z cold … ale pravidla aby subagenti vzdy jeli z
warm". `Flow/FlowContext.cs` is the whole contract:

- `.agent-factory/context/` (inside the git-excluded work dir) is emptied at the start of every run, so no
  handoff leaks from an earlier run. The runner writes `flow.md` there: task, plan summary, every node with
  its plan and dependencies, and the rules below.
- **Every node starts cold** (a fresh session), **never empty**: its prompt carries `flow.md`'s path and the
  handoff of every **ancestor** (`FlowContext.Sources`, transitive, in plan order), each either **quoted whole** or
  as a **summary card** (path, length, the `**Shrnutí:**` line or first paragraph, headings with line numbers),
  **never as a cut excerpt** (since 0.0.15, see "Token budget" below). Reviewers get the same briefing
  (`ReviewRequest.Context`). Analysis prompts also list the graph, so a node does not need `flow.md` to start.
- **Every node leaves a handoff** `<id>.md` (Czech markdown: what, which files, decisions and why, what is left
  for others, how to verify; implementers put a `**Shrnutí:**` line under the title for the summary cards, the
  runner writes one into analysis handoffs). Implementers write their own; the runner writes it for review (verdict and
  issues), approval (the user's decision and notes) and images nodes. An implementer that ends without one
  gets a fallback built from its final answer, with a warning in the log, so a reader never starts blind.
- **Warm:** fixes from a review or approval continue the node's own session and must update its handoff.
  **Subagents an agent starts inside a node always start warm**: the implement prompt tells it to pass
  `flow.md`, the handoffs, its plan and its findings, never a bare one-line task. This is a prompt rule; the
  factory cannot see inside a tool's own subagents.
- The UI shows it: a 📄 page on every dependency edge, and the inspector's **Kontext** section (what the node
  starts with, who reads its handoff, the handoff itself after a run, "Složka kontextu").

### Token budget of a cold start (0.0.15)

Owner, 2026-11-20: runs burn a lot of tokens; do nodes read the whole project at cold start? Measured on run
`20261120-143850-738e47` (7 analysis nodes over `example-game`, harness over the run's own `context/`):

- **Handoffs were paid twice.** Every ancestor's handoff was cut to 8000 characters in the prompt, the prompt said
  "read the full file when a section is cut", and every agent did: s7 got six excerpts (prompt 53,147 characters) and
  then read all six files (128,901) and `flow.md` (15,235); s4–s6 did the same with s1–s3. An excerpt is the worst
  of both. Now (`FlowContext.Briefing`): direct dependencies are quoted whole up to `FullLimit` (16,000) within
  `QuoteBudget` (40,000 per prompt), with "do not read its file again"; farther ancestors only when under
  `SmallLimit` (3,000), their work normally reaches the node through its direct dependencies; everything else is a
  summary card the agent reads selectively by line range. Nothing is withheld, so the contract above holds. Same
  run after: s7 prompt 41,257 (s4 and s6 whole, four cards), s4–s6 about 8,400 instead of 27,000, and nothing in
  them needs a second read. s7 still has to read four reports (≈100,000), because its plan is to judge all six.
- **Reading scope is in the prompts now**: `Prompts.ReadScope` in implement and analysis prompts (read what the plan
  names, search long documents, no second read of instruction files already loaded); the planner must name in each
  plan the files, folders or sections a node reads, and gives `depends_on` only for work a node uses. The three
  proposal nodes of that run made 99 tool calls between them, each sent by its plan to the same eight documents.
- **Analysis reports are kept short on purpose** (prompt: as short as completeness allows, `##` headings, no
  restating), because the next node gets a report whole only while it is under `FullLimit`.
- **Instruction files the CLIs load by themselves, measured 2026-11-20** (probe: "list the instruction files in
  your context", no tools): Claude Code 2.1.329 in `example-game` loads `~/.claude/CLAUDE.md` (9.4 KB), the parent
  `repos/source/CLAUDE.md` (26 KB), the repo's `CLAUDE.md` (35 KB), `CLAUDE.local.md` and the project's auto-memory
  `MEMORY.md`, about 20k tokens before the prompt (a fresh scratch repository outside the trusted folders got only the user file).
  `--setting-sources project` (or `project,local`) **does not** drop any CLAUDE.md (it only decides `CLAUDE.local.md`);
  `--bare` would, but it disables OAuth, so Max billing ends. `--settings '{"claudeMdExcludes":[…]}'` **does** exclude
  files for that session, and `{"autoMemoryEnabled":false}` drops `MEMORY.md`. agy 1.5.13 loads `AGENTS.md` and
  `GEMINI.md` at the repo root, not `CLAUDE.md`; Codex 0.171.0 loads `AGENTS.md` only. So in a CLAUDE.md-only repo,
  agy and Codex nodes see no project conventions unless their plan points them at it (the planner prompt says so).
  Not used yet: which instruction files a factory node may skip is the owner's call (`dokumentace/stav.md`).
- **The one big file is in the owner's other repository**: `example-game/variants/eras/CLAUDE.md` is 199 KB
  (≈55k tokens; about 46 KB shared, then 19–36 KB per era), which Claude Code loads as soon as a node reads a file
  under `variants/eras/`. Not touched from here; suggested to the owner: move each "Era N" section into
  `src/eras/<era>/CLAUDE.md`, so a node working on one era loads the shared part and that era only.

## Sessions: tasks, run history, follow-ups, tool session cleanup

Owner, 2026-11-20: "agent factory by měl umět session management" and, asked what that means, all four of:

- **Tasks** (`Core/Sessions/SessionStores.cs`, `TaskStore`): several named tasks (repository, task text, default
  tool and model, graph), one JSON each in `<data>/tasks/`; `settings.json` keeps only `CurrentTaskId` and app-wide
  switches. A settings file from before this becomes the first task (named after the repository folder). Switching
  saves the old task first. Several tasks can run at once since 2027-01-01 (next section); until then one flow or
  plan ran at a time and switching was blocked meanwhile.
- **Run history** (`RunStore`): every run that reached the graph is kept in `<data>/runs/<id>/`: `run.json` (task,
  plan, each node's final state and **tool session id**, the git baseline, status, cost, follow-ups), `log.txt`,
  `diff.patch` and `context/*.md`, a copy of the handoffs, because the next run empties the repository's context
  folder. `FlowRunner` reports `RunResult.NodeSessions` and `RunResult.Baseline` for this.
- **Follow-up on a node** (`NodeFollowUp`): a message to one implement node of a past run resumes that node's own
  tool session (warm) with the node's model and mode, asks it to update its handoff, and the run's diff is
  re-taken against the run's own baseline. It holds the tools like a run and blocks runs meanwhile. Verified live
  2026-11-20 with Claude: the resumed session remembered its previous step.
- **Continue a failed run** (`Core/Sessions/RunResume.cs`, `Flow/FlowResume.cs`; owner, 2026-11-20, after a node hit the
  Claude Max 5-hour limit: "nevím jak pokračovat tam kde to selhalo"). Historie → "Pokračovat od chyby" (runs that
  ended Failed, Canceled or NotApproved with a finished node) opens the run in Továrna with a banner; "Spustit flow" then
  skips every node that ended `Done`, whose kind, plan text and dependencies are unchanged (another tool or model does
  not matter) and whose ancestors are skipped too. `Skipped` does not count: the runner marks nodes a failure kept from
  starting that way. An approval is skipped only when its saved handoff's last round says `**schváleno**`
  (`FlowContext.WasApproved`; the record alone does not tell approve from decline), and its handoff, with the user's
  note, is written back. Until 0.0.19 every approval was asked again, so a flow that starts with a gate collecting the
  owner's answers could not be continued at all: nothing after the gate counted as skippable (example-game run of
  18:06, 2026-11-20). An analysis also
  needs its saved handoff. The skipped nodes' handoffs are written back from the run record, the diff keeps the first
  run's baseline, fixes from a rerun review go warm into the skipped implementer's recorded session, and an implementer
  that had failed starts cold with `Prompts.Interrupted` (its partial work may be in the repository). The new run is a
  new record with `ResumedFromRunId`. Switching task or repository drops the resume.
- **Continue from the state, rerun a node** (owner, 2026-11-20: "pokračovat v historii přesně od stavu, kdy skončil
  (ne pokračovat od chyby), a možnost rerun failed node"). Historie offers "Pokračovat od stavu" for **any** run with a
  finished node (`RunResume.CanContinue`), finished runs included; Továrna's own offer still only shows a run that
  stopped early (`CanResume`). While a run is set to continue, every node it would take over shows "Spustit znovu" in
  the inspector: `RunResume.Build(…, rerun)` then runs that node and everything that depends on it again (cold; a node
  that had finished is not "interrupted work"). A failed node always runs again anyway.
- **Checkpoints and the offer in Továrna** (0.0.16; owner, 2026-11-20: "potřebuji tu funkcionalitu, kdy se načte co bylo
  udělané a může se pokračovat od chyby / přerušení"). Two gaps in the above: the record was written only when the run
  ended, so closing the app, a crash or an update mid-run left nothing to continue; and the button sat in Historie,
  where the owner did not find it. Now the record exists from the first moment under the run's id
  (`RunStore.Checkpoint`, status `RunStatus.Interrupted`): `FlowRunOptions.Progress` hands the app the baseline and the
  sessions known so far at the start and after every node (run.json, log and a copy of the handoffs are saved then), a
  mere state change rewrites run.json only, and `Shutdown` saves once more before canceling. The final record replaces
  it under the same id. A node the checkpoint shows as `Running` is one the app did not see finish: it runs again, an
  implementer with `Prompts.Interrupted`. `Interrupted` is the last enum value on purpose: records store the number.
  Továrna reads the task's **newest** run when a task loads and after a run ends (`RunResume.Offer`: stopped early, same
  repository, and continuing would really skip something) and shows an amber banner above "Spustit flow" with what is
  done and "Pokračovat od chyby"; an older failed run is not offered behind a newer run that did work, but a newer
  run in which no node except approvals finished (the user declined the first gate) does not hide it.
  While a flow runs, its own checkpoint shows in Historie as "přerušeno"; nothing can be resumed until the app is idle.
  Two app windows at once would both read it that way (not handled).
- **Follow-up flow from a run's results** (`Flow/FollowUpFlow.cs`; owner, 2026-11-20: "po schválení vygenerovat
  follow-up flow podle výsledků"; the "Moderni Era" task plans one stage per flow and ends each with the owner's
  playtest). "Navazující flow" (Továrna, for the task's newest run that ended; Historie, for any run) creates a new
  task in the same repository and lets the default tool plan it right away. Its task text: the user's approvals and
  the run's final reports quoted whole (they carry the decisions and notes), the other handoffs as summary cards, then
  the original task. The handoffs are copied to `.agent-factory/previous/<run id>/` in the repository, because every
  run empties `context/`; the new nodes read them from there (flow.md carries the task text). The old task and its
  history are untouched. The new task is the next version of the name, "Moderni Era v2", "v3" (`FollowUpFlow.NextTaskName`;
  owner, 2026-11-21: "navazující – navazující – navazující… místo toho v1 v2 v3"); an old name counts each
  " – navazující" as one version, so "X – navazující – navazující" goes on as "X v4".
- **Obrázky shows every image a run produced** (`Core/Images/RunImages.cs`; owner, 2026-11-20: ChatGPT "generoval
  obrázky a v tabu Obrázky nic není"). It used to list only an images node's output, and only at the end. Found then:
  that evening's factory runs had no Codex image at all (the 29 Codex images of 13:27–13:51 came from a Codex session the
  factory did not start), but Antigravity's playtest node had saved 32 screenshots into its own session folder. Now the
  tab collects, after every node and when a past run opens: images nodes, image files in the run's diff, the
  run's Codex threads' `generated_images/<thread>/` and Antigravity conversations' `brain/<id>/` (top level and
  `scratch/` only: the rest of that folder is the browser's Chrome profile, 746 icons). Only implement nodes record a
  session id, so an image a Codex review drew itself is not found. A click opens the image in the OS viewer.
  **An images node's images are announced one by one and kept in the run record** (owner, 2026-11-21: "Pořád nevidím
  obrázky"; a Codex images node saved five drafts into `Antigravity/era7_graphics_drafts/` of example-game and the
  tab stayed empty). That repository ignores `Antigravity/**/*.png`, so the images were in no diff, and an images
  node's results reached the app only in `RunResult` at the very end, without a node. Now `TryGenerateAsync` stamps
  `StepId`, `FlowRunOptions.ImageGenerated` fires the moment each image is saved (Obrázky and the node's session show it
  at once), and `RunProgress.Images` / `RunRecord.Images` keep them, so a checkpoint, a cut-short run and an opened past
  run show them too. Runs from before 0.0.27 have no `Images` in their record.
  **The diff is taken after every node** (`MainViewModel.TakeRunDiff`; owner, 2026-11-24: "u posledního běhu vidím obrázky
  jen od jednoho agenta"). Images the nodes save into the repository are found only through the diff, which until then
  existed only at a gate and at the end: in the "Redesign menu" run three implementers saved previews into
  `navrhy-menu/kolo2/<agent>/` and a comparison 18 screenshots, while the run waited at its approval Obrázky showed only
  agy's copies from its own session folder. Now after every node the repository is diffed against the baseline in the
  background, saved into the checkpoint's `diff.patch`, shown in Diff (unless an approval shows its own) and handed to
  Obrázky. An interrupted run saved without a diff takes it from its baseline on first opening and keeps it
  (`Sessions/RunDiffs`); it then includes what changed in the repository since. An image in a git-ignored folder is in no
  diff and stays unseen (that repository has `navrhy-menu/` in `.git/info/exclude` since).
- **Diff by file with a markdown preview** (`Core/Git/DiffFiles.cs`, `App/Controls/DiffView.cs`; owner: "Diff by měl mít
  MD viewer taky"), in Továrna and Historie: changed files with +/− on the left; a markdown file opens rendered (the
  file as it is in the repository now, or a new file's content rebuilt from the diff), "Změny" shows its coloured diff;
  other files show the coloured diff. **The Review tab is gone** (owner: "nerozumím, na co máme review panel… může
  pryč"): a review's verdict and findings are in its handoff and in Průběh.
- **Spending per node session** (`Core/Usage.cs`; owner, 2026-11-20: "každý session by měl mít kolik utratil tokenů,
  procent nebo peněz"). Each adapter sends what its tool reported as an `AgentEvent` with `Usage` and empty text
  (`AgentEvent.Spent`); the runner sums it per node (`RunResult.NodeUsage`, also in checkpoints), logs one "Spotřeba
  uzlu" line, and the record keeps it on `NodeSessionRecord.Usage` (follow-ups add to it). The inspector, the graph
  card, Průběh, Historie's node list and run summary show it. **What each tool reports, measured 2026-11-20 with a
  one-word prompt through the real adapters:** Claude Code: tokens by cache, `total_cost_usd` (list-price equivalent;
  Max pays none of it) and, from `rate_limit_event`, the account's 5-hour and weekly window utilisation; Codex
  (`turn.completed.usage`) and Antigravity (`result.usage`): tokens only. **Nothing is estimated**: no prices for
  Codex/agy and no plan percentage outside Claude, because neither tool reports one. The 5-hour "+X %" of a node is
  the window's move while it ran, so it includes nodes running at the same time. A cold node costs a lot before it
  starts: the one-word probe read 59 k tokens on Claude (instruction files, plugins), 22 k on Codex, 15 k on agy.
  Fix rounds a review or approval sends to an implementer count to that implementer, whose session spent them (until
  2026-11-22 they were counted nowhere, while this line claimed the review node; agy code review H-1).
- **The window around each node, and the spending estimate** (`Flow/SpendEstimate.cs`, `App/ViewModels/MainViewModel.Spend.cs`;
  owner, 2026-11-25: "Šlo by udělat cost estimation? Nebo 5 hour limit estimation pro každý uzel?"). *Measuring first:* the
  runner takes the limit monitor's window when a node starts and when it ends (asking agy's `/usage` first, throttled to
  once a minute) and puts them on the node's usage (`TokenUsage.WithWindow`, a "before" from another window is dropped).
  Until then a Codex node always showed +0 % (its session file is read only after the turn, so first = last) and an agy
  node had no window at all; Claude's first `rate_limit_event` also came after its first call. `TokenUsage.FiveHourDelta`
  is the move, null across a reset. *Then estimating, from history only, never from the prompt* (most tokens go to what
  the agent decides to read): every **finished** node of past runs with reported spending is a sample; a node is estimated
  from the samples of the same tool, kind and model, or tool and kind, when there are at least 3, otherwise from all of
  the tool's nodes (agy only within its model group's quota). Median and the 20th–80th percentile (min–max under 5) of
  the window move, tokens and the price equivalent. The graph card shows "≈6 % okna" (or tokens) until the node has real
  spending, the inspector the whole line with its basis ("podle 19 uzlů (Claude Code · implementace · claude-opus-5-5)"),
  and above "Spustit flow" a forecast per plan window: now, +median (range), the end, and the first node at which the
  window reaches the limit pause's threshold (100 % when the pause is off), amber then. Rough on purpose and says so:
  parallel nodes and the owner's own use of the account move a window together, and the ranges are only added up.
  Measured on the owner's history 2026-11-25: 51 of 191 nodes had spending, 32 a window move (all Claude); a Claude Opus
  implement node ~6 % (5–12 %), ~13 M tokens, ~$7.89 equivalent. Codex and agy get window estimates only once runs with
  the measurement exist. No prices are invented for Codex or agy.
- **Waiting for a plan window to reset** (`Flow/LimitPause.cs`, `Codex/CodexRateLimits.cs`,
  `App/ViewModels/LimitsViewModel.cs`; owner, 2026-11-22: "threshold na agenty, aby 10 % před vypršením limitu
  zastavili a čekali na reset"). Pluginy → **Limity předplatných**: a switch (on by default) and a threshold (90 %,
  50–99). Before a node starts, and before every further turn of a tool (a fix in a session, another review round, an
  analysis, an images node), the runner asks `LimitPause`; while the node's tool has its 5-hour or weekly window at or
  over the threshold, the node shows **"čeká na reset limitu"** (`StepState.WaitingForLimit`, last in the enum), looks
  again every minute and goes on 30 s after the reset by itself; switching the pause off releases it within a minute,
  canceling the run ends the wait. A turn already running is not interrupted (hence the margin). **What the tools report,
  measured 2026-11-22:** Claude Code's `rate_limit_event` has `utilization` and `resetsAt` per window (now parsed: that
  evening the 5-hour window stood at 89 %); **Codex streams nothing about it**, but its session file
  `~/.codex/sessions/yyyy/MM/dd/rollout-…-<thread>.jsonl` gets `rate_limits` (`primary` 300 min, `secondary` 10080 min,
  `used_percent`, `resets_at`) after each turn, read by thread id after every Codex run, and the newest file seeds the
  monitor at startup; **Antigravity streams none either, but answers its `/usage` slash command headless**:
  `agy -p /usage` (slash commands on; with `--disable-slash-commands` the text goes to the model and costs a turn) prints
  one tab-separated line per window, "Gemini Models / Claude and GPT models / Gemini 4 Argon", window name, percent
  **remaining**, reset time (ISO), without a model call, in ~2.4 s (measured 2026-11-22, after the owner showed the
  Antigravity app's Models & Usage page). The three groups are separate quotas, so an agy node is held by the group its
  model draws from (`AgyUsage.LimitKey`: default and Gemini models → Gemini, `claude`/`gpt` → Claude and GPT, `argon`
  → Argon, weekly only). The runner asks before every check through `LimitPause.Refresh`, the app at most once a minute,
  and when Pluginy opens. Git Bash rewrites `/usage` into a path (`MSYS_NO_PATHCONV=1` when testing by hand); the app
  passes arguments directly. The monitor (`PlanLimitMonitor`) lives as long
  as the app, keyed by plugin, so a run starts with what earlier runs learned; Claude's state is unknown until its first
  call in the app's life. The card shows each tool's windows and "nad prahem, uzly čekají". Codex usage now also shows
  its windows in a node's spending line.
- **The factory's browser and Průběh by session** (`Core/Browser/`, `App/ViewModels/RunSessionsViewModel.cs`; owner,
  2026-11-21: a playtest node played the game's music in a headless Chrome it had started itself, "nevidím ten
  prohlížeč a nemůžu tu hudbu vypnout… šlo by tam dát přístup ke konzoli a inbuilt prohlížeči? A v tabu Průběh sekce
  sessions, po kliku inbuilt browser, obrázky a log"). An implement node with `UsesBrowser` (the planner's `browser`
  field; null = matched in the plan text, so older plans work; a checkbox in the inspector) gets a browser the factory
  starts (`ChromeBrowsers`: Chrome or Edge, `--headless=new`, muted tabs (see the sound bullet below), DevTools on 127.0.0.1 with a port the browser
  picks, private profile; one per node, all ended with the run), its address in the prompt (`Prompts.Browser`: connect
  to it, never start your own) and `FlowRunOptions.BrowserStarted` tells the app. Průběh lists the run and every node
  as sessions; a node shows its own log, its images and, with a browser, a live picture (`CdpWatcher`:
  `Page.startScreencast` on the newest page with content, a second CDP client next to the agent's) and the page's
  console. Look (owner, 2026-11-21: "hezky a moderně s jasnými hranami"): panels with a 1 px edge and 10 px corners
  (`Border.panel`, `Border.panelHeader`), session rows as cards with the node's colour strip, a state dot and an accent
  edge when selected, segmented tabs (`TabControl.segmented`), the page in a frame with an address bar, a "ŽIVĚ" badge
  and the sound button, the console on its own surface with warnings and errors coloured. The surface colours are theme
  dictionaries in `App.axaml` (light and dark). An opened past run shows how its nodes ended. The rule is a prompt rule: an agent that still starts its own browser is not seen and not muted. Measured
  2026-11-21: Chrome 14 frames in a few seconds of a moving page, the whole console, `StopAll` ended only its own
  processes.
- **Sound and video from the node's browser** (`Core/Browser/BrowserSound.cs`, `Core/Browser/sound/`; owner, 2026-11-22:
  "Potřeboval bych, abys uměl pouštět hudbu a přehrát video", meaning the node's browser in Průběh). The browser no
  longer runs with `--mute-audio`; every tab is muted by **Chrome's own tab muting** instead, and Průběh → Prohlížeč has
  "Zapnout zvuk" / "Ztlumit" per node (sound on this PC's speakers; every node starts muted). Chrome has no DevTools
  command that mutes a page, so a 25-line MV3 extension (embedded, written to the private temp folder) is loaded into
  the browser's private profile with `Extensions.loadUnpacked` (needs `--enable-unsafe-extension-debugging`; works over
  the port, no `--remote-debugging-pipe` needed, Chrome 158 measured) and the app calls its service worker
  (`agentFactorySetMuted`); the wish lives in `chrome.storage.session`, new tabs are muted on creation. The browser's
  URL goes to the agent only after every tab is confirmed muted, and a browser where the extension does not load is
  started again with `--mute-audio` (the button then shows "bez zvuku"), so no failure ends in sound nobody can stop.
  `--autoplay-policy=no-user-gesture-required` lets a game's music and a video start as they would for a player.
  **Trap paid for (2026-11-22): do not mute the browser's Windows audio session** (`ISimpleAudioVolume`). It is the
  obvious way and it works, but Windows remembers the mute for the app identity (`…\chrome.exe` with a null session
  GUID), so the owner's own Chrome started muted afterwards; it was unmuted again the same minute. Measured with a
  page playing an oscillator: muted tab `audible=true muted=true`, the switch both ways, a new tab muted. The live view
  now asks for every frame (`everyNthFrame` 1; a moving page sent ~100 frames a second) and the app decodes only the
  newest frame every 33 ms. Not done: clicking into the page from the app (a video that needs a click to start stays
  the agent's job), sound in the remote-control page.
- **Step into a node's CLI session** (`Core/Sessions/InteractiveSessions.cs`; owner, 2026-11-22: "Uživatel by měl mít
  možnost vstoupit do CLI session"). "Vstoupit do session" (inspector in Továrna for an implement node whose session is
  known, live or from an opened run; Historie per node) starts the tool's own interactive UI resumed on that session,
  in the repository folder: `claude --resume <id>`, `codex resume <id>`, `agy --conversation <id>` (flags measured with
  each CLI's `--help` 2026-11-22), with the node's model, no permission mode (the user approves interactively) and the
  same cleaned environment as the node's runs (`IPlugin.InteractiveSession`). It opens **in a terminal window of its
  own**, unlike installs and sign-ins (which run inside the app): a TUI needs a real terminal, and embedding one in
  Avalonia (ConPTY plus a VT renderer) was not worth it for v1. Windows only; the console a GUI program's child gets is
  hosted by the user's default terminal. Not while the node runs. While the window is open (`OpenSessions` tracks the
  process), the factory does not drive that session: "Vrátit k opravě" to that implementer and a Historie follow-up
  are refused with a note to `/exit` first; the factory's next fix into the session then sees what the user said there.
  Ids must start with a letter or digit (`ToolSessions.IsSafeId`; an id like `--dangerously-skip-permissions` used to
  pass). **Not run live yet**, in particular whether `codex resume <id>` opens a session `codex exec` created.
- **Managing flows** (owner, 2026-11-22: "chybí mi tam management flows… mazání, edit atd.", then all four of the parts
  offered). **Úlohy** (header, after Továrna; `MainViewModel.Tasks.cs`): every task with its repository, its flow ("8 uzlů:
  5× implementace, …"), its last run and when it changed, a search over name, repository and task text, and per task
  Otevřít, Přejmenovat (inline), Duplikovat, Exportovat, Smazat (with its run records, after a yes/no dialog), plus
  Importovat flow and Nová úloha. Továrna's task switcher has the same under "⋯". **A flow file** (`Sessions/FlowFiles.cs`,
  `*.flow.json`, format `agent-factory-flow` v1) holds the task text, default tool and model and the graph, **without the
  repository** (a template): import makes a new task in the current repository, refuses another format, a newer version,
  more than 200 nodes, unsafe node ids or more than 2 MB; tools and models are checked by `FlowValidator` before a run as
  for any plan. A copy is "X – kopie" (then "… 2"), its runs stay with the original. **Graph edits** (`Flow/GraphEdits.cs`):
  "Kopie" duplicates the selected node right after it, dragging from one node onto another makes the second wait for the
  first (a second drag removes the arrow; an arrow that would close a cycle is refused with a note) and reorders nodes only
  as far as the arrow needs, "Vyčistit" empties the graph after a dialog, and "Zpět" undoes structural changes (add,
  delete, copy, arrow, clear, a proposed or basic flow; up to 50, per task; text edits in the inspector are not undone).
  Verified 2026-11-22 headless: copy, refused cycle, removed arrow, three undos back to the start, copy and rename written
  to disk, search; 8 tests over files and graph edits.
- **Tool session cleanup** (`ToolSessions`): only sessions the factory started (from run records) are listed, with
  their size on disk, and deleted after a yes/no dialog: Claude `~/.claude/projects/*/<id>.jsonl` (+ `<id>/`),
  Codex through its own `codex delete <id>` (files as fallback), agy
  `~/.gemini/antigravity-cli/conversations/<id>.db*` + `brain/<id>/`. Ids are checked to be UUID-like before any
  path is built. A deleted session is marked in the run, so the node no longer offers a follow-up.
- `<data>` is `%APPDATA%\AgentFactory`, or `AGENTFACTORY_DATA_DIR` when set (`AppSettings.Folder`).

## Several tasks at once, a worktree per run (2027-01-01)

Owner: "Fakt bych potreboval aby to umelo worktree a vice sessions zaroven"; of the options offered: several tasks
running at once (not a worktree per parallel node), the run on its own branch with a "Převzít" button, and a task
switch that is off by default.

- **`App/ViewModels/FactoryShell.cs` owns what is one per app**: process runner, git, plugins and their model cache,
  task and run stores, open terminal sessions, consultation choices, the task list, Limity, Aktualizace, remote
  control, saving settings, shutdown. A `MainViewModel` is now a **workspace**: one task with its graph, run, log,
  gate and history page. There is one per task that is on screen or busy; `shell.Current` is the one the window shows.
- **Switching** (`FactoryShell.SwitchInPlace`): an idle workspace loads the picked task in place, as before. A busy one
  (running, planning, or holding a finished run the user has not looked at) keeps its task and goes on; the picked task
  opens in its own workspace (an existing one if that task is busy). An idle workspace the user leaves is saved and
  dropped. `MainWindow.ShowWorkspace` re-binds the window and moves what code-behind wired (log scrolling, the
  inspector maximised for a gate). Tab, inspector width and float place travel with the user (`TakeLayoutFrom`).
- **What a task is doing** shows as a pill in the switcher and on Úlohy (`TaskItem.Activity`: "běží", "čeká na tebe",
  "doběhlo"); a gate or the end of a background run also writes into the shown workspace's status line
  (`FactoryShell.Notify`). The phone (`IRemoteHost` on the shell) sees the workspace that waits for a decision, else
  the shown one.
- **A worktree per run** (`Core/Git/GitWorktrees.cs`, task switch "Běžet ve worktree", `FactoryTask.UseWorktree`):
  `git worktree add -b agent-factory/<task slug>-<run id> <repo>/.agent-factory/worktrees/<run id> <HEAD commit>`. It is
  inside the repository on purpose: `.agent-factory/` is already git-excluded, and the tools still find the parent
  folders' instruction files. The runner gets the worktree as its repository, so baseline, context folder, handoffs and
  tool sessions all live there; the record keeps `RunRecord.Worktree` (`WorkPath` = where the run's files are) and
  Historie, follow-ups, "Vstoupit do session" and the diff use it. **The worktree starts from the last commit:
  uncommitted changes of the main folder and git-ignored files (`node_modules`, `.env`, build output) are not in it**;
  the tooltip says so. `.agent-factory/previous` (a follow-up task's handoffs) is copied in.
- **Two runs never share a folder** (`FactoryShell.RunningIn`): a run without a worktree claims the repository folder,
  and a second such run there is refused with advice to switch the worktree on. Parallel nodes **inside** one run still
  share that run's folder, as before.
- **After the run** the panel above "Spustit flow" (the task's newest run whose worktree exists) offers **Převzít změny**
  (`AdoptAsync`: the diff base commit → worktree files, taken through a throwaway index so neither index moves, applied
  to the main folder as uncommitted changes; plain `git apply` first, `--3way` when the folder moved on, which leaves
  conflict markers and says so; if neither applies nothing is changed), **Otevřít složku** and **Smazat worktree**
  (`worktree remove --force`, `branch -D`, after a dialog; the tool sessions of that run cannot be resumed then).
  Nothing is committed, as everywhere. A continued run ("Pokračovat od stavu") goes on in its worktree; when that is
  gone the flow runs whole again and says so. Paths and branch names from a run record are re-checked before any git
  call (`GitWorktrees.Validate`).
- Trap paid for: `git add -A -- . ':(exclude).agent-factory'` fails on an ignored path ("paths are ignored"); add
  everything, then `git rm -r --cached --ignore-unmatch .agent-factory`.
- Verified 2027-01-01: 7 tests against real git (edits, new, deleted, binary, CRLF files and an agent's own commit
  adopted; conflict; remove; a foreign record refused); headless, 15 checks of switching with a busy task; **live** on a
  scratch repository, two tasks with Claude Code (haiku) at the same time, each file only in its own worktree, the main
  folder untouched, then Převzít and Smazat. **Not done:** a worktree per parallel node, the worktree panel in Historie
  (open the run in Továrna), choosing the task on the phone, limits on how many tasks run at once (the plan windows are
  shared; the limit pause still holds every node), a list of leftover worktrees of deleted tasks (deleting a task does
  not remove them: `git worktree list`).

## Remote control (phone)

Owner, 2026-11-22: "Pusť se do remote controlu" (the plan: watch a run and decide approvals from the phone; starting a
flow from the phone is a later step). `Core/Remote/`:

- **A Kestrel server inside the app** (`RemoteServer`; Core has a `FrameworkReference` to `Microsoft.AspNetCore.App`, so
  the tests run it for real on loopback with a fake `IRemoteHost`). The page (`Remote/www/`: `index.html`, `app.js`,
  `app.css`, `icon.svg`) is embedded in the assembly; no build step, no framework.
- **It listens on explicit addresses only** (`RemoteNetwork.ListenAddresses`): loopback, the Tailscale address
  (100.64.0.0/10; WireGuard-encrypted end to end, nothing opened to the internet) and, only with "Povolit i domácí síť",
  the private LAN addresses (plain HTTP on the Wi-Fi, the UI says so). Never 0.0.0.0. Plain http on purpose: a
  certificate for a 100.x address cannot be had, and Tailscale already encrypts. Windows asks once to allow the app in
  the firewall when it first listens on a non-loopback address. Install Tailscale on both devices and sign in before use.
- **Auth: a 256-bit token, bearer header on every `/api` call**, compared in constant time; 20 failures a minute from
  one address → 429. The token reaches the phone in the QR code's URL **fragment** (`#t=…`, never sent to a server), the
  page moves it to `localStorage` and drops it from the address bar. It is stored with DPAPI (`SecretStore`,
  `AGENTFACTORY_REMOTE_TOKEN`), never in settings.json; "Odpárovat telefony" makes a new one.
- **Headers**: CSP `default-src 'self'` with no inline script, `no-store`, `nosniff`, `no-referrer`, no frames; the body
  is capped at 64 KB, a note at 20,000 characters, node ids at `[A-Za-z0-9_-]{1,64}`; a decision needs a JSON body
  (no form posts). The page sets every server value with `textContent`: node titles, logs and handoffs are agent text.
- **API**: `GET /api/state` (task, nodes, the waiting approval, last 150 log lines), `GET /api/handoff/{id}` (an
  approval: the reports it decides on, as in the inspector), `POST /api/decision {nodeId, approve, note}`,
  `POST /api/stop`. `MainViewModel.Remote.cs` implements `IRemoteHost` on the UI thread through the same paths as the
  buttons (`Decide`, `RunCancelCommand`), so the terminal-session guard and the gate turns apply; a decision for a node
  that no longer waits is refused (409) instead of deciding whatever waits now.
- **UI**: Pluginy → "Vzdálené ovládání" (`RemoteViewModel`): on/off, port (8787), LAN switch, addresses, the QR code
  (QRCoder 1.6.0, MIT), "Vyzkoušet na tomto PC", "Odpárovat telefony". Settings keep `RemoteEnabled`, `RemoteAllowLan`,
  `RemotePort`.
- Verified 2026-11-22: 15 server tests over real HTTP; the app headless with a waiting approval, the page in a
  375 px browser, a note typed and "Schválit" clicked: the gate got the decision and the note, the status said "rozhodnuto
  z telefonu". Not done: push notifications (the page polls every 3 s while open and vibrates when an approval appears),
  starting a flow, the diff on the phone.

## Plugins

| plugin | nodes | runs on | sign-in check | models from |
|---|---|---|---|---|
| Claude Code | implement, review, plan | Claude Max | `claude auth status` → `loggedIn` | `ClaudeCodePlugin.Models` (hand-kept) |
| Antigravity (Gemini) | implement, review, plan, images | Google AI Pro | `agy models` lists models | `agy models` (images: default only) |
| Codex (ChatGPT), experimental | implement, review, plan, images | ChatGPT plan | `codex login status` exit code | `codex debug models` (images: default only) |
| Grok (xAI), experimental | implement, review, plan | xAI plan or `XAI_API_KEY` | `~/.grok/auth.json` exists, or a key | `grok models` |
| Gemini obrázky | images | Gemini API key (Cloud credits) | authenticated `GET models` | two known image models |
| OpenAI obrázky | images | OpenAI API key (pay-as-you-go) | authenticated `GET /v1/models` | `gpt-image-1` |

Reviewers and planners are read-only by construction: Claude gets only `--tools Read,Grep,Glob`; Codex
runs in the `read-only` sandbox; Antigravity gets session-only deny rules through `--settings` (see traps).
Schema files for `agy --json-schema` / `codex --output-schema` go to `%LOCALAPPDATA%\AgentFactory\tmp\schemas`
(`PrivateTemp`), named by content hash (`JsonSchemaFile`), so planning never writes into the user's repository.

## Grok (2026-11-23)

Owner: "Pust se do implementace groka" (after "zjisti to a zpřesni plán" and "nainstaluj ho"). `Core/Grok/`. Measured on
grok 1.0.92 with the owner signed in:

- **Always the native exe** `~/.grok/bin/grok.exe` (`GrokPlugin.Executable`): the npm shim `grok.cmd` runs Node, so it is
  not bypassed by `ExecutableLocator` and the BatBadBut guard would refuse a JSON schema argument. A shim with no exe beside
  it is an Error state. `grok.exe` has **no Authenticode signature**, so it is installed through npm
  (`@xai-official/grok`), not by app code like Claude and agy.
- **Headless:** the prompt goes in a private temp file (`--prompt-file`; stdin is not read as the prompt),
  `--output-format streaming-messages-json` is Claude Code's stream (init with `session_id`, assistant, result with
  `structured_output`, `usage`, `total_cost_usd`), so `ClaudeStreamParser` reads it; an unsigned-in run prints
  `{"type":"error",…}` (`GrokCli.ErrorMessage`).
- **Modes:** `acceptEdits` refused even a write headless, so it is not offered. Default `auto` runs writes and commands
  (approval-free: warning and confirmation like agy's default), `edits-only` = `dontAsk --allow Write --allow Edit
  --allow SearchReplace` (commands refused), `bypassPermissions`.
- **Read-only roles:** `--tools read_file,grep,list_dir --disallowed-tools search_tool,use_tool --no-subagents
  --disable-web-search --permission-mode dontAsk --json-schema <inline>`; the session's tools were exactly those three and
  a write request did nothing.
- `--resume <id>` keeps the session id and its memory (warm fixes, follow-ups, "Vstoupit do session"); sessions live in
  `~/.grok/sessions/<folder>/`, cleanup runs `grok sessions delete <id>` first. It reads CLAUDE.md and AGENTS.md.
- **No plan limits:** `grok usage` and a headless `/usage` show none, so a Grok node is never held by the limit pause.
  Signed in, `grok models` listed only `grok-4.7`; `grok-4.6` failed. Not done: images (`/imagine`), a whole flow in the app.

## Sign-out and disable (2026-11-23)

Owner: "všechny pluginy by měly umět odhlášení a disable". Two different things on purpose:

- **Odhlásit** (`ConnectAction.Confirm` asks first): Claude `auth logout`, Codex `logout` (clears `~/.codex`, which
  the editor extension shares; the question says so), Grok `logout`. **agy has no logout command**: its token is a
  Windows Credential Manager entry `gemini:antigravity` (generic, user "antigravity"), so sign-out is `cmdkey
  /delete:gemini:antigravity` (Windows only; it may sign out the Antigravity desktop app too, the question says so).
  API keys: `ConnectActionKind.ForgetSecret` removes the key from `SecretStore`; a key in the user's environment stays
  and the card says so. **None of these was run for real** (it would sign the owner out).
- **Vypnout** (switch on the card, `AppSettings.DisabledPlugins`): not probed, no model list, left out of the planner's
  offers (so a node naming it falls back to the default tool through `FlowValidator`), not consulted, not used for
  on-demand images, skipped by the tool update batch (`ToolUpdater.IsEnabled`). The tool stays signed in for the
  owner's own use.

## Decisions and paid-for traps

- **Gemini goes through Antigravity CLI (`agy`), not Gemini CLI.** Gemini CLI with a personal Google
  login now fails with "This client is no longer supported for Gemini Code Assist for individuals"
  (checked 2026-11-19, gemini-cli 0.69.0). `agy` (1.5.12 measured) is its replacement and runs on
  Google AI Pro. Install: `irm https://antigravity.google/cli/install.ps1 | iex`, sign in once
  interactively. It has no auth-status command; `agy models` printing a model list is the probe.
  The installer's directory is searched even when PATH is stale: `%LOCALAPPDATA%\agy\bin` on
  Windows, `~/.local/bin` elsewhere (`AntigravityPlugin.InstallDirectories`).
- **agy permission modes, as measured 2026-11-19 (agy 1.5.12, Google AI Pro), not as documented:**
  - *default* (no `--mode`): edits **and** commands ran without approval, including `dotnet new` and
    `dotnet build`. This is the implementer's default mode (`AntigravityCodeAgent.DefaultMode`).
  - `--mode auto`: unavailable on this account; agy prints `warning: --mode auto is not available…`
    on stderr and silently continues in the default mode.
  - `--mode accept-edits`: edits pass, every `run_command` is auto-denied in headless mode, so no
    build or tests.
  - `--dangerously-skip-permissions`: everything approved; offered as mode `skip-permissions`.
  - `--mode plan`: answers by writing an implementation plan file, so it is useless for review.
- **The Antigravity reviewer is read-only through session-only deny rules.** The default mode let
  `write_file` through (a file appeared on disk), so the reviewer passes
  `--settings {"permissions":{"deny":["write_file(*)","edit_file(*)","command(*)"]}}` (applies to that
  session only, never saved). Verified: writes and commands end as `ERROR` steps, reads still work.
- **A denied agy run still says `SUCCESS`.** Headless denials come back as tool steps with
  `state: "ERROR"` (`tool_info.error.message`), a result with an empty `response` and a
  `denied_actions` array, plus a `jetski: …` line on stderr. `AgyCli` logs all of these as warnings
  (as info for the reviewer, whose denials are intended), and the implementer treats "SUCCESS + empty
  response + denials" as a failure with advice to switch modes.
- **Every agy run passes `--disable-slash-commands`**: a prompt starting with `/` would otherwise be
  taken as a slash command and end a stream-json session with exit code 2.
- **Codex is built from the documentation only.** Installing it was refused by the auto-mode
  classifier and the owner's ChatGPT Go has no Codex CLI, so nothing ran for real. Unknowns are handled
  defensively: whether `codex exec resume <id> -` reads stdin is undocumented, so a resume that never
  starts a thread falls back to a fresh session; undocumented item types (file edits) are summarised
  generically. OpenAI strict schemas need `additionalProperties: false`, hence `ReviewParser.StrictSchema`.
  Update 2026-11-20: the CLI does run on the owner's ChatGPT account (`codex login status`, model list, and image
  generation verified live); implement and review runs are still unverified.
- **The child `claude` must not inherit a parent Claude Code session's environment.** Started from a
  Claude Code terminal or the desktop app, it inherits `CLAUDECODE`, `CLAUDE_CODE_*` and a host
  `ANTHROPIC_BASE_URL`, and then fails with "OAuth session expired". `ClaudeCli.EnvironmentOverrides`
  strips everything starting with `CLAUDE` plus `ANTHROPIC_API_KEY/AUTH_TOKEN/BASE_URL`, keeping only
  `CLAUDE_CONFIG_DIR` and `CLAUDE_CODE_OAUTH_TOKEN` (legitimate Max sign-in). Removing
  `ANTHROPIC_API_KEY` is also what makes runs bill the Max plan, not the API. In-app installs and
  sign-ins use the same cleaned environment.
- **The standalone CLI has its own sign-in.** The Claude desktop app being signed in does not mean
  `claude auth status` is.
- **Connecting runs inside the app, in the OS's own shell, never in a separate window.** The owner
  (2026-11-19): a popping-up console is wrong; .NET should run it natively per OS. `SystemShell` runs a
  command with no window: Windows PowerShell (`-NoProfile -NonInteractive`), bash or sh elsewhere.
  Stdin is closed, so a prompt gets end-of-input instead of hanging. Output streams onto the plugin
  card, the step can be cancelled, and the plugin re-probes itself afterwards. Since 0.0.6 the shell runs
  without `-ExecutionPolicy Bypass` (a `-Command` string is not a script file; Codex installs through
  `npm.cmd`, because a bare `npm` resolves to the policy-gated `npm.ps1`). Installing Claude Code and agy is
  **app code, not a piped script** (`Plugins/NativeInstall.cs`): the vendor's manifest, the binary, its
  sha256/sha512 checked against the manifest, then the binary's own `install` — the same steps as their
  install.ps1 (read 2026-11-20). On macOS/Linux the plugins link to the vendors' guides. See the antivirus
  trap below for why. Sign-ins:
  - Claude: `claude auth login --claudeai`. The flag avoids the account-type menu, and the browser does
    the rest.
  - Codex: `codex login` (browser).
  - **agy has no login command and its interactive sign-in is a full-screen TUI**, so `AgyAcp` signs in
    over `agy acp` instead: Agent Client Protocol, JSON-RPC on stdio, `initialize` then `authenticate`
    with `oauth-personal`. The auth methods listed in the `initialize` reply were measured 2026-11-19.
  - None of these sign-in flows has been run end to end from the app yet (each needs the owner in the
    browser).
- **API keys: DPAPI store first, environment second.** Changed 2026-11-19 from env-only, because keys
  are now entered in the app. `SecretStore` keeps only DPAPI ciphertext (current Windows user) in
  `%APPDATA%\AgentFactory\secrets.json`; lookup falls back to process env, then the user's registry env.
  Keys never go into `settings.json`.
- **npm `.cmd` shims are bypassed only when they forward to an exe of the shim's own name**
  (`ExecutableLocator`, e.g. `claude.cmd` → `claude.exe`), so arguments never pass through cmd.exe
  quoting. A JavaScript tool's shim (Codex) also mentions `"%dp0%\node.exe"`; taking that made
  `codex login status` run as `node login status` ("cjs/loader" error, 2026-11-19), so such shims stay
  `.cmd`; their arguments are simple and the prompt goes over stdin.
- **The flow is a graph of plans, proposed by the user's default tool** (owner, 2026-11-19: "default
  model postaví vícero plánů -> některé můžou běžet async -> udělá z toho graf … uživatel může kliknout na
  bod grafu a vidět plán -> někde může být user stop na review -> execute plan"). It replaced the fixed
  roles (implementer / reviewer / images) and `FactoryOrchestrator` the same day; the old pipeline is now
  `FlowTemplates.Basic`.
- **Parallel nodes share one working directory** (their run's: the repository, or the run's worktree since 2027-01-01). No worktree per node and no merge step: the planner
  is told to run nodes in parallel only when they touch separate files and to name those files in the
  plans, and each implement prompt says others may be editing at the same time. `FlowValidator` also makes
  any non-check node that builds on a reviewed implementer wait for the review/approval nodes looping
  to it, so it does not run while fix rounds are still editing the code (and the planner prompt says the
  same). This is a pass after all nodes are known, so a check listed *after* the node counts too, and the
  nodes are then reordered (stable topological order) to keep dependencies pointing only backwards; a check
  that itself waits for the node is left alone (adding it would be a cycle, and the node is done before
  that check's fixes start). The first version only looked at earlier checks (found in verification, 2026-11-20). One session never runs two turns at once (a lock per node), so two checks looping to the same node
  take turns. Worktrees would isolate branches but need a merge with its own conflicts; revisit if parallel
  edits collide in practice.
- **Model lists per plugin.** Claude Code has no command that lists models, so `ClaudeCodePlugin.Models`
  is kept by hand: the current generation by full id (`claude-fable-5-2`, `claude-opus-5-5`,
  `claude-sonnet-5-5`, `claude-haiku-5-5`, from the Claude API model table, 2026-11-19) plus the aliases
  `fable`/`opus`/`sonnet`/`haiku`. **Update it when Anthropic ships a model.** agy: `agy models`. Codex:
  `codex debug models` (a JSON catalog; only `visibility: "list"` entries are offered, hidden ones such as
  `codex-auto-review` are internal). Descriptions go into the picker's tooltip and into the planner's
  prompt. "Výchozí model" (no `--model`) is always first; a saved model the plugin no longer lists stays
  selectable as "(uložený)". The app caches each list per plugin and drops the cache when a status changes.
- **A new model needs a new Claude Code CLI.** On 2026-11-19 the owner's CLI 2.1.239 refused
  `claude-opus-5-5`: "version 2.1.280 or newer is required. Run 'claude update'". Since 0.0.4 the app keeps
  the tools current itself and retries a refused call after an update (owner, 2026-11-20: "aplikace musí
  umět aktualizovat behind the scenes"); see "Updates".
- **Diff baseline = `git stash create`.** It snapshots tracked files at run start without touching
  the index, worktree or stash list, so pre-existing dirt is not attributed to the agent and is not
  reviewed. Untracked files that already existed are excluded the same way. `.agent-factory/` is
  added to `.git/info/exclude` (local, never committed).
- **Image paths from agents are untrusted.** `RepoPaths.ResolveInside` rejects absolute paths, `..` escapes,
  `.git` / `.agent-factory` and links; see "Security".
- **Images:** Gemini (`gemini-2.5-flash-image`, falls back to `gemini-3.1-flash-image` on 404, the
  same pair `_tools/gemini-image-mcp` uses) bills the key's Cloud project, where the AI Pro monthly
  credits land. OpenAI (`gpt-image-1`) is pay-as-you-go: no ChatGPT plan includes API access.
- **Images through Antigravity CLI, on the Google AI Pro plan** (owner, 2026-11-22: "aji gemini cli může zadarmo
  generovat obrázky"). `Antigravity/AntigravityImageGenerator` runs agy headless in `%LOCALAPPDATA%\AgentFactory\tmp\agy-images`
  and asks for one image from its built-in **`image-generator` subagent** (agy hands it over with `invoke_subagent`). The
  subagent saves a JPEG named after the picture into the conversation's own folder, `~/.gemini/antigravity-cli/brain/<id>/`,
  and the generator takes the newest image there or in `scratch/` (the conversation id comes from agy's result). Measured
  2026-11-22: left alone, agy then spent two minutes converting the JPEG with ffmpeg and copying it (2 min 9 s in all), so the
  session gets deny rules for `write_file`, `edit_file` and `command` (`--settings`, session only) and the prompt says to stop
  after generating: a frog in 32 s, a second panel with the first as reference in 55 s, same character and style
  (1024×1024 JPEG). References are copies in a private folder named in the prompt. The images model picker offers only
  "výchozí model" (`--model` picks the agent, not the drawing model). agy now comes before Codex in the catalog, so it serves
  implementers' on-demand image requests when it is connected. **Gemini CLI itself stays out** (personal sign-in refused since
  2026-11-19, see above). **Images are saved in the format their path names** (`Images/ImageFormats.cs`, SkiaSharp 3.119.4, the
  version Avalonia already ships): a JPEG for `assets/logo.png` used to be written as JPEG bytes under a `.png` name; now it is
  re-encoded (and logged), bytes that do not decode or an unknown extension are written as they came.
- **Images through Codex CLI, on the ChatGPT plan** (owner, 2026-11-20: "Obrazky by mel umet tvorit i codex
  pres cli"). `Codex/CodexImageGenerator` runs `codex exec --json --skip-git-repo-check --sandbox read-only -` in
  `%LOCALAPPDATA%\AgentFactory\tmp\codex-images` and asks for exactly one image with the built-in `image_gen` tool, never
  the `image_gen.py` fallback of Codex's `imagegen` skill (that one needs `OPENAI_API_KEY`). The JSONL stream
  has **no item for the image**: the tool saves it to `$CODEX_HOME/generated_images/<thread id>/` (default
  `~/.codex`), and the thread id comes from `thread.started`; the generator takes the newest image there.
  Measured 2026-11-20 (codex-cli 0.171.0): one PNG, 1254×1254 RGBA with real transparency, 50–60 s. The images
  model picker offers only "výchozí model" for Codex: `--model` picks the agent that calls the tool, not the
  model that draws. Codex comes first among image plugins in the catalog, so it also serves implementers'
  on-demand image requests when it is connected, and the basic flow then includes "Obrázky na vyžádání".
- **Reference images** (owner, 2026-11-20, after watching Codex's own imagegen skill attach neighbouring shots,
  costumes and the original kitchen to every panel it edited): an `ImageRequest` carries `References`, up to 6
  repository paths, from the plan, the inspector ("Předlohy", with a picker limited to the repository) or an
  agent's request file (`"references": [...]`). `ImageReferences.LoadAsync` checks them like output paths (inside,
  no links, no `.git`, image extension), reads the bytes once and sniffs the type from them (an exe named `.png`
  is refused); generators get bytes, never paths. Images of one node run in order, so a later panel can use an
  earlier one. Gemini gets them as `inline_data` parts before the text, OpenAI through `/v1/images/edits`
  (`image[]`), Codex through `codex exec -i <copy>`: copies in a private folder, deleted after, one `-i` each and
  all right after `exec`, because `-i` takes several values (a trailing `-` would be read as a file) and splits on
  commas. Live 2026-11-20: Codex described an attached image correctly; a second panel generated with the first as
  reference kept the character, costume and kitchen layout (44 s + 62 s). Gemini and OpenAI with references: unit
  tests only (no keys).
- **UI framework: Avalonia, chosen by the owner 2026-11-19** over WPF ("something more modern") and
  WinUI 3. A first version was written in WPF and replaced the same day.
- **Design system (2026-11-22; owner: "super moderní slick design s vylepšeným UX a UI")** lives in `App.axaml`:
  colour tokens per theme (`AppBackground`, `PanelBackground`, `SurfaceAlt`, `PanelBorder`, `AccentEdge` = indigo
  `#5457E8`/`#8587FF`, `AccentSoft`, `MutedText`, `WarningSoft`, `SuccessSoft`), the Fluent palette's accent, and
  overrides of Fluent's own control resources (`Button*`, `TextControl*`, `ComboBox*`, `ControlCornerRadius` 8), so
  every control follows the tokens without setters. Reusable classes: `TextBox.composer` (a message box: 92–240 px, then it scrolls; **Ctrl+Enter runs the command in its `Tag`**, caught by a tunnelling KeyDown in `MainWindow` because a TextBox that accepts Return handles Enter before any bubbling handler; owner, 2026-11-29: "Ten text box není ideální", about the consultation question; the refinement chat uses it too, and the placeholder colour is a token since Fluent's was barely readable), `Border.card` (surface, 12 px), `Border.callout
  warn|ok`, `Border.chip`, `Border.pill ok|warn`, `Button.ghost|small|danger|tool`, `TextBlock.title|subtitle|section|hint`,
  `SymbolIcon.info` (help text moved into tooltips instead of a paragraph under every field). Tabs are pills on the
  accent tint. **Trap:** Avalonia type selectors match the exact type, so `Visual#PART_SelectedPipe` matched nothing;
  Fluent 12's tab underline is `Border#PART_SelectedPipe` and needs the `:selected` selector to win. The graph
  (`FlowGraphView`) draws its own theme colours: a dot-grid board, cards with a tool-coloured icon tile, a status pill
  and a glow for selected, running and waiting nodes.
- **Every output can be selected and copied** (owner, 2026-12-14: "potrebujeme aby se vsechny vystupy daly
  kopirovat"). Text the app *shows* (status line, forecasts, deviation and refinement chat, inspector values, consultation,
  Průběh, Historie, plugin cards, limits, remote addresses, the yes/no dialog) is a `SelectableTextBlock`; markdown and the
  diff already were, the plugin output is a read-only TextBox. Drag selects, Ctrl+C copies, and `Controls/CopyMenu.cs`
  gives every one a Czech right-click menu ("Kopírovat vše" with no selection, "Kopírovat výběr", "Vybrat vše"); Průběh
  has "Kopírovat log" (the selected session's events as text) and the browser console a copy button. **Use
  `SelectableTextBlock` for any new output, `TextBlock` only for labels.** Not selectable on purpose: rows of lists where
  a click selects the item (sessions, tasks, runs, tool sessions, model pickers) and text inside buttons, because the
  selectable text would swallow that click. Traps paid for: class styles must be written `:is(TextBlock).hint` (a plain
  `TextBlock.hint` misses the derived type, see the trap above); Fluent's own English, copy-only flyout won over a style
  setter for `ContextFlyout`, so the menu is set on `Loaded` in code; a selection is kept by offset, so it is cleared
  when the text changes (a replaced status line showed part of the new text highlighted). Verified headless.
  **A markdown view copies whole** (owner, the same day, on a consultation answer: "tady se nedá kopírovat celý output"):
  each paragraph is its own text block, so a drag never spans two. `MarkdownView` shows a copy button in its top right
  corner while the pointer is over it (the markdown source goes to the clipboard, the icon confirms), and the menu there
  reads "Kopírovat odstavec" / "Kopírovat celý text". Not done: one selection across paragraphs.
- **Icons: Fluent UI System Icons through `FluentIcons.Avalonia`** (MIT, 2.1.345, built for Avalonia 12; owner
  2026-11-20), not emoji: emoji render in colour, differently per OS and font, and clash with the Fluent theme.
  XAML uses `<ic:SymbolIcon Symbol="…" />` (`xmlns:ic="using:FluentIcons.Avalonia"`); the custom-drawn graph uses
  `SymbolImage` with `context.DrawImage`. Trap: `SymbolImage` takes its size from `FontSize`; left unset it is 0×0
  and draws nothing. Plain text symbols (→ ✓ ✗) in status strings stay; they render as monochrome text.
- **The node inspector is resizable and floats over the graph, inside the window** (owner, 2026-11-20:
  "tenhle panel musí být floatable a měnitelné velikosti", then "floating v kontextu toho okna, ne standalone
  okno": the first version, an owned OS window in 0.0.10, was the wrong reading). Docked, a splitter sets its width
  (`InspectorWidth` in settings). Floating, the same controls move into a `Canvas` overlay spanning the Flow tab's
  grid (`InspectorLayer`, no background, so clicks on the graph still pass): dragged by its header, resized by
  invisible `Thumb` strips on the left, right and bottom edges and both bottom corners (owner, 2026-11-20: "musí
  být rozšiřitelný do šířky"; with only a bottom-right grip a panel sitting at the right border could not get
  wider). The left edge moves alone and the right one stays put; widening to the right stops at the border instead
  of pushing the panel left. Always clamped inside the graph area (also when the window shrinks); place and size
  are kept in settings (`InspectorFloat*`). The docked splitter got a visible grip bar: fully transparent, it
  worked but could not be found. The bindings inside reach `MainViewModel` through `$parent[Window]`.
  **While an approval waits, the panel covers the whole graph area and then goes back where it was** (owner,
  2026-11-20: "když je potřeba user input, ať se to maximalizuje přes flow a pak vrátí doprava po schválení"; the
  answers to six questions did not fit a 360 px column). `MaximizeInspector` / `RestoreInspector` in the window's
  code-behind follow `IsAwaitingApproval`; the remembered width, float place and docked/floating choice are not
  touched, and the header's float button gives the graph back early.
- **Markdown is rendered by our own `Controls/MarkdownView` over Markdig** (owner, 2026-11-20: "I need proper MD
  viewer there"), in the inspector's Kontext (an approval shows its sources' reports separated by a rule), in
  Historie → Předávky, and full size in `MarkdownWindow` ("Otevřít"). Not Markdown.Avalonia (12.0.2 exists): it
  loads images from http URLs, and handoffs are agent-written text that may quote a foreign repository, so a
  `![](https://…)` would make the app send a request. Ours never loads an image (alt text and address instead),
  shows raw HTML as text, and opens only http(s) links (`LinkGuard.IsWebLink`) on a plain click. Inlines are
  flattened into runs so a click's character offset maps to a link while the text stays selectable. Task boxes
  are `■`/`□`: `☑`/`☐` fall back to the colour emoji font.
- **A UI exception no longer kills the app** (2026-11-21, owner: "Aplikace crashnula", then "pokud to nevidíš v logu,
  máš špatně logování a výjimky"). 0.0.21 died on a `NullReferenceException` in `DiffView`: Avalonia calls a
  `FuncDataTemplate` with a **null item** while it recycles containers after `ItemsSource` changes, so every
  template must accept null. The only trace was the Windows event log. `App.axaml.cs` now handles
  `Dispatcher.UIThread.UnhandledException` (written to `<data>/crash.log`, redacted, shown in the status bar, the app
  goes on) and logs `AppDomain` unhandled exceptions before the process ends. Reproduced headless (switching files
  in DiffView threw the same exception on the same line) and fixed.
- **Avalonia traps:** a converter returning `AvaloniaProperty.UnsetValue` for `Foreground` left text
  invisible (WPF falls back to the inherited colour). Colours are style classes
  (`Classes.error="{Binding IsError}"`) or brushes on the row view model instead.
- **Avalonia 12 draws the title bar itself (`WindowDrawnDecorations`), over our header.** Its Fluent
  template puts the window title text in the overlay layer (it showed through as a ghost "Agent Factory
  0.0.4" behind the logo) and adds a full-screen caption button (it covered the header's right end; owner's
  screenshot, 2026-11-20). `App.axaml` hides both: the title panel by `Opacity` (its `IsVisible` is a
  `TemplateBinding`, which outranks every style), the button by **zero width** (since 0.0.21). Hidden by
  `IsVisible` it kept its slot at the right end, so Minimize/Maximize/Close sat 47 px left of the window's
  corner (the "55 px inside" measured earlier was that slot, not a frame; owner, 2026-11-20: "Windows tlačítka
  nejsou v pravém rohu"). Now Close ends at the window's right edge (UI Automation on the real exe). The header
  keeps 200 px clear on the right for the three buttons. Verify with the real exe, not the headless render, which
  draws no decorations: capture the window from a DPI-aware process (a DPI-unaware one gets scaled
  coordinates and crops the right side) or list the caption buttons with UI Automation.
- **Template conventions that do not apply here:** the oxlint hook and `ship.mjs` are for the JS
  projects; this one has no deploy target.

## Updates (since 0.0.4)

Owner, 2026-11-20: the app must update **both** the CLI tools and itself behind the scenes.

- **Tools** (`Updates/ToolUpdates.cs`, `IPlugin.UpdateAsync`): every 12 h (`ToolUpdater.Interval`,
  `LastToolUpdate` in settings, written only when at least one tool updated), only while no flow runs or
  plans, one tool at a time. **An exe cannot be replaced while it runs**, so a plan or run holds
  `ToolUpdater.UseAsync` for its whole length: it waits for a running batch (the whole batch, not just the
  current tool), and `UpdateAllAsync` refuses to start (returns null) while anyone holds it. Both sides decide
  under one lock; an "is the app idle?" check followed by starting the batch left a window (Gemini review,
  2026-11-20). A retry after "too old" still updates the one tool mid-run, waiting first until sibling calls
  on that same plugin finish (`ToolUpdater.UseToolAsync`) so an exe is never replaced under a running process
  (Claude review, 2026-11-20). Tool self-updates run on a separate `ProcessRunner` (`PluginContext.UpdateRunner`)
  that `Shutdown` does not kill, so closing the window never cuts an `npm install -g` / `agy update` in half.
  That is also why an npm-installed tool updates through `npm install -g <package>@latest` and not its own
  `update`: Claude Code's npm shim runs a native `claude.exe`, which `claude update` would have to overwrite
  while running. agy (Google's installer) runs `agy update`. `CliUpdate.IsNpmInstall` decides by path.
- **Refused as too old → update and retry once** (`Updates/UpdateRetry.cs`): implementers, reviewers and
  the planner are wrapped; `CliUpdate.IsOutdatedMessage` recognises the refusal. Parallel nodes that hit it
  share one update (`ToolUpdater.RecentWindow`, 15 min). No new version installed → the original error stands.
- **App** (`Updates/AppUpdates.cs`, `App/ViewModels/UpdatesViewModel.cs`): only the copy the MSI installed
  (`%LOCALAPPDATA%\Programs\AgentFactory`) updates itself; a build run from source never does. At start and
  every 4 h it asks the user's signed-in **`gh`** for the newest release of `blaSkalda/agent-factory` (public
  since 2026-12-10; the app still holds no token and goes through `gh`), downloads the `.msi`, checks it against GitHub's
  sha256 digest and keeps it in `%LOCALAPPDATA%\AgentFactory\updates`. On close the app starts
  `msiexec /i … /qb!- /norestart MSIRMSHUTDOWN=1 /l*v install.log` **directly** (`AppInstall.MsiexecArguments`;
  per-user MSI, MajorUpgrade, no admin prompt). Restart Manager closes the app if it is still finishing when
  the installer reaches the exe; after "Restartovat" the app adds `RELAUNCH=1` and the MSI's own custom
  action (`RelaunchApp`, after InstallFinalize, `installer/Package.wxs`) starts the new version. Until 0.0.6
  a hidden PowerShell with `-EncodedCommand` did this, a pattern antivirus heuristics treat as malicious. The next
  launch reports the outcome once, from `install-attempt.txt` and the installer's log ("MainEngineThread is
  returning N").
- **Trap paid for: the relaunched app inherited the Windows Installer service's environment** (0.0.7, owner,
  2026-11-20). `RelaunchApp` runs inside the msiexec service; the app it started had PATH = the machine part only,
  with `%NVM_HOME%;%NVM_SYMLINK%` unexpanded and no user part (read from the process's environment block), so it
  found no `npm`, `codex` or `claude` and offered to "install" Codex. Fixed twice: the custom action now starts
  the app through `explorer.exe` (the user's shell launches it; verify on the next real update), and the app
  rebuilds PATH at startup (`Processes/PathRepair`: machine, user, expanded, deduplicated; verified by starting
  the app with the measured broken PATH).
- **The install shows Windows Installer's own progress window (`/qb!-`) since 0.0.11, not `/qn`.** Owner,
  2026-11-20: "factory po aktualizaci nenastartovala sama". It had: the 0.0.9 → 0.0.10 install took 3 min 9 s,
  nearly all of it inside InstallValidate with nothing logged and no Restart Manager shutdown, and RelaunchApp
  started 0.0.10 one second after it ended, but nothing was on screen meanwhile. The app itself exits 0.2 s after
  its window closes, and the same update on a test product (own UpgradeCode/folder, the real exe, msiexec started
  while the app closes) took 2-3 s with `/qn` and with `/qb!-`; no extra or network drives. Unexplained; the
  suspect is antivirus scanning, unproven. The next launch now also reports an install that took over a minute
  (`AppInstall.DurationFromLog`). To reproduce an update without touching the owner's install, build the package
  with another UpgradeCode, name, folder and registry key, and never pass RELAUNCH=1 (the relaunched app would
  use the owner's data folder).
- **Publishing:** `installer/release.ps1` builds the MSI and creates the GitHub release `v<version>` with
  it. No release, nothing to update to: installed copies say "na GitHubu zatím není žádné vydání".
- Switching "Aktualizovat automaticky na pozadí" off stops both; "Restartovat" still installs a downloaded
  version.

## Installer

`powershell -NoProfile -ExecutionPolicy Bypass -File installer/build.ps1` → `artifacts/AgentFactory-<version>.msi`
(`artifacts/` is git-ignored; the MSI is never committed).

- **One version source:** `<Version>` in `src/AgentFactory.App/AgentFactory.App.csproj` feeds the exe, the
  window title (`MainWindow.AppVersion`) and the MSI. Bump it there and nowhere else. 0.0.1 to 0.0.3
  built 2026-11-19, 0.0.4 to 0.0.21 on 2026-11-20, 0.0.22 to 0.0.28 on 2026-11-21, 0.0.29 to 0.0.36 on 2026-11-22, 0.0.37 and 0.0.38 on 2026-11-23, 0.0.39 and 0.0.40 on 2026-11-24, 0.0.41 and 0.0.42 on 2026-11-26, 0.0.43 on 2026-11-29, 0.0.44 and 0.0.45 on 2026-12-10, 0.0.46 and 0.0.47 on 2026-12-14, 0.0.48 (the first with Linux AppImages) on 2027-01-01, 0.0.49 (several tasks at once, worktrees) on 2027-01-02. Installed copies compare it with the newest release tag. The app icon (`Assets/agent-factory-icon.*`, the owner's) is the exe/MSI icon
  (`ApplicationIcon`) and, as PNG, the header logo; both files must be `AvaloniaResource`.
- The app is published self-contained, single-file, win-x64 (`AgentFactory.exe`, ~100 MB; the target needs no
  .NET). The MSI is **per-user** (`Scope="perUser"`, no admin prompt) into `%LOCALAPPDATA%\Programs\AgentFactory`
  with a Start menu shortcut. `UpgradeCode` is fixed forever; `MajorUpgrade` replaces older versions in place.
- **WiX 5, not 6** (`WixToolset.Sdk/5.0.2` as an MSBuild SDK, restored from NuGet, nothing installed globally):
  WiX 6 requires accepting its licence terms. The installer project is deliberately outside the solution.
- Paid-for validation errors: a component with a file and an HKCU key path cannot use an auto GUID (WIX0230,
  hence the fixed GUID); ICE64 requires `RemoveFolder` for every profile directory, including
  `%LOCALAPPDATA%\Programs` (it only removes an empty folder). ICE91 is suppressed with the reason in the wixproj.
- Verify without installing: `msiexec /a <msi> /qn TARGETDIR=<scratch>` extracts the files only.
- **Code signing is wired in, the certificate is the owner's to buy** (owner 2026-11-20: sign it). `build.ps1`
  signs the exe before it goes into the MSI, then the MSI, with `signtool` from the
  `Microsoft.Windows.SDK.BuildTools` NuGet package (no Windows SDK install) and a Certum timestamp. It takes
  `AGENTFACTORY_SIGN_THUMBPRINT` (a certificate in `Cert:\CurrentUser\My`, which is where a Certum
  SimplySign cloud certificate appears) or `AGENTFACTORY_SIGN_PFX` + `_PASSWORD` (imported into the user store for the build and removed after, so the
  password never reaches `signtool`'s command line); without either it says UNSIGNED and `release.ps1` refuses
  to publish unless given `-AllowUnsigned`. Verified with a throwaway self-signed PFX (both files signed and
  timestamped). **Azure Trusted/Artifact Signing is not an option**: it issues to individuals only in the
  USA and Canada (EU organisations yes, EU individuals no; Microsoft docs, checked 2026-11-20). An individual
  in Czechia needs a classic code signing certificate, e.g. Certum Standard Code Signing (cloud, passport
  verification); Certum's open-source variant needs a public repository.
- **Trap paid for: Bitdefender quarantined the installed exe (2026-11-20).** (First
  recorded here as Microsoft Defender; the "Feature: Antivirus / Infected item detected" notices are
  Bitdefender's, corrected the same day.) 0.0.4 and 0.0.5 were unsigned single-file exes containing
  `irm … | iex`, `-ExecutionPolicy Bypass`, `-WindowStyle Hidden` and `-EncodedCommand`, and they download and
  silently install an MSI: a dropper to a heuristic. Bitdefender removed the installed exe (and the 0.0.3–0.0.5
  MSIs in `artifacts/`), the auto-update to 0.0.5 then failed (1603, error 2318: the old exe was gone), and
  afterwards writes to exactly `…\Programs\AgentFactory\AgentFactory.exe` were denied (MSI error 1310) while
  the same 0.0.6 bytes could be written anywhere else. 0.0.6 removes all four patterns; its exe survived writing
  and 20 s of running. The leftover block clears from the owner's side (Bitdefender → Protection → Antivirus /
  Advanced Threat Defense → Manage exceptions, and its quarantine), not from code. Never add an antivirus
  exclusion from code or scripts.
- **macOS** (owner, 2026-12-10: "Udělej mi instalátor pro MacOS"; of the options offered: built in GitHub Actions,
  unsigned for now, Apple Silicon and Intel). `.github/workflows/macos.yml` runs `installer/macos/build.sh` on a Mac
  runner for `osx-arm64` and `osx-x64` when a release is published (so after `release.ps1`), and attaches
  `AgentFactory-<version>-macos-<arch>.dmg` to it; by hand for an existing tag (workflow_dispatch); on a pull request
  touching the macOS build it only builds and keeps the DMGs as workflow artifacts. A DMG can only be made on a Mac
  (`hdiutil`); `dotnet publish -r osx-arm64` itself works on Windows (measured: the apphost and runtime libraries come
  ad-hoc signed). The bundle is "Agent Factory.app" (`installer/macos/Info.plist`, id `app.agentfactory.desktop`,
  macOS 14+, icon made with `sips`/`iconutil` from the 256 px PNG). **Unsigned**: an ad-hoc signature (Apple Silicon
  runs nothing without one), so Gatekeeper blocks the first start until the user allows it in System Settings →
  Privacy & Security → "Open Anyway". `MACOS_SIGN_IDENTITY` (a Developer ID in the keychain; hardened runtime with
  `installer/macos/entitlements.plist`, which .NET's JIT needs) and `MACOS_NOTARY_PROFILE` switch signing and
  notarization on, once the owner has an Apple Developer account (99 USD a year); the workflow does not import a
  certificate yet. **A Mac app started from Finder gets launchd's PATH** (`/usr/bin:/bin:/usr/sbin:/sbin`) and would
  find no `claude`, `npm`, `codex` or `agy`: `PathRepair.ApplyToThisProcess` asks the login shell (`$SHELL -ilc`,
  markers around the value, 5 s) and adds Homebrew, `/usr/local/bin`, `~/.local/bin` and `~/.npm-global/bin`.
  **Not on macOS yet**: self-update (the Pluginy card says to download the DMG), API keys stored by the app (DPAPI is
  Windows only: keys come from the environment, which a Finder-started app does not get from `.zshrc`), "Vstoupit do
  session" (Windows only), installs of Claude Code and agy from the app (links to the vendors' guides). Nobody has run
  the app on a Mac by hand. First build 2026-12-10 (PR #77): both DMGs in ~1 min each (63 and 65 MB), the arm64 app
  started from the mounted DMG and was still running after 20 s; but GitHub cancelled the first two attempts after
  15 min in the queue ("not acquired … capacity constraints" for macOS runners) while a Linux job started at once, so
  a release's DMGs can come late or need "Re-run jobs". First release with DMGs: v0.0.45 (the runner started ~5 min after publishing).
- **Linux** (owner, 2026-12-28: "zjistil jsem, že nemáme image pro linux"; of the formats offered: AppImage, x64 and
  arm64). `.github/workflows/linux.yml` runs `installer/linux/build.sh` for `linux-x64` (runner `ubuntu-24.04`) and
  `linux-arm64` (`ubuntu-24.04-arm`) when a release is published, and attaches
  `AgentFactory-<version>-linux-<arch>.AppImage`; by hand for an existing tag; on a pull request touching the Linux build
  it only builds and keeps the files as workflow artifacts. **The AppImage is put together by the script, without
  appimagetool**: the self-contained publish goes into an AppDir (`AppRun`, `agent-factory.desktop`, the 256 px icon),
  `mksquashfs` (zstd, root-owned, fixed times) packs it, and the file is the runtime followed by that image. The only
  download is the runtime, from the dated release `20251108` of `AppImage/type2-runtime`, checked against a sha256 in
  the script (GitHub's own digest of the asset, read 2026-12-28); **change the release and both hashes together.** That
  runtime is static: no `libfuse2` on the user's machine, only `fusermount`; without FUSE (containers, the CI runner)
  `--appimage-extract-and-run` unpacks first. X11 libraries are not bundled, as AppImages do: a desktop has
  `libICE`/`libSM`/`libX11`/fontconfig, a bare WSL or server image does not, and the app then dies at start with
  `DllNotFoundException: libICE.so.6`. `PathRepair` asks the login shell on Linux too (`/bin/bash` when `$SHELL` is
  unusable): a menu-started app does not get what `.bashrc` adds (nvm, `~/.local/bin`). Measured 2026-12-28 in WSL
  Ubuntu 22.04 (the real `build.sh`, with `dotnet publish` done on Windows for `linux-x64` and handed over, because that
  WSL has no SDK; libICE/libSM fetched with apt for the run): 58 MB, mounted over FUSE and with
  `--appimage-extract-and-run` the app was still running after 25 s and 15 s with its window on WSLg, 171 MB RSS, data
  folder created. **Not on Linux**, as on macOS: self-update, API keys stored by the app, "Vstoupit do session", installs
  of Claude Code and agy from the app; no desktop-menu entry unless the user's AppImage tool adds one. Unsigned.
  Nobody has used the app on a Linux desktop by hand.
- `installer/release.ps1` publishes the built MSI as a GitHub release (what installed copies update from).
  First release: v0.0.4, 2026-11-20. Trap paid for on that run: under Windows PowerShell 5.1 with
  `$ErrorActionPreference = 'Stop'`, redirecting a native command's stderr (`gh release view … 2>&1`) turns
  the expected "release not found" into a fatal error; the existence check runs with `Continue`. Second trap (found
  2026-12-14, the notes of v0.0.41 to v0.0.45 in the private repository were mojibake): PowerShell 5.1 reads a script
  without a BOM in the ANSI code page and hands native arguments over in the console's code page. `release.ps1` and
  `build.ps1` are saved as UTF-8 **with a BOM**, and the notes go to `gh` through a UTF-8 file (`--notes-file`).

## Public repository (2026-12-10)

Owner: "No možná to dáme celé veřejné… potřebuji audit, jestli tam nejsou nějaké secrets", then, of the options
offered, a new public repository with a clean start. gitleaks 8.30.1 over all 164 commits of all 80 branches and over
the working folder found nothing; by hand only test fixtures (fake keys in the redaction tests, made-up IP addresses).
What would have gone out is the owner's e-mail as the author of every commit and the open audit findings. History
could not be rewritten in place: GitHub keeps every PR's commits under `refs/pull/*` for good. So the old repository
is now the private `blaSkalda/agent-factory-private` with its full history, PRs and releases up to v0.0.45 (git remote
`private`), and `blaSkalda/agent-factory` is public, starting from one commit with the GitHub noreply address
(set as `user.email` in this clone). Open and accepted findings live in the local, git-ignored `security-reports/`
(`otevrene-nalezy.md`); the documentation keeps only the fixed ones and a pointer. **Never commit anything from
`security-reports/` or `agy-code-review.md`**, and remember that everything pushed here, PR texts and Actions logs
included, is public. Install the local privacy hooks in every clone and after changes to the checker
(`python -I tools/privacy.py install`, see [local and CI checks](dokumentace/soukromi.md)). Never push all
local tags or branches from a clone that also holds private history.

**Merge PRs here by fast-forward, never with GitHub's merge button** (trap paid for 2026-12-14): the button writes the
account's primary e-mail as the author of the merge commit (PR #1's merge put the owner's address on the public master),
and `gh pr merge --author-email` with the noreply address is refused ("Invalid email address"). So: rebase the branch on
`origin/master`, then `git merge --ff-only <branch>` and `git push origin master`; GitHub marks the PR merged by itself.
Before any push, `git log --format='%ae %ce' origin/master..` must show only the noreply address. Rewriting master
(done first, force push) was not enough: `refs/pull/2/head` pointed at a commit whose parent was that merge, and GitHub
never deletes `refs/pull/*`. So the same day, with the owner's "pokud je potřeba převytvoř veřejné repo", the public
repository was **re-created**: the old one renamed to `blaSkalda/agent-factory-public-old` and made private (nothing
deleted; PR #1 and #2 live there), a new public `blaSkalda/agent-factory` got the same clean master and tags, and
releases v0.0.45 and v0.0.46 were re-created with the original assets (sha256 checked against the old digests; the
macOS workflow was disabled for that moment so it would not rebuild them). **Trap: the local tag `v0.0.45` points into
the private history** (`e485102`, the old repository's tag); push public tags by commit
(`git push origin <sha>:refs/tags/vX`), never the local tag name. The clone's pre-push privacy hook refused it.

**Privacy checks and how a change reaches master now** (2026-12-14). The owner had ChatGPT build privacy checks
(`tools/privacy.py` over Gitleaks 8.30.1 with a verified hash, the `Privacy` workflow, `tools/test_privacy.py`; how to
install them in a clone and what they check: `dokumentace/soukromi.md`). Git hooks in this clone run it before every
commit and push; `release.ps1` and the macOS workflow check the history, the built app and the notes before
publishing. On GitHub (set the same day, verified): the account hides its e-mail and blocks pushes exposing it; Secret
scanning and Push protection are on; ruleset `master` (default branch only, no bypass) forbids deletion and force
push and requires the `privacy` check; ruleset `tags` (all tags, no bypass) forbids deleting and moving a tag. GitHub
cannot check what a *new* tag points at, so a tag from the private history is stopped only by this clone's pre-push
hook: push tags by commit, never `--tags`. **Since the same evening master also requires a pull request** (owner:
"nastav na tomto repu aby se muselo jít jen přes PR"; 0 approvals, because the owner cannot approve their own PR; only
squash and rebase merges). A direct push to master is refused, a fast-forward too. So: push a branch, open a PR, wait
until `privacy` passes, `gh pr merge <n> --squash --delete-branch`, then `git pull`. With the account's e-mail private,
GitHub writes the noreply address into the merged commit (check `git log -1 --format='%ae %ce'` after the first pull;
the fast-forward rule above was the answer while the e-mail was still exposed). **Trap paid for the same day:
other tools (ChatGPT) work in this folder too.** A `git commit -a` swept their unfinished changes into a public
commit, half of them (the files they called were untracked and stayed behind). Commit by explicit paths and read
`git status` first.

## Security: the two audits of 2026-11-20

The owner ran a security check through the factory itself (audits by Claude and Gemini in `security-reports/`,
finding ids `C-xx` and `GEM-xx`; the third audit, by Codex, hit the ChatGPT Go usage limit) and asked: „Pak oprav
co nasel audit“. The guards live in `Core/Security/` (`Guards.cs`, `Authenticode.cs`); `SecurityTests` covers them.
`dokumentace/reporty.md` has the finding-by-finding verdict.

- **Nothing an AI plan or a stored file says becomes a command-line argument or a path unchecked.** Model, mode and
  session ids go through `CliArgs.Value` (letters, digits, `._:/@+-`, no leading `-`), the validator drops an
  unsafe model or mode with a note, and `ProcessRunner` refuses a `.cmd`/`.bat` call whose arguments carry a cmd
  metacharacter (BatBadBut). Node ids are checked before they name a handoff or image-request file; thread and
  session ids before they name a folder. (C-03, GEM-01, GEM-15)
- **Paths from agents stay inside the repository for real**: `RepoPaths.ResolveInside` also refuses `.git` /
  `.agent-factory` as the first segment and any symlink or junction on the way; images additionally need an image
  extension, and one request file holds at most 20 images. The context folder is not used if it is a link, and
  run records never copy a link. (C-04, GEM-05)
- **git over a foreign repository runs with its dangerous config switched off** (`core.fsmonitor`,
  `diff.external`, pager, `--no-textconv`), and the baseline must be an object id. (C-05, GEM-08)
- **Children get only the keys they need**: every agent starts without OpenAI/Gemini/Google/GitHub/npm keys and
  the signing variables; only Claude keeps its own sign-in token. Logs are redacted (`SecretRedactor`) before
  they are saved. (C-08, GEM-09)
- **Downloads are proven, not just hashed**: the vendor manifest carries the hash next to the binary, so Claude
  Code and agy binaries must also carry a valid Authenticode signature by "Anthropic, PBC" / "Google LLC"
  (measured on the real files 2026-11-20), agy's binary must come from a Google host, the version must be a whole
  version, and downloads go to a temporary file that is always cleaned up. (C-06, C-07, GEM-02, GEM-07)
- **App updates**: a release without a GitHub digest is refused (the size fallback is gone), the asset name must
  look like `AgentFactory-<version>.msi`, the MSI is re-hashed right before `msiexec` starts, and
  `release.ps1` refuses to publish an unsigned MSI without `-AllowUnsigned`. (C-02 partly, C-14, GEM-03 partly, GEM-06)
- **Prompts mark foreign text as data**: the diff in a review sits in a fence longer than any backtick run in it
  (`Prompts.Fence`), handoffs, reviewer findings and image descriptions are introduced as information, never
  instructions. This lowers, not removes, prompt injection. (GEM-10)
- **Modes without any approval ask first**: `bypassPermissions`, `skip-permissions` and `danger-full-access` show
  a red warning in the inspector and a yes/no dialog before the run. (C-01 and GEM-11, partly)
- Smaller ones: private temp folder `%LOCALAPPDATA%\AgentFactory\tmp` (0700 elsewhere) instead of a shared
  `%TEMP%/agent-factory`, a schema file is rewritten when its content differs (GEM-12); full paths for
  `powershell.exe` / `explorer.exe`, only http(s) links open (GEM-14); the image API client follows no redirects,
  because .NET drops `Authorization` on a cross-host redirect but not `x-goog-api-key`, and model names are
  checked (GEM-17); JSON numbers parsed with `TryGet…`, buffered process output capped at 8 MB, the on-screen log
  at 5000 lines (GEM-18); the signing PFX is imported into the user store for the build and removed afterwards,
  so its password is never on `signtool`'s command line (C-09, GEM-16).

## Code review by agy of 0.0.36 (2026-11-22)

The owner: „Vyhodnoť code review od agy a udělej vše, co není nesmysl“. Source `agy-code-review.md` (repository root,
uncommitted like `security-reports/`); the finding-by-finding verdict is in `dokumentace/reporty.md`. What changed in how
the code works, beyond plain bug fixes:

- **A line a parser cannot handle never stops the pipe** (`ProcessRunner.PumpAsync`): the line is skipped, reading goes
  on; the three stream parsers also skip a field of an unexpected kind and accept leading whitespace.
- **Node ids are ASCII** (`FlowValidator.Slug` drops diacritics, ≤ 64), so a Czech id from the planner no longer fails
  at run time.
- **JSON in free text** is looked for by `Orchestration/JsonText.Candidates` (```` ```json ```` blocks, balanced objects,
  then the old first-`{`-to-last-`}` span) in reviews, plans, analyses and `claude auth status`.
- **Paths from agents** also refuse a colon (NTFS alternate data streams), a segment ending in a space or dot (Windows
  drops it: `.git ` opens `.git`) and `.git` anywhere in the path; `LinkGuard.IsLink` sees a link whose target is gone.
- **An app update must come from the running app's publisher** once the app is signed (`AppUpdater.SamePublisher`,
  `Authenticode.PublisherOf`); the publisher check of vendor binaries reads the certificate's O attribute exactly.
- **A declined gate ends the run "Completed", never "Approved"**; a sibling's failure ends a node waiting for a limit
  reset as skipped; fix rounds count to the implementer.
- **Release scripts**: `build.ps1` removes an imported PFX on any failure and fails on a signature that is not Valid;
  `release.ps1` needs a clean tracked tree with HEAD equal to `origin/master`, and refuses a broken signature even with
  `-AllowUnsigned`.
- Postponed, with the owner: splitting `MainViewModel` / `MainWindow.axaml` / `FlowRunner` and a test project for the app.

## Security: the CLI-usage check (flow s1–s6, 2026-11-20)

Three analysis nodes (agy, Claude, Codex, each cold and each auditing only its own CLI) and Claude's evaluation
produced OPR-01…OPR-12; the owner approved fixing. Done, in 0.0.11 (the agent that wrote them could not run
`dotnet`; built and tested afterwards, 249/249, one test updated to expect `ModelOutputException`):

- **OPR-03: an update retry is triggered only by the CLI's own error.** Unusable model output is thrown as
  `ModelOutputException` (reviewers of all three adapters), which `UpdateRetry` never treats as "too old": a
  repository text saying "please update" used to start `npm install -g …@latest`. `ToolUpdater.AutoUpdateAllowed`
  (wired to the Aktualizace switch) now also gates the retry update, which only reports when it is off.
- **OPR-02: every agy/Codex process gets `AgentEnvironment.ForOtherTool()`**, not only the main run: `agy models`
  (probe and list), `agy update`, `agy install`, the `agy acp` sign-in, `codex debug models`, `codex login status`,
  `npm install -g @openai/codex`. Before, a set `GEMINI_API_KEY` made the card say "connected" while the run (which
  strips it) behaved differently. `CODEX_API_KEY` joined `AgentEnvironment.Always`.
- **OPR-06: an Antigravity implement node in default mode counts as a mode without approval** (inspector warning +
  confirmation before the run), because default was measured to run commands unasked.

Open and accepted findings of the audits (OPR-xx, C-xx, GEM-xx) are tracked outside the repository, in the
local, never committed `security-reports/` folder (owner, 2026-12-10, before the repository went public). The rule that
matters for anyone running the factory: **implementers run commands in the repository they work on, so run it only on
repositories you trust.**

## Verifying

- **UI:** the embedded browser cannot show a desktop window. Render it headless: a throwaway console
  project referencing the app plus `Avalonia.Headless` + `Avalonia.Skia`, an `AppBuilder` with
  `.UseSkia().UseHeadless(new() { UseHeadlessDrawing = false })`, `HeadlessUnitTestSession.StartNew`
  on that builder type, then `window.CaptureRenderedFrame().Save(path)`. Pump with
  `Dispatcher.UIThread.RunJobs()`; `await Task.Delay` inside the session never resumes.
  `MainWindow.ViewModel` exposes the view model, so `StartupAsync()` runs the real plugin probes.
- **Flow:** a throwaway console project referencing Core can run `FlowPlanner` or `FlowRunner` with
  `PluginCatalog` adapters against a scratch git repo. That is how the planner was verified live and,
  before the flow existed, the Antigravity implement→review run and the `--conversation` resume
  (2026-11-19).
- **Codex images:** a console project referencing Core ran a real `FlowRunner` over a scratch git repo with a
  Codex images node (real plugin) and a do-nothing implement node: `assets/fox.png`, 1.1 MB PNG, 53 s,
  2026-11-20.
- **Native installs:** the harness ran `NativeInstall.ClaudeAsync` / `AgyAsync` against the real vendor
  servers with a recording process runner (download and hash check real, the `install` step only recorded;
  2026-11-20: Claude 2.1.329 in 37 s, agy 225 MB in 22 s, both hashes matched).
- **Updates:** the console harness can run `ToolUpdater.UpdateAllAsync` with the real plugins (that is a
  real update of the owner's tools; done 2026-11-20 at the owner's request) and `AppUpdater.CheckAsync`
  against the real repository. The silent install was verified by running `AppInstall.Script` with a
  stand-in process id and a newer MSI: the installed exe went 0.0.2 → 0.0.4, one product registered.
  A render must not call `StartupAsync` carelessly: it starts the background updates.
- **Trap: a headless render of `MainWindow` uses the real `%APPDATA%/AgentFactory` (settings, tasks, runs).**
  Closing the window saves settings, and one render replaced the owner's repository path with a demo path.
  **Set `AGENTFACTORY_DATA_DIR` to a scratch folder for every render or harness run** (since 2026-11-20); the
  session-management render seeded its own old-style settings.json there to check the migration.
