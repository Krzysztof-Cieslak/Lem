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


# T302h: anchors over git diffs

The decisions G1–G4 at the end were approved as recommended (G1 b, G2 b, G3 a, G4 a).

## T302h: follow Repo decisions' code spans over git commit transitions
Settled by existing decisions (not asked):
- Sender: only the host's reactor, as Actor.Agent ledger.anchors (Anchoring.caller); no kernel binding (T301 D11).
- Digest and follow semantics are unchanged (D8). A before text whose digest at the span does not match falls back to the lazy branch on the after text.
- Stale = settled with a lost span. A moved span is not stale, nothing reopens a decision, and the reactor never restores a lost span (D10, T301i as built).
- Reanchoring is persisted at a keyed causal point, never through a file watch (D9). Here the cause is the commit transition git/<from>..<to>.
- Uncommitted edits made outside lem stay with the read-only lazy check.
- Changes are noticed at the T302 D6 gate (host start, GitSync.runner at turn start, LedgerProtocol.handlersWith before client reads), only when LedgerGitFiles.fingerprint changed. `lem ledger` without a serving host follows nothing, just as it imports nothing.
- New host slot ledger.anchors.git = follow|off, default follow, next to the code that reads it (AGENTS.md:97-99). It is separate from the per-turn ledger.anchors.follow, because git following runs outside any turn.
- Only live (Open/Settled) Repo-scope decisions of this repository (its portable id and aliases) are followed. Session decisions stay with turn-end following and the lazy check, since session environments may be copies.
- Git runs only from Lem.Host and is handed to Lem.Ledger.Host as functions, as GitLocate is (T302g).

Code map:
- src/Lem.Ledger.Host/GitAnchors.fs (new, after GitSync.fs):
  - type GitTree = {Head; IsAncestor from to; Changed from to paths (workspace-relative, no renames); Show commit path (None when absent); Read path (the working tree); AddedIn decision hash}, all Task-returning functions taking a CancellationToken.
  - followHead service visible tree baseline:
    - When no decision has a live code span (Anchoring.anyAnchored), return at once.
    - With no baseline for this workspace, record HEAD and write nothing.
    - When baseline B = HEAD H, do nothing.
    - Otherwise: paths = Anchoring.anchored visible (Changed B H). For each path, ChangedFile {Before = Show B path; After = Read path}. Run Anchoring.follow with cause git/B..H and the G1 rule (when IsAncestor B H is false, follow moves only and drop losses). Then record B->H.
  - followImported: decisions that GitImport.Imported gained are followed from AddedIn of their newest imported event, with cause git/import/<hash>. Skipped when AddedIn is None.
  - Traces: ledger.anchors.git (from, to, files, decisions); ledger.anchors.followed through Anchoring.follow; ledger.anchors.failed on a defect, which never fails the import and never advances the baseline.
- src/Lem.Ledger.Host/WorkingStore.fs:
  - Stream ledger/<store>/git-anchors, with entries {workspace: sha256 of the absolute workspace path, from, to}, keyed git/<workspace>/<from>..<to>.
  - WorkingStore.anchoredAt and recordAnchoredAt.
  - The stream is kept forever: new golden tests/Lem.Ledger.Host.Tests/golden/git-anchors-v1.jsonl. The index stream and its golden are not changed.
- src/Lem.Ledger.Host/GitSync.fs: GitSync.importer takes the anchors arguments (GitTree, workspace key, enabled). Its run becomes importFrom -> compare -> followImported -> followHead. The rule for keeping the fingerprint is unchanged.
- src/Lem.Ledger.Host/Anchoring.fs: reuse key, follow and followIn as they are. Add only a moves-only filter for G1.
- src/Lem.Host/LedgerStores.fs, LedgerGitFiles.gitTree workspace:
  - Commands: `git merge-base --is-ancestor`; `git diff --name-only --no-renames --relative <from> <to> -- <paths>` in batches of LogBatch; `git show <commit>:./<path>`; Fs.readText for the working tree.
  - Reuses head, gitLines and addedIn.
- src/Lem.Host/Host.fs (around line 655): pass gitTree options.Workspace and the slot value to GitSync.importer. HostSlots.anchorsGit (Slot.enum) goes next to anchorsFollow.
- Only if G2 (b) is chosen: a convergent anchor fold in src/Lem.Ledger/Decision.fs evolve, decided from DecisionHistory like settlements.
- Docs:
  - docs/modules/ledger.md: the git paragraph in "Anchors and staleness" (replacing line 142) and the follow step in "Stores"/Import.
  - A T302h section in docs/plans/t302-ledger-git.md (plan, as built, decisions).
  - The variants list for the new slot.
  - tasks.md row T302h set to done, then `bun scripts/tasks.ts`.

