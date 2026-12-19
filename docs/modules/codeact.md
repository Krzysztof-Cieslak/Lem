# Module spec: the CodeAct strategy (`src/Lem.CodeAct`)

Spec: §4.3–4.5 (functions, machines, strategies, turn results), §5 (sessions, steering at step
boundaries, prompt = pure render), §6.5 (kernel behaviour: host bridge, finishing, activity), §6.9
(action surfaces), §6.10 (example cells), §10 (models), §13 (grants), §15 (variants), §18 (egress,
sandbox, guardrails).
Tasks: T127, T127b (grants), T128 (crash recovery), T206 (steering, compaction), T143 (background jobs), T155 (the time budget). Builds on [sessions.md](sessions.md) (the turn-runner boundary),
[prompt.md](prompt.md) (the render and context events), [models.md](models.md) (`ILlm`),
[interpreters.md](interpreters.md) (the bridge and kernels), [kernel-protocol.md](kernel-protocol.md),
[egress.md](egress.md), [environments.md](environments.md) and [grants.md](grants.md).
Code: [`src/Lem.CodeAct`](../../src/Lem.CodeAct) (pure apart from the capabilities it is handed; the EFF
analyzers apply to every file).
Tests: `tests/Lem.CodeAct.Tests` and the `codeact-*` scenarios of the JIT-vs-native diff.

The CodeAct strategy runs a session's turns: it is the `TurnRunner` behind `SessionHost`. The model acts
by writing cells (code for a kernel that keeps its state across cells and turns) and, on the hybrid
surface, by calling a few direct tools; a turn ends only with a result the harness checked.

| Piece | Where |
|---|---|
| Variant slots and settings (`CodeActSlots`, `CodeActSettings`, the policies) | `Settings.fs` |
| Where context events live, and the merged history (`ContextLog`, `History`) | `ContextLog.fs` |
| The action surfaces as tools (`Tools`, `ToolAction`) | `Tools.fs` |
| The step journal (`StepEvent`, `StepCodecs`, `StepJournal`, `JournalWriter`) | `Journal.fs` |
| Crash recovery: the call in doubt, the decision card (kind `decision.outcomeUnknown`), its receipts (`Recovery`) | `Recovery.fs` |
| The agent's questions (`Questions`, kind `agent.question`; `Questions.kinds` has every kind turns use) | `Questions.fs` |
| The loop guard (`LoopGuard`) | `LoopGuard.fs` |
| What the model is told (`Instructions`: sections, notes) | `Instructions.fs` |
| Receipts (`Receipts`, `Reads`, `KernelNote`) | `Receipts.fs` |
| Kernels per session, the host's side of the protocol, `Ensure` (`SessionKernel`, `Interpreter`, `Hands`, `Watch`, `KernelJournal`) | `Kernels.fs` |
| Cells' values kept for `recall` (`Recall`: keep, restore, the `recall` binding) | `Recall.fs` |
| The hybrid tools over the bridge's bindings (`Hybrid`) | `Hybrid.fs` |
| What cells ask of the history: `history.compact`, `history.list`, `history.read`, `history.open` (`HistoryAsks`, `HistoryBindings`) | `History.fs` |
| What cells ask of the decision ledger: `ledger.relevant`, `check`, `open`, `ask`, `suggest`, `addFinding`, no settle (`LedgerHands` on the hands, `SessionLedger`, `LedgerBindings`; `ask` ends the turn through `SessionKernel.Await`; docs/modules/ledger.md) | `LedgerBindings.fs` |
| Background jobs: the hands' `Jobs`, their interpreter `LiveJobs`, notices (`JobNotices`), a session's jobs (`SessionJobs`) and the `jobs` bindings (`JobBindings`) | `Jobs.fs` |
| The turn runner (`CodeAct`, `CodeActConfig`) | `CodeAct.fs` |
| The sandbox's policy for the file bindings (`SandboxGuard`) | `SandboxGuard.fs` |
| Hands in an environment opened through `IEnvs` (`EnvHands`, `KernelPlan`) | `Environment.fs` |
| Command lines split as sh and PowerShell split them (`ShellSyntax`, `CommandLine`); one simple command's words (`ShellSyntax.words`: `shell.run`'s plain searches) | `ShellSyntax.fs` |
| Host calls as grants, the guard's slots and settings (`Permissions`, `GrantSlots`, `GrantSettings`) | `Permissions.fs` |
| The grants guard (`GrantGuard`, `GrantSetup`) | `GrantGuard.fs` |

## Composition

```fsharp
let codeact =
    CodeAct.create
        { Sessions = SessionLog.typed store.Log      // the session events
          Contexts = ContextLog.typed store.Log      // the context events, same store
          Steps    = StepJournal.typed store.Log     // the step journal, same store
          Blobs    = Some blobs                      // the host's blob store (large kept values)
          Profile  = fun profileId -> …              // the variants of a turn's profile
          Hands    = fun turn -> …                   // the session's environment and interpreter
          Catalog  = fun modelRef -> …  }            // ModelInfo, for the render's cache mapping
let! host = SessionHost.create sessions snapshots codeact.Runner
                { SessionSettings.defaults with Kinds = Questions.kinds }
```

- The turn runs in the host's environment `'R` (`IClock`, `IScopeWith`, `ILlm`: the `Llm` that
  `ModelAccess.llm` makes, so every request passes the model-egress hooks). Kernels and bindings run in
  the hands' environment `'K` (`IShell`, `IFs`, `IFsOps`, `IClock`, `IScopeWith`): envd's capability
  records through `EnvClient` (`EnvHands.ofHandle` over an `EnvHandle` from `IEnvs.Open`), or the local
  ones in embedded mode.
