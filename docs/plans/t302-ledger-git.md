# T302: the ledger git store

Spec §12.5. Built as lanes T302b–g stacked linearly (T302h, anchors over git diffs, follows later). The decisions at the end (D1–D16) were approved as recommended.

## T302b: git layout, export selection, upcasting read (pure, Lem.Ledger)
First commit: split T302 in tasks.md into T302b–g (linear deps, T302b←T302a; T303 gets a dependency on T302g), then run `bun scripts/tasks.ts`.
Code:
- `src/Lem.Ledger/GitLayout.fs`: `path decision hash` = `.lem/ledger/<d-id>/<hex>.json`; `parsePath`; `render` (indented JSON + `\n`); `parse` (decode → `Hash.verify` on the raw members → upcast).
- `src/Lem.Ledger/Export.fs`: `exportable` = the longest chain prefix ending at a trigger (Settled, Reopened, Superseded, Discarded, ConflictResolved, a person's WhySet). Only for a current Repo scope with a portable id. Refused if any Repo scope in the chain is path-shaped. Never an open decision.
- `Codecs.readStored`: verify, then apply the vN→vN+1 upcasters (empty for v1).
Tests (tests/Lem.Ledger.Tests):
- `GitLayoutTests`: render/parse is the identity on golden/events-v1.jsonl; bad hashes, foreign names and v2 are refused.
- `ExportTests`: open → nothing; Opened..Settled exports the exact prefix with unchanged hashes; a path-shaped alias is refused; Session → nothing.
- `UpcasterConformance`: the v1 goldens read and verify.
Done when: tested, goldens unchanged, tasks split.
Check: `dotnet test --project tests/Lem.Ledger.Tests`; `git diff --exit-code tests/Lem.Ledger.Tests/golden`; `bun scripts/tasks.ts check`.

As built (T302b):
- `Promoted` is a trigger too: a decision settled in its session and promoted afterwards would otherwise export nothing until its next trigger (or export session-scoped events, if the prefix before the promotion were taken). A prefix must also hold a `Settled` ("never an open decision" = never settled: a never-settled decision that is discarded, or gets a person's why, exports nothing), and it ends in the Repo scope.
- A repository id that is neither portable nor path-shaped exports nothing (`Ok []`); a path-shaped one anywhere in the chain is an `Error` (to be traced as `ledger.git.refused` by T302e). Events of several decisions are an `Error`.
- `Sha256` moved from Hash.fs into its own file before Codecs.fs, so `Codecs.readStored` hashes the raw members itself. Besides the raw-member check, a current-version event must hash the same as decoded (an unknown member, hashed with it, would be dropped silently otherwise). Duplicate members are refused (no canonical form).
- `GitLayout.parseAt path text` (also checks the event is the one its path names) for T302d's reads; `GitLayout.Directory` = `.lem/ledger`.
- Lem.Ledger's architecture allowlist forbids `System.StringComparison`, `StringSplitOptions` and `System.Exception`, so the layout code compares and splits by hand and `readStored` checks duplicates instead of catching.

## T302c: causal DAG, Conflicted, ConflictResolved (core + working store)
Code:
- Model: `DecisionStatus.Conflicted`; `DecisionState.Heads`; `DecisionRecord.Conflict` (the candidate Settled events). New state fields are written only when set.
- `src/Lem.Ledger/History.fs`: `heads`, a deterministic `topological` order, `ancestors`, `concurrentSettlements`.
- `Decision.evolve`: a concurrent Settled with a different answer → Conflicted. `ConflictResolved` puts the chosen settlement in force and the status back to Settled.
- `Decision.decide`:
  - `ResolveConflict` is a person's only, on a Conflicted decision, and must name every candidate.
  - Local commands' parents are all heads.
  - Other people's ops are refused while Conflicted.
- `react`: no intent on Conflicted; Deliver on a resolution only if the origin never got that settlement.
- `LedgerMachine.check`/`import` and `LedgerService.importInto` accept events whose parents are all known; an unknown parent is a Conflict (update the SDK doc).
- `LedgerIndex`: a `conflicted` status (additive).
- `ledger/resolveConflict` (owner-only) and `LedgerService.resolveConflict`; summaries carry `conflict`.
Tests:
- History property (the fold is independent of topological order); conflict and same-answer cases; the role property covers ConflictResolved.
- ServiceTests: fork import → Conflicted → resolve (one event with two parents) → restart, same state.
- Conformance: amend the head-conflict case to "unknown parent"; add "a fork with known parents is accepted".
- Replay and Protocol tests.
Done when: imported forks show as Conflicted and a person resolves them; v1 and index goldens unchanged.
Check: `dotnet test --project tests/Lem.Ledger.Tests`; `dotnet test --project tests/Lem.Ledger.Host.Tests`; `git diff --exit-code tests/*/golden`.

As built (T302c):
- The fold's ancestry lives in `DecisionState.History` (`DecisionHistory`: parents per event, settlements, resolutions, where each settlement was put in force, the latest settlement-changing events, the end event). It is derived, never written by `Codecs.state`, and its equality is always true, so v1 states (state.json and the kept drafts and anchors states) read back unchanged; a state read from JSON lacks it, so forks are folded from events (`Decision.replay`).
- A settlement is delivered where it is first put in force (its `Settled`, or the resolution or reopening that put it in force), and `SettledSeq` names that event: `readTo` there gives the settlement. A same-answer merge keeps the settlement in force (no new delivery); a resolution choosing the settlement that was in force delivers nothing.
- A reopening on one branch leaves a concurrent settlement on the other in force (the fold looks at the latest settlement-changing events). Events concurrent with a discard or supersession leave the decision ended; of two concurrent ends the lower hash stands, so every topological order folds to the same status, answer, candidates and heads (which of two settlements with the same answer stays in force, and the sequence numbers, follow the order).
- `IndexChange.Resolved` (`resolved`) was added beside the `conflicted` status (additive; the index golden is unchanged).
- Two clones that open the same decision apart (same scope and key, different `Opened` events) give a second parentless event: still `LedgerAppendError.Conflict`. T302f has to decide what to do with them.
- `ledger/resolveConflict` takes `rejected` explicitly, so a candidate that arrived after the person looked makes the resolution invalid. The generated declarations (`tests/Lem.Ledger.Tests/golden/ledger.d.ts`, `tests/Lem.CodeAct.Tests/golden/ledger.d.ts` and `ledger-prompt.md`) gain the additive types; the v1 event, state and index goldens are unchanged.

## T302d: SDK provider + `lem.ledger.git` extension
Code:
- Lem.Sdk/Ledger.fs:
  - `ILedgerStoreEnv` (IExtensionEnv + IFs + IShell) and a `LedgerStoreEnv` record, mirroring `CopyEnv`.
  - `LedgerStoreSite {Workspace; Repo}`.
  - `LedgerStoreProvider {Id; Description; Open: site -> Eff<ILedgerStoreEnv, Result<LedgerStore option,string>>}`; `None` = not opted in.
  - The contribution type becomes the provider; `Versions.Sdk` 0.2; update sdk.md and extensions.md.
- `extensions/Lem.Ext.LedgerGit` (`Product.extensionId "ledger.git"`, Lem.Sdk only):
  - `Open` gives None without `.lem/ledger/`.
  - `Append`: `Export` rules; write a temporary file, then move; never overwrite; refuse path-shaped ids.
  - `Read`: parse files (`readStored`), topological pages, bad files reported.
  - `Watch`: own appends plus clock-polled listing changes.
  - README.
- Register it in `Builtins.candidates` and in tests/Lem.Extensions.Tests.
- `src/Lem.Host/LedgerStores.fs` opens providers with the host's IFs/IShell (as WorkspaceCopy.fs does). No ledger wiring yet.
Tests (new tests/Lem.Ext.LedgerGit.Tests):
- LedgerStoreConformance linked in, run in a temporary directory.
- Not opted in; refusals; files are never rewritten; a corrupt or v2 file is skipped; CRLF files read.
- ArchitectureTests.
Done when: conformance and architecture tests pass, with the SDK bumped and documented.
Check: `dotnet test --project tests/Lem.Ext.LedgerGit.Tests`; `dotnet test --project tests/Lem.Extensions.Tests`.

As built (T302d):
- The store's `Append` does not apply `Export.exportable` itself: the conformance suite (which the plan links in) appends session-scoped and open decisions under a non-portable repository id, so a store that kept only exportable prefixes could not pass it. The store keeps what it is given, with the working store's chain checks (`LedgerMachine.check`/`unknownParent` moved into `History.check`/`History.unknownParent`, the machine's names delegating), and refuses (`Refused`) path-shaped repository ids in `Opened`/`Promoted` events (D15) and decision ids or hashes that are not a file name of the layout. Choosing the prefix stays with T302e's exporter, which appends `Export.exportable` only.
- "Bad files reported": extensions have no trace capability, so `LedgerPage` gained `Skipped: string list` (each skipped file with why; empty for the working store), part of the SDK 0.2 change; T302e/f trace them.
- `Open` gives an `Error` for a repository id that is not portable and when `.lem/ledger` is not a directory. The host confines the provider's files to `<workspace>/.lem/ledger` (`LedgerStoreProviders.env`); the module is `LedgerStoreProviders` (in `LedgerStores.fs`), since `LedgerStores` is the SDK's contribution-type module.
- Positions (review fix): a watch's cursor is a count per decision, so a reorder would lose events. An event is given only once all its parents are (a child read before its parent's file, mid-pull, waits, listed in `Skipped`), so each scan only appends to the order readers saw; the topological fallback happens only when files that were given disappear (history rewrites, T302g), and a store restarted reads the topological order.
- `Watch` polls every 2 s on the extension's clock (`LedgerGit.pollInterval`).

## T302e: opt-in and export from the host (never commit)
Code:
- `lem ledger init` also creates `.lem/ledger/README.md`.
- `src/Lem.Ledger.Host/GitSync.fs`, wired in Host.fs after `ledgerRepo`:
  - Opens the provider for `options.Workspace` and its portable id (nothing without them).
  - The exporter is a `LedgerService.watch` on the Repo scope: on each event it appends `Export.exportable` to the git store.
  - After each write, an index entry `InGit {decision; hash}` keyed `<stream>#<seq>/git` (additive).
  - At start it never re-exports events that were once in git.
- Traces `ledger.git.refused` and `ledger.git.failed`; failures never fail a settle.
- `lem ledger list`/`show` mark files that are uncommitted.
Tests (Lem.Host.Tests, real git):
- settle → a file with identical hash and parents appears untracked, and nothing is committed or staged;
- not opted in, Session and open decisions → no file;
- a restart is idempotent;
- WhySet exports the next prefix;
- an alias is never exported.
Done when: settled Repo decisions appear as working-tree files of an opted-in workspace.
Check: `dotnet test --project tests/Lem.Host.Tests` (ledger-git tests); `dotnet test --project tests/Lem.Ledger.Host.Tests`.

As built (T302e):
- `GitSync` (Lem.Ledger.Host) gets the store already opened: Lem.Ledger.Host cannot reference Lem.Host, so Host.fs opens the providers (`LedgerStoreProviders.openAll` for `{options.Workspace; the portable id}`, the binary's providers only, the first store that opens) and hands it to `GitSync.start`; the exporter's handle is `Host.GitExporter` (`Seen`: how far it followed each decision, what the tests wait on).
- `InGit` is not a new entry type: `IndexEntry` gained an optional `hash` and `IndexChange` the case `in-git`, with the decision's scope and status after the event (the index stream has one schema; v1 entries read and write as before, the index golden is unchanged). `WorkingStore.start` keeps them apart from the decision's own entries (they share sequence numbers) in `WorkingStore.InGit`.
- Every event the store holds after an append is recorded (files a pull brought too); events once recorded are left out of later appends, so a deleted file is not written back and the decision's next trigger fails with a `Conflict` (traced, `ledger.git.failed`) until T302g flags it. The append and its record are shielded from cancellation.
- The exporter acts at triggers only (`Export.isTrigger`); defects (a store that throws) are traced as `ledger.git.failed` and the watch goes on.
- `lem ledger list`/`show` mark `[uncommitted]` from `git status --porcelain -z -- .lem/ledger` in the workspace the command runs in (`LedgerOps.Uncommitted`).
- Providers are opened at host start only, and `lem ledger settle` without a serving host runs its own ledger with no exporter: what it settles is exported at the next host start.

## T302f: import from git (branches, pulls, merges) and resolving conflicts
Code:
- GitSync import runs at host start, at turn start (beside `Anchoring.runner`) and before client `ledger/list|get|query`.
- It is gated by a fingerprint: `git rev-parse HEAD` plus a digest of the `.lem/ledger` listing.
- It imports the missing events through `ledgerStore.Append` in topological order (DAG; forks become Conflicted) and records `InGit` for them.
- `lem ledger resolve <decision> <n|hash>`. `show` lists the candidates (answer, by, at, the commit that added each).
- Agents: Conflicted is not binding; `relevant`/`check` show `conflict`.
Tests (two clones of a bare repo; the CI gate's merge tests):
- A settles and commits, B pulls → B has the same hashes.
- Divergent settles on two branches, then merge → Conflicted with both candidates; the owner resolves; a two-parent file is exported, committed and pulled → the other clone is Settled.
- The same answer → no conflict.
- Import is idempotent over restarts.
- A planted path-shaped file is refused.
Done when: decisions travel between clones, and conflicts stay until a person resolves them.
Check: `dotnet test --project tests/Lem.Host.Tests`; `dotnet test --project tests/Lem.Ledger.Host.Tests`; `dotnet test --project tests/Lem.Ext.LedgerGit.Tests`.
As built (T302f):
- `GitSync.importFrom` reads the git store with `ScopeQuery.all` and selects decisions itself: a chain `Export.exportable` refuses (a path-shaped repository) is refused and traced, and decisions outside the repository's portable scope are left alone. It appends the decision's whole git chain through `LedgerService.ledgerStore`'s `Append` (known events change nothing), then records `InGit` for every git event the working store holds (also those it had already: what the exporter would otherwise write back).
- `GitImporter` (Host's `GitImporter`, `SyncLedger`) serializes imports and keeps the fingerprint only once an import ran to its end. The fingerprint (`LedgerGitFiles.fingerprint`, Lem.Host) is `git rev-parse HEAD` plus a SHA-256 of the store's two-level listing (name, kind, size, time written), handed to Lem.Ledger.Host as a function.
- Client reads sync through `LedgerProtocol.handlersWith sync` (`handlers` = `handlersWith (Eff.ret ())`); turns through `GitSync.runner` (before the turn's runner, at `Run` only: recovered turns follow a host start, which imported already).
- Two clones that open the same decision apart (T302c's open question): not imported, traced `ledger.git.failed` (a `Conflict`), tried again when the files change. Repository decisions open only by promotion, which keeps the session-derived id, so this needs a person opening the same key in two clones.
- `lem ledger` without a serving host does not import (as it does not export, T302e): the next host start imports.
- `ledger.check` now gives `Conflicted` decisions too (with `conflict`, no answer); the binding's description is unchanged, so the CodeAct goldens are untouched.
- `lem ledger resolve` takes a candidate's number in `show`, its hash, or a unique start of its hex (4+ digits); `show`'s candidates name the commit that added each file (`git log --diff-filter=A -1`, `LedgerOps.AddedIn`).

## T302g: history rewrites, branch view, docs, done
Code:
- `GitSync.compare`: for each `InGit` settled-history event:
  - present: the file is in the working tree or HEAD;
  - elsewhere: reachable from another ref but not from HEAD (`git log --all --not HEAD -- <path>`; a file deleted or reverted on this branch is missing);
  - missing: otherwise.
- An in-memory projection field `git: present|elsewhere|missing` (+ missing hashes), recomputed at each sync, plus the warning trace `ledger.git.history-missing`. Never restored.
- Protocol: summaries and `ledger/get` carry `git`; a `ledger/gitStatus` notification on subscribe (for T303); CLI marks `[history missing]` and `[other branch]`.
- Agents: settlements found only on another branch (elsewhere) do not bind.
- Docs:
  - spec §12.5/12.7 (export = prefix, Conflicted = fold, same-answer merge, T302 decisions);
  - ledger.md "Git store";
  - sdk.md and extensions.md;
  - docs/plans/t302-ledger-git.md with as-built notes;
  - the AGENTS repo map;
  - tasks.md: T302b–g and T302 done.
Tests (the CI gate's history-rewrite tests):
- reset plus reflog gc → missing, not restored;
- a squash that keeps the file → fine;
- a force-pull that drops the commit → missing;
- a branch switch → elsewhere (not bound), back → present;
- flags survive a restart.
Done when: rewrites are flagged in the protocol and the CLI, switches are not losses, and the docs match.
Check: `dotnet test`; `lane check`; `bun scripts/tasks.ts check`.

As built (T302g):
- `GitSync.compare store locate` looks up every `InGit` event; the lookups are a function (`GitLocate`, paths → `GitFile` `Here | Elsewhere | Missing`) handed in from Lem.Host (`LedgerGitFiles.locate`: the working tree's files, then `git ls-tree -r --name-only HEAD -- .lem/ledger`, then `git log --all --not HEAD --no-renames --relative --format= --name-only -- <paths>` in batches of 100), since Lem.Ledger.Host does not run git. A decision is `Missing` (with the events) when any event is in no ref or only in HEAD's earlier commits (deleted or reverted on this branch), else `Elsewhere` when any is only in another ref, else `Present`. `git log --all` does not read the reflog, so a reset is `Missing` at once, not only after the reflog expires.
- The status lives in `Projection.Git` (`WorkingStore.setGit`, which changes nothing when the map is the same) and is recomputed inside the importer's run, after the import, i.e. only when the fingerprint changed (host start, turn start, client reads); `lem ledger` without a serving host compares before it runs. The fingerprint also digests the refs' files (`refs`, `reftable`, `packed-refs` of the common git directory), so a ref deleted, created or moved without HEAD or the store's files changing (deleting the branch that held `elsewhere` events, `git branch backup <lost commit>`) is seen at the next sync (review fix). Defects while comparing are traced as `ledger.git.failed` like an import's.
- `GitStatus` (Lem.Ledger, `Present | Elsewhere | Missing of EventHash list`) is one JSON object, `{"status": "present" | "elsewhere" | "missing", "missing": [hash, …]}` (`ProtocolCodecs.gitStatus`), on summaries (`git`, optional) and on `ledger/get`, whose result became `DecisionView {State; Git}` (`ProtocolCodecs.decisionView`, `LedgerDecisionView`: the view's members plus `git`; `ProtocolCodecs.view` is unchanged). `LedgerOps.Get` returns the view too, and `LedgerCommand.show` takes the status.
- `ledger/gitStatus` carries decision id → `GitStatus` for the decisions the subscription selects (those with history in git): sent once when `ledger/subscribe` starts (an empty map when none) and again whenever that map changes; it runs beside the watch (`Eff.race`), so the watch's end ends it.
- Agents: `LedgerIndex.check` leaves out `Elsewhere` decisions (they answer nothing on this branch), `relevant` gives them with `git`; the `git` member's description (in the CodeAct declarations) says not to reuse them. A `Missing` decision still answers: the loss is flagged, not hidden. The binding descriptions are unchanged; the generated declarations gain the additive `git` member and `LedgerGitStatus` (`tests/Lem.Ledger.Tests/golden/ledger.d.ts` also `LedgerDecisionView` and `LedgerGitStatuses`; `tests/Lem.CodeAct.Tests/golden/ledger.d.ts` and `ledger-prompt.md`); the v1 event, state and index goldens are unchanged.
- No SDK type a store implements changed, so `Versions.Sdk` stays `0.2`.

## Decisions (approved as recommended)
Check: each line is approved or changed before T302b starts, and recorded in docs/plans/t302-ledger-git.md.
- D1 What is exported: (a) the working chain prefix up to each trigger, byte for byte (includes the suggestions and drafts inside it); (b) a separate filtered chain with its own hashes and parents; (c) everything, open decisions too. Recommend (a), and reword §12.5's "only settled history".
- D2 When to export: (a) as soon as a trigger is in the working store (a watch); (b) `lem ledger export` only; (c) a git hook at commit. Recommend (a).
- D3 Hashes and parents: (a) shared; the working store becomes a DAG that imports forks, and local parents = all heads; (b) separate, with a mapping. Recommend (a).
- D4 Who writes files: (a) the host, with its IFs, in the host's workspace: temporary file + move, never overwrite, no add, no commit; (b) envd in the session's environment; (c) the host also stages them. Recommend (a).
- D5 Missing events: (a) a flag only; restoring is an explicit person's act later (CLI/T303); (b) re-export at start. Recommend (a), with `InGit` entries preventing silent restore.
- D6 Noticing switches and pulls: (a) host start, turn start and client reads, gated by a HEAD + listing fingerprint; (b) a file watcher; (c) on query only. Recommend (a).
- D7 File format: (a) indented JSON + newline (the hash is over the canonical form); (b) canonical single-line JSON. Recommend (a).
- D8 Opt-in marker: (a) `lem ledger init` writes `.lem/ledger/README.md` (plus repo.json); (b) a `.gitkeep`; (c) a config slot. Recommend (a).
- D9 Conflicted: (a) a status folded from the DAG: concurrent Settled events with different answers (the same answer merges); (b) any concurrent Settled; (c) a new event. Recommend (a), with a spec note; v1 meaning is kept.
- D10 Where T303 reads it: (a) `ledger/*`: summary fields `conflict` and `git`, `ledger/get`, a `ledger/gitStatus` notification, `ledger/resolveConflict`; (b) a new event stream. Recommend (a).
- D11 Delivery: (a) none on Conflicted; on a resolution only if the origin lacked that settlement; (b) re-deliver on every resolution. Recommend (a).
- D12 What a person sees: (a) the candidates (answer, by, at, commit) in show/get, `lem ledger resolve`, and agents not bound; (b) agents use the newest settlement. Recommend (a).
- D13 Git store `Watch`: (a) its own appends plus clock-polled listing changes; (b) appends only. Recommend (a).
- D14 Extension vs core: (a) `lem.ledger.git` on Lem.Sdk only, through a privileged provider factory with IFs + IShell (SDK minor bump), and the pure DAG/layout code in Lem.Ledger; (b) core in Lem.Ledger.Host. Recommend (a).
- D15 Path-shaped ids: (a) refused on export and on file import, traced; (b) on export only. Recommend (a).
- D16 Anchors over git diffs (ledger.md mentions it; the T302 row does not): (a) a new task after T302g; (b) in T302f. Recommend (a).