Tests:
- tests/Lem.Ledger.Host.Tests/GitAnchorsTests.fs (fake GitTree, FakeClock):
  - No baseline: HEAD is recorded and nothing is written.
  - A descendant commit inserts lines above a settled span: one Reanchored keyed git/<B>..<H>/reanchor/<d>/<path>, not stale, baseline H.
  - An edit inside the span: AnchorLost and stale. A deleted file: lost.
  - A non-descendant move follows G1: with the recommendation, moves are written and no AnchorLost.
  - A crash between the commands and the baseline record, then a re-sync: still exactly one event each.
  - A turn already followed an edit, then the commit of that edit is followed: nothing more is sent.
  - Session-scoped and discarded decisions are untouched.
  - Slot off writes nothing.
  - An imported decision whose commit predates a code change is followed from AddedIn.
  - The baseline golden reads back.
- tests/Lem.Host.Tests/LedgerGitTests.fs (real git, two clones of a bare repo; the CI gate's merge and history-rewrite tests):
  - A settles a Repo decision anchored to f.fs lines 10-12, commits f.fs and .lem/ledger, and pushes. B pulls: same anchor, not stale.
  - A inserts 5 lines above and pushes. B pulls; at turn start or ledger/get the span is at 15-17.
  - A edits line 11 and pushes. B pulls: lost, stale in ledger/list, and `[stale]` in `lem ledger list`.
  - A commit made in B outside lem (insert above) is followed at the next client read.
  - A merge of a branch that moved the span: moved.
  - Checkout of a branch that deleted the span, then back: as G1 decides. Recommended: not stale on either; the lazy check flags it while on the other branch.
  - A host restart between the pull and the sync follows once.
- tests/Lem.Ledger.Tests (only if G2 (b) is chosen): the HistoryTests property 'every topological order folds to the same Anchors/Lost/Stale' for concurrent Reanchored/AnchorLost from two clones.
- Slot goldens: tests/Lem.Variants.Tests/golden, tests/Lem.Contracts.TypeScript.Tests/golden (variants.d.ts, fixtures.ts), profile ids (AGENTS.md:99).

Done when:
- Pulls, merges and commits made outside lem move or lose the code spans of the repository's decisions in an opted-in workspace exactly once per commit transition, across a crash or restart.
- Decisions imported from another clone line up with this clone's code.
- Stale shows in ledger/list, ledger/get and `lem ledger list`.
- Branch switches behave as G1 decides.
- These goldens are byte for byte unchanged: the v1 event and state goldens, the index golden, the CodeAct ledger goldens and the replay goldens.
- Docs and tasks.md are updated.

Known limits:
- Worktrees and clones of one repository on one machine share the user's working store and the portable id, so Repo anchors describe whichever workspace followed them last. Turn edits already have this problem.
- An agent running `git checkout` inside a turn is followed by the turn-end reactor as an edit (T301i behaviour).

As built (T302h):
- G2 (b): `DecisionHistory` keeps per event the opening's anchors as its branch leaves them (`Slots`, one `AnchorSlot` per opening anchor: `Current`, `Lost`, `Dropped`, each with the event that last changed it) and `Forked`. A chain folds `Anchors`/`Lost` with `apply` exactly as v1 (the v1 goldens are unchanged); once an event did not follow every head, the record's anchors are the merge of the heads' slots (latest change if one follows the others; else a drop, then a loss, then a move, each of the lowest event hash). `HistoryTests` gained the property "every topological order folds to the same anchors, lost spans and staleness" (it fails with the merge disabled) and examples.
- `GitAnchors.fs` is compiled before `GitSync.fs` (the importer calls it), not after. `GitSync.importer` takes `GitAnchoring option` (`Tree`, `Workspace`, `Mode`); its run is importFrom -> compare -> `GitAnchors.afterImport` (followImported, then followHead).
- `Anchoring.followWith` (a decision filter and a moves-only flag) is the one addition to Anchoring; `follow` is `followWith` with all decisions and losses.
- `GitTree.Changed` returns `None` when git cannot compare (a baseline no longer in the repository): HEAD becomes a fresh baseline, traced `ledger.anchors.unavailable`.
- A transition the workspace made before (a switch away and back) gets `/<n>` in its cause (`git/<from>..<to>/<n>`) and its stream key, else its keyed commands would be deduplicated as the earlier ones'. A first baseline is an entry without `from`, keyed `git/<workspace>/<to>`.
- G1 is decided by ancestry only: a checkout of a branch that descends from the baseline is a forward move and is followed fully.
- After review: the baseline is recorded and moves to HEAD also while no decision has a live code span, so the first commit after the workspace's first anchored decision is followed. `afterImport` leaves the decisions `followImported` followed out of `followHead` (their spans are in the coordinates of the commit that added them). After stays the working tree's text (docs say so); a working-tree file that cannot be read other than absent is a defect (`readWorking` raises), not a deletion. A first baseline taken again (after a rewritten history) is keyed `git/<workspace>/<to>/<n>`, so it is appended and read back at a restart.
- Second review, not changed (documented instead):
  - The skip set of `afterImport` is in memory, for one run: after a crash or defect between `followImported` and `followHead`'s record, the next sync imports nothing and `followHead` follows those decisions from the baseline too. The suggested guard (skip a decision whose events a commit not in the baseline's history added) is not safe as stated: a person who commits the exported `.lem/ledger` files together with an edit of the span (`git add -A`) would have that decision skipped, and the edit would never be followed, which is the case the first review's major fix closed. Telling an imported anchoring apart from this clone's own needs the anchors' source commit recorded per decision (a new stream entry or index field), which is more than a nit. The remaining case needs a crash and a span whose digest also matches at its lines in the baseline's text; `docs/modules/ledger.md` lists it under the known limits.
  - While nothing is anchored, each HEAD change a sync sees appends one short entry to `ledger/<store>/git-anchors` (kept forever). Keeping that baseline only in memory (recording only once something is anchored) would lose it at a restart between the first anchoring and the next commit, and the start's sync would follow from an older persisted baseline. An event log has no overwrite, and reusing keys would make `recordAnchoredAt` treat the new move as a duplicate (its exactly-once rule). So the growth stays (one entry per HEAD change seen at a sync, not per commit), and the docs say so.
