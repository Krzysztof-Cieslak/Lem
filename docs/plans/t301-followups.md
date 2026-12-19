# T301g–i: ledger follow-ups

Follow-ups of T301 (docs/plans/t301-ledger-core.md), built one lane each, stacked on T301e in the order g, h, i. The decisions at the end were approved as recommended.

## T301g: agent questions as decisions
Code map:
- TUI (first). App.fs: `Card.Decision` for `ledger.decision` requests (owner clients):
  - Text: the editor; YesNo: y/n; OneOf/ManyOf: option keys;
  - sends `ledger/settle {decision, answer, draftRevision 0, key <request id>/<generation>}`;
  - a discard key sends `ledger/discard`;
  - Timeline.fs:331 reads the question from the payload.
  - Add any missing fields (response, options) to `DecisionAsk` as optional fields only.
- Headless.fs: `ledger.decision` counts in `RunOutcome.Questions` (stuck without a terminal); at a terminal, settle via `ledger/settle`.
- CodeAct.ask, variant slot `codeact.questions = request|decision`:
  - with `decision` and `Hands.Ledger` enabled, open through LedgerHands like `lem.ledger.ask`:
    - key `question/<turn>/<step>`; Response.Text; Scope.Session; Origin.Session(session, turn);
    - context = the question (MaxChars); anchors `Topic agent-question`, `Topic <reason>`;
    - command key `<turn EventRef>/ledger/ask/...`; then `Delivery.askOpen`; end `NeedInput [decision/<id>]`.
  - Otherwise fall back to `agent.question`.
  - Journaled as `Ledger.Call`.
- Input rendering: a Resolved Text decision from a question renders as the answer text (plus the note), as `agent.question` does now.
- Docs: AGENTS.md:274, codeact.md "Questions", the slot listed with the variants.

Tests:
- Lem.Tui.Tests:
  - a card per Response; keys send one `ledger/settle` with the expected answer and key;
  - a viewer still sees the request under others.
- Lem.CodeAct.Tests TurnTests:
  - a text-only reply opens one decision and ends `NeedInput [decision/<id>]`;
  - `request`, or no hands, gives `agent.question`;
  - a re-run opens no duplicate.
- Lem.Host.Tests e2e: a scripted text reply; the owner settles over RPC; the next turn has one Resolved input showing the answer text; one RequestResolved after a restart.
- Headless: stuck, with the question listed.
- Lem.Replay.Tests: the golden is unchanged; a recorded decision question replays without a ledger.

Done when: a TUI user answers both `lem.ledger.ask` decisions and text-only questions from a card, delivered once; `lem run` reports them; the replay golden is unchanged.

Check: `dotnet test --project tests/Lem.Tui.Tests`, `tests/Lem.CodeAct.Tests`, `tests/Lem.Host.Tests`, `tests/Lem.Replay.Tests`.

