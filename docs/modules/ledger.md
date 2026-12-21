# Decision ledger (spec §12)

The ledger keeps choices among alternatives, with their rationale: agents open decisions, suggest
answers, add findings and draft why; only people settle, reopen, discard, supersede, promote and write why. Permissions are
not here (the grants log, spec §13). Built in T301a–e, with follow-ups T301g (agent questions), T301h (drafted why), T301i (anchors and staleness) and T301j (one request per question); plans and as-built notes in
[`docs/plans/t301-ledger-core.md`](../plans/t301-ledger-core.md) and
[`docs/plans/t301-followups.md`](../plans/t301-followups.md).

## Modules

| Module | What |
|---|---|
| `src/Lem.Ledger` | The pure core (Fable-safe: FSharp.Core, Lem.Contracts, Lem.Identity): the model, `Decision` (decide, evolve, react, recover), `Sha256` (its own SHA-256), `Hash` (ids, event hashes), every codec (event schema v1, goldens never regenerated; `Codecs.readStored` verifies and upcasts kept events), `GitLayout` and `Export` (the git store's files and what it gets, T302b), the `ledger/*` messages and the `ledger.decision` request kind's types. Exposed by `Lem.Sdk`. |
| `src/Lem.Ledger.Host` | `LedgerMachine` (one actor per decision), `WorkingStore` + `LedgerIndex` (streams, index, projection), `LedgerService`, `LedgerProtocol` (`ledger/*`), `Delivery`, `GitSync` (the exporter to the git store, T302e, and the importer from it, T302f), `GitAnchors` (code spans followed over git commit transitions, T302h). |
| `src/Lem.Sdk/Ledger.fs` | The `LedgerStore` contract, its providers (`LedgerStoreProvider`, `LedgerStoreSite`, `ILedgerStoreEnv`) and their contribution type (`ledger-store`, privileged). |
| `extensions/Lem.Ext.LedgerGit` | `lem.ledger.git`, the bundled `git` provider: the git store (below). |
| `src/Lem.Host/LedgerStores.fs` | `LedgerStoreProviders`: opens contributed providers for the host's workspace, with the host's files (confined to `.lem/ledger`) and shell; `LedgerGitFiles`: the README and `.gitignore` `lem ledger init` writes, and which decisions have uncommitted files. |
| `src/Lem.CodeAct/LedgerBindings.fs` | The kernel API (`lem.ledger`), `LedgerHands` on the hands. |
| `src/Lem.Host/LedgerCommand.fs` | `lem ledger list|show|settle|why|reopen|discard|init`. |

## Machine

Each decision is a stream `ledger/<store>/<decision-id>` of `StoredEvent`s (schema version, canonical
hash, parents = the decision's heads when it was appended, decision, event, sender, time). Its actor is the
single writer. `Decision.decide` freezes the question; options and criteria are append-only and
idempotent by key; only an `Actor.Person` whose id is a `user:` principal settles, reopens, discards,
supersedes, promotes and writes why; agents and people draft why (below); the host's anchoring reactor and
people move and lose code spans (below); a person resolves a conflict (`ResolveConflict`, below). `Decision.react` gives intents: `Ask` on `Opened`/`Reopened` that leave it open,
`Deliver` where a settlement is first put in force (`Settled`, or a resolution or reopening that put one in force the origin never got), `Withdraw` on `Discarded`/`Superseded`, nothing while `Conflicted`; they run in order.

## Causal DAG and conflicts (T302c)

A decision's events form a DAG by their parents (`History`: `heads`, a deterministic `topological`
order, `ancestors`, `concurrentSettlements`). The working store keeps a chain until a fork is imported
(`LedgerStore.Append` accepts events whose parents it has; an unknown parent, or a second parentless event,
is `LedgerAppendError.Conflict`); a local command's first event then follows every head (`Hash.follow`),
which merges the branches (`DecisionState.Heads`, written as `heads` only when there are several).

`Decision.evolve` folds the settlements from the DAG: the latest `Settled`, `Reopened` and
`ConflictResolved` events are those no other of them follows. No settlement among them: open. One answer:
settled (a merge with the same answer keeps the settlement in force, and delivers nothing new). Different
answers: `Conflicted`, with the candidates in `DecisionRecord.Conflict` (`conflict` in the state and in
summaries): nothing in force, agents not bound, and every other command refused by status. A person
resolves it with `ResolveConflict(chosen, rejected)` (`ledger/resolveConflict`, owner only), naming every
candidate; `ConflictResolved` puts the chosen settlement in force. An event concurrent with a discard or
supersession leaves the decision ended (of two concurrent ends, the lower hash stands). Folding the same
events in any topological order gives the same status, settlement and candidates (`HistoryTests`).

Anchors fold convergently too (T302h, G2): the fold keeps, per event, the opening's anchors as that event's
branch leaves them (`DecisionHistory.Slots`, one `AnchorSlot` per opening anchor: `Current`, `Lost` or `Dropped`
with the event that last changed it). A chain folds `Anchors` and `Lost` with `apply`, exactly as in version 1;
once an event did not follow every head (`DecisionHistory.Forked`), the record's anchors are the merge of the
heads' slots: the latest change of a slot when one follows every other; of concurrent changes, a drop (a
settlement while it was lost), else a loss, else a move, each the one of the lowest event hash. So a span lost
on any branch stays lost unless a change that follows the loss (a person's reanchoring, or settling again)
restored it, and every topological order folds to the same `Anchors`, `Lost` and `Stale` (`HistoryTests`).

The fold keeps the ancestry it needs in `DecisionState.History` (each event's parents, the settlements,
where each was put in force): derived, never written, and left out of equality, so a state read from JSON
folds further events of its chain alike, while a fork needs the events (`Decision.replay`). The index
records `conflicted` as a status and `resolved` as a change (both additive).

## Ids and keys

- A decision's id is `d-` and 16 hex digits of the SHA-256 of canonical `{scope, key}`: opening is
  idempotent per (scope, key), and promotion keeps the id.
- Agents' commands are keyed by what caused them; from cells, `<turn EventRef>/ledger/<op>/<key>`
  (`<key>`: the decision key for `open` and `ask`, `<decision>/<finding id>` for `addFinding`,
  `<decision>/<digest of answer and rationale>` for `suggest`, `<decision>/<generation>/<digest of the text>` for `draftWhy`, the
  generation read in the hands). Without a key, a digest of the decision,
  principal, actor and command (traced as `ledger.key-derived`).
- People's commands use the client's key (`client/<client id>/<key>`), else the decision's head.
- What the host does about a ledger event is keyed `<ledger stream>#<seq>/{ask,deliver,withdraw}`.
- The oracles of hashes and ids: `tests/Lem.Ledger.Tests/golden/events-v1.jsonl` (every event's hash and
  decision id, never regenerated) and `HashTests`' vectors (the SHA-256 against .NET's). A port of `Lem.Ledger`
  (Fable, T508) recomputes them.