- Host slots are not in the variants or TypeScript goldens (`HostSlots.all` is the host's own list), so no golden or profile id changed for `ledger.anchors.git`.

## Decisions
G1 Branch switches. Question: what to do when HEAD moves to a commit that does not descend from the old one (checkout, reset, rebase)? The reactor never restores a lost span, so losses written on a switch would leave decisions stale after switching back. Options: (a) follow every move fully, losses included; (b) forward moves (fast-forward, merge, commit, an imported decision's commit) follow fully, and other moves write only Reanchored, never AnchorLost, while the lazy check flags mismatches on that branch; (c) non-forward moves write nothing and only move the baseline. Recommend (b): a switch is not a loss (as in T302g), and no person's act is needed after switching back.
G2 Clones disagreeing on stale. Question: reactor anchor events sit inside the exported prefix (T302 D1), so two clones that follow the same pull write concurrent Reanchored/AnchorLost events in the shared DAG (D3). Decision.apply is order-dependent for them, and the T302c property checks only status, answer, candidates and heads. Options: (a) accept and document it (anchor state is best-effort; the next settlement converges, and the lazy check shows the truth now); (b) a convergent fold: a span lost on any branch stays lost unless a person's Reanchored descends from that loss, concurrent moves are resolved by the lower event hash, and the topological-order property gains Anchors/Lost/Stale; linear v1 chains fold as before; (c) write no git-driven anchor events and keep an in-memory anchor view instead (departs from D9). Recommend (b): stale is status-like and shown to people and agents (D10). If it is too big for this lane, (a) now and (b) as a follow-up.
G3 Renamed files. Question: a git rename loses the file's spans, because Reanchor keeps a span's path. Options: (a) lost, and a person reanchors; (b) follow renames with a new path-changing reanchor (new event semantics, codec and goldens). Recommend (a) in T302h, with (b) as a follow-up if renames prove common.
G4 Workspaces not opted in. Question: should commits made outside lem in a workspace without .lem/ledger (no git store) also be followed? Options: (a) only opted-in workspaces, inside GitImporter's run; (b) also any git workspace with Repo decisions, behind a HEAD-only gate. Recommend (a): it serves the goal (decisions travelling between clones) with the one existing gate; (b) can follow later.