### As built (T301g)
- The TUI card is `Card.Ledger` (`Card.Decision` was taken by `decision.outcomeUnknown`). Owners only: `Setup.Owner` (true embedded and for `lem attach`, which signs in as the host's OS user); a viewer sees the request among the waiting ones. Keys: yes/no `y`/`n`, one of `1`…`n`, many of `1`…`n` to mark and `s` to send, `x` (or `Ctrl+X` on a text card) to discard; settle keyed `<request id>/<request seq>`, discard `…/discard`. Lem.Tui now references Lem.Ledger (Fable-safe).
- `DecisionAsk` gained optional `context`, `options` and `reason`; `reason` (from the anchors: topic `agent-question` and the reason's topic, `DecisionRequest.reasonOf`) marks an agent's question. The input rendering lives in the prompt's transcript (`Transcript.Questions`, from the request's payload): a Resolved text answer to such a request renders as a JSON string of the text plus `\n\nNote: <note>`, as `agent.question`'s; other decisions render as before.
- `codeact.questions` is read lazily (`CodeActSettings.questions`, from the turn's variants kept in `CodeActSettings.Profile`), only for a reply's question with a ledger in the hands: reading it with the other settings shifted the journaled variant reads and broke the replay golden `session-v1.jsonl`; read lazily, the golden replays unchanged.
- `lem run` (headless): the decision counts in `RunOutcome.Questions` (the agent's question in full, the request's context), exit code 3, and the CLI prints `lem ledger settle <id> <answer>`. It does not settle at the terminal: the run ends with its turn, and the settlement starts the next one, so settling is `lem ledger settle` or the TUI.
- A question whose decision the ledger refuses, or that is not open after asking (settled already), falls back to an `agent.question` request.
- After review: the turn ends on the decision only when this turn asked it (its origin), else falls back; cells may not use the `question/` key prefix (`reservedKey`). An orphaned decision (opened, its request not) cannot be discarded by the strategy (only people discard): codeact.md says so. The TUI's settle key carries a digest of the answer, discard takes `x` twice, marks are kept per card, and the card shows a cell's decision's context and the selected option's body (bounded).

## T301h: drafted why
Code map:
- Lem.Ledger Decision/Model/Codecs:
  - `DraftWhy(gen, text)` is accepted from an Agent or a Person, while Open or Settled:
    - gen = current + 1; the same gen and text is a no-op;
    - another text gets the new error `ledger.draft-taken`; text is bounded.
  - The record gains drafts (gen, text, by) and `AdoptedDraft`.
  - Settle checks draftRevision is in 0..current gen (above it is invalid).
  - Reopen clears the adoption and keeps the drafts.
  - Pure `Decision.why` gives: WhySet (person) > adopted draft > latest draft (unreviewed).
  - Optional state fields; new golden `state-v1-drafts.json`; the old `state.json` still decodes.
- Host:
  - `LedgerService.draftWhy`;
  - get/list/summaries carry `why {text, source person|adopted|draft, generation}`;
  - new owner-only `ledger/setWhy` (T301c did not expose it);
  - CLI: `lem ledger show` (why + source), `settle --adopt-draft[=gen]`, `lem ledger why <id> <text>`;
  - regenerate ledger.d.ts.
- Kernel: `lem.ledger.draftWhy(decision, text)` under `ledger.write`:
  - key `<turn EventRef>/ledger/draftWhy/<decision>/<gen>`, the gen read in the hands;
  - visibility as for suggest;
  - CodeAct ledger.d.ts and ledger-prompt.md goldens;
  - a delivered settlement's input invites a draft when none is adopted.
- Optional (D5): slot `ledger.whyDrafter = off|model`:
  - a host reactor on Settled (no adopted draft, no WhySet) calls `model.role.summarizer` (fallback main);
  - key `<ledger stream>#<seq>/draft`; writes WhyDrafted as `Actor.Agent ledger.drafter`;
  - replay reads the event, never the model.
- TUI card: shows the latest draft; "adopt" sends draftRevision = gen.

Tests:
- DecisionTests:
  - generations +1; idempotence; a different text is refused;
  - agents draft but never SetWhy;
  - a draftRevision too high is refused;
  - the why order; reopen keeps drafts.
- The role property still holds (agents never Settle/Reopen/Discard/Supersede/Promote/SetWhy).
- CodecTests: v1 events decode; old and new state goldens.
- Host ServiceTests and ProtocolTests: setWhy is owner only; get shows the source.
- CodeAct LedgerTests: draftWhy round-trips, re-run once, hidden without `ledger.write`; replay.
- If the drafter is built: one WhyDrafted per settlement across a restart (FakeClock + scripted model); none when off.

Done when: an agent drafts, a person adopts it or overrides with SetWhy, and the effective why shows over RPC, the CLI and the TUI; the v1 goldens are untouched.

Check: `dotnet test --project tests/Lem.Ledger.Tests`, `tests/Lem.Ledger.Host.Tests`, `tests/Lem.CodeAct.Tests`.

### As built (T301h)
- Not built: the optional host drafter (`ledger.whyDrafter = off|model`, D5 (b)). It stays a follow-up; it would be the host's first model call outside a session and needs a budget and cost owner.
- The record's drafts keep the sender's principal (`DraftedWhy.By`): `WhyDrafted` carries no actor in v1, so `Decision.apply` now takes the stored event's sender. `Decision.generation` gives the latest generation; `Decision.why` gives the effective why (`EffectiveWhy {text, source, generation}`, generation 0 for a person's).
- `ledger/get` keeps its result type (`DecisionState`); its codec is `ProtocolCodecs.view`: the state's members plus a top-level `why`, which state readers ignore. `Codecs.state` and `golden/state.json` are unchanged, since `drafts` and `adoptedDraft` are written only when set. The record's own `why` stays a person's `{text, by}`.
- The v1 event golden's fifth decision settles with draft revision 2 and no draft. `decide` now refuses that, so the scenario stores that event directly. `events-v1.jsonl` is byte for byte the same, and it still folds (`adoptedDraft` 2 naming no draft; `why` falls back to the latest draft).
- After review: `apply` records `AdoptedDraft` only when a draft of that generation exists at that point of the fold (it depends only on event order, so replay stays deterministic). So a v1 settlement naming a draft not yet written adopts nothing: the golden's fifth decision now folds to `adoptedDraft` absent instead of 2, its effective why is the latest draft (source `draft`), and its delivery invites a draft. Nothing else in the committed goldens folds differently: `state.json` has no drafts, and `state-v1-drafts.json` adopts draft 2, which exists.
- "A delivered settlement's input invites a draft": `DecisionSettled` gained an optional `invite` (`DecisionRequest.invite`), set at delivery to a session when no draft was adopted and no person wrote why. An agent's question's answer still renders as its text and note only (T301g), so a reply question does not show the invite. Run steps' outcomes carry none.
- The kernel's `draftWhy` (after review) re-uses the generation of any existing draft with the same text, by anyone, so a cell run again adds no draft even when other drafts followed its first run; otherwise it takes the next generation. Its key is the binding's `<turn>/ledger/draftWhy/<decision>` plus `/<generation>/<digest of the text>`, added in the hands, so a refused attempt's key never answers another text. Two concurrent drafts race: the loser gets `ledger.draft-taken`, and a retry takes the next generation (`LedgerHands.ofServiceWith` takes the read, so a test interleaves another session's draft between the read and the send).
- TUI: the card asks `ledger/get` once per card (request and its seq) when it shows. A draft written after that is not shown until the card is shown again. `a` (`Alt+A` on a text card) toggles adoption.