## Drafted why (T301h)

- `DraftWhy(generation, text)`: from an agent or a person (a person's actor must be the sender), while
  the decision is open or settled. The generation is the latest draft's + 1; the same generation and
  text again changes nothing; another text for a taken generation is `ledger.draft-taken`. The text is
  at most `MaxBody`. `WhyDrafted` folds into the record's `drafts` (generation, text, sender's principal).
- `Settle`'s `draftRevision` is the draft the person adopts: 0 (none) to the latest generation; above
  it is `ledger.invalid`. The record's `adoptedDraft` is the settlement in force's, recorded only when that draft exists when it settles (an old settlement naming a later draft adopts nothing); a reopening clears it
  and keeps the drafts.
- `Decision.why` is the effective why: a person's (`WhySet`, source `person`), else the adopted draft
  (`adopted`), else the latest draft (`draft`, unreviewed). Agents see the source in `relevant`/`check`
  results (summaries' `why`), so they can tell a person's why from a guess.
- The state codec writes `drafts` and `adoptedDraft` only when set, so a state without drafts is written
  as before (`golden/state.json`); `golden/state-v1-drafts.json` keeps one with them.
- A settlement delivered to a session (`DecisionSettled`) carries `invite`, asking for
  `ledger.draftWhy`, when it adopted no draft and no person wrote why (`DecisionRequest.invite`); run
  steps get none.
- People: `lem ledger settle … --adopt-draft[=<generation>]` (the latest when no generation),
  `lem ledger why <decision> <text>` (`ledger/setWhy`), and `lem ledger show` lists the drafts and the
  why with its source. The TUI's decision card asks `ledger/get` once for the latest draft, shows it, and
  `a` (`Alt+A` on a text card) adopts it with the settlement.

## Anchors and staleness (T301i)

- `Anchors` (pure, Fable-safe): a code span's digest is `sha256:` and the SHA-256 of its lines, each
  followed by `\n` (CRLF and LF alike; D8). `follow anchor before after` (`followLines` on lines split
  once) gives `Unchanged`, `Moved span'` or `Lost` (file deleted or empty of it):
  - with the file before (the reactor, T302): the line map decides first (common prefix and suffix, then
    the longest common subsequence of the changed region when it has at most `MaxDiffCells` cells,
    checked without overflow). Lines the change left together are unchanged or moved, so two copies of
    a block keep their own anchors. When a hunk touched the span, it moved only if the same lines are
    among the lines the change added (a block cut and pasted), compared line by line; otherwise it is
    lost, even when an identical block is elsewhere in the file (its own lines changed: D10);
  - without it (the lazy check): unchanged when the digest still matches at the span, else the nearest
    span with the digest, else lost. This cannot tell an edited span from an identical block elsewhere,
    nor two copies apart, and it hashes each candidate window; files over `MaxSearchLines` are not
    searched.
- `Reanchor anchors` moves current, not lost, code spans: each anchor must have the path and digest of
  one (an anchor is never added, nor a digest changed); spans already there change nothing.
  `LoseAnchor anchor` marks a current code span lost; lost already changes nothing. Only
  `Actor.Agent ledger.anchors` (`Decision.Anchorer`, the host's reactor) and people send them (D11): no
  kernel binding. The record's `Anchors` are the current ones and `Lost` the lost ones (kept on promote
  and reopen); `Stale` is settled with a code span lost (D10): a moved span is not stale, and nothing
  reopens a stale decision. The state codec writes `anchors` only when they differ from the opening's
  and `lost` only when any (`golden/state-v1-anchors.json`); version 1's `reanchored`/`anchorLost` events
  about other anchors fold to nothing.
- A person clears staleness: a person's `Reanchor` of a lost span (where it was, or at other lines with
  its digest; a lost span is paired before a current one of the same path and digest) restores it (the reactor's never does: `Reanchored` from a `user:` principal folds lost
  spans back); or a person settles again (reopen, settle): a settlement drops the spans lost by then from
  the current anchors, as the person decided with the code as it is.