- In an environment, the session's processes and kernels run in its sandbox under the agent's
  overrides (`KernelPlan.Sandbox`, e.g. a reviewer's read-only workspace), and `SandboxGuard` checks
  every host call of the file bindings against the same policy before the plan's guard
  ([sandbox.md](sandbox.md)). The sandbox is opt-in (T137: the host's `sandbox.driver` is `none` by
  default): without one, processes run with the user's rights, and the bindings keep only to the
  policy's denied and read-only paths; their other writes outside the workspace ask, as a command's
  do (T151, sandbox.md "Agents: overrides and the bindings"). `Hands.Sandbox` is the policy when a
  driver confines them (`None` otherwise): the prompt
  describes it, and approval modes (T134) can read whether commands are confined.
- The session host must know the kinds `agent.question` and `decision.outcomeUnknown` (`Questions.kinds`),
  and the host's registry the slots a turn reads (`CodeActSlots.read`: the core's, the render's, content
  exclusions', the strategy's and its grants guard's). Both are the composition root's (`src/Lem.Host`).
- The composition root (`src/Lem.Host`) attaches the grants guard to each turn's hands
  (`GrantGuard.attach` with `GrantSetup.create grants sessions turn (GrantSettings.ofVariants
  variants)`, the variants of the turn's profile): without it, nothing asks the grants log. `lem run`
  puts the run's grant requests to the person at the terminal ([host.md](host.md)); without one it
  withdraws them, and the call fails "not answered". Requests are keyed by the turn and the call, so a
  later turn (a later run) asks again: no answer, or a person's "once", is final only for its call.
- `codeact.Close()` closes every session's kernel when the host stops.
- The composition root owns the environments' background jobs (`LiveJobs`, below "Background jobs"):
  it gives each turn's hands `Jobs = liveJobs.Jobs`, tells the session host when a job ends
  (`SessionHost.send … (JobNotices.key job) JobNotices.by (Command.NotifyJob …)`), closes them when the
  host stops, and, when it starts, tells every session that waits for jobs that they were lost
  (`JobNotices.lostAll`).

## A turn

Each step:

1. **Boundary** (`TurnContext.Boundary step`): steers that arrived are delivered to the turn and enter the
   history here, never in the middle of a step.
2. **History**: the session's events and its context events, merged (below), folded by
   `Transcript.ofItems`.
3. **Frame**: the prefix's sections (instructions, the surface's tools, the interpreter's prompt with the
   bridge's declarations, both in the turn's prompt style (below, "Prompt style"), and, when a driver
   confines the hands' processes, the sandbox's description:
   `Instructions.sandbox` of `Hands.Sandbox`, [sandbox.md](sandbox.md) "In the host") through
   `Transcript.reconcile`: recorded once (`Framed`), later changes as `Updated` at the end of the
   history.
4. **Budgets** (`codeact.budget.steps`, `codeact.budget.tokens`, `codeact.budget.seconds`): over budget,
   the turn asks the user to go on (a question, below). With a time budget the turn's clock is read here
   (below, "The time budget").
5. **Compaction** (below): a summary prepared during the last step is recorded first; otherwise the
   history is compacted now if a cell asked, the window filled during the last reply, or the prompt reached
   the threshold.
6. **Render and request**: `Render.render` with the notes for this call (`Live.Notes`), then
   `Render.request` with the template (the model of `model.role.main`, the surface's tools,
   `codeact.maxOutputTokens`) and the catalog's caching caps.
7. **Model call** through `ILlm`, folded with `ChatAggregate` (the policies below). A request that
   overflows the window is compacted and sent again, once a step.
8. **Reply**: recorded (`Replied`) with the suffix its prompt ended with (`Shown`) and what the call
   used (`Used`: the request's model, the response's usage, the catalog's context window, and the
   cost at the catalog's prices).
9. **Actions**: every tool call in order, each journaled before it runs (`callStarted`, after a workspace
   snapshot for the step's first; "Crash recovery" below) and answered by a receipt (`Returned`) before
   the next call (with the files it changed: "Changed files" below), also calls that did not run (invalid arguments, an unknown tool, calls after an
   accepted `finish`).
   When the reply's prompt reached the threshold, the summary is prepared beside them (below).
10. **Ending**: an accepted `finish` ends the turn with its result; otherwise the loop guard, the length
    and text-only policies decide whether the turn goes on. A summary prepared during the last step, or
    asked for by its last cell, is recorded before the turn ends, so the next turn starts compacted.

**Steering and queueing** (spec §5, [sessions.md](sessions.md#prompts-steer-and-queue-spec-5-192)): a steer
that arrives while a turn runs waits in the session's inbox until the next step boundary, so the model
reads it after every result of the step's reply (a tool call is always followed by its result) and before
its next call; a queued prompt waits for the turn to end and starts a turn of its own. Steps never stop
in the middle for a steer: an interrupt is the control path. (A grant request a call waits on is
withdrawn when a steer arrives: below, "Grants".)

A turn ends only with a `TurnResult` (spec §4.5): `Done` from a cell's `finish`, `NeedInput` on a
question the strategy opened, or the `Error` of a policy (`FailTurn`: the session records the reason).

### The context log

Context events (frames, replies, receipts; prompt.md) live in the stream `context/<session>` of the host's
event store, version 1 of their JSON (`ContextCodecs.event`). The strategy is their only writer, one turn
at a time per session. **A context event's place in the history is its envelope's `Cause`**: the last
event of the session's stream when it was recorded. `ContextLog.merge` puts each context event after that
session event, in the context stream's order. Session events appended meanwhile (a steer, an answer)
only wait in the inbox until a boundary delivers them, so the merged order is the order the model saw
them. A fork's history is its parent's items up to the fork point, then its own (`ContextLog.load`).

Keys derive from the turn's start event and the step: `<session>#<seq>/step/<n>/frame`, `/reply`,
`/receipt/<k>`; a retried append is deduplicated.

## Action surfaces (spec §6.9)

`agent.actionSurface` (`cells-only` | `hybrid`; both ship, the default is provisional until T218):

| Surface | Tools |
|---|---|
| `cells-only` | `cell {code, texts?}`: a cell for the session's kernel |
| `hybrid` | `cell`, and `read {path, offset?, limit?}`, `edit {path, old, new, all?}`, `bash {command, timeoutMs?}` |

- **Texts** (T140): `cell`'s optional `texts` is an object from names to strings, e.g.
  `{"code": "// intent: add the native layer\nawait lem.fs.write(\"src/X.fs\", posix)", "texts": {"posix": "module …"}}`.
  File bodies, commit messages, patches and a command's input go there instead of into the code, so
  backticks and `${` need no escaping (in the dogfooding sessions they ended TypeScript template literals,
  and the model's workarounds changed the text).
  - Names are identifiers (`[A-Za-z_][A-Za-z0-9_]*`, at most 64 characters), never the bridge's global or
    `Out`, at most 32 of them (`Tools.checkName`, `Tools.MaxTexts`): other names do not decode, and the
    receipt names each (`$.texts["1x"]: "1x" is not a name …`); nothing starts.
  - `texts` sent as a JSON string that holds the object of strings, perhaps followed by one `}`, decodes
    as that object (T153): in the Harbor runs a model sent `"texts": "{\"py\": \"…\"}}"` (the arguments'
    own closing brace inside the string), was refused, and sent the whole 6 KB file again, five times.
    Its names are checked as an object's are; any other string is refused as before (`$.texts: expected
    object, got string`). Only decoding is lenient: the schema and the descriptions are unchanged (no new
    version of the tools), so it holds for every version and in replay alike.
  - Before `cell/run`, in the action `runAction` journaled, each text is bound with `value/decode` as an
    inline string (`CellTexts.bind`), up to `values.argumentMaxBytes` of JSON each, as a host call's
    argument. A name the kernel refuses (`invalidName`: a reserved word of its language, one of its own
    globals) fails the cell before its code runs, and the receipt says which text and why
    (`Receipts.unbound`, after a new kernel's note).
  - Texts are part of the call's arguments: the reply (`Replied`) keeps them, the step journal's
    `callStarted` their fingerprint, and a cell run again after a crash (`rerun`) binds them again in its
    kernel. The receipt does not repeat them; values the cell passes on are journaled as host calls'
    arguments are (a bounded preview, a digest in the replay journal).
  - Bound names persist like a cell's declarations (until a later cell or text rebinds them). The bun-ts
    kernel declares them to its checker (`declare let posix: string`), so `codeact.cell.typeCheck`
    accepts cells that use them.

- **Slips refused before a cell runs** (T153): the bun-ts kernel refuses a cell with a line that starts
  with `[`, `(` or a template literal which JavaScript joins to the line before it (no semicolon is
  inserted there), as a `syntaxError` that names both lines and the `;` that ends the first; nothing runs
  (interpreters.md, "The kernel"). The receipt is a syntax error's (`SyntaxError (line 5, column 1): …`,
  then the line, then "Nothing ran."). It runs whether `codeact.cell.typeCheck` is on or not.

- **Finishing is the bridge's `finish`, called from a cell** (`await lem.finish(result)`), on both
  surfaces. A separate finish tool would make the model retype its evidence; from a cell the result is
  built from the values the cell holds (spec §6.5: evidence from values, never retyped). Spec §6.9's
  "one cell tool + finish" is that.
- Tools are made from codecs (`ToolSpec.ofCodec`), and their arguments decode with the same codecs: what
  does not decode is a receipt with the issues, and nothing runs.
- **Same capabilities.** `read`, `edit` and `bash` are host calls of the bridge's own bindings
  (`fs.read`, `fs.edit`, `shell.run`), through the same guard (`Hands.Guard`, and so the same grants),
  settings and content exclusions as cells' calls. `edit` is `fs.edit(path, {old, new, all})` (one
  implementation of edits by text, spec §6.8: the binding replaces the text and patches the lines that
  changed, checked against the digest it read, and its errors are `edit`'s), then, for a file in the
  workspace, a ranged `fs.read` of three lines around what changed for the receipt (outside the
  workspace that read would ask a person again, so the receipt shows the changed lines alone); `read`
  shows numbered lines as a `Piece.File` (they count as seen).
- **The edit guard** (spec §6.8, T204b; `edit.guard`: `off`, `warn` by default, `require`): a session's
  `SeenLines` holds the `SeenRanges` of the prompt the step sent (`Observe`, at each render) and gives the
  bindings their hooks (`CoreSettings.EditGuard`). An edit carries it at once, so the same action may edit
  again; what the guard warned of (text) and each edit (`Piece.Edit`) are appended to the action's receipt
  (`Take`), so the next render's `SeenRanges` carries the edits from the log, through replays, restarts and
  compaction alike. Cells and hybrid's `edit` are guarded the same way. Lines a change's `old` text covers
  whole count as seen without a read (T152, interpreters.md): in the Harbor runs most warnings were about
  lines the model had typed exactly as `old` (after seeing them as `t.text` or in a search), which said
  nothing new; what stays checked is lines matched in part and `all` replacements.
- **A conversation keeps the surface and the tools its frame recorded** (the `tools` section's version):
  tools come before the system prompt in providers' prefix checks, so changing them mid-conversation would
  break Anthropic's check on preserved thinking. A new surface applies to new sessions.
  - **A change to a tool's schema or description is a new version of the tools** (`Tools.Version`,
    `ToolSet`): the section's version is the surface's name for version 1 (`cells-only`, as frames
    recorded before T140) and `<surface>/<version>` after it (`cells-only/2`: `cell` with `texts`).
    `Tools.specs` renders every version exactly as it was (`tests/Lem.CodeAct.Tests/golden/tools-v1.json`
    is kept, never rewritten); a conversation framed with an older version keeps its tools, and one framed
    with a version this host does not know (a newer lem's) gets the current tools, as an `Updated` frame.
  - Arguments decode with the newest codecs, whose older versions are subsets: `texts` works in a
    conversation framed with version 1 too, although its `cell` tool does not declare it.

### Prompt style (spec §6.10; T146a)

`codeact.prompt.style` (`kernel-first` by default, or `concise`; `CodeActSettings.PromptStyle`, read
once per turn like every slot) chooses how much the prompt teaches working in the kernel. The
dogfooding sessions after T139–T143 still read files through the shell in most commands (`sed -n`,
`cat`, `head`, `tail`; most of them piped or chained) and printed the output, which gives no ranges, no
`matches` and nothing the edit guard counts as seen; `lem.repo.grep` was never mentioned.

- **The instructions** (`Instructions.text style`): `concise` is the text as it was before T146a, byte
  for byte (`golden/instructions-concise.md`). `kernel-first` says "work in steps you can check … one
  cell can take several steps" instead of "small steps", and adds a language-neutral **"Working in the
  kernel"** section with its reasons (`golden/instructions-kernel-first.md`): the kernel keeps values
  exactly while the context is re-read every step and retyped text costs output and goes wrong, so keep
  results in variables and pass them on by name; pass values on by name, not as text (T146c: a
  variable given straight to the next call, a file's text as a command's `stdin`, a search's matches to
  `fs.editRange`, what cells hold to `finish`, never goes through the context; what the model is shown
  is cut at a limit, a file read stays whole in its variable, a command's output beyond its own limit is
  cut in its result too and the cut result names where all of it is). The wording follows NOOA's: no
  "by reference" (the kernel and the host copy values; only handles and blob hashes are references),
  concrete moves instead; end a cell with what decides the next step; take known
  steps in one cell; read with `lem.fs.read` and a range of lines (numbered lines, a range `fs.editRange`
  takes, lines shown count as seen) rather than `sed -n`/`cat`/`head`/`tail`; search with
  `lem.repo.grep` (matches as ranges, filtered in the kernel) rather than `grep | head`, one command per
  `lem.shell.run`; change what was read or found with `lem.fs.editRange` rather than retyping old text.
  Plain wording with reasons, no "MUST": recent models over-apply loud rules.
- **The interpreter's prompt** is `provider.PromptPack style` (`Interpreter.Prompt style surface`): the
  pack says how in its language and shows it in examples (bun-ts: [interpreters.md](interpreters.md)).
- **Fixed per frame, not per conversation:** the instructions and the interpreter's prompt are frame
  sections, so the same profile gives the same frame at every step (nothing is recorded), and a profile
  with another style reaches a conversation once, as an `Updated` frame of those two sections (as any
  changed section does; tools stay what the frame recorded). Sessions framed before T146a get one such
  update when the default applies to them.
- **Comparing:** `bun scripts/cells.ts` over sessions of each style (docs/research/kernel-first-prompting.md
  §4.4); later an axis of T217's eval matrix.

## Kernels (spec §6.5)

One kernel per session (`SessionKernel`), started when the first cell needs it and kept across turns
and cells: it lives for the session unless it is killed (an interrupt's escalation), it dies, or the
host stops (T135).

- It is started in the hands' environment (`Hands.Env`, the host's scope), not the turn's: an RPC peer
  lives in the scope that connected it, and an interrupt cancels the turn's.
- Its process must not die with the thread that started it. bubblewrap's `--die-with-parent`
  (`PR_SET_PDEATHSIG`) ties a process to the *thread* that forked it, and thread-pool threads end after
  20 seconds idle: in a dogfooding session (T132) the kernel was killed (SIGKILL, exit code 137) between
  turns and while a cell waited for a person's grant, so every turn started a new kernel. The shell and
  terminal interpreters start every process on one thread that lives as long as the host or envd
  (`ProcessStarter` in `Lem.Effects.Live` and `Lem.Pty`; [envd.md](envd.md)).
- The bridge is `CoreBindings.all` with the turn's settings (`CoreSettings.Exclusions` from the session's
  variants, `codeact.output.maxChars` (what the model is shown) and `codeact.output.keepChars` (what a
  command's result keeps of each stream for cells, a million characters by default, T148); `Words`, how `shell.run` tells a plain search, from
  `ShellSyntax.words` in the hands' shell dialect; `Sandbox`, the hands' confining policy, which a
  search's matches are checked under), behind the running turn's `Hands.Guard` (`SessionKernel.Guard`,
  set before each action: hands are per turn, a kernel outlives the turn that started it); `finish`
  validates with the session's `Codecs.turnResult` and the turn's checks, and only from the running cell.
- **Interrupts** cancel the turn's scope. The cell runs shielded from it and is stopped in stages
  (`Kernel.interrupt`: `cell/cancel`, then a kill after `ExitGrace`), so a busy cell does not leave the
  kernel busy; the next turn waits until it stopped (one turn at a time uses a kernel). An interrupt that
  began runs to its end, also when the cell answers first: cut short, its `cell/cancel` would be cancelled
  or not depending on timing, which exact replay cannot follow (replay.md).
- **Restarts** (Jupyter semantics): a kernel that exited or was killed is dropped; the next cell starts a
  new one (fresh owned directories per launch, numbered on from the journal's `KernelLaunched`, also
  after the host restarted) and its receipt says that names from earlier cells are gone, why, and which
  values came back (below, "Kept values and `recall`").
- **Every restart is logged with its reason.** How a kernel ended (`KernelEnd`) is journaled as
  `kernelEnded` before the launch that replaces it: when a cell finds it gone (during the cell or after
  it: its exit code and the end of its standard error), when the host kills it (`killed`), when its launch
  failed (`notStarted`), or, at the first launch after the host restarted, `hostStopped` unless the
  journal already says how it ended. `KernelEnds.describe` puts it in words (an exit code above 128 is
  the signal that ended it, except on Windows: `was killed by signal 9 (SIGKILL)`):
  - the cell whose kernel ended: `The cell did not complete: the kernel was killed by signal 9 (SIGKILL).
    The next cell starts a new kernel: …`;
  - the next cell's receipt starts with `[A new kernel started for this cell (the previous kernel …):
    names from earlier cells are gone …]`, and carries `Receipt.Restarted` (`{launch, reason}`) for
    people: the TUI shows `↻ new kernel: <reason>; names from earlier cells are gone` under the call, and
    `lem run` an activity line (`  ↻ new kernel  …`). A receipt with `Restarted` always starts with that
    note (a rerun's line comes after it), so clients drop its first piece from what they show.
- Each cell is `t<turn>-s<step>-<k>` (`-<attempt>` when people chose to run it again after a crash), with
  its `// intent:` line, `codeact.cell.timeoutMs` (at most what is left of the turn's time budget, below,
  "The time budget"), and `check` when `codeact.cell.typeCheck` is on and the kernel handles
  `cell/check`. Its receipt names its value `Out["<cell>"]`.
- **The cell's wall time (T304k).** A cell blocked in `lem.workflow.run` or `lem.agents.*` once waited for ever: its own clock stops during host calls, and nothing bounded those. Now:
  - `codeact.cell.wallMs` (1800000) bounds a cell's elapsed time, host calls included. The cell tool's optional `timeoutMs` (tools version 3; versions 1 and 2 keep their schemas) overrides it and raises the cell's own time when larger, capped by `codeact.cell.maxTimeoutMs` (7200000; `CellWall.asked`, `CellWall.ms`, `CellWall.ownMs`); the turn's time budget caps both.
  - `SessionKernel.Run` waits for one delay to the deadline on the hands' clock (journaled, so replay cancels it where the recording did). A call of the cell entering the guard cancels the delay; once no call of the cell is in the guard, it is armed again with what is left. The time the delay ran counts, and so does the stretch in the guard if it was shorter than `CellWall.SliceMs` (5 s); a stretch of 5 s or more (a person was asked for a grant or approval) does not count. The decision comes only from journaled delays and clock readings, never from which flow got somewhere first. A cell waiting on a run journals one delay; each time a host call passes the guard adds a delay and a few clock readings. It waits once per call that entered the guard (one that enters while no delay is armed cancels the next at once, `RunningCell.Pending`) and once more, also when the cell stopped meanwhile (then without waiting), so the journaled calls depend on what the cell did, not on whether a call or the cell's answer came first. Requests that the runs a cell waits for open (a workflow's gate, an agent's grant) do not pause it.
  - When it runs out the host stops the cell as an interrupt does (`Kernel.interrupt`); the kernel cancels its host calls. The outcome becomes `timedOut` (`CellRecord.WallOut`), and the receipt says the wall time ran out (while the cell waited on host calls when some ran then, `CellRecord.WallInCalls`; else its own work outlasted a small `timeoutMs`) and names the runs that go on. When the turn's time budget cut the wall time it says so as for the own time (`TimeBudget.stopped`), and with no host calls running then that is all it says: both clocks then stop the cell at the same moment, and whichever comes first, the receipt reads the same. The runs come from `Agents.Abandon` (journaled `Runs.Abandon`): the host's agents mark the runs the session's calls still wait for as watched (`WatchRun`, recorded before it answers, so the next step may end `waiting` on them, `Ensure.runs`).
  - The host's `workflow.run` and `agents.*` wait for their run with the host call's cancellation; cancelled (wall time, interrupt, a dead kernel), they stop waiting, the run goes on, the session watches it, and a watcher in the run host's environment sends `NotifyRunEnded` when it ends. They no longer hold a kernel's connection open while it closes.
- **The cell timeout and approval waits (T141).** In dogfooding (T132) cells were stopped at the
  600-second timeout while a host call waited for a person to approve `strace`, and the receipt said
  only "timed out". Now no wait for a person counts against a cell:
  - the kernel counts only the cell's own time (`timeoutMs`, kernel-protocol.md): its clock stops while
    any host call of the cell is in flight, guard and binding alike;
  - the host bounds the cell's commands instead (`CellCommands`): `shell.run` and `jobs.wait` (T143: a
    wait for a process is the cell's time, not a person's) from the running cell run for at most what is
    left of `codeact.cell.timeoutMs` after the cell's earlier commands and waits (their `timeoutMs`
    option is added, or lowered when longer; the step journal shows a command's bound). A wait that
    reaches it gives the job's status (`running`), not an error. Their time
    is measured around the binding, after the grants guard answered, on the hands' clock (recorded:
    replay gives the same bounds). Once the commands used it up, the next one is refused before it
    runs: `failed` with code `cellTimeout` and a message saying to run it in a cell of its own. A cell
    looping over commands therefore still ends: at most twice the timeout, plus the time people take;
  - an interrupt still stops a cell at once, waiting or not.

  The host never signals the kernel from the guard (a `cell/hold` notification was planned and
  dropped): replay answers the guard from one journal entry (`Hands.Guard`) without running it, so the
  notification would be missing there and the kernel's input would diverge.

### The working directory (spec §6.5; T147)

A session's kernel has a working directory (`SessionKernel.WorkingDir`): a directory inside the
workspace, relative to it (`.`: the workspace itself). Cells set it with `lem.cd(path?)` (the `cd`
binding: `path` relative to the current one; a directory inside the workspace, else
`outsideWorkspace`, `notADirectory` or `notFound`; no path: the workspace again) and read it with
`lem.cwd()`. It lasts across cells and turns while the kernel lives; each launch starts in the
workspace, and the first receipt of a new kernel says which directory it dropped
(`ShownIn.afterRestart`).

- **One rewrite, before both guards** (`WorkingDir.rewrite`, pure): `SessionKernel.Call` turns the
  path arguments of the core bindings (`fs.*`'s path, `fs.editRange`'s range, `fs.patch`'s patches,
  `repo.grep`/`repo.files`'s `options.path`, `shell.run`/`jobs.start`'s `options.cwd`,
  `context.pinFile`'s path, `cd`'s path) into the workspace's, and fills in the working directory
  where they default to the workspace (commands run in it, searches walk it, `fs.list` lists it).
  The grants guard, the sandbox guard, the binding, the step journal and replay all see the
  rewritten call, so they check and record the real path. With the workspace as the working
  directory, calls are unchanged.
- **Results relative to it** (`WorkingDir.present`): the paths a core binding's result shows (`path`
  members at any depth, `repo.files`'s `files`, a failure's data such as a stale range) are relative
  to the working directory (`../x` for a workspace path outside it; absolute outside the
  workspace), so a path or a range a binding gave goes back as it is. After a `cd`, earlier relative
  paths are relative to the old directory, as in a shell: a range kept from before resolves in the
  new one, where at worst its file is missing or its lines differ (`stale`), never another file
  edited.
- **The host keeps the workspace's paths.** `Reads` (provenance) come from the rewritten result; a
  cell's `Returned` keeps the digest of what the cell got and the directory of its call, and file
  pieces of the receipt (and of direct tools') are keyed on the workspace's path (`ShownIn.keys`,
  `ShownIn.apply`), so content exclusions, seen ranges (the edit guard) and blocks see the real file;
  `FileView.Shown` holds the path as the model named it, which the header shows.
- **The model is told**: a cell's receipt starts with `[cwd: <dir>]` while the directory is not the
  workspace; the declarations say paths are relative to the working directory, and the kernel-first
  prompt says how `cd` sets it. Direct tools (`read`, `edit`, `bash`) follow it too; only cells set
  it, so a conversation that never uses cells never has one.

### `Ensure` (spec §4.3, §4.5)

A result is decoded by `Lem.Sessions.Codecs.turnResult`, then checked (`Ensure.all`):

| Check | Refuses |
|---|---|
| `summary` | a `done` whose summary is blank |
| `evidence` (`codeact.finish.evidence = required`) | a `done` without evidence |
| `requests` | a `needInput` naming a request that is not open as input (the session would wait for nothing) |
| `jobs` | a `waiting` on a job that is not one of the session's, or that ended already as far as the strategy knows (`SessionJobs.Check`: the session would wait forever) |

A refused `finish` throws in the cell with the issues (`finishRejected`); the model fixes the result and
finishes again.

### Background jobs (spec §5, §6.5; T143, T145)

Work that runs while the agent does something else, or longer than a cell (watches such as `gh pr checks
--watch`, servers, long test suites), runs as background jobs instead of `&`, `nohup` or sleep loops: a
cell starts one and goes on, and a turn that needs it to end ends `waiting` on it. A build or test run the
model waits for right away is a `shell.run` with a timeout, not a job and a `jobs.wait` (the kernel-first
prompt says so; `concise` keeps its old bullet: dogfooding found 19 of 19 jobs of a session waited for in
the cell that started them).

| Binding | Does |
|---|---|
| `jobs.start(command, {name?, cwd?, stdin?})` | starts the command line with the environment's shell, as `shell.run` runs it (sandboxed, the commands' variables), and returns `Job {id, name, command}` at once; ids are `j1`, `j2`, … in the session |
| `jobs.list()` | the session's jobs this host started, as `JobStatus` (`state`: `running`, `exited`, `killed` or `failed`, `exitCode`, `reason`, `bytes`) |
| `jobs.status(id)` | one job's status; a job that ran before the host restarted fails `lost` (or `gone`), an unknown one `notFound` |
| `jobs.output(id, {from?, maxChars?})` | `JobOutput {text, from, next, bytes, running}`: stdout and stderr together as they arrived, from a byte offset (by default the last `maxChars`, `codeact.output.maxChars`), never cutting a character; `next` is where to read on. A job keeps its last megabyte (`Jobs.RetainBytes`): an older offset reads from the first byte kept |
| `jobs.wait(id, {timeoutMs?})` | the status once the job ended or the wait timed out; bounded by the cell's timeout (above) |
| `jobs.kill(id)` | stops the job and what it started; its status (`killed`) |

- **The environment's side** is a capability of the hands, `Hands.Jobs` (`Jobs<'K>`: data in and out,
  like `Hands.Guard`). `LiveJobs` is its interpreter: it starts each job with the shell of the
  environment the call runs in (the hands' sandboxed one), reads its output until it ends, keeps its last
  megabyte, and tells the session when the job ends on its own (`JobNotices.ended`: how, e.g.
  `` `dotnet test` exited with code 1 after printing 2048 bytes. ``, on the first line, then its last ten
  lines and how to read more), as `Command.NotifyJob` keyed `jobs/<id>/ended`. A job `jobs.kill` stopped
  sends no notice (the cell saw its end). Jobs live as long as the host: `LiveJobs.Close` kills them
  without notices. Reattaching to envd's processes after a restart is later work.
- **Notices reach turns through the session** (sessions.md): a running turn reads `Job j1 finished: …` at
  its next step boundary, like a steer; a turn that ended `waiting` resumes once every job it named ended
  (the notice is the next turn's input); a job that ends while the session is idle and waits for nothing
  starts a turn with its notice, like any input, so the prompt says to kill jobs no longer needed.
- **An end the cell saw is not told twice** (T145). A `jobs.wait`, `status`, `list` or `kill` answer that
  says a job ended (exited, killed, failed) is noted on the running action (`RunningAction.SawEnd`, from
  the answer alone, which a recording journals), and its receipt names the job (`Receipt.JobsEnded`:
  ids in the order the jobs started, the newest `Receipt.MaxJobs`, never in the order concurrent answers
  came). The session still records the notice and people see it (the TUI, `lem run`), but the render
  leaves it out of the prompt when a receipt before its delivery named the job (prompt.md, "The
  render"): between steps it is omitted; at a turn's start, where it may be the turn's only input (a cell
  waited for the job and finished the turn before the notice came, so the notice starts the next turn),
  it shows as its first line, `` Job j1 finished: `make` exited with code 0 after printing 2048 bytes. ``,
  so a turn never starts with nothing new. The session machine and `LiveJobs` do not change: the decision is
  the render's, from the log before the delivery, so earlier prompts never change and replay agrees.
- **The strategy's side** (`SessionJobs`, one per session): ids are numbered on from the step journal,
  read once per host process at a session's first turn (`Prepare`). The strategy learns of an end only
  from data a recording journals: what a cell's `jobs.*` call answered (`Observe`), a job's notice among
  a turn's inputs (`Delivered`, at its start and each boundary), or the journal after a restart
  (`Orphans`). Never from a process's timing, so a recorded session replays exactly (replay.md).
- **Journal** (step events, kept in `golden/step-events-jobs-v1.jsonl`): `jobStarted {job, name, command,
  cwd, call}` before the process starts; `jobEnded {job, how, bytes}` when the strategy learns it:
  `exited`, `killed` or `failed` from a cell's answer, `reported` (the notice's note) from a turn's
  inputs, `lost` after a restart.
- **A host restart.** No job survives its host. A host that starts sends `JobNotices.lostAll` to sessions
  waiting for jobs (keyed like the jobs' own notices, so a notice sent before the crash wins): they go on
  with `Job j1 finished: lost: …`. At a session's first turn in a host process, jobs the journal started
  and never ended are journaled `lost` (or `reported`, when the session's log has their notice), and the
  model's next call carries a note naming those it was not told about.
- **Grants**: `jobs.start` needs what `shell.run` of the same command line needs (`Permissions.jobsStart`:
  each simple command, redirections, auto approvals, `codeact.grants.askCommands`). Its process runs in
  the sandbox as commands do, so `SandboxGuard` has no path of its own to check. `jobs.list`, `status`,
  `output` and `wait` only read: the step journal does not journal them as host calls (`kill` and `start`
  are).
- **Receipts** name the jobs an action started (`Receipt.Jobs`, for people, never rendered: the TUI's
  `▸ job j1 started  CI: gh pr checks --watch`, `lem run`'s `  ▸ job j1 started  …`), and the jobs whose
  end its calls saw (`Receipt.JobsEnded`, read by the render only to leave out their notices, above).

### Chosen variables in the prompt (T138)

`Hands.Variables` lists the variables a person chose for the environment's commands, by name, with why one is missing. `Instructions.variables` adds a `variables` section to the prefix (empty when there are none, like `sandbox`): which are set for commands (not for a cell's own process), that `gh` is authenticated when `GH_TOKEN` or `GITHUB_TOKEN` is, that credentials read as `[redacted NAME]`, and which were asked for and left out. `EnvHands.ofHandle` wraps the environment's client with `Redacting.client` below the recording taps. The journal's `HandsInfo.variables` keeps the list (absent when empty) so replay renders the same prompt.

## Receipts

Stable and bounded when made (`codeact.receipt.maxChars`), recorded through `ContextEvent.withhold`:

- **Cells**: what the cell printed, the value it ended with or its error (syntax, type, runtime,
  timeout, cancellation), the names it declared, whether its `finish` was accepted, a note when the
  kernel was new, a reminder when the `// intent:` line is missing, and a last line when the cell
  retyped what earlier receipts showed (the retyped-text hint, below). A cell that stopped early (an
  error, a timeout, a cancellation) lists the names it declared but never assigned apart (the kernel's
  `unassigned`): `Declared: tk, tl` and `Not assigned (the cell stopped first): c1`, so the model does
  not read an `undefined` name as a value next time. A timed-out or cancelled cell names each host call
  it stopped while the guard had it wait for a person (`CellRecord.Waiting`: calls the guard had not
  answered when the cell ended), e.g. `shell.run: strace -f ls (stopped while it waited for its
  approval)` (`Receipts.callTitle`: the binding and its first argument, cut at 120 characters); their
  requests are withdrawn (below, "Grants"). **Provenance:** the files the
  cell read through the bridge (`fs.read` calls attributed to its cell id) make the receipt a
  `Piece.Quote` with those sources: the egress hooks redact it, and the render withholds it, if one of
  them is excluded; it never counts as seen. What a command printed (`shell.run`) has no provenance
  (egress.md).
- **A cell's value** (T203a, `CellValue.ofValue`) shows from its JSON, the one `recall` keeps (so up to
  `codeact.recall.maxBytes`; beyond, or with recall off, the kernel's preview):
  - a string as its text (`Value of Out["…"] (string, N chars):`), cut in the middle at
    `codeact.output.maxChars` as printed output is;
  - what one of the cell's host calls returned, matched by the digest of its canonical JSON (the
    kernel tells the host nothing more, so this works for any kernel): `shell.run`'s `RunResult` as
    `bash` shows it (command, exit code or `timed out (killed)`, output, which a command cut at its
    timeout keeps up to where it was killed; cut at `codeact.output.maxChars` while the result keeps far
    more, all of it stored and named in the marker, T148), and for a plain search with `matches` (T142,
    interpreters.md) a last line on editing one: ``[2 matches, each a line checked against its file:
    `lem.fs.editRange(Out["t1-s2-1"].matches[0], text)` replaces the first one's line.]``;
    `fs.read`'s `FileText` as `read` shows it (numbered lines in a `Piece.File` from the line it
    starts at, so a ranged read counts exactly its lines as seen, and exclusions withhold them;
    within `codeact.read.maxLines` and `codeact.read.maxChars`: a read that does not fit (a file read
    whole may hold 2 MiB, T149) shows its head and its tail, half the bounds each, the lines left out and the `lem.fs.read(path, { lines })`
    that reads them, and for a whole Markdown file its headings (T203b, below),
    `fs.edit`'s and `fs.editRange`'s `Edited` as `edit` shows it (what changed, then each fresh range's
    lines as a `Piece.File`, up to `codeact.read.maxLines` lines in all), `fs.write` and `fs.patch` as
    the files written; `repo.grep`'s `GrepResult` (T202) as ripgrep prints it: a line of what it found
    (``the first 100 of 250 matches in 12 files for "retry"``), the matches as `path:line: text`
    (context lines `path-line- text`, groups apart with `--`), cut as output is, and a last line on
    editing one with `lem.fs.editRange(Out["…"].matches[0], text)`; `repo.files`'s `RepoFiles` as
    its count and the paths, one a line;
  - anything else as the kernel's preview, within `values.previewLimits` (4000 characters, 50 items, 4
    levels, 1000 characters per string).
- **A cell whose texts could not be bound** (T140): which text and why (`invalidName`, or over
  `values.argumentMaxBytes`), and that nothing ran. Receipts never repeat a cell's texts.
- **`read`**: a `Piece.File` (path, digest, the lines shown), numbered, within `codeact.read.maxLines`
  and `codeact.read.maxChars`. Without an offset or a limit, a file that does not fit shows as a cell's
  file value does (head, tail, the lines left out: "read them with offset n"); with one, the lines
  from the offset that fit, and where to read on.
- **Smart previews of files** (T203b, spec §6.7, `Receipts.headAndTail`): lines are counted with
  their number (8 characters each); a line longer than half `codeact.read.maxChars` is cut with its
  length (`… [50000 characters]`), so a minified file cannot fill the context. A Markdown file (`.md`,
  `.markdown`, `.mdx`) read whole and left out in part adds its ATX headings (`#` to `######`, outside
  fenced code) as a file piece of their lines, numbered, so the model reads the section it needs;
  over 80 headings, the deepest levels go first. Logs and data keep their plain cut and previews
  until sessions show they need more.
- **`edit`**: what changed, and the changed lines with three lines of context as a `Piece.File` of the
  new version (`Receipts.edited`, from the `Edited` result and the ranged read after it; without that
  read, each fresh range's lines).
- **`bash`**: the command, its exit code (or timeout) and its bounded output (a command cut at its
  timeout keeps what it printed). A plain search with `matches` ends with one line on editing one
  (`Receipts.ran`): with `edit` and its line as `old`, or from a cell, whose `lem.shell.run` gives the
  matches as ranges for `lem.fs.editRange` (`bash`'s own result never reaches a cell).
- **Refused host calls** (grants, below): `Refused: <why>` for a direct tool; in a cell, the error the
  kernel throws with code `denied` and the same reason, which the cell's receipt shows unless the cell
  catches it.

### The retyped-text hint (T146b)

A cell whose code and `texts` retype text that earlier receipts showed (a file's lines copied into a
string or an edit's `new` text, a command's output pasted back into a string) ends its receipt with one line
(`Retyped`, research [kernel-first-prompting.md](../research/kernel-first-prompting.md) §4.3), after the
edit guard's pieces:

```
[Hint: this cell retyped about 670 characters that Out["t1-s1-1"] already holds; use that value by name (or the variable that held it) instead of copying its text.]
```

- **When**: the retyped characters reach `codeact.hints.retypedChars` (200; 0 turns the hint off). Only
  runs of at least 100 characters count (`Retyped.MinRun`, or the threshold if it is lower): ids, paths
  and command lines run again are short; copied blocks are long.
- **Not an edit's old text** (T154): an edit by text must retype the text it replaces, so asking to use a
  value by name cannot be followed there. The literals that give the `old` texts of a cell's `fs.edit`
  changes (`old: "…"`, `'…'` or `` `…` ``, `"old": …`, literals joined with `+`) are left out of what is
  probed, and so are a text or a variable given as one (`old: name`, `{ old }`, with the literals the name
  is assigned), in any cell that calls `fs.edit` (`Retyped.editOld`, `Retyped.probed`). Everything else
  counts as before, `new` texts and `fs.editRange`'s text included. Finding them reads the code lexically
  (string literals in double, single or back quotes, `${…}`, comments, regular expressions; keys followed
  by `:`), as TypeScript and code of its shape write them, not with a parser: an `old` text built any other
  way still counts. In the Harbor runs of November 29, 84 of the 125 hints were on cells that call
  `fs.edit`; with T154, 49 of them get none, and 35 still do for text retyped beside the old ones (mostly
  `new` texts that keep unchanged lines, or new tests copied from existing ones).
- **Against what**: the receipts the step's prompt showed (`Retyped.shown` over the transcript the step
  rendered: what a collapse hid does not count, excluded files are withheld first, receipts of the cell's
  own step are not earlier), as the model read them: a file piece's lines without their numbers, `\r\n`
  as `\n`. Every cell action gets it, on both surfaces; a cell run again after a crash too (against the
  receipts before its step).
- **Naming**: in a cell's receipt, the text from its value's label on (`Value of Out["t1-s2-1"] …`, then
  the value's file or edit pieces, or a handle's preview) is that value; only a label naming a cell of
  the receipt's own turn and step counts, so printed text that looks like one names nothing. A value is
  named while the kernel holds it: a receipt with a new kernel (`Restarted`, or its note) keeps only the
  values its note says came back, and so does the hint of a cell that itself ran in a new kernel. Text
  from elsewhere (what a cell printed, a direct tool's result, a value since lost) is "an earlier result".
  A probe matches the newest receipt whose value holds it by name before any other; the hint lists at most
  three names, the most retyped first (`and n more`), and adds "an earlier result" when some text came from
  elsewhere.
- **Matching** is language-neutral: the code is probed (between the old texts left out) with the escapes
  most languages share decoded (`\n`, `\t`, `\r`, `\"`, `\'`, `` \` ``, `\\`, `\$`, `\/`), and each text as it
  is. Probes are windows of
  half the shortest run (at most 64 characters) every quarter window, hashed (Rabin-Karp) and looked up
  while each receipt's text is scanned once; probes with the same text share one lookup; matched windows
  that overlap make runs, whose ends are extended while the text agrees. The work is linear: the cell's
  first 262,144 characters (`Retyped.MaxProbedChars`, its code first) against the newest 4,194,304 characters
  of receipts (`Retyped.MaxShownChars`).
- **Recorded, never re-rendered**: the line is a `Piece.Text` of the receipt, computed from the log and the
  cell's input alone (no clock, no I/O), so replay gives the same receipt. It never quotes the text (only
  counts and `Out["…"]` names of cell ids), never blocks or fails the cell, and is not part of the loop
  guard's fingerprint.

## Policies (spec §4.5)

| Situation | Slot | Behaviour |
|---|---|---|
| A reply without a tool call | `codeact.policy.textOnly` = `nudge` (default) \| `ask` \| `done`; where its question goes: `codeact.questions` = `decision` (default) \| `request` (T301g, "Questions" below) | `nudge`: the next call carries a note on how a turn ends; a second such reply in the turn is a question. `ask`: a question at once. `done`: `Done` with the text as its summary, if it passes `Ensure` (else a question) |
| A reply cut at the output limit (`maxTokens`) | `codeact.policy.lengthCut` = `continue` \| `fail`, `codeact.policy.lengthRetries` (2) | its calls run if their arguments decode (a cut call does not), the next call says to go on in smaller steps; more cuts in a row than the retries fail the turn |
| An empty reply (no text, no call; reasoning alone counts as empty) and not refused | `codeact.policy.emptyRetries` (2) | asked for again, unrecorded (the same request); then the turn fails |
| A retryable model error (rate limit, overload, server, transport, invalid response) | `codeact.policy.modelRetries` (4), `codeact.policy.retryDelayMs` (1000) | retried after the provider's `Retry-After`, else a doubling delay (at most a minute) |
| The request does not fit (`contextOverflow`) | `codeact.compaction.mode` | compacted (the provider's limit, else the catalog's window) and sent again, once a step; with nothing to summarize, or mode `off`, the turn fails |
| The window filled while replying (`contextWindow`) | `codeact.compaction.mode` | the reply's calls run, and the next call compacts first (it fails the turn if it cannot); mode `off` fails the turn |
| Another model error (auth, quota, refusal, egress blocked, …) | — | the turn fails with the error |
| A reply that stops with `refusal` or `contentFilter` (T150), empty or not | `codeact.policy.refusalRetries` (2) | asked for again, unrecorded (the same request, after the retries' doubling delay), on a count of its own (never as an empty reply); still refused after the retries, the last reply is recorded and the turn fails at once, `the model refused to answer` (or `the provider's content filter stopped the model's reply`) and `: <its text>` when it wrote any; its calls, which the stop may have cut, do not run (each is answered `Not run`); no summary is prepared beside them |
| `pause` | — | the conversation is sent again |
| The same action with the same result, repeatedly | `codeact.loopGuard.repeats` (3; 0 off) | one fewer: a note warns the model; at the limit: a question (`loop`) |
| Steps or tokens used up | `codeact.budget.steps` (100), `codeact.budget.tokens` (none) | a question (`budget`); three steps before the limit a note says so |
| The time used up | `codeact.budget.seconds` (none) | a question (`budget`); every step says what is left (below, "The time budget") |

**Refusals** (T150). A refusal is the provider's answer to the conversation as it stands: sent again, the
same request is usually refused again (Anthropic's guidance: change the conversation first, or ask
another model). In the Harbor runs of November 29, 28 of 180 Terminal-Bench 2.0 trials ended "the model
gave 3 empty replies in a row" on refusals: of 65 repeats of a refused request, 62 were refused again,
and the 3 answered (in 3 trials) gave 2 passes. A repeat costs little (the same prompt, mostly cached
input, and a refusal writes next to nothing), so a refused reply is asked for again a bounded number of
times (`codeact.policy.refusalRetries`, 2), never as an empty reply and without recording the refused
ones. Still refused, it ends the turn at once, with a reason that says so: what `lem run --json` gives as
`ending.reason` and clients show on the result card; the next prompt (rephrased, or in a new session)
starts over. A refusal can also cut a reply mid-call (Harbor: a cell's code cut inside a string), which
is why its calls never run. A refused summary is asked for again the same way; still refused, it is no
summary. After a host restart between the reply and its receipts, recovery cannot tell a refused reply
(the stop is not recorded) and answers its calls `notRun` as for any halted step.

**Questions.** The strategy ends a turn `NeedInput [id]` on a request of kind `agent.question`
(`{question, reason}`, answered with text; reply as input, open across turns), opened through
`TurnContext.Open` with id `q-<turn>-<step>`. The answer is the next turn's input (`Request q-1-2 was
answered: …`). The loop guard fingerprints the tool, its canonical arguments and the receipt.

With `codeact.questions = decision` (T301g, the default) and a ledger in the hands (`Hands.Ledger`), the
question of a reply (reason `reply`) is a decision of the ledger instead, asked as `lem.ledger.ask` asks:
a `Text` decision in the session's scope keyed `question/<turn>/<step>` (`Questions.decision`; a turn
run again, or a host that restarted, asks the same one), its first line the question and all of it
(`MaxChars`) the context, anchored to the topics `agent-question` and the reason, `Origin.Session(session,
turn)`, called through the hands (`LedgerCall.Ask` keyed `<turn EventRef>/ledger/ask/question/…`, so a
recording journals it as `Ledger.Call` and replay answers it without a ledger), which opens its
`ledger.decision` request (`Delivery.askOpen`). The turn ends `NeedInput [decision/<id>]`; a person settles it
from the TUI's decision card or `lem ledger settle`. The next turn reads the settlement as it reads an
`agent.question`'s answer (`Request decision/<id> was answered: "<text>"`, the note after `Note:`): the
transcript knows the request from its payload's `reason` (`Transcript.Questions`). The loop guard's and
budgets' questions stay `agent.question` (operational stops, D2), as does every question with `request`,
without a ledger, or when the ledger refuses. The slot is read only when a ledger could take the question,
so recordings made before it replay unchanged. The turn ends on the decision only when it is open and this
turn asked it (its origin is `Origin.Session(session, turn)`); otherwise it asks with a request. The key prefix
`question/` is the strategy's: cells' `lem.ledger.open` and `lem.ledger.ask` refuse it (`reservedKey`). When the
ledger opens the decision but its session request cannot open now for a transient reason (`Delivery.askOpen`
gives `AskFailure.Stopped`: the session stopped; or the host's sessions have not started), the hands return
`LedgerError.AskPending(decision, reason)` (`ledger.ask-pending`, T301j, traced as the warning
`ledger.ask-pending`) and the turn still ends `NeedInput [decision/<id>]`, with no fallback: the decision's `Ask`
intent (the ledger's reactor) or `Delivery.recover` at the host's next start opens the request, keyed by the
decision's event, so it opens once. Until then the session holds no such request (it keeps only open ones), so it
goes idle; the settlement answers the request once it opens and starts the next turn. When the session refuses
the request (`AskFailure.Refused`: a deterministic refusal, which the reactor and `recover` meet too), the hands
return `Unavailable` and the question falls back to an `agent.question`, so it shows; the decision stays open
until a person discards it. The fallback is also for a question whose decision did not open (the ledger refused
it, or it is not this turn's), so no question is asked both ways.

### The time budget (spec §5; T155)

Harbor's Terminal-Bench runs (November 29) ran out of the task's time in 12 of 180 trials: the model
was never told the limit, asked for 30-minute command timeouts, and let cells run to the 600-second
cell timeout (one killed a dataset download two thirds through) until Harbor killed lem.
`codeact.budget.seconds` (none by default; `lem run --time-limit <duration>`, or the session layer through
`session/overrides`) gives a turn a time budget:

- **Where it counts from: the log.** The turn's `TurnStarted` time, as the session recorded it, plus the
  budget is its deadline (`TimeBudget.since`, pure, over the session's events; no clock reading, so a
  restarted host and replay find the same one). A turn that only job notices started, right after a
  turn that ended `Waiting` on jobs, resumes that turn's work and goes on with its time (`lem run` goes on
  through such turns: otherwise each would get the whole budget again); a turn a prompt, a steer or an
  answer started gets the whole budget.
- **What is left** is the deadline minus the turn's clock (journaled): read at each boundary, before the
  budget checks (the reading `Live.Now` then uses; without a budget the turn reads no clock there), and
  right before each cell or `bash` runs (after the kernel is acquired: a launch may install Bun).
- **What the model reads: a note at every step** (`Instructions.timeLeft`, `note:time`, last in the
  suffix with the other notes, recorded with the reply as `Shown`; the prefix and the cache are untouched):
  at the first step the budget and how to plan for it (timeouts within the time left, work that may take
  long as a background job checked between steps, finish before the time runs out, saying what is left),
  then `[Time: 12 min left of this turn's 20 min.]`; when little is left (a tenth of the budget, between
  one and five minutes: `TimeBudget.isShort`) it adds `Finish now: …`. Durations read in the unit that
  matters (`45 s`, `4 min 30 s`, `12 min`, `1 h 5 min`).
- **Cells and commands run for at most what is left**: a cell's `timeoutMs` is `codeact.cell.timeoutMs`
  or what is left, whichever is less, but at least five seconds (`TimeBudget.MinCellMs`: a finishing cell
  written after the deadline still runs); its commands and waits share it (above, T141), so they are cut
  too, and the step journal shows their bound. Hybrid's `bash` gets the same bound on its `timeoutMs`. A
  cell stopped at a timeout the budget cut ends its receipt with `[The cell's timeout was 4 min 30 s,
  cut to fit the turn's time budget.]`.
- **Time up**: the next boundary stops the turn as the other budgets do: a `budget` question, `The turn
  used its time budget (20 min). Reply to let the agent go on, or say what to do instead.` (`lem run`:
  exit code 3, the question printed). The answer starts a turn with the whole budget again.
- **Bounds.** Nothing interrupts a cell at the deadline (a race with the kernel that replay could not take
  again): the cut timeout stops it. A cell's own time counts apart from its commands' (T141), so a cell can
  still run up to twice what was left, and the model call that began before the deadline runs to its end:
  a caller with a hard limit leaves a margin (the Harbor agent does).

## Compaction (spec §5)

A conversation that fills the model's context window has its oldest part replaced by a summary the model
writes: a `Collapsed` context event ([prompt.md](prompt.md#compaction-compaction-t206), which has the
pure part: cuts, the summary request, the collapse). The originals stay in the logs; the frame (the prefix)
is never touched.

**When** (`codeact.compaction.mode`, read once per turn):

| Trigger | `auto` | `overflow` | `off` |
|---|---|---|---|
| A reply's prompt reached `codeact.compaction.threshold` (80%) of the window: the provider's `Usage.Input` and output, else the estimate | prepared in the background | — | — |
| The prompt about to be sent reached the threshold (estimated: `Tokens`) and nothing was prepared | compacted first | — | — |
| The request overflowed (`contextOverflow`), or the window filled during the last reply | compacted, sent again | same | the turn fails |
| A cell called `lem.history.compact(focus?)` | compacted before the next call | same | the binding refuses (`off`) |

- **The window** is the catalog's (`ModelInfo.Limits.Context`); on overflow the provider's limit, when it
  says. Without one, only overflow and cells' asks compact (the threshold needs a window).
- **The cut** (`Compaction.choose`): the latest that keeps `codeact.compaction.keep` (30%) of the window as
  it is, among those whose summary request leaves room for the summary
  (`codeact.compaction.summaryTokens`, 8192, plus 1024; at most half the window); failing that, the
  earliest that fits.
- **The summary request** is the conversation's own request up to the cut (the call that ended there, or
  this one), with its breakpoints, then the instruction (`Instructions.summarize`: what to keep, ids for
  `lem.recall`, and the cell's focus): same model, tools, tool choice and reasoning, so the provider's cache
  hits; only the output limit is the summary's. It goes through the turn's `ILlm` (`ModelAccess`: the
  egress hooks, recorded and replayed like every call). Only the reply's text counts; the model's retry,
  empty-reply and refusal policies apply, and a summary still refused after its retries (which may be cut)
  is no summary: the compaction fails with the refusal's reason.
- **Background preparation**: when a reply's prompt reached the threshold, the summary is asked for beside
  the step's actions (`Eff.both`, each in its flow); the next call records it first if it still applies.
  Nothing else waits on it until then. A summary that fails changes nothing: the threshold starts no other
  in the turn (overflow and asks still do), and a defect in it fails the summary, never the cell beside it.
- **Recorded** through the strategy's `record`, keyed `<turn start>/collapse/<k>`: one collapse per step at
  most from the threshold, another after an overflow. The summary is a `Quote` of the files its request
  quoted, so exclusions added later withhold it.
- **What the model sees afterwards**: `[Summary of an earlier part of this conversation:]` and the summary
  where the range began; pins hidden by the range show again; the frame and the cache key are unchanged.
  Replies after the range's start lose their reasoning (prompt.md's boundary; CodeAct requests no reasoning,
  so providers' checks on it do not apply).
- **Activity**: clients show a collapse as an activity line (the TUI's `◇ Compact`, `lem run`'s `◇ compacted`).

`lem.history.compact(focus?)` (`HistoryBindings.compact`, group `history`): the model asks for a compaction
before its next step, keeping `focus` in particular; it answers at once, and the next step compacts first
(if nothing is old enough yet, a note says so). Asks of an earlier turn are forgotten when a turn starts.

**Reading collapsed parts back** (T201b): the originals of a collapsed range stay in the context log, and
cells read them back. `lem.history.list()` gives each range (`r1`, `r2`, … in the order the collapses
were applied) with the entries it covers, its summary and its originals' length; `lem.history.read(range,
{from, maxChars})` gives the originals as text (`Originals.text`: inputs, replies' text and calls,
receipts, turn ends; files content exclusions keep from models withheld as the render does) from a
character offset, bounded (`codeact.outputChars` by default), with `next` to read on;
`lem.history.open(id)` gives a `HistoryRange` handle, which `history.read` takes as well as an id. They load
the session's log as the turn does.

**Pins** (spec §6.6, T201c): `lem.context.pin(name, value)` keeps a value in view at every later step as it
is now (a string as its text, data as JSON, a handle or blob by reference; at most `codeact.outputChars`
characters); `lem.context.pinFile(name, path, {lines})` keeps a live view of a workspace file (outside the
workspace or excluded is refused); `lem.context.unpin(name)`; `lem.context.pins()` gives each pin with its
characters and estimated tokens, file pins as their files are now. The bindings only ask (`ContextAsks`,
per session; asks of an earlier turn are dropped when a turn starts); the turn records them as
`Pinned`/`Unpinned` context events right after the cell's receipt, so the log's order is the order the
model saw. Before each call the turn reads the live-pinned files through the hands, as `fs.read` reads
them (`ContextBindings.readPinned`: content exclusions, the sandbox's policy; journaled for replay),
into `Live.Files`, and the `pins` view (prompt.md) shows them; a file that cannot be read, or is longer
than `codeact.outputChars` characters, shows as unavailable.

**Handles** (T201b): a session's handles come from per-session tables (`HandleTable`, one per kind), so
they resolve only in that session. A cell that ends with one shows it by reference (`Piece.Ref`:
`[handle Out["cell"]: HistoryRange] preview`, never its id). The journal keeps it by reference
(`KeptJson.Handle`); a new kernel gets it back as `Out[cell]` while the table has it (the host did not
restart: then it is gone), and `lem.recall` of it says it has no JSON form. Handle ids are random bytes from
the hands' `IIds`, journaled in the hands' lane, since they reach the kernel in the host's replies.

## Crash recovery (spec §5, §6.5, §12.1, §19.1)

When the host stops in the middle of a turn (a crash, a kill, an upgrade), nothing auto-resumes: the
session's actor recovers the turn (`Intent.RecoverTurn`, [sessions.md](sessions.md)) through the
runner's `Recover`. A call that started and has no receipt is **in doubt** (`OutcomeUnknown`): its side
effects may or may not have happened. The turn pauses on a decision for a person, with the evidence the
logs give, and goes on only with their answer. If nothing is in doubt (the host stopped during a model
call, or before a call started), the turn is abandoned as before and the session is held.

### The step journal

Journal before side effects. The strategy writes the stream `steps/<session>` of the host's event store
(version 1 of `StepCodecs.event`; `tests/Lem.CodeAct.Tests/golden/step-events-v1.jsonl` is what it wrote,
never regenerated), one entry at a time per session (`JournalWriter`), every entry keyed:

| Event | Written | Key (after `<turn start>/step/<n>/call/<k>/attempt/<a>`) |
|---|---|---|
| `callStarted {call, tool, cell?, intent?, fingerprint, snapshot?}` | before the call does anything | `/started` |
| `kernelLaunched {launch}` | before a kernel starts (key `kernel/<launch>`) | |
| `kernelEnded {launch, how}` | when the host learns how a kernel ended, before the next launch (key `kernel/<launch>/ended`); `how` is `exited {code?, stderr}`, `notStarted {reason}`, `killed` or `hostStopped` (T135; `golden/step-events-kernel-ended-v1.jsonl` is what it wrote first) | |
| `jobStarted {job, name, command, cwd?, call?}` | before a background job's process starts (key `jobs/<job>/started`; T143, `golden/step-events-jobs-v1.jsonl`) | |
| `jobEnded {job, how, bytes?}` | when the strategy learns how a job ended (key `jobs/<job>/ended`); `how` is `exited {code}`, `killed`, `failed {reason}`, `lost` or `reported {note}` ("Background jobs" above) | |
| `hostCallStarted {call, index, binding, args, approved?}` | before a host call of the running call runs (not the reads: `fs.read`, `fs.list`, `fs.stat`, `recall`, `jobs.list`, `status`, `output`, `wait`, and `ledger.relevant`, `ledger.check`); `approved`: how it ran that no grant in force allowed (auto approvals, a person's answer; T134, absent when none) | `/host/<i>` |
| `hostCallEnded {call, index, failed, summary}` | after it | `/host/<i>/ended` |
| `printed {call, text}` | as the running cell streams output (at most 64 entries and 16000 characters per call) | `/output/<j>` |
| `valueKept {call, cell, value, type}` / `valueLost {call, cell, type, reason}` | after a cell returned a value | `/value` |

- **A call's end is its receipt** (`Returned` in `context/<session>`); the journal does not repeat it, so
  there is no window between two writes. A call is in doubt exactly when it has a `callStarted` and no
  receipt.
- `call` is `{turn, step, index, id, attempt}`: the reply's tool call (its id is the model's) and which
  attempt at running it. `fingerprint` hashes the tool and its canonical arguments.
- `snapshot`: with `codeact.journal.snapshots` on and hands that have workspace snapshots
  (`Hands.Snapshots`, envd's shadow git), the workspace before the call: each step records it before its
  first action, and each action but `read` after it (T205a), so a call's `snapshot` is the workspace
  after the call before it. Journals before T205a have the step's snapshot on every call.

### Changed files

After every action but `read` (with snapshots on, as above), the strategy snapshots the workspace again
and diffs it against the snapshot before the action (`ChangedFiles`, T205a). The receipt keeps what
changed (`Receipt.Changed`: the first `Changed.MaxFiles` files in path order, `{path, kind}` with kind
`added`, `modified` or `deleted`, and the total), absent when nothing did, and ends with a line the
model reads: `Changed files: src/a.fs (modified), b.txt (added), and 3 more.` (at most
`ChangedFiles.MaxNamed` named). Files content exclusions cover are neither named nor counted
(egress.md). Equal trees skip the diff. A rerun after a crash shows the rerun's changes. The snapshot
after an action is the one before the next, so each receipt shows only its own action's changes, also
changes made by commands and the kernel that the bridge does not see; the snapshot calls are journaled
with the hands' (replay answers them), so sessions recorded before T205a replay with a divergence at
the first action (re-record them).
- Bounded: arguments and results 400 characters, output as above, values as below. Events stay small.

### Diffs and undo

T205b. Each call that changed the workspace journals the snapshot after it
(`StepEvent.CallChanged`, before its receipt); with its `CallStarted.Snapshot` that is what the agent
changed, so changes a person made between calls and turns are never the agent's (`AgentChanges.spans`).
`AgentChanges.files` gives each file the agent changed, from the snapshot before its first change to the
one after its last, with what that did to it; files it changed back are left out.

- **`lem.diff(options?)`** (`DiffBindings`, `Diffs.fs`): what changed in the workspace since the running
  turn's first recorded call (`since: "session"`: the session's), by anyone: a fresh snapshot against
  that one, `{ since, files, patch }`. Files content exclusions cover are neither named nor in the patch;
  `paths` narrows it (relative to the workspace). Read-only for the journal; allowed by the `fs.read`
  capability.
- **Two-phase undo** (`Undo`, spec §5): `Undo.preview` takes a snapshot and splits the agent's files of a
  turn (or of every turn) into those that go back (unchanged since the agent's last change) and those
  kept (changed again since, by a person or a later turn); files already as they were are left out, so a
  second undo finds nothing. `Undo.apply` previews again and goes on only if the workspace is still the
  tree the person previewed (`UndoError.Moved` otherwise), then restores each file as it was before the
  agent's first change of it (`Restore` with paths), and snapshots the result.
- The host serves both to clients: `session/changes` (the files, lines added and removed, the patch) and
  `session/undo` (without `expect` a preview, with the preview's tree the undo; `rejected` `moved` or
  `nothing`); the TUI's result card shows them (tui.md). The model is not told of an undo yet (Left for
  later).
- Snapshots are pruned by generation (envd.md, Limits): undo reaches only the kept ones.

### Activity

T205c. What a cell did, in words for people (spec §6.5), kept in its receipt as `Receipt.Activity`
(`ActivityLine`: a `kind` and a one-line `title`) and never rendered to the model; clients show it
(tui.md; `lem run`'s lines, `Activity.ofReceipt`).

- **Derived host-side** from every host call of the cell (`Activities.ofHostCall`), so bindings need no
  kernel-side wrappers: `fs.read` and `diff` give `read`; `repo.grep` gives `refs` (the pattern, its
  matches and files); `fs.write`, `fs.edit`, `fs.editRange` and `fs.patch` give `edit`; `shell.run` and
  `jobs.start` give `run`, or `test` for commands that run tests (with the exit, or `✗` and why);
  `agents.<name>` gives `agent` (its summary, or why it could not run). Other calls, and failed reads
  and edits, give none.
- **Reported by kernels** with `cell/activity` (`Activities.ofKernel`): any kind word (`review`,
  `applies`, …), lower-cased. Reports that come after the cell's result (late) are dropped.
- **Order**: by the order the calls began and reports came, not by when calls ended, so concurrent
  calls give the same lines in replay. At most `Receipt.MaxActivity` (32) lines are kept.
- **Sources**: a kernel's `read` activity with a `path` or `paths` detail (`Activities.readPaths`) adds
  those files to the receipt's sources, so content exclusions cover reads the bridge does not see
  (egress.md).

### Recovering a turn

`CodeAct.Runner.Recover` (`Recovery.find` over the context log and the journal, pure):

1. The turn's last reply; its calls without a receipt. The first with a `callStarted` (its latest
   attempt) is in doubt; those after it never started.
2. **Evidence**: the call (tool, cell, intent, its code or arguments), what it printed, its host calls
   (ended or running), and the workspace's changes since the call began (a new snapshot diffed against
   the call's `snapshot`; or why they are not known).
3. **The decision** (`Recovery.request`): a request of kind `decision.outcomeUnknown`, id
   `unknown-<call name>` (`-<attempt>` after the first), origin the turn, `ToOpener`, `Lifetime.Turn`.
   Its payload is a decision card (`OutcomeUnknownDecision`: `question`, `scope: "session"` (spec §12.3),
   `call`, `evidence`, `options`); the answer is `{option, note?}`, one of the options:

   | Option | The call's receipt |
   |---|---|
   | `completed` | what people decided, then the evidence; not an error |
   | `failed` | the same, an error: the model checks what it left behind |
   | `rerun` | the call runs again (attempt `a+1`, journaled like any call, cell `<name>-<a+1>`); its new result, after a line saying so |
   | `inspect` | the evidence, an error: the model looks at what it did before going on |
   | (withdrawn, `CancelRequest`) | "nobody decided", an error |

4. The turn **pauses**: it stays running and awaits the answer (`TurnContext.Await`). Steers wait in the
   inbox for the next boundary; an interrupt ends the turn (and withdraws the decision).
5. With the answer, the call gets its receipt (keyed as it would have been), the calls after it get
   "Not run: the host stopped before this call started.", and the turn goes on from the next step: the
   model's next request is the previous one plus these receipts (append-only).

- **Idempotent.** Every write is keyed by what it records: recovering again (the host stops again before
  the answer) re-opens nothing (`TurnContext.Open` with the same key returns the first opening) and
  waits for the same request. A rerun that is in doubt again is a new attempt with a request of its own.
- **Never re-runs by itself.** Only a person's `rerun` runs a call again.
- Not in scope of a decision: calls that never started (they did not run) and model calls (they have no
  side effects); both end as above.

#### Commands in doubt (T205d)

A command a journaled host call runs (`shell.run`, and so the hybrid `bash`) reports as it runs: the
kernel gives the binding a `CommandProgress` (`CoreBindings.shellRunWith`), which journals
`StepEvent.CommandOutput` under the host call's key: the process's id once spawned, then what it printed,
the first chunk at once and then at most every second, an interval that doubles every 16 reports up to a
minute (each report the tail, at most `CoreBindings.ProgressChars`, of what came since the last). So a
long command's journal grows slowly yet keeps its latest output, and a host that stops while it runs
loses at most an interval of it. The decision about the call in doubt shows, per host call, the process
(`HostCallSeen.Pid`: "it may still run") and the end of what it printed (`HostCallSeen.Output`, at most
`Recovery.CommandChars`); the TUI's card and `lem run`'s prompt show the commands that were running.
The process itself is not re-attached: no environment keeps processes past the host today (Left for later).

### Overflow (spec §6.6, T201a)

What is cut is stored, not lost. `shell.run` stores a cut stream (interpreters.md); CodeAct asks
kernels for all of a cut output (`overflowChars`: a third of `values.argumentMaxBytes`, in characters;
kernel-protocol.md) and stores it; and a cell's string or command result whose text its receipt cuts
to `codeact.outputChars` is stored before the receipt is made (`Receipts.valueBody`). Each goes to the
environment's blob store from the redacted text, and the marker line of the cut text names where (the
blob's file, else its hash); a command's result in a receipt also gets a line per stream it cut. The
grants guard's workplace lists the store's directory as readable (`Workplace.Readable`, from
`Hands.BlobRoot`, journaled in `HandsInfo.blobRoot`): `fs.read` there needs no grant, and a command's
path arguments and inputs there count as in the workspace (listed commands, auto approvals); writes
there are still writes outside the workspace.

### Kept values and `recall` (spec §6.5 "Durability")

The bun-ts kernel has no snapshots (`caps.snapshot = false`), so durability is Jupyter semantics plus
the journal: after a cell returns a value, the host asks the kernel to encode `Out[cell]`
(`value/encode`, at most `codeact.recall.maxBytes`) and journals its JSON, inline up to
`values.inlineMaxBytes`, in the host's blob store (`CodeActConfig.Blobs`) beyond. A value that cannot be
kept is journaled as lost with why (no JSON form, too large, a handle).

- A **new kernel** (after a kill, or after the host restarted) gets the latest `codeact.recall.restore`
  kept values back as `Out[cell]` (`recall`), and its first receipt lists them.
- **`lem.recall(id)`** (the `recall` binding, from cells): any kept value, by the cell's id or the id of the
  tool call that ran it; `notKept` with the reason otherwise.
- What comes back is JSON: names cells declared, functions, class instances, promises, open resources
  and handles are gone with their kernel.

## Grants (spec §13, §18; T127b)

Before a host call runs, from a cell or a direct tool alike, the turn's grants guard (`GrantGuard`,
attached to the hands by the composition root) asks the grants log ([grants.md](grants.md)) about
what the call needs. A guardrail, not a boundary: the sandbox (T113) is the boundary where a host turns
one on, and it is off by default (T137; Windows v1 has none): then the grants guard is the control
that stands between the agent and what the user's rights reach (spec §18).

**What a call needs** (`Permissions.needs`, pure: from the call's arguments and the workplace, never
the filesystem):

| Binding | Needs |
|---|---|
| `shell.run` | `shell.exec` for each simple command of the line (`ShellSyntax`, below), and `fs.write` for each file a redirection writes outside the workspace or to a protected path |
| `jobs.start` (T143) | what `shell.run` of the same line in the same working directory needs (`Permissions.jobsStart`) |
| `fs.write`, `fs.patch` | `fs.write` for each file outside the workspace or under `codeact.grants.protectedPaths` (default `.git` and the project's directory: hooks run code, configuration changes behaviour) |
| `fs.edit`, `fs.editRange` | as `fs.write` for the file, and `fs.read` for a file outside the workspace: their results (and a stale range's error) show its lines |
| `fs.read` | `fs.read` for a file outside the workspace (content leaves for the model) |
| network bindings | `net.connect host:port` for each endpoint (`Permissions.connects` with `Permissions.endpoint`); no core binding is one yet |
| others (`fs.list`, `fs.stat`, `jobs.status`, `jobs.kill`, …) | nothing: a binding that runs programs, writes, reads outside the workspace or connects must have a rule (`BindingRule`) |

Resources are canonical (`Resource.validate`): commands are their words joined by single spaces
(`ShellSyntax.resource`), paths in the workspace are workspace-relative, others absolute, all
`/`-separated with `..` resolved (with the OS's case rules, as content exclusions compare them). A path
grants cannot name (a UNC share) refuses the call. Symbolic links are not followed.

In an environment the file bindings' calls pass `SandboxGuard` first ([sandbox.md](sandbox.md)). Where
no driver confines (the default), it refuses only what the policy's own roots forbid (reads of
credentials and the data directory, writes to protected paths), so a binding's write outside the
workspace (`/tmp`, `/etc`) reaches this guard as a command's does (T151): asked, asked under auto
approvals too, run unasked under yolo approvals.

**Commands** are split by `ShellSyntax.parse` with the environment's shell (sh; PowerShell 7 on
Windows): lists (`;`, `&&`, `||`, `&`, newlines), pipelines, subshells and groups are flattened, and
command substitutions (`$(…)`, backquotes; `$(…)`, `@(…)`, `(…)` in PowerShell) are parts of their own,
before the command that holds them. Quotes and escapes are removed; nothing is expanded, so a word that
the shell expands (a parameter, a tilde, braces; a variable, splatting) is marked. Whatever it does not
follow is **opaque**, and the whole line is one `shell.exec` for a person: control flow, functions,
here-documents and here-strings, process substitutions, arithmetic, script blocks, hashtables, type
literals and member calls, `--%`, unclosed quotes, nesting deeper than 8, more than 256 commands; so is
a line that redirects to a name the shell expands, to a relative path after a `cd`, or that needs more
than 16 grants. A `cd` (and its PowerShell spellings) needs nothing itself; after a `cd` to a plain path
later commands may run in any directory the line may be in (subshells and groups are flattened, so a
`cd` in one may have been undone: the set only grows, and an argument is checked from each), and after
any other `cd` (alone, to `-`, with an option or an expansion) their working directory is unknown.

**Listed commands.** `codeact.grants.allowCommands` (privileged; default `pwd`, `ls`, `cat`, `head`,
`tail`, `wc`, `grep`, `echo`, `git status` and their PowerShell counterparts: commands that read, write
nothing and start no other program) run without a person when written plainly: no word the shell
expands, in a known working directory in the workspace, and no argument or input redirection (`<`)
that names a path outside it (an option with a path or `..` attached counts) or a file content
exclusions keep from models (`GrantSettings.Exclusions`, the turn's): what they print goes to the
model. Deny grants, policy rules and gates still apply: a
listed command is allowed only when nothing but "no grant applies" stands in the way.

**Deciding.** For each need, `Grants.check`: allowed, denied (the call fails `denied` with the reasons
and a reminder not to work around a denial), or a person must decide. Then, by `codeact.grants.mode`
(privileged):

| Mode | A call a person must decide |
|---|---|
| `ask` (default) | its requests are made at once (batched prompts), and the call waits for their answers |
| `auto` | as `ask`, with auto approvals on (below): commands written plainly in the workspace run unasked, sandbox or not |
| `deny` | refused at once, nothing recorded: unattended runs |
| `yolo` | with yolo approvals on (below): it runs unasked, whatever it reaches, sandbox or not; deny grants and policy still refuse |

- **What the guard says.** `Hands.Guard` gives `Ok` with the call's `Approval`s: each need that no
  grant in force allowed and how it ran (`auto`, or `person` with the request's key; listed commands
  and needs a grant covered are not repeated). `SessionKernel.Call` hands them to the step journal
  (`hostCallStarted.approved`, for audits) and to the running action, whose receipt keeps the first 16
  (`Receipt.Approvals`, for clients; the render never reads it, and it is written only when not empty).
  The replay journal's guard result carries them (`null` when there are none, as before).

- **Keys** derive from what asks: `<turn's start event>/<cell or tool call>/<action>/<digest of the
  resource>` (`GrantGuard.key`). A retried call is the same request with the same answer; the same
  command in another cell asks again (or is covered by a broader grant, e.g. answered for the session
  with a suggested pattern such as `npm run **`).
- **Requests** name the session (`Context.Session`), the repository when the composition root knows it
  (`GrantSetup.Repo`, the place: the file or the command's working directory), the turn's first
  sender as principal and the agent; their evidence says which turn and call asked
  (`asked by: session s1, turn 3, t3-s2-1`), the whole command line and why a line was not split.
  This is how the turn shows its pending requests: clients list them with `grants/pending` and
  `grants/subscribe` by session (T130); the grants log owns them, the session opens none.
- **Waiting**: the first denial or unanswered request refuses the call and withdraws the others. An
  **interrupt** cancels the wait (a cell's host call is cancelled with the cell) and withdraws the
  requests, with the reason "the call was cancelled: the turn was interrupted or its cell stopped". The
  wait never counts against the cell's timeout (above, "Kernels"), and a cell stopped while one of its
  calls waits names the call in its receipt. A **steer** that arrives while a call waits withdraws its requests too: the call fails
  ("a message from the user arrived"), and the steer comes at the next boundary. A request times out
  after `codeact.grants.timeoutMs` (the grants service closes it), and the call is refused.
- **A host that stops** mid-wait cancels the turn and so withdraws its requests; after a crash they stay
  pending in the grants log (durable) until answered, timed out or withdrawn: what happens to the turn
  is recovery's (T128).

### Approval modes (spec §13.3; T134)

Auto approvals run, without asking anyone and **sandbox or not**, a `shell.exec` need the rules leave
to "no grant applies" (deny grants, policy rules and gates first, as for listed commands) whose
command stays in the workspace as far as the guard can see (`GrantNeed.InWorkspace`): written plainly,
as listed commands must be (no word the shell expands, every directory it may run in inside the
workspace, no argument or input outside it or excluded from models), and not one of
`codeact.grants.askCommands`. This is opencode's experience: the agent's local commands run, what
reaches outside the workspace asks.

- **What still asks.** Writes outside the workspace or to protected paths (`fs.write`, also a
  redirection's), reads outside it (except the environment's blob store: below), network bindings (`net.connect`), opaque lines, commands with an
  expansion or a path outside the workspace, and `codeact.grants.askCommands` (privileged; matched
  ignoring case after leading assignments and wrappers such as `env`, `sudo`, `nohup`, `time`,
  `timeout`, `nice`, `xargs`, with the program's directory dropped): downloads and remote shells
  (`curl`, `wget`, `ssh`, `scp`, `rsync`, `nc`, …), git's remotes (`git clone|fetch|pull|push|ls-remote`),
  hosting CLIs (`gh`, `glab`), installs, adds and publishes of the package managers (npm, pnpm, yarn,
  Bun, pip, uv, Poetry, Cargo, Go, `dotnet add package|tool install|nuget push`, gem, Bundler, Homebrew,
  apt, apk, dnf, yum, snap, winget, Chocolatey, Scoop) and PowerShell's (`Invoke-WebRequest`,
  `Install-Module`, …), and a shell's inline command line (`sh -c`, `bash -c`, `pwsh -c`, `cmd /c`).
  First installs of components ask through the installer as always.
- **Opaque lines ask.** The guard cannot see whether one names a download or reads outside the
  workspace for the model, so a person judges it.
- **What it trusts without a sandbox** (the default since T137): the command's arguments stay in the
  workspace, but the program runs with the user's rights. A build, a test runner or a script the agent
  wrote can read the user's files, credentials included, and write anywhere the user can. Clients say
  so (`approvals: auto · unsandboxed`, `lem run`'s line), and only the host's config, the command line
  or a person turn the mode on.
- **A sandbox makes it stronger.** With a driver that confines (sandbox.md "Opt-in"), what an
  auto-approved command does is held to the environment's policy: writes to the workspace and the
  environment's own directories, credentials hidden. The same commands run unasked either way.
- **The network is the line.** Nothing closes it without a sandbox, and a confining sandbox leaves it
  open unless the environment's spec closes it: an auto-approved command can send what it reads. The
  ask list is a guardrail of known spellings, not a boundary (a script the agent wrote, or a cell's own
  `fetch`, reaches the network in any mode). Auto-approved commands with the network closed, and asking
  to open it, wait for the egress proxy (spec §18).
- **Where they hold** (`AutoApprovals.decide`, pure): the grants log's check of `approvals.auto` on the hands' driver
  (`GrantSetup.Sandbox`: the composition root's, from the environment's sandbox; `none` when nothing
  confines), in the session's context: a grant allows them (a person's, for the session, the host or a
  repository: the TUI's switch, `lem grants allow approvals.auto '*'`); a deny grant or policy forbids
  them; with no grant they follow the mode (`auto` and `yolo` on, `ask` and `deny` off); a policy that asks leaves
  them off. Policy forbids them everywhere with a deny rule on `*` (the host makes one from a policy
  file that forbids `auto` or pins the mode to another value: `AutoApprovals.policyRules`), or only
  unsandboxed with a deny rule on `none`.
- **Checked per call**, once and only when a need is in the workspace: a switch applies to the next
  command, also in the running turn. In `deny` mode with auto approvals on, what they cover runs and the
  rest is refused.

**Yolo approvals** (`codeact.grants.mode = yolo`, or a grant of `approvals.yolo`): nobody is asked about
anything. Once a call's needs are checked, everything that would ask (or, in `deny` mode, be refused for
want of a grant) runs: commands of any kind (downloads, git's remotes, installs, `sh -c`, opaque
lines), writes and reads outside the workspace or to protected paths, network bindings, and calls
nothing can name in a grant (`CallNeeds.Refused`). The guard says so on each (`ApprovedBy.Yolo`:
activity lines `yolo`, `✓ yolo-approved`); auto approvals still say `auto` for what they cover.

- **What still refuses.** Deny grants and policy rules (and gates) for what the call needs: yolo
  approves what nobody decided, never what someone forbade.
- **Sandbox or not.** Unsandboxed, everything the agent does runs with the user's rights, network
  included; clients say so (`approvals: yolo · unsandboxed`, `lem run`'s line). With a confining
  driver its policy still holds.
- **First installs.** The host's installer approves a component's first install on yolo approvals too
  (`YoloInstalls`, the composition root's): the host's mode, a host grant of `approvals.yolo`, or a
  session in the environment whose `Ensure` asks; checked on `none` (the installer is not confined).
  An environment is created before its first session exists, so a session's switch covers only later
  installs (an environment recreated); the host's mode or a host grant covers the first.
- **Where they hold** (`YoloApprovals.decide`, pure): the grants log's check of `approvals.yolo` on the
  hands' driver in the session's context, as for auto approvals: a grant allows them (a person's: the
  TUI's `/yolo`, `lem grants allow approvals.yolo '*'`), a deny grant or policy forbids them, with no
  grant they follow the mode (`yolo` on, others off). A policy file that forbids `yolo` or `auto`
  for the mode, or pins it to another value, forbids them (`YoloApprovals.policyRules`: a deny rule on
  `*`); a rule on `none` forbids them only unsandboxed.
- **Checked per call**, once and only when something would ask or be refused for want of a grant.
- **A person's switch** (`session/setApprovals`, host.md): `yolo` grants `approvals.yolo` for the
  session; `auto` and `ask` switch it off (revoking the session's grant, and a session deny grant
  where the host's mode is `yolo`). The mode was called `off` before (it checked nothing, deny grants
  included); `yolo` replaces it.

| Slot | Default | |
|---|---|---|
| `codeact.grants.mode` | `ask` | privileged |
| `codeact.grants.allowCommands` | the read-only commands above | privileged: a project can never loosen it |
| `codeact.grants.askCommands` | downloads, remotes, installs and inline shell lines (above) | privileged |
| `codeact.grants.protectedPaths` | `.git`, `.git/**`, the project's directory | privileged |
| `codeact.grants.timeoutMs` | none | only tightens |

## Content exclusions (spec §18)

`ContentExclusions.compile` over the turn's variants (`ContentExclusions.read`: policy, host, project
lists) gives one `Exclusions` for the render (`RenderConfig.Exclusions`), the context log
(`ContextEvent.withhold`), the bindings (`CoreSettings.Exclusions`: `fs.read`, `fs.edit` and
`fs.editRange` refuse excluded files before reading them, so `read` and `edit` do too) and, through the same slots, the egress hooks. Settings that do not compile fail
the turn rather than send excluded content.

## Variants

Every setting is read once per turn through the turn's profile (`CodeActConfig.Profile`), so it is
recorded and replayable (spec §15): `agent.actionSurface`, `model.role.main`, the render's slots
(prompt.md), content exclusions' (egress.md), `values.previewLimits`, `values.inlineMaxBytes`,
`values.argumentMaxBytes` (the largest argument of a host call a cell passes: a file's text for
`fs.write`, a command's input; the kernel's `argumentBytes`, T139), and:

| Slot | Default |
|---|---|
| `codeact.policy.textOnly`, `.lengthCut`, `.lengthRetries`, `.emptyRetries`, `.refusalRetries`, `.modelRetries`, `.retryDelayMs` | `nudge`, `continue`, 2, 2, 2, 4, 1000 |
| `codeact.questions` (T301g) | `decision` (`request`: always `agent.question`) |
| `codeact.loopGuard.repeats` | 3 |
| `codeact.budget.steps`, `codeact.budget.tokens`, `codeact.budget.seconds` (T155; `lem run --time-limit`) | 100, none, none |
| `codeact.maxOutputTokens` | none (the model's) |
| `codeact.cell.timeoutMs`, `codeact.cell.typeCheck` | 600000, false |
| `codeact.cell.wallMs`, `codeact.cell.maxTimeoutMs` (T304k: a cell's wall time, host calls included; the most a cell's `timeoutMs` may ask) | 1800000, 7200000 |
| `codeact.output.maxChars`, `codeact.receipt.maxChars`, `codeact.read.maxLines`, `codeact.read.maxChars` | 16000, 20000, 2000, 16000 |
| `codeact.output.keepChars` (what a command's result keeps of each stream for cells; at most 1,000,000, never fewer than `codeact.output.maxChars`; T148) | 1000000 |
| `codeact.finish.evidence` | `optional` |
| `codeact.journal.snapshots` | true |
| `codeact.recall.maxBytes`, `codeact.recall.restore` | 4194304 (a long command result still shows as one, T148), 20 |
| `codeact.grants.mode`, `.allowCommands`, `.askCommands`, `.protectedPaths`, `.timeoutMs` | see Grants |
| `codeact.compaction.mode`, `.threshold`, `.keep`, `.summaryTokens` | `auto`, 80 (percent of the window), 30 (percent), 8192 |
| `codeact.prompt.style` | `kernel-first` (or `concise`: the prompt before T146a; above, "Prompt style") |
| `codeact.hints.retypedChars` (the retyped-text hint; 0: off) | 200 |

Defaults are provisional until evals decide (spec §1, principle 7).

## Testing

`tests/Lem.CodeAct.Tests`:

- **Units**: tools from codecs and their decoding (texts' names checked; texts in a string read as
  their object, other strings refused), every version of the tools rendered as it was (golden:
  `tools-v1.json` kept, the current version's rewritten with `UPDATE_GOLDEN=1`), the loop guard, line
  edits (line endings kept), `read` receipts, the merged history's order, the checks of a result, questions, the recorded surface and tools' version, quotes'
  provenance, the slots; the instructions in each prompt style (golden: `instructions-concise.md`, the
  text before T146a, must not change; `instructions-kernel-first.md`), the bindings they name, and a
  changed style reaching the frame as an update of the instructions and the interpreter's prompt.
- **Turns** on the real session host (in-memory store of payloads: every event through its JSON), with the
  script kernel in process and a scripted model that can hold a request: both surfaces doing a small
  coding task (read, edit, run a command, finish with evidence; each request a prefix of the next),
  finishing refused and accepted, a steer delivered at the next boundary, one kernel for the session
  (names declared in earlier cells and turns stay, one launch, never ended), an interrupt that leaves the
  kernel's names, a busy cell killed and the kernel restarted, a kernel that exits during a cell and one
  that died between turns (each end journaled before the next launch, the receipts saying why), the loop
  guard, each text-only policy and a question answered into the next turn, length cuts, empty replies,
  refused and filtered replies (asked for again unrecorded and then answered; refused every time: 1 +
  `refusalRetries` calls, the reason, the last one's cut calls answered and never run), retries, overflow,
  fatal errors, the step budget, content exclusions for cells and direct tools, an unknown tool, calls
  after `finish`; texts (a 50 KB F# file with double backticks and fences written
  byte for byte, names refused by the codec and by the kernel before anything runs, texts sent as a string
  that holds their object bound and replayed, a conversation framed with version 1 of the tools keeping
  them); a cell's commands sharing its timeout (one cut at what is left, the next refused), and a cell
  stopped while its call waits for approval (the receipt names the call and what the cell never
  assigned); a grant answered after longer than the cell's timeout (the cell completes) is in the grants
  turns. The time budget (`TimeBudgetTests`, on a clock the tests move
  forward): where a turn's time counts from, the notes, a cell's commands and `bash` bounded by what is
  left, the floor once the time is up, and the turn stopping on its question.
- **Grants**: the parsers (both dialects case by case; seeded random lines: plain lists split exactly,
  substitutions at any depth flattened in order, and any line split or opaque, never a crash), host
  calls as grants (`PermissionTests`), the guard over the real grants service (listed, asked and
  answered, keys, a broader session grant, policy and deny grants, modes, batched requests, an
  interrupted wait, timeouts, network; auto approvals: workspace commands unasked without a sandbox and
  with one, nothing in the grants log, downloads, installs, opaque lines and writes outside asking, a
  person's session grant and deny grant, policy everywhere and only unsandboxed, the decision and the
  policy rules a policy file makes; `cd` and the ask list in `PermissionTests`), and turns on the real session host for both surfaces (answered,
  denied, refused by policy, a write outside the workspace, interrupts, steers, timeouts, mode deny, a
  host stopping and crashing mid-wait), with replay and determinism of the logs and requests.
- **Replay**: the recorded logs render, through the render alone, to exactly the requests sent; the same
  inputs give the same context log, requests and session events.
- **Compaction** (`CompactionTests`, a catalog with a small window): prepared in the background beside a
  step's cell and recorded before the next call, the summary request being the previous call's request plus
  the instruction; the threshold before a call; an overflow compacted and sent again; a cell's
  `history.compact` with a focus, also in the turn's last cell; the window filled during a reply; a failed
  summary; modes `off` and `overflow`; each replays into the requests sent.
- **Steering**: a steer after every result of a step's reply, a queued prompt in a turn of its own.
- **The retyped-text hint** (`RetypedTests`): the detector alone (exact counts through escapes and
  line endings, texts, the threshold, short runs, 0 off, several values named the most retyped first and
  at most three, printed output, a direct tool's file piece, a file value, values lost or restored with a
  new kernel, a label of another cell, the cell's own step, excluded files and quotes, bounded work on a
  million characters); the old texts of `fs.edit` changes left out in every form `editOld` reads (quotes,
  `${…}`, quoted keys, `+`, texts and names, comments, strings and regular expressions that look like a
  call), while text retyped beside them, in `new` texts or without an `fs.edit` call still counts; turns
  where cells retype a value by code and by texts (the receipt's last line, the next request shows it,
  replayed), where an edit retypes its old text (no hint) and also a value beside it (hinted), and with the
  slot at 0; a recorded session with both replays exactly (`Lem.Replay.Tests`).
- **Background jobs** (`JobTests`): a job's output read from offsets without cutting a character, its
  tail by default and its last megabyte kept; a cell that starts a job, waits for it and reads its
  output (both ends journaled, the receipt naming the job, the notice delivered at a step boundary); a
  turn that ends waiting for a job and resumes with its notice; a killed job (no notice); a wait cut at
  what is left of the cell's timeout and the next refused; `finish` waiting for an unknown or ended job;
  a host restart with a running job (journaled lost, the next turn told) and one while a turn waits for
  it (the host's lost notice resumes the session); replay of the logs into the requests sent. Grants:
  `jobs.start` needs what `shell.run` needs (`PermissionTests`).
- **Crash recovery** (`RecoveryUnitTests`, `CrashTests`): the journal's version 1 read back (and
  `kernelEnded` as first written); how kernels ended in words; finding the
  call in doubt; the card and its answers; each decision's receipt; kept values. End to end, the host
  process is stopped mid-cell as a crash would stop it and started again on the same stores (with a
  command that hangs the first time): the decision and its evidence (output, host calls, workspace
  changes), nothing run before the answer, one decision over two restarts, every answer path (rerun
  included; a rerun binds its cell's texts again in the new kernel), calls after the one in doubt, a crash during a model call (abandoned), values back after a
  host restart and a kill, `lem.recall`, launch numbers; each replays into the requests sent.
- **Providers**: turns through `ModelAccess` with `anthropic.messages` and `openai.responses` and their
  catalogs, on streams in each provider's documented format (tool calls and results, tools from codecs,
  breakpoints, a stable cache key).
- **Live** (the pinned Bun; skipped offline, required in CI): TypeScript cells on the bun-ts kernel for
  both surfaces, a rejected `finish`, a cell writing a file with backticks from its texts (type-checked;
  a reserved word refused), a turn in an environment of `lem.env.local` opened through `IEnvs`, TypeScript
  cells that start jobs, wait for one and end a turn waiting for another (and the prompt's jobs examples,
  of every style, type-check in the session's kernel), and a host stopped during a TypeScript cell (the decision shows what it printed; `Out` and `lem.recall` give a
  kept value back to the new kernel).

Native AOT: `codeact-hybrid`, `codeact-text-only` (a session on the session host with the script
kernel, an in-memory workspace and a scripted model; the receipts, the context log and the logs replayed
into the requests), `codeact-compaction` (a summary prepared beside a cell and one a cell asked for: the
summary requests as the calls before them plus the instruction, the collapses, the logs replayed into the
calls), `codeact-recovery` (two restarts mid-cell, the decision, a rerun, `recall`; the
card, the journal, the receipts, the session's events), `codeact-retyped-hint` (what receipts showed and
the hints for cells retyping it), and `codeact-shell-syntax`, `codeact-grant-needs`
and `codeact-grant-guard` (the parsers, host calls as grants, the guard over the grants service on the
fake clock, auto approvals and their decision), on all eight targets.

## Left for later

| What | Task |
|---|---|
| The decision ledger takes over `decision.outcomeUnknown` (its cards as Session-scope decisions, anchors) | T301 |
| Reattaching to a command in doubt after a restart and resuming its output by byte offset: no environment keeps processes past the host today (embedded envd dies with it; piped and remote envd stop with their connection, and a new envd deletes the old spill files). Its process and partial output are journaled as it runs (T205d) | when envd outlives hosts (T501, T504) |
| Background jobs that survive a host restart: reattach to envd's processes and resume their output by byte offset (today a restart loses them, reported `lost`) | later |
| Kernels with snapshots (`snapshot`/`restore`) restored instead of kept values | interpreters that have them |
| Values in envd's blob store (remote environments); `recall` of data that holds references (T213's `Value.Data`) | T501 |
| Network bindings (`lem.http`, …) and their `net.connect` rules; the egress proxy for commands' own connections | T113 and the bindings' tasks |
| Following symbolic links for workspace checks; commands in `sh -c`/`pwsh -c` strings split too | the sandbox is off by default (T137), so nothing catches them there |
| Withdrawing grant requests a crash left pending (the call in doubt never ran; recovery knows its keys) | when recovery holds `IGrants` |
| Exact replay of model streams and variant reads from a journal | done: T131, [replay.md](replay.md) (`Recording.codeact`) |
| Telling the model that a person undid its changes (a session notice before its next turn) | later |
| A person's compaction (a session command, the TUI's `/compact`) beside the model's `lem.history.compact` | when clients ask (T130's successors) |
| Compaction as the bundled extension `lem.compaction` (spec §16.4), a summarizer contributed by extensions | with a strategy contribution type (below) |
| Brokered bindings (`lem.ask` for the model's own questions, `lem.llm`, agents) | T213 and their tasks |
| A strategy contribution type for extensions (the SDK would need sessions, the render and interpreters) | when a second strategy exists |