## T301i: anchors and staleness
Code map:
- New Lem.Ledger/Anchors.fs (pure, Fable-safe):
  - `spanDigest` = SHA-256 of the span's lines, `\n`-normalised, as `sha256:<hex>`;
  - `follow anchor before after`:
    - Unchanged when the digest still matches at the span;
    - Moved span' when a line diff maps the span through untouched hunks, else the nearest exact digest match of the same length;
    - Lost when the file is deleted or a hunk touches the span with no match.
  - Kernel: `lem.ledger.spanDigest(range)`, or a FileRange accepted as an anchor.
- Decision.fs:
  - accept `Reanchor` (only moves existing CodeSpans with the same path and digest) and `LoseAnchor` (only a current anchor), both idempotent;
  - the record gains current `Anchors`, `Lost`, and `Stale` = Settled and Lost not empty, kept on promote and reopen;
  - optional state fields and a new golden.
- LedgerIndex:
  - index the current anchors;
  - check-by-digest uses current non-lost spans and returns stale ones flagged;
  - `relevant` ranks stale ones lower and has a `stale` filter;
  - summaries carry `stale` and `lost`.
- Lem.Ledger.Host/Anchoring.fs (Eff): at turn end (the host hook beside HostChanges/T205b, `session/changes`):
  - for each path the turn changed that is anchored (projection path index), read before/after from the turn's snapshots via envd;
  - run `follow`; send Reanchor or LoseAnchor as `Actor.Agent ledger.anchors`, keyed `<turn-ended EventRef>/reanchor/<decision>/<path>`;
  - recovery redoes missing keys;
  - slot `ledger.anchors.follow = turn|off`.
- Lazy, read-only: `relevant`/`check` in the hands compare spans with the workspace now and report fresh, moved or stale per anchor (journaled); nothing is written.
- T302 reuses `Anchoring.follow` over git diffs.
- Protocol/CLI/TUI: `ledger/list {stale}`, `lem ledger list --stale`, `ledger/get` lost anchors, a stale badge; regenerate ledger.d.ts.

Tests:
- AnchorsTests (FsCheck):
  - an insert above moves the span; an edit inside loses it;
  - a moved block is found by its digest; a deleted file loses it;
  - CRLF equals LF; deterministic.
- DecisionTests:
  - idempotent; an agent cannot add anchors or change digests;
  - settled + lost = stale;
  - v1 events decode.
- Host:
  - Anchoring: one Reanchored per turn across a crash and restart;
  - QueryTests: check after a move; stale ranking and filter.
- CodeAct: a lazy stale result for a span edited outside a turn; replay from the journal.
- Host e2e: a scripted turn edits an anchored file, giving Reanchored, or AnchorLost and stale.

Done when: anchors follow turn edits, broken spans are flagged lost, and stale decisions show in relevant/check/list (also for edits outside lem); the replay and v1 goldens are unchanged.

Check: `dotnet test --project tests/Lem.Ledger.Tests`, `tests/Lem.Ledger.Host.Tests`, `tests/Lem.CodeAct.Tests`, `tests/Lem.Host.Tests`.

### As built (T301i)

