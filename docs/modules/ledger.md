# Decision ledger (spec §12)

The ledger keeps choices among alternatives, with their rationale: agents open decisions, suggest
answers and add findings; only people settle, reopen, discard, supersede and promote. Permissions are
not here (the grants log, spec §13). Built in T301a–e; plan and as-built notes in
[`docs/plans/t301-ledger-core.md`](../plans/t301-ledger-core.md).

## Modules

| Module | What |
|---|---|
| `src/Lem.Ledger` | The pure core (Fable-safe: FSharp.Core, Lem.Contracts, Lem.Identity): the model, `Decision` (decide, evolve, react, recover), `Hash` (its own SHA-256, ids, event hashes), every codec (event schema v1, goldens never regenerated), the `ledger/*` messages and the `ledger.decision` request kind's types. Exposed by `Lem.Sdk`. |
| `src/Lem.Ledger.Host` | `LedgerMachine` (one actor per decision), `WorkingStore` + `LedgerIndex` (streams, index, projection), `LedgerService`, `LedgerProtocol` (`ledger/*`), `Delivery`. |
| `src/Lem.Sdk/Ledger.fs` | The `LedgerStore` contract and its contribution type (`ledger-store`, privileged). |
| `src/Lem.CodeAct/LedgerBindings.fs` | The kernel API (`lem.ledger`), `LedgerHands` on the hands. |
| `src/Lem.Host/LedgerCommand.fs` | `lem ledger list|show|settle|reopen|discard`. |

## Machine

Each decision is a stream `ledger/<store>/<decision-id>` of `StoredEvent`s (schema version, canonical
hash, parents = the previous head in the working store, decision, event, sender, time). Its actor is the
single writer. `Decision.decide` freezes the question; options and criteria are append-only and
idempotent by key; only an `Actor.Person` whose id is a `user:` principal settles, reopens, discards,
supersedes, promotes and writes why; `WhyDrafted`, `Reanchored`, `AnchorLost` and `ConflictResolved` are
in the v1 codec but refused for now. `Decision.react` gives intents: `Ask` on `Opened`/`Reopened`,
`Deliver` on `Settled`, `Withdraw` on `Discarded`/`Superseded`; they run in order.

## Ids and keys

- A decision's id is `d-` and 16 hex digits of the SHA-256 of canonical `{scope, key}`: opening is
  idempotent per (scope, key), and promotion keeps the id.
- Agents' commands are keyed by what caused them; from cells, `<turn EventRef>/ledger/<op>/<key>`
  (`<key>`: the decision key for `open` and `ask`, `<decision>/<finding id>` for `addFinding`,
  `<decision>/<digest of answer and rationale>` for `suggest`). Without a key, a digest of the decision,
  principal, actor and command (traced as `ledger.key-derived`).
- People's commands use the client's key (`client/<client id>/<key>`), else the decision's head.
- What the host does about a ledger event is keyed `<ledger stream>#<seq>/{ask,deliver,withdraw}`.

## Stores

The working store (host-local, on the host's event log) keeps every decision's stream, an index stream
`ledger/<store>/index` (one entry per opening, status change and promotion), and an in-memory projection
(scope, path prefix, anchor paths and globs, topics, words) rebuilt at start. `LedgerService.ledgerStore`
is the `LedgerStore` contract over it: `Read`/`Watch` by `ScopeQuery` and cursor, `Append` of stored
events byte for byte (through the decisions' actors).

## Service

`LedgerService`: `openDecision`, `appendOption`, `appendCriterion`, `suggest`, `addFinding`,
`settleFinding` (agents, as a `LedgerCaller`); `settle`, `reopen`, `discard`, `supersede`, `promote`,
`setWhy` (a `Person` the host verified); `get`, `query`, `relevant`, `check`, `watch` (replay, then live),
`await` (until settled, discarded or superseded; survives a restart).

## Client protocol

`ledger/list`, `get`, `query`, `subscribe` (+ the `ledger/event` notification) for viewers;
`ledger/settle`, `reopen`, `discard`, `supersede`, `promote` for the owner only, the caller made a person by
`IdentityServer.caller`. `ledger/promote` puts a decision in the host's repository (`HostRepo.id`) when
its params name none, and refuses another (`NotPromotable`): a host's agents see only its repository's
decisions. That id is the workspace's absolute path, which T302 must replace by a portable identity before
decisions travel through git. The CLI does the same through a serving host, or its own ledger when none serves.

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

## Kernel API (`lem.ledger`)

Core bindings, declared when the hands reach a ledger (`Hands.Ledger`, `LedgerHands.ofService` in the
host; none elsewhere). Results are plain JSON, never handles. There is no settle.

| Binding | Capability | Does |
|---|---|---|
| `ledger.relevant(search?)` | `ledger.read` | decisions matching paths, topics, words, statuses, best first, 20 by default |
| `ledger.check({key} or {digest})` | `ledger.read` | settled decisions with that key in the session, or anchored to that code-span digest |
| `ledger.open(opening)` | `ledger.write` | opens a decision in the session's scope, `Origin.Direct`: nothing is delivered |
| `ledger.ask(opening)` | `ledger.write` | opens it with `Origin.Session(session, turn)`, opens the session's request (`Delivery.askOpen`) and ends the turn `NeedInput [decision/<id>]` (`SessionKernel.Await`); the settlement is the next turn's input. A decision already settled is returned and the turn goes on; one opened by `open` is refused (`notAsked`) |
| `ledger.suggest(decision, answer, rationale)` | `ledger.write` | a suggestion by the session's agent |
| `ledger.addFinding(decision, finding)` | `ledger.write` | a finding by the session's agent |

Cells open decisions only in their session's scope (promotion is a person's), as `Actor.Agent <session>`
attributed to `system` via `codeact`.

**What a session sees.** The host gives each session's hands `LedgerHands.ofService ledger sessions
<session> (Some <repo>)`, the repo being the host's project (`HostRepo.id`; a host serves one). Its lists
(`relevant`, `check`) keep only decisions in `Session <session>` or `Repo` of that repository (any path
prefix); `suggest` and `addFinding` on any other decision are refused as `unknownDecision`, the same as a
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

- **T302** (`lem.ledger.git`): a `LedgerStore` contribution that passes `LedgerStoreConformance`
  (`tests/Lem.Ledger.Host.Tests/Conformance`); stored events carry canonical hashes and causal parents, so
  chains copy byte for byte; `Conflicted` and `ConflictResolved` arrive there.
- **T303** (Decisions panel): `ledger/*` and `ledger/subscribe` (replay, then live, resumable by position).
- **T306b** (Choice gates): `Delivery.awaitForStep` / `resumeStep`.
- **T402** (judgments): `relevant` and `check` are the baseline before judgments.
- **T404** (triggers): a `LedgerService.watch` on `Settled`.

## Not yet

`agent.question` requests as ledger decisions, drafted why (`WhyDrafted`), and anchors and staleness
(`Reanchored`, `AnchorLost`) are follow-up tasks in tasks.md.