- The index looks paths up by the current anchors; `check` by digest uses current spans that are not
  lost and flags stale decisions; `relevant` puts stale ones after the others; `query`/`relevant`/
  `ledger/list` take `stale` (true: only stale, false: only others). Summaries carry `stale` and `lost`,
  `ledger/get` the state's `lost` and a top-level `stale`.
- At the end of each turn (`ledger.anchors.follow = turn`, the default; `off`), `Anchoring.runner` around
  the turn runner runs `HostAnchors.afterTurn`, which returns at once when no decision the session sees
  has a code span that is not lost (`Anchoring.anyAnchored`). Otherwise it reads the session's step
  journal (the whole of it: it has no index by turn), takes the turn's net change (`AgentChanges.net`: one
  snapshot diff from the snapshot before the changing call that started first to the one after the call
  that finished last; a cell's calls may run at once), reads the anchored files there
  (`Snapshots.Show`, envd's `snapshot/show`) and follows them (`Anchoring.follow`): a `Reanchor` per
  decision and file, keyed `<turn EventRef>/reanchor/<decision>/<path>`, and a `LoseAnchor` per lost span
  (`…/lost/<span>`). A turn recovered after a crash runs it again: sent commands are keyed, and following
  from the state they left changes nothing. Failures are traced (`ledger.anchors.failed`,
  `ledger.anchors.unavailable`) and never fail the turn.
- Lazily, read-only: in a session's hands, `relevant` and `check` compare each current code span with
  the workspace now (plain repo-relative paths only; each file read and split once per call) and give
  `checks` per span (`fresh`, `moved` with its span, `stale`); a settled decision with a stale span is
  stale there, filtered and ranked as such. `relevant` checks at most the index's result (20 by default);
  with a `stale` filter it lifts that cap (stale ones rank last, so the cap would cut them) and applies
  the limit after filtering.
  Nothing is written; the reply is journaled, so replay answers the same. Edits outside lem show here.
- People: `lem ledger list --stale` (stale ones of any status), a `[stale]` mark in `lem ledger list`,
  and `lem ledger show` lists anchors, lost ones and staleness.
- Over git (T302h, `ledger.anchors.git = follow`, the default; `off`), in an opted-in workspace only (G4): pulls,
  merges, commits and checkouts made outside lem move or lose the code spans of the repository's open and
  settled decisions (by its portable id or an alias; session decisions stay with turns' ends and the lazy
  check) once per commit transition. The host's git importer runs it after each import, i.e. only when the
  fingerprint changed (host start, turn start, client reads; `lem ledger` without a serving host follows
  nothing): `GitAnchors.followImported`, then `GitAnchors.followHead` (see Stores). It uses the same
  `Anchors.follow` from the baseline commit's text (`git show`) to the working tree's, as
  `Actor.Agent ledger.anchors`, keyed `git/<from>..<to>/reanchor/<decision>/<path>`; a span whose digest does
  not match at its lines in the baseline's text falls back to the lazy branch on the working tree's (so what a
  turn followed already sends nothing more). HEAD that does not descend from the baseline (a checkout, a
  reset, a rebase) only moves spans and never loses one (G1): a branch switch is not a loss, and the lazy
  check flags the mismatch while it lasts. A checkout of a branch that does descend from the baseline is a
  forward move, followed fully: so a span lost by a commit on a feature branch (`git checkout -b`, a commit
  that edits or deletes it, a sync) stays lost after switching back to the branch it came from; a person
  reanchors it (or settles the decision again) there. A rename loses the file's spans (G3: `--no-renames`); a
  person reanchors. The spans are followed to the working tree's text, so an uncommitted edit in a file the
  commits also changed is followed with them (an edit inside a span loses it, as a turn's edit would); an
  uncommitted edit in a file no commit changed stays with the lazy check. A file that cannot be read (access
  denied, locked) is a defect (`ledger.anchors.failed`), never a deletion.

## Stores

The working store (host-local, on the host's event log) keeps every decision's stream, an index stream
`ledger/<store>/index` (one entry per opening, status change and promotion, and one `in-git` entry per event
in the git store, T302e), and an in-memory projection
(scope, path prefix, anchor paths and globs, topics, words) rebuilt at start. `LedgerService.ledgerStore`
is the `LedgerStore` contract over it: `Read`/`Watch` by `ScopeQuery` and cursor, `Append` of stored
events byte for byte (through the decisions' actors).

**Git layout and export (T302b, pure).** The git store (T302d) keeps one file per stored event,
`.lem/ledger/<decision id>/<hex>.json` (`GitLayout.path`; `<hex>` is the event hash's 64 digits without
`sha256:`); `GitLayout.parsePath` names an event's file back and refuses anything else (READMEs, temporary
files, upper-case hex, other depths, `\` separators). A file is the stored event's JSON, indented, and a final
`\n` (`GitLayout.render`); the hash is over the canonical form, so the layout never changes it.
`GitLayout.parse` reads strict JSON (a BOM and CRLF are fine) through `Codecs.readStored`: the hash must be
the SHA-256 of the members as written (every member but `hash`, unknown ones too), then the upcasters (none:
v1 is the only version) bring older versions up; a version later than `Codecs.SchemaVersion` is refused, and a
current-version event must hash the same once decoded (nothing dropped or rewritten). `GitLayout.parseAt`
also checks that the file holds the event its path names. `Export.exportable` gives what a git store gets of
one decision's working chain: the longest prefix ending at a trigger (`Settled`, `Reopened`, `Superseded`,
`Discarded`, `ConflictResolved`, `Promoted`, a person's `WhySet`), byte for byte (suggestions and drafts
inside it too); nothing for a decision whose current scope is a session or a repository id that is not
portable, or whose prefix holds no settlement (never settled); refused when the chain names a path-shaped
repository.

**Git store (T302d).** Ledger stores besides the working store come from `ledger-store` contributions
(privileged, native only): a `LedgerStoreProvider {Id; Description; Open}` whose `Open` takes a
`LedgerStoreSite {Workspace; Repo}` and runs in `ILedgerStoreEnv` (the extension's environment, the host's
`IFs` and `IShell`; `LedgerStoreEnv`, `LedgerStoreEnv.withScope` for the store's later calls). `None` means the
workspace has not opted in. The host opens providers with `LedgerStoreProviders.openAt`/`openAll`
(`src/Lem.Host/LedgerStores.fs`), its files confined to `<workspace>/.lem/ledger`; the exporter (below) writes
to the first that opens. The bundled `lem.ledger.git` (`git`) opens only for a portable repository id, and
gives `None` without a `.lem/ledger` directory. Its store:
- `Append` checks the events as the working store does (`History.check`, `History.unknownParent`: the same
  `Invalid` and `Conflict` cases), refuses (`Refused`) a path-shaped repository id in an `Opened` or `Promoted`
  event and a decision id or hash that `GitLayout.parsePath` would not read back (a path in the id), and writes
  each new event to a temporary file (`.<name>.tmp`, beside it) that it then moves into place. Before it writes,
  it adds `.lem/ledger/.gitignore` when it is missing (`GitLayout.IgnoreFile`, `GitLayout.ignoreText`: `*.tmp`,
  which also matches the `.<name>.<random>.tmp` the host's file writes make on the way): the exporter writes in
  the background, so a `git add -A` meanwhile (a person's, a script's) would otherwise list a temporary file
  and fail with `unable to index file` once it was moved away (T156d). Ignored files are never listed. A
  workspace opted in before the file existed gets it at its next export; a file a person changed is kept. The
  `.gitignore`, like the README, is not an event's file: `Read` and the host's fingerprint, `uncommitted` and
  `locate` see only `<decision id>/<hex>.json`; like the README, it changes the fingerprint only when it is
  created or a person edits it. Writing it is the one write before the rule exists: it goes through the host's
  own temporary file once per workspace (at init, or at the first export of a workspace opted in earlier). It never
  overwrites: a file already at the name must hold the event, else the append is refused and the file stays.
  It keeps what it is given: choosing the prefix (`Export.exportable`) is the exporter's job (T302e), so the
  conformance suite's session and open decisions are kept too.
- `Read` lists `.lem/ledger/<decision id>/` (other names are ignored, as are files starting with `.`), parses
  each file with `GitLayout.parseAt` (a BOM and CRLF are fine; a file is read again only when its size or
  time changes), orders each decision's events topologically and selects decisions by the scope their events
  fold to. An event is given only once its parents are (one whose parent's file is not there yet, mid-pull, waits and is listed in `Skipped` as waiting), so the order a reader saw always holds and new events come after it; only when files it gave are gone (a history rewrite, T302g) is the order topological again, and positions may shift. Files that are not sound events (corrupt, a later version, an
  event their path does not name, not a file) are left out and listed in `LedgerPage.Skipped` (empty for the
  working store), for the host to report.
- `Watch` wakes on its own appends and polls the directory every `LedgerGit.pollInterval` (2 s, on the
  extension's clock) for files a checkout or pull brought.

**Export (T302e).** A workspace opts in with `lem ledger init`, which writes `.lem/repo.json` (the portable id),
`.lem/ledger/README.md` (the directory is the opt-in, D8) and `.lem/ledger/.gitignore` (the store's temporary
files are never staged). `.lem/repo.json` is also written under a temporary name, in `.lem`, but only by
`lem ledger init` and a person's first promotion when there is no file, never in the background, so it is not
ignored. At start, after reading the repository's ids,
the host opens the `ledger-store` providers of the binary for `{Workspace; Repo}` (nothing without a portable
id or without `.lem/ledger`; a provider that fails is a host warning) and starts `GitSync` on the first store
that opens; it stops before the ledger. The exporter is a `LedgerService.watch` of the repository's scope (its
portable id: decisions under an alias, a path, are never selected) from the start of the working store. At each
trigger (`Export.isTrigger`) it reads the decision's stream, takes `Export.exportable`, leaves out the events
the index says were in git once, appends the rest to the git store and records each event the store now holds
as an `IndexChange.InGit` entry (`{"change": "in-git", "hash": …}`, with the decision's scope and status after
the event, keyed `<stream>#<seq>/git`; additive: older entries read as before, and `WorkingStore.start` keeps
them apart from the decision's own entries, in `WorkingStore.InGit`). The append and its record are shielded
from cancellation, so files written are recorded also when the host stops. So a restart exports nothing again,
and a file that went away (a reset, a person) is never written back (D5: T302g flags it); a later trigger of
that decision then fails with a `Conflict` (its parent is not there). The host writes files only: it never
stages or commits (D4). A refusal (a chain that names a path-shaped repository, a store's `Refused`) is traced
as `ledger.git.refused`; any other failure, a store that throws included, as `ledger.git.failed`; neither
reaches the command that settled, and the watch goes on (the next trigger, or the next start, tries again).
An export reads the decision's whole chain, so triggers it covered are skipped (`GitExporter.Covered`): a start
reads each decision once. A watch that ends with a defect is traced as `ledger.git.stopped` (an error).
`lem ledger list` marks decisions whose files are not committed `[uncommitted]` and `lem ledger show` says so
(`LedgerGitFiles.uncommitted`: `git status --porcelain -z` of `.lem/ledger` in the workspace the command runs
in). Limits: providers are opened at start only (a workspace that opts in while its host runs exports from the
next start), and `lem ledger settle` without a serving host settles on its own ledger, which exports nothing:
the next host start exports it.

**Import (T302f).** The host brings the working store up to date with the git store (`GitSync.importFrom`):
it reads every decision of the store, and for each in the repository's scope appends the events the working
store lacks, in the store's order (each after its parents), through the working store's `LedgerStore.Append`
(the decision's actor). Every event of the store the working store then holds is recorded `InGit`, so the
exporter never writes it back. Branches that settled differently fold to `Conflicted` (T302c): the decision
has no settlement in force and nothing is delivered until a person resolves it (`lem ledger resolve`,
`ledger/resolveConflict`); the resolution follows both heads, is exported as a two-parent file and, once
committed and pulled, settles the other clones. The same answer on both branches merges without a conflict.
A chain that names a path-shaped repository is refused (D15, `ledger.git.refused`); decisions of another
repository or a session are left alone; a decision the working store does not take (an unknown parent, a
second history: two clones that opened the same scope and key apart, or an invalid chain: a malformed file)
is traced as `ledger.git.failed` and tried again when the files change; only an import the ledger refused
because it was stopping is tried again at the next sync (`GitImport.Retry`). A chain whose every event is `InGit` already (the host's own exports) is skipped
without reading the working store. Imports also trace `ledger.git.imported`, `ledger.git.conflict` and
`ledger.git.skipped` (each file the store skipped). `GitImporter.Sync` runs at host start (before the exporter
starts), at each turn's start (`GitSync.runner`, around `Anchoring.runner`) and before `ledger/list`, `get` and
`query` (`LedgerProtocol.handlersWith`); it imports only when the workspace's fingerprint changed
(`LedgerGitFiles.fingerprint`: the HEAD commit, read from git's files without starting git (`git rev-parse
HEAD` only when they cannot say, e.g. a reftable store), a digest of the `.lem/ledger` listing (D6) and a
digest of the refs' files (`refs` and `reftable` of the common git directory, and `packed-refs`, T302g)), one
import at a time; the fingerprint is kept only once its import ran to its end without a failure to retry.
The listing costs one directory read per decision at every turn start and client read: T303a's panel
lists every 20 s only while it is open; a cheaper gate may still be wanted. Agents: `check` also gives conflicted
decisions, and `relevant` gives them as before, each with its candidates (`conflict`) and no answer: a
conflicted decision binds nothing. Limits: `lem ledger` without a serving host runs its own ledger, which
does not import: what a pull brought is imported at the next host start.

**History rewrites (T302g).** Each import is followed by `GitSync.compare`: every event recorded `InGit` is
looked up in git (`LedgerGitFiles.locate`: the working tree, then `git ls-tree -r HEAD -- .lem/ledger`, then
`git log --all --not HEAD --relative --name-only -- <paths>` in batches of 100) and each decision with events once in git
gets a `GitStatus` in the projection (`Projection.Git`, in memory only: a restart compares again at its first
sync, so the flags survive it): `present` (every file in the working tree or at HEAD), `elsewhere` (some only in
another ref's commits, which HEAD does not reach: a branch switch is not a loss) or `missing` with the events in no
ref (a reset, a rebase or a force-pull that dropped the commit) or deleted in HEAD's own history (a `git rm` or a
revert on this branch, which no other ref keeps; the reflog does not count, so a reset is missing before the reflog
expires too). A missing decision is traced `ledger.git.history-missing` (a warning) at each compare; its files
are never written back (D5: `InGit` keeps the exporter from it; its next trigger fails with a `Conflict` until a
person restores the files). Agents: `check` leaves out a decision whose history is `elsewhere` (its settlement
is another branch's, so it binds nothing here) and `relevant` gives it with `git`; a `missing` one still answers
(the loss is flagged, the decision stands). `lem ledger list` marks `[history missing]` and `[other branch]`,
`show` explains them (and lists the missing events); `lem ledger` without a serving host compares before it
runs. The compare runs only when the fingerprint changed; the fingerprint covers the refs (their files'
listing), so a branch that held `elsewhere` events deleted, or a lost commit kept by a new branch, is seen at
the next sync.

**Anchors over git (T302h).** After each import (and its compare), the importer follows code spans over git
(`GitAnchors.afterImport`, with `GitAnchoring`: the workspace's git as functions, `GitTree`, from
`LedgerGitFiles.gitTree`: `head`, `git merge-base --is-ancestor`, `git diff --name-only --no-renames --relative
<from> <to> -- <paths>` in batches of 100, `git show <commit>:./<path>`, the working tree and `addedIn`; the
workspace's key, `sha256:` and the SHA-256 of its absolute path; and the slot's mode):
- `followImported`: each decision the import gained events for is followed from the commit that added its
  newest imported event (`git log --diff-filter=A`) to the working tree, cause `git/import/<hash>`, so a decision
  settled in another clone lines up with this clone's code; none when no commit of HEAD's history added it.
- `followHead`: the workspace's first time, HEAD is recorded as its baseline and nothing is followed; while no
  visible decision has a live code span, the baseline only moves to HEAD (so the first commit after the
  workspace's first anchored decision is followed; each such move appends one short entry to the stream below,
  one per HEAD change a sync sees, not per commit); when HEAD is another commit than the baseline, the anchored
  files that changed between them are followed (moves only unless HEAD descends from the baseline, G1) with the
  cause `git/<from>..<to>`, and then HEAD becomes the baseline. A transition the workspace made before (a switch
  away and back) gets `/<n>` (`git/<from>..<to>/<n>`), so its commands are not taken for the earlier ones. A
  baseline git no longer knows (a rewritten history) is replaced by HEAD, traced `ledger.anchors.unavailable`.
  The decisions `followImported` followed in the same run are left out: their spans are in the coordinates of
  the commit that added them, not the baseline's.
- The baselines are the stream `ledger/<store>/git-anchors`, kept forever (`GitAnchored`: `{"workspace", "from"?,
  "to"}`, keyed `git/<workspace>/<from>..<to>[/<n>]` or `git/<workspace>/<to>[/<n>]` for a first baseline; golden
  `tests/Lem.Ledger.Host.Tests/golden/git-anchors-v1.jsonl`), read at start (`WorkingStore.anchoredAt`,
  `recordAnchoredAt`). The record follows the commands: a crash in between follows the same transition with
  the same keys, so nothing is sent twice.
- Traces: `ledger.anchors.git` (from, to, files, decisions), `ledger.anchors.followed` per decision and file;
  a defect is `ledger.anchors.failed`: it never fails the import, and the baseline does not move (the
  fingerprint is kept as before, so the next change of it follows again).
- Known limit (crash between the two follows): which decisions `followImported` followed is known only in the
  run. A crash or defect after it and before `followHead` records the baseline leaves the baseline where it was,
  and the next sync imports nothing, so `followHead` follows those decisions from the baseline too; only a span
  whose digest also matches at its lines in the baseline's text moves twice (else the lazy branch leaves it).
- Known limits: worktrees and clones of one repository on one machine share the user's working store and the
  portable id, so Repo anchors describe whichever workspace followed them last (turn edits share this); an agent
  running `git checkout` inside a turn is followed by the turn's end as an edit.

## Service

`LedgerService`: `openDecision`, `appendOption`, `appendCriterion`, `suggest`, `addFinding`,
`settleFinding`, `draftWhy` (agents, as a `LedgerCaller`); `settle`, `reopen`, `discard`, `supersede`, `promote`,
`setWhy` (a `Person` the host verified); `get`, `query`, `relevant`, `check`, `watch` (replay, then live),
`await` (until settled, discarded or superseded; survives a restart).

## Client protocol

`ledger/list`, `get`, `query`, `subscribe` (+ the `ledger/event` and `ledger/gitStatus` notifications) for viewers;
`ledger/settle`, `setWhy`, `reopen`, `discard`, `supersede`, `promote` for the owner only, the caller made a person by
`IdentityServer.caller`. `ledger/get` returns the state with its effective why beside it
(`ProtocolCodecs.view`: a top-level `why {text, source, generation}`); summaries in `list` and `query`
carry the same `why`. `ledger/promote` puts a decision in the host's repository when its params name
none or name it (by its portable id or an alias), and refuses another (`NotPromotable`): a host's agents see
only its repository's decisions. The event always carries the portable id (`LedgerRepoSource.Ensure`: the
first promotion writes `.lem/repo.json`), never a path. The CLI does the same through a serving host, or its
own ledger when none serves. Where a decision's history in git is now (T302g, below `Stores`) is the summaries'
and `ledger/get`'s `git` (`ProtocolCodecs.decisionView`: the view's members and `git`), and `ledger/subscribe`
sends `ledger/gitStatus` (decision id → status, for the decisions it selects) when it starts and whenever that
changes.

## Repository id (T302a)

Repo scopes name a repository by a portable id, `r-<16 hex>`, in the committed `.lem/repo.json`
(`{"id": …}`, `HostPaths.projectRepo`). `LedgerRepoFile` (Lem.Host, through the host's `IFs`, `IShell` and
`IIds`) reads it; the first `ledger/promote` (`LedgerRepoSource.Ensure`, only once the promotion is known to be valid: a person,
this repository, a live session decision, a valid path prefix: `LedgerProtocol.promotable`) or `lem ledger init` writes it when there is
none. In a full git repository with commits the id is derived (`LedgerRepoFile.ofRoot`) from the SHA-256 of the root
commit (the least, ordinal, of the roots HEAD reaches, `rev-list --max-parents=0 HEAD`: never other refs, such as
notes, orphan branches or remotes, which differ between clones), mixed with the
workspace's path from the top level (`rev-parse --show-prefix`) when the workspace is below it: clones agree, and
workspaces nested in one repository (or in an unrelated ancestor's tree) get ids of their own, since they share the
user's working store. With no git, no commit yet or a shallow clone, the id is random; the file is written under a temporary name and moved into place, so a file
another writer made first wins. From then on the file wins, also in shallow clones (whose oldest commits are not
roots): the person commits it. `LedgerRepo { Id; Aliases }` is what a host's repository goes by: its id and the
workspace's absolute path (`HostRepo.id`), which decisions promoted before T302a carry. The alias matches at read
time (`LedgerRepo.matches` in the hands, `LedgerService.alias` for the index's queries and `check`; in memory,
set at each start and when the id is written) and is never written: `Decision.handle` refuses path-shaped
repository ids (`LedgerRepo.isPathShaped`), and `ScopeQuery.selects` compares ids exactly, so the git store
(T302) never exports an alias. Grants and environment consent keep `HostRepo.id`: they never leave the host.

**Random ids and conflicts.** Only the file says what a repository's id is, and only the workspace path is an
alias: an id written before another was committed (a random one in a shallow clone or before the first commit, or one
derived on a branch before a merge of unrelated histories, whose HEAD did not yet reach the other root) is no alias of the committed one. To avoid it, deepen a
shallow clone (or make the first commit) and run `lem ledger init` before the first promotion, then commit the file.
When a merge or pull brings a `.lem/repo.json` that differs from the one written here, keep the committed id (take
the incoming version): decisions promoted here under the other id stay in the working store under it and no longer
show in this repository; nothing moves them yet.

## Delivery

A decision opened from a session (`Origin.Session`) gets a session request of kind `ledger.decision`
(`decision/<id>`, `Reply.AsInput`, `Lifetime.Session`, no client capability answers it). A settlement
answers it, so it reaches the turn as an input exactly once (the session's key dedupe and its
`session.not-open` refusal); a discard or supersession cancels it. `Delivery.recover` at the host's start
delivers what was missed, from the session's log. The request's payload (`DecisionAsk`) has the question,
the response and, optional (T301g), the context, the options, and `reason` when the agent's question opened
it (`DecisionRequest.reasonOf`: the topic `agent-question`); clients show it as a card for owners (the TUI's
decision card settles with `ledger/settle`, keyed `<request id>/<request seq>`, or discards), and `lem run`
lists it and points to `lem ledger settle`. CodeAct opens one for a reply's question (`codeact.questions`,
codeact.md "Questions"). Run steps pull: `Delivery.awaitForStep` and
`resumeStep`, keyed `run/<run>/decision/<id>/<seq>/{resume,end}`.

**One request per question (T301j).** An asker (`lem.ledger.ask`, a reply's question) opens the decision,
then its request at once (`Delivery.askOpen`), so the turn can end waiting for it. If the decision opened for
the asking session but its request could not open for a transient reason (`AskFailure.Stopped`: the session
stopped; or the host's sessions have not started), the hands return `LedgerError.AskPending(decision, reason)`
(`ledger.ask-pending`, traced as a warning), not `Unavailable`: the decision's `Ask` intent, or `recover` at the
next start, still opens that request, keyed `<opened>/ask` as `askOpen` keys it, so the asker waits for
`decision/<id>` and never asks another way. A turn that ends `NeedInput` on a request not open yet leaves the
session idle (it keeps only open requests); the settlement answers the request once it opens and starts the next
turn. A session's refusal (`AskFailure.Refused`, e.g. `session.unknown-kind` or an invalid payload) is
deterministic: the `Ask` intent and `recover` are refused too (only traced, never retried), so the hands return
`Unavailable` and the asker asks another way.

## Kernel API (`lem.ledger`)

Core bindings, declared when the hands reach a ledger (`Hands.Ledger`, `LedgerHands.ofService` in the
host; none elsewhere). Results are plain JSON, never handles. There is no settle.

| Binding | Capability | Does |
|---|---|---|
| `ledger.relevant(search?)` | `ledger.read` | decisions matching paths, topics, words, statuses, best first, 20 by default |
| `ledger.check({key} or {digest})` | `ledger.read` | settled decisions with that key in the session, or with a current (not lost) code span of that digest; stale ones flagged |
| `ledger.spanDigest(range)` | `ledger.read` | the digest of a range's lines (`Anchors.spanDigest`), for `check`; a range is also accepted as an anchor when opening |
| `ledger.open(opening)` | `ledger.write` | opens a decision in the session's scope, `Origin.Direct`: nothing is delivered |
| `ledger.ask(opening)` | `ledger.write` | opens it with `Origin.Session(session, turn)`, opens the session's request (`Delivery.askOpen`) and ends the turn `NeedInput [decision/<id>]` (`SessionKernel.Await`); the settlement is the next turn's input. A decision already settled is returned and the turn goes on; one opened by `open` is refused (`notAsked`); one whose request could not open yet fails `askPending`, and the turn still ends waiting for it |
| `ledger.suggest(decision, answer, rationale)` | `ledger.write` | a suggestion by the session's agent |
| `ledger.addFinding(decision, finding)` | `ledger.write` | a finding by the session's agent |
| `ledger.draftWhy(decision, text)` | `ledger.write` | the next drafted why (open or settled); a text drafted before (any generation) changes nothing |

Cells open decisions only in their session's scope (promotion is a person's), as `Actor.Agent <session>`
attributed to `system` via `codeact`.

**What a session sees.** The host gives each session's hands `LedgerHands.ofService ledger sessions
<session> <repo>`, the repo being the host's project's ids (`LedgerRepo`, read from `.lem/repo.json` at each
turn, with the workspace path as its alias; a host serves one). Its lists (`relevant`, `check`) keep only
decisions in `Session <session>` or `Repo` of that repository (any of its ids, any path prefix); `suggest`, `addFinding` and `draftWhy` on any other decision are refused as `unknownDecision`, the same as a
decision that does not exist, so nothing of it is shown; `open` and `ask` take only the session's scope.
The check is the host's, in the hands, so a recording journals what the session was allowed to see.

**`ask` and the cell.** `ask` checks first that a cell runs and has not called `finish`
(`SessionKernel.AskRefusal`: `notInCell`, `finished`) and opens nothing otherwise. After it, the cell's
result is `NeedInput [decision/<id>]`; a `finish` later in the same cell replaces it (the request stays
open, so its answer starts a turn). Several asks in one cell wait for all their requests.

**Pinned text.** The group's declarations and the prompt's section of them are goldens:
`tests/Lem.CodeAct.Tests/golden/ledger.d.ts` and `ledger-prompt.md` (`UPDATE_GOLDEN=1`, review the diff).

`relevant` and `check` are reads (not in the step journal). A recording journals every call as
`Ledger.Call` and records whether the hands had the bindings (`HandsInfo.ledger`, absent when false), so
replay declares the same and answers from the journal without a ledger.

## Plug-in points

- **T302** (`lem.ledger.git`): a `LedgerStoreProvider` contribution whose store passes `LedgerStoreConformance`
  (`tests/Lem.Ledger.Host.Tests/Conformance`, linked into `tests/Lem.Ext.LedgerGit.Tests`); stored events carry canonical hashes and causal parents, so
  histories copy byte for byte; imported forks fold to `Conflicted` (T302c, above).
- **T303** (Decisions panel): `ledger/*` and `ledger/subscribe` (replay, then live, resumable by position), with
  `conflict`, `git` and `ledger/gitStatus` to flag conflicts and rewritten history (restoring lost files is a
  person's act there, D5); `ledger/workspace` (T303a, viewer) for the panel's header: whether the host has a git
  store for the workspace, the checked-out branch, HEAD and the decisions whose files are not committed (the
  host runs git for it, `LedgerGitFiles.workspace`, handed to `LedgerProtocol.handlersWith`: Lem.Ledger.Host runs
  none).
  As built (T303a): the TUI's decisions panel lists with `ledger/list` (every status, filtered on the client) and
  `ledger/workspace` only while it is open (on opening, `r`, every 20 s), shows one decision from `ledger/get` and
  a `ledger/subscribe {decision}` replay folded with `Decision.evolve` (its history; the subscription is cancelled
  when the panel leaves it), and sends `settle`, `setWhy`, `reopen`, `discard`, `promote` (repo `None`: the host's)
  and `resolveConflict` (rejected: every other candidate) with idempotency keys
  `<decision>/<seq seen>/<action>[/<digest>]`. `supersede` is not offered (P6 b).
- **T306b** (Choice gates): `Delivery.awaitForStep` / `resumeStep`.
- **T402** (judgments): `relevant` and `check` are the baseline before judgments.
- **T404** (triggers): a `LedgerService.watch` on `Settled`.

## Not yet

A host drafter of why (D5's optional `ledger.whyDrafter = off|model`, a model call on `Settled`) is not built:
agents draft through `lem.ledger.draftWhy`.