- As planned, with these differences:
  - The reactor's commands are keyed by the turn's start event (`<turn EventRef>/reanchor/<decision>/<path>`),
    not its end: anchoring runs in a wrapper of the turn runner, after the turn's work and before
    `TurnEnded` is written, so a crash before the end recovers the turn and follows its files again
    (the keys and the state make that change nothing twice). Lost spans have their own keys
    (`…/lost/<span>`), as `LedgerOp` holds one anchor per `LoseAnchor`.
  - Reading a file before and after a turn needed a snapshot read: `Snapshots.Show` (envd
    `snapshot/show`, recorded and replayed as `Snapshots.Show`).
  - The lazy check marks spans in summaries (`checks`) rather than in a separate result.
  - No TUI badge: the TUI shows no settled decisions until the Decisions panel (T303), which gets
    `stale` and `lost` from `ledger/list` and `ledger/get`. The CLI marks `[stale]`.
  - A range given as an anchor (`lem.ledger.open({anchors: [range]})`) takes the range's path as it is:
    it must be workspace-relative (as `fs.read` gives it when the working directory is the workspace).
  - After review: with the file before, the line map decides before the digest shortcut, and a span a
    hunk touched is lost unless its lines reappear among the added lines (no move to an identical block
    elsewhere); the lazy check keeps the plan's digest search and its limits (ledger.md). The line
    table's size guard divides instead of multiplying (no int overflow).
  - Turn end returns at once without a visible code span, and uses one net snapshot diff per turn; the
    session's whole step journal is still read then (it has no index by turn).
  - Re-review: `relevant` with a `stale` filter lifts the index's cap and limits after filtering (written-
    stale decisions ranked past the first 20 were cut); the net change starts at the earliest started
    changing call; a person's `Reanchor` pairs with a lost span first.
  - Staleness is cleared by a person: a person's `Reanchor` of a lost span restores it (`Reanchored` from a
    `user:` principal; the reactor's never restores), and a settlement drops the spans lost by then.

## Decisions (approved as recommended)

T301g (agent questions as decisions):
D1 How a person answers decisions in the TUI before T303: (a) a TUI decision card that calls ledger/settle and ledger/discard (owner clients only); (b) session/answer forwards ledger.decision answers to ledger/settle for owners; (c) wait for the T303 panel. Recommend (a): it keeps settle on the one owner-only path, and it also fixes lem.ledger.ask, which TUI users cannot answer today (App.others shows no card, and `lem ledger` is refused while the embedded host holds the lock).
D2 Which questions become decisions: (a) all (reply, loop, budget); (b) only reply, with loop and budget staying agent.question (they are operational stops, not choices); (c) none by default, opt in. Recommend (b); revisit stuck escalations with T306b.
D3 Rollout: (a) variant slot codeact.questions = request|decision, default decision once D1's card ships, falling back to request when the hands have no ledger; (b) a hard switch. Recommend (a): AGENTS.md wants configurable behaviour as variants, and old recordings keep replaying.
D4 What the next turn sees: (a) the answer text (plus the settlement's note), as for agent.question today; (b) the DecisionSettled JSON. Recommend (a) for Text decisions opened by a question; the model's prompt stays as it is.

T301h (drafted why):
D5 Who drafts the why: (a) agents through lem.ledger.draftWhy (the asking agent has the context; no new model call; replay through the journal); (b) a host drafter reactor that makes a model call on Settled; (c) both, with (b) behind a slot. Recommend (a) now, and (b) only if wanted, as slot ledger.whyDrafter = off|model (model.role.summarizer, falling back to main, keyed <ledger stream>#<seq>/draft): it would be the host's first model call outside a session and needs a budget and cost owner.
D6 When drafting happens and what draftRevision means: (a) drafts while Open and after Settled; the settlement records the generation the person adopted (0 = none); a later WhySet wins; (b) drafts only after settle, with draftRevision always 0. Recommend (a): refuse a draftRevision above the current generation; an older one just records what was seen.
D7 Are agent drafts visible to other agents in relevant/check results? (a) yes, marked source draft|adopted|person; (b) only a person's why and adopted drafts. Recommend (a), so agents can tell a person's why from a guess.

T301i (anchors and staleness):
D8 The CodeSpan digest: (a) SHA-256 of the span's lines, LF-normalised; (b) the whole file's digest, as FileRange has; (c) a whitespace-normalised hash. Recommend (a): exact and cheap, and it is what check's digest reuse expects; consider (c) later with judgments.
D9 When re-anchoring is persisted: (a) at turn end over the turn's changed files, plus a read-only lazy check in relevant/check; (b) a file watch on the workspace; (c) only at commit (T302). Recommend (a): the turn end has the before and after snapshots and a causing event to key by, which a file watch lacks; (c) comes later through the same Anchors.follow.
D10 What stale means: (a) Settled with at least one CodeSpan lost (a moved span is not stale); (b) any anchored file changed since settle. Recommend (a): stale decisions are flagged and ranked lower, check still returns them flagged, and nothing reopens them automatically.
D11 Who may send Reanchor and LoseAnchor: (a) the host's anchoring reactor and people; (b) also agents from cells. Recommend (a): no kernel binding; agents report what they see through findings.
