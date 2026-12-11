# T301: the decision ledger core 

Spec §12. Drafted from the codebase (grants log as the template: Lem.Grants / Lem.Grants.Host; session requests; workflow wait gates). Split into lanes T301a–e (the docs step, f, is folded into each part, finished by T301e). The decisions below were approved as recommended.

## 1. T301a: Lem.Ledger, the pure core (Fable-safe)
Code map:
- New src/Lem.Ledger/Lem.Ledger.fsproj, referencing only FSharp.Core, Lem.Machines, Lem.Contracts and Lem.Identity (Fable-compatible; `PrincipalId.isPerson` reads a principal's kind from its id, as Lem.Grants does). Add it to Lem.slnx.
- Model.fs:
  - DecisionId, Key, Scope (Session of SessionId | Repo of RepoScope {Repo; Path option}), Anchor (every §12.4 case);
  - Opt, Criterion, Answer, Finding/FindingId/FindingStatus, Settlement, Why;
  - Origin (Session of sid * turn option | RunStep of run * step | Direct), Actor (Agent of id | Person of UserId);
  - DecisionEvent (every §12.4 case) and StoredEvent {SchemaVersion; Hash; Parents; Decision; Event; By; At};
  - DecisionStatus (Open | Settled | Discarded | Superseded; Conflicted is reserved for T302);
  - DecisionState, LedgerCommand, LedgerError, LedgerIntent (Deliver of origin * settled EventRef).
- Decision.fs, modelled on GrantLog.fs:
  - decide: the question is frozen; options and criteria are append-only and idempotent by key; only a Person may Settle, Reopen, Discard, Supersede or Promote (and SetWhy), and a Person is an `Actor.Person` whose id is a `user:` principal (`PrincipalId.isPerson`) and the command's sender; only people confirm or refute a finding, and a finding is withdrawn by its author or by a person; Settle needs Open status; Reopen needs Settled; promotion goes only Session -> Repo; WhyDrafted, Reanchored, AnchorLost and ConflictResolved are refused (deferred);
  - evolve; react (Settled with an origin gives Deliver); recover.
- Hash.fs: hash = sha256 of Json.serializeCanonical of {schemaVersion, parents, decision, event, by, at}; in the working store the parents are the previous head (a linear chain). SHA-256 is Lem.Ledger's own plain F# `Sha256` (no System.Security.Cryptography under Fable); follow-up for T508: a JS-side vector test that Fable's build gives the same digests, ids and event hashes (the module could move to Lem.Contracts for the next Fable-shared component). Stored events with a schemaVersion above `Codecs.SchemaVersion` are refused until an upcaster reads them.
- Codecs.fs: hand-written schema v1 codecs for events, StoredEvent, state, commands and errors.
- Protocol.fs: params and results for the ledger/* methods, plus ProtocolCodecs.
Tests (new tests/Lem.Ledger.Tests, modelled on Lem.Grants.Tests):
- DecisionTests: lifecycle; refusals by role; idempotent open and append; frozen question.
- A property test: an Agent can never produce Settled, Reopened, Discarded, Superseded or Promoted.
- CodecTests with golden/events-v1.jsonl and state.json, never regenerated later.
- HashTests: stable hashes and parent chains.
- ArchitectureTests: Fable-safe references only (FSharp.Core, Lem.Contracts, Lem.Machines, Lem.Identity).
Done when: the tests pass, the golden v1 files are committed and the role property holds.

## 2. T301b: Lem.Ledger.Host, the machine, working store and service
Code map:
- New src/Lem.Ledger.Host, referencing Lem.Ledger, Lem.Machines.Host and Lem.Store.
- LedgerMachine.fs: the Machine record; stream ledger/<store>/<decision-id>; EventSchema.create Codecs.storedEvent.
- WorkingStore.fs:
  - per-decision streams on the host EventLog (stores.Log);
  - an index stream ledger/<store>/index with one entry per Opened, status change or Promoted, keyed by the causing EventRef (the SessionIndex pattern);
  - an in-memory projection: scope, repo path prefix, anchor (PathGlob/CodeSpan path), topic and token indexes, rebuilt at start;
  - the §12.5 LedgerStore adapter (Append, Read ScopeQuery, Watch ScopeQuery).
- LedgerService.fs: one actor per decision via ActorRegistry (like GrantsService.start), with Recover = Decision.recover. Its functions:
  - open: idempotent; the same scope and key return the existing decision;
  - appendOption, appendCriterion, suggest, addFinding;
  - settle, reopen, discard, supersede and promote, which take a Person;
  - get, query, relevant, check;
  - watch: replay, then live;
  - await decision: until Settled, Discarded or Superseded; survives a restart.
- New src/Lem.Sdk/Ledger.fs: the LedgerStore contribution type, mirroring Lem.Sdk/Grants.fs, so T302's lem.ledger.git plugs in.
Tests (new tests/Lem.Ledger.Host.Tests):
- ReplayTests: the same inputs on InMemoryEventLog + FakeClock give the same log.
- ServiceTests: idempotent open; a second settle is refused; await sees a settle before or after it is called and across a restart.
- QueryTests: scope, path prefix, anchors and topics.
- StoreTests and SqliteTests.
- Conformance/LedgerStoreConformance.fs, for T302 to reuse.
Done when: conformance passes on the in-memory and the SQLite store, watch replays then goes live, and a restart rebuilds the indexes.

## 3. T301c: host wiring, the ledger/* client RPC (owner-only settle) and the CLI
Code map:
- src/Lem.Host/Host.fs: start LedgerService after the stores open, next to GrantsService (L558-581), with cleanup.Push stop; add services.SetLedger, a field and a member.
- New src/Lem.Ledger.Host/LedgerProtocol.fs:
  - for any client: ledger/list, ledger/get, ledger/query, ledger/subscribe, and the notification ledger/event;
  - owner only: ledger/settle, ledger/reopen, ledger/discard, ledger/supersede, ledger/promote. The caller becomes a Person through IdentityServer.caller with Role.Owner (ClientServer.fs:970).
- src/Lem.Host/ClientServer.fs ~982: mount the handlers. src/Lem.Host/ClientProtocol.fs: method registry and owner gating, like run/answer (:1559).
- Regenerate packages/sdk/src/generated/contracts.d.ts.
- CLI: `lem ledger list|show|settle|reopen|discard` in Commands.fs plus a new LedgerCommand.fs, with its own service in Eff.bracket, like the grants CLI (L338-350).
Tests:
- tests/Lem.Host.Tests/ProtocolTests.fs:
  - an owner settles over the client server;
  - a viewer gets the typed error (the same shape as the grants test at L898);
  - subscribe replays, then streams.
- The TS contract golden.
- A CLI test.
Done when: a person can list and settle over RPC and from the CLI, and non-owners are refused.

## 4. T301d: exactly-once delivery to the originating session or run step
Code map:
- New src/Lem.Ledger.Host/Delivery.fs: the reactor for LedgerIntent.Deliver.
- For Origin.Session:
  - when the decision opens, open a session request of kind ledger.decision, id decision/<decision-id>, Reply.AsInput, Lifetime.Session;
  - on Settled, answer it with the idempotency key <Settled EventRef>/deliver, so the session's not-open refusal and the key dedupe make delivery exactly once;
  - on Discarded or Superseded, cancel it with a reason;
  - the answer then reaches the turn through Inbox and InputsDelivered.
- New src/Lem.Ledger/RequestKind.fs: the ledger.decision RequestKind (payload and answer codecs, and no client Capabilities, so only ledger/settle answers it). Register it with Questions.kinds or the host's registry.
- Recover at host startup: for every Settled decision whose origin request is still open, redeliver (the pattern of Gates.resume at Host.fs:1584).
- For Origin.RunStep, the step pulls:
  - the helper Ledger.awaitForStep wraps LedgerService.await;
  - its ResumeStep and EndStep keys come from the terminal event: run/<run>/decision/<id>/<seq>/{resume,end};
  - T306b wires the Choice gate to it.
- docs/modules/sessions.md: list the decision request kind.
Tests:
- Ledger.Host DeliveryTests:
  - settle, crash, restart: exactly one RequestResolved and one InputsDelivered;
  - discard cancels the request;
  - a settle while the session is idle starts the next turn;
  - a run-step await resumes once across a restart.
- A Lem.Host.Tests end-to-end test: a ScriptedTurnRunner opens a decision, the owner settles over RPC, and the next turn gets one Resolved input.
Done when: the crash and replay tests show one delivery per settlement, for both sessions and run steps.

## 5. T301e: the lem.ledger kernel API (no settle) and the ledger capabilities
Code map:
- New src/Lem.CodeAct/LedgerBindings.fs, a core HostBinding group like HistoryBindings:
  - lem.ledger.relevant, open, ask, suggest, addFinding, check, with no settle-like binding;
  - every call is keyed <turn EventRef>/ledger/<op>/<key>;
  - ask = open with Origin.Session, then end the turn with NeedInput [decision/<id>] (as CodeAct.ask does at CodeAct.fs:480);
  - results are JSON, or HandleIds if Q10 says so.
- Wire it in CodeAct.fs:328-355 and in Kernels.fs's bridge building (:620-627).
- src/Lem.Agents/Capabilities.fs:35-36:
  - ledger.read -> [ledger.relevant; ledger.check];
  - ledger.write -> [ledger.open; ledger.ask; ledger.suggest; ledger.addFinding].
- The TS declarations are generated from the BindingSurface; update their goldens.
Tests:
- tests/Lem.CodeAct.Tests:
  - each binding round-trips;
  - ask ends the turn and the settled answer arrives as the next input;
  - a re-run cell opens no duplicate decision;
  - the surface has no settle.
- tests/Lem.Agents.Tests: without ledger.write, attenuation hides open, ask and suggest.
Done when: an agent opens or asks from a cell, a person settles over RPC, and the answer arrives once.

## 6. T301f: docs, spec and task status
Code map:
- New docs/modules/ledger.md: machine, stores, service, client protocol, delivery, kernel API, and the plug-in points for T302 (LedgerStore conformance, hashes and parents), T303 (ledger/* plus subscribe), T306b (awaitForStep), T402 (relevant/check) and T404 (a watch on Settled). Link it from AGENTS.md.
- spec.md §12: write down the answers to the decisions (settle via RPC, the delivery mechanism, ids and keys, hashing, core versus extension).
- tasks.md:
  - T301a..e done;
  - follow-ups: agent.question as decisions, WhyDrafted, anchors and staleness (Reanchored/AnchorLost).
Done when: the docs match the code, the task graph checks, and every T301 part is done.

## Decisions (approved as recommended)
Q1 Settle with no settle in lem.ledger: (a) owner-only ledger/settle|reopen|discard|supersede|promote RPCs like run/answer, plus a lem ledger CLI; (b) wait for the T303 panel. Recommend (a).
Q2 agent.question requests as ledger decisions: (a) in T301; (b) later, as T301g, with T301 adding only lem.ledger.ask. Recommend (b).
Q3 Session delivery: (a) a session request of kind ledger.decision, AsInput, Lifetime.Session, id decision/<id>; (b) a new InputContent case, which changes the session events and the golden. Recommend (a).
Q4 Run-step delivery: (a) pull with LedgerService.await, keys derived from the terminal event, like Gates.outcome; (b) push ResumeStep from the ledger reactor. Recommend (a); T306b wires it.
Q5 DecisionEvent cases in T301: (a) put every case in the v1 codec, but decide only Opened/OptionAppended/CriterionAppended/Suggested/FindingAdded/FindingSettled/Settled/WhySet/Promoted/Reopened/Superseded/Discarded and refuse WhyDrafted/Reanchored/AnchorLost/ConflictResolved; (b) only the implemented cases, adding the rest later. Recommend (a), so no upcaster is needed later.
Q6 Ids and keys: (a) DecisionId = d- + 16 hex of sha256(canonical {scope,key}), with opening idempotent per (scope, key) and the id kept across promotion; (b) a random id plus a key index. Recommend (a). Command keys come from the causing event.
Q7 Hashing in the working store: (a) a full StoredEvent with a canonical hash and parents = the previous head (linear), so T302 copies events byte for byte; (b) plain seq-ordered events, with T302 hashing at export. Recommend (a).
Q8 RepoScope type: (a) Lem.Ledger's own {Repo; Path}, the repo id from HostRepo.id; (b) reuse Lem.Grants.RepoScope. Recommend (a), keeping the ledger independent of grants.
Q9 Core or extension: (a) core, like grants (src/Lem.Ledger*), with LedgerStore an SDK contribution type so T302 is an extension; (b) a bundled extension, which first needs an event-store capability and kernel-binding contributions in the SDK. Recommend (a).
Q10 relevant/check before judgments, and the result shape: (a) relevant = anchors, path prefix, topic and lexical tokens, and check = an exact key or digest match on settled decisions, returned as JSON; (b) the same, but returned as HandleIds (Values.fs:7). Recommend (a) for T301.

## T301b as built
- **`LedgerStore`'s shape** (src/Lem.Sdk/Ledger.fs): capabilities take no streams or callbacks, so `Read` and `Watch` take a `ScopeQuery` (a scope, the decisions within it by their current scope, and/or one decision), a `LedgerCursor` (events seen per decision) and a page size, and return a `LedgerPage`; `Watch` waits until there is an event past the cursor. `Append` takes the stored events themselves (byte for byte, by hash: known ones change nothing, new ones must follow the head, and a new decision's chain must start with its `Opened`) and returns their hashes, so T302 copies chains between stores. `ledger-store` is privileged; registering it in the host's catalog is T301c's wiring.
- **Only `Lem.Ledger` joins the SDK surface**, as an SDK package. So that it does not drag `Lem.Machines` (whose `Machine`, `Envelope`, `Outcome`, … would then be versioned as SDK) into the surface, Lem.Ledger no longer references Lem.Machines (a change to T301a's code, made here): `LedgerIntent.Deliver` carries Lem.Ledger's own `LedgerRef` (`{stream, seq}`, the same JSON as `EventRef`, so the v1 golden lines mean what they meant), `Decision.streamName` gives the stream's name, `Decision.react`/`recover` take it, and the `Machine` record and the `StreamId` are in `Lem.Ledger.Host/LedgerMachine.fs`, as `GrantMachine.fs` does for grants.
- **Imports go through the actors.** The working store's `LedgerStore` is `LedgerService.ledgerStore`: its `Append` sends the new events to the decision's actor as `LedgerInput.Import` (the machine checks the chain against its head), so the actor stays the single writer of its stream and later commands follow the imported head. A stopped ledger refuses with `LedgerAppendError.Refused`; the machine takes its store's id, so store ids may contain `/`.
- **Index and projection** are in their own file, `LedgerIndex.fs` (pure), next to `WorkingStore.fs` (I/O). Index entries carry the decision's scope and status after the event (golden: tests/Lem.Ledger.Host.Tests/golden/index-events-v1.jsonl). The projection is rebuilt from the index (which decisions exist) and each decision's stream (its state). An opening's entry is written before the opening is sent (keyed by the opening's event, `stream#1`, so once; a refused opening writes none), and `WorkingStore.start` indexes every event of each decision that the index lacks (not only those after its last entry), so entries a host lost between an append and its refresh come back. While the host runs, a command's outcome and the refresh after it are shielded from the caller's cancellation, so a caller that gives up never leaves the projection stale. Watchers wait on the decisions' streams and on the projection's change signal (`WorkingStore.Changed`).
- **Keys:** agents' commands use the caller's key (T301e derives it from the turn) or a digest of the decision, the principal, the actor and the command, with a `ledger.key-derived` trace event; people's commands use `Person.Key` (T301c: the client's request), so a retried request gets the first outcome, else a digest keyed also by the decision's head (a retry after the command took effect is a new command, refused if the state no longer allows it).
- **`open` is `LedgerService.openDecision`** (`open` is an F# keyword); `settleFinding` and `setWhy` are there too. Delivery is `LedgerSettings.Deliver` (a no-op until T301d); `await` returns the state and the `EventRef` of the event that ended the decision, for T301d/T306b's keys.

## T301c as built
- **Protocol** (`src/Lem.Ledger.Host/LedgerProtocol.fs`, beside `GrantsProtocol`): `handlers service caller clientKey`. `Caller` answers for the request's method: the host asks `IdentityServer.caller` with `ClientProtocol.leastRole context.Method`, and with the owner role for the people's methods whatever the table says, and maps a failure to `LedgerError.NotAPerson`. Reads are a viewer's, the five people's methods an owner's. `ledger/query` is `LedgerService.relevant` (best first); `ledger/list` is `LedgerService.query` with a scope and statuses.
- **Client keys:** the people's methods take an optional `key` (Lem.Ledger's `Protocol.fs`), keyed `client/<client id>/<key>` as every client command is (`Person.Key`): the same key again, on any connection of the same client (a session token resumes it), gets the first outcome. A command without a key is keyed by the decision's head and its content (T301b), so a second settle is refused (`wrong-status`). A fresh sign-in is a new client, so its keys are its own.
- **Subscribe:** `ledger/subscribe {decision?, after}` replays each selected decision's events after `after` (a `LedgerPosition`: decision id to the seq of the last event seen; from the first event for a decision left out), then goes live, sending each event once (`LedgerService.watch` advances its `LedgerCursor` past every notice). Clients resume from the last `(decision, seq)` of each they received. Cancelling the request ends it with the JSON-RPC cancelled error; the connection ending ends it too (`Peer.Ending`, new in Lem.Rpc with `Peer.Ended`, linked to the request's cancellation and dropped when the watch ends: a peer that closes its side lets handlers finish, and the watch would otherwise wait for the next event); the ledger's stop (`LedgerService.stop` cancels `Stopping`, which `watch` links) ends it with the position past the last event sent.
- **No `services.SetLedger`:** extensions have no ledger capability in the SDK (`HostServices` has slots, packages and grants), and adding one is beyond T301c; the host has a `Ledger` member (`LedgerService<HostEnv>` on the working store `host`, started after grants, stopped in cleanup). `ledger-store` is in `Builtins.catalog`.
- **TypeScript:** the ledger's and its protocol's types are generated into `tests/Lem.Ledger.Tests/golden/ledger.d.ts` (as grants' are into `grants.d.ts`), type-checked by `bun scripts/declarations.ts`; `packages/sdk`'s `contracts.d.ts` holds what extensions see and is unchanged.
- **CLI:** `lem ledger list|show|settle|reopen|discard` (`LedgerCommand.fs`) works through `LedgerOps`: a serving host's ledger over `ledger/*` as the OS user (`LedgerClient.run`, found with `HostClient.locate`; a host that answers but refuses the connection, a wrong token or a refused sign-in, is reported as the error: `HostClient.dial`'s `DialError.Refused`), else, when no host serves (no `listener.json`, or nothing answers at it), a ledger of its own under the data directory's lock (`Commands.ledger`, sharing the owner sign-in with `lem grants` through `Commands.asOwner`). A host that runs without serving (the TUI's embedded host) holds the lock and has no listener: there the command is refused, reads included, since a second process writing (or opening) the same event store is not safe. Its commands carry no key (a command line is not retried).

## T301d as built
- **Intents:** `Decision.react` now gives `LedgerIntent.Ask(origin, opened)` on `Opened` and `Reopened`, `Deliver` on `Settled` (as before) and `Withdraw(origin, ended, reason)` on `Discarded`/`Superseded` (nothing for `Origin.Direct`); `Decision.recover` is unchanged (the settlement in force). Intents are not persisted (no golden changes); the codec has the new cases. The ledger's actors run intents in order (`IntentOrder.Sequential`), so a request opens before a quick settlement answers it.
- **The kind's parts are split:** Lem.Ledger cannot reference Lem.Sessions (it would pull Lem.Machines into the SDK surface, T301b), so `src/Lem.Ledger/RequestKind.fs` has the payload and answer types and codecs (`DecisionAsk`, `DecisionSettled`, `DecisionRequest.KindId`/`id`/`payload`/`answer`/`check`, in `ledger.d.ts`), and the `RequestKind` value is `Lem.Ledger.Host.Delivery.kind`, built by hand with `Capabilities = []` (`RequestKind.answerableBy` refuses an empty list): no client can answer it, `session/answer` refuses with the client error `cannotAnswer`. The host registers it with `Delivery.register Questions.kinds`. Lem.Ledger.Host now references Lem.Sessions.Host and Lem.Runs.Host.
- **Delivery** (`src/Lem.Ledger.Host/Delivery.fs`): `Delivery.settings store sessions` is the ledger's `LedgerSettings` (the session host is a getter: the host starts the ledger before its sessions; intents before then are recovered at the start). `ask`/`deliver`/`withdraw` read the decision from its stream as of the intent's event and send `OpenRequest`/`Answer`/`CancelRequest` keyed `<ledger stream>#<seq>/{ask,deliver,withdraw}`, attributed to the event's sender via `ledger`; `session.not-open` and `session.request-exists` mean it happened before. `ask` is public so T301e's `lem.ledger.ask` can open the request before its turn ends `NeedInput` (the session ignores a `NeedInput` on a request that is not open); the reactor's own attempt is then a duplicate.
- **Recovery** (`Delivery.recover ledger sessions known`, Host.fs after sessions start, `known` = the session index): it does not decide from whether a request is open, but from the session's log. For each decision opened from a known session, its intents are split into generations (an opening or reopening's `Ask` and the `Deliver` or `Withdraw` after it), and each command's key is looked up on the session's stream (`EventLog.findCommit`, which starts no actor). A generation whose `Ask` was never committed is replayed whole (asked, then answered), except when what followed it was committed (its settlement answered an earlier request: asking now would leave a request nothing answers) or when it ended in a discard or supersession (nothing was asked, so nothing is withdrawn, and asking only to cancel would start a turn to say so): then nothing is sent; a generation whose answer or withdrawal is missing gets it if the request that generation opened (origin `Stream <its Ask's event>`) is still open, so every settlement reaches its own request, in order, including a reopen and settle (or several settlements) made through the CLI's own ledger while no host ran, which delivers nothing. A request the session settled otherwise (a client cancelled it) stays settled and is not retried. Sessions not in the index are skipped without being touched; a closed, archived or never-started session is skipped once its state is read (only when some command is missing). No known gap remains for settlements. Startup cost: a settled decision whose settlement the session committed is skipped after one indexed key lookup (`<stream>#<settled seq>/deliver`, from the projection), without reading its stream; open, discarded and superseded decisions and undelivered settlements still have their whole stream read and one key looked up per intent, so the work grows with the number of such decisions (and their history) as events are kept forever, which the indexed lookups keep acceptable for now. A missing command for a closed session also reads that session's state (starting its actor) at every start.
- **Run steps** pull: `Delivery.awaitForStep ledger run decision` wraps `LedgerService.await` and gives a `StepDecision` with the keys `run/<run>/decision/<id>/<seq>/{resume,end}` (`Delivery.stepKeys`, the seq of the event that ended the decision); `Delivery.resumeStep runs ledger run step decision` checks the decision's origin is that step, then sends `ResumeStep` and `EndStep` (`Done` with the `DecisionSettled` JSON, or `Failed` when discarded or superseded). The plan's `Ledger.awaitForStep` is `Delivery.awaitForStep` (a module `Ledger` would shadow the `Lem.Ledger` namespace). T306b wires the Choice gate to it.
- **Tests:** `tests/Lem.Ledger.Host.Tests/DeliveryTests.fs`. Restarts named "stops" are graceful (services stopped in order); crashes (`crash`) start a new host on a copy of the log with nothing stopped. Covered: the ledger stops with its settlement's intent lost and restarts twice (one `RequestResolved`, one `InputsDelivered` in the running turn); an idle session's settlement starts turn 2 once over two full restarts; discard cancels; a lost ask is asked once; reopen then settle again while the host runs (two `RequestOpened`, two `RequestResolved` with answers a then b, each starting a turn whose transcript shows it, unchanged after a restart); a reopen and settle made through the CLI's ledger with no host running (delivered at the next start as the second answer); two settlements made with no host running (each delivered in order to its own request); a crash right after the session accepted the answer and one after the settlement was recorded but before the session was told (one delivery each, also with the decision's actor recovering); decisions of unknown and closed sessions are skipped (asserted on the `ledger.delivery-skipped` trace and the absence of `ledger.delivery-refused`, since a refused command appends nothing); a never-asked generation whose settlement answered an earlier request is not asked again, and one since discarded sends nothing (no request opened only to be cancelled); a run step resumes and ends once across restarts. The Lem.Host.Tests end-to-end test opens the decision for a session through `host.Ledger` (as T301e's binding will), since the host has no turn-runner seam; the owner settles over `ledger/settle` and the next turn starts with one `Resolved` input; then the owner reopens and settles again over the protocol, and a second, distinct answer reaches the next turn (these test turns end failed, which holds the session, so the owner's prompt starts that turn and it takes the answer with it); a restarted host has exactly one `RequestResolved` per settlement, in order.

## T301e as built
- **Bindings** (`src/Lem.CodeAct/LedgerBindings.fs`): `ledger.relevant`, `check`, `open`, `ask`, `suggest`, `addFinding`; no settle; plain JSON results (Q10 (a)). Declared only when the hands have a ledger (`LedgerHands.Enabled`), so sessions without one (tests, older recordings) declare nothing new and the replay golden is unchanged. Details in docs/modules/ledger.md, "Kernel API".
- **A capability of the hands**, not of `CodeActConfig`: `Hands.Ledger: LedgerHands<'K>` (one `Call: LedgerCaller -> LedgerCall -> Result<LedgerReply, LedgerError>`), built per turn by the host with the session and its repository (`HostRepo.id`). Recording journals each call as `Ledger.Call` (and `HandsInfo.ledger`); replay answers from the journal with no ledger.
- **Visibility is enforced in the hands:** lists keep the session's own decisions and its repository's; calls on any other decision are refused as `UnknownDecision`; cells open only in their session's scope.
- **`ask`** = open with `Origin.Session(session, turn)`, then `Delivery.askOpen` (new: opens the request for the decision's current generation, keyed by its `Opened`/`Reopened` event) before the turn ends `NeedInput [decision/<id>]` through `SessionKernel.Await`. It is refused before anything opens outside a cell or after `finish` (`SessionKernel.AskRefusal`); a decision opened by `open` (no session origin) is refused as `notAsked`; one already settled is returned and the turn goes on.
- **Keys:** `<turn EventRef>/ledger/<op>/<key>`, `<key>` being the decision key (open, ask), `<decision>/<finding id>` (addFinding) or `<decision>/<digest of answer and rationale>` (suggest).
- **Capabilities** (`Lem.Agents`): `ledger.read` = relevant, check; `ledger.write` = open, ask, suggest, addFinding. The plan's `HistoryBindings.fs` is `History.fs`, and the bridge is built in `Lem.CodeAct/Kernels.fs`.
- **Tests:** `tests/Lem.CodeAct.Tests/LedgerTests.fs` (round-trips, scopes, ask once, notAsked, ask after finish, goldens), `tests/Lem.Agents.Tests` (attenuation), `tests/Lem.Replay.Tests` (a recorded open/ask replayed without a ledger).
- **Promotion's repository** (after review): `ledger/promote` takes `repo` and `path`, both optional; `repo` defaults to the host's (`HostRepo.id`, the workspace's absolute path), and another repository is refused (`NotPromotable`), since agents see only their host's repository's decisions. **For T302:** an absolute path is not a repository identity that carries over to other clones; before decisions travel through git, repo scopes need a portable identity (e.g. the remote, or a path relative to `.lem/ledger/`), with the working store's absolute-path scopes mapped to it.
