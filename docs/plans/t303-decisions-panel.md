# T303: Decisions panel and grants view

Spec §19.4. Status: plan; decisions P1–P6 below were approved as recommended (P1 b, P2 b, P3 a, P4 a, P5 a, P6 b).

## What exists (from reading the code)

- TUI (`src/Lem.Tui`): Elm-style; panels are a record + an optional `Model` field + a key handler in `App.fs` and a draw function in `View.fs` (the runs panel: `RunsPanel` App.fs:364, `runsKey` App.fs:2274, `View.runsPanel` View.fs:1605, `/runs` in `Commands.fs`). `TuiClient.interpret` turns each `Cmd` into an RPC call. Tests: golden screens (`Screens.fs`, `UPDATE_GOLDEN=1`) and key-driven tests through `App.update` (`AppTests.fs`).
- The TUI already uses `ledger/get`, `ledger/settle` and `ledger/discard` for decision cards (App.fs:1189-1269), and references the pure `Lem.Ledger` (`Decision.evolve`/`replay`, codecs, `GitStatus`, `Candidate`).
- Ledger protocol (`LedgerProtocol.fs`): viewer reads `ledger/list` (scope, statuses, stale), `ledger/get`, `ledger/query`, `ledger/subscribe` (replay then live, plus the `ledger/gitStatus` notification); owner commands `settle`, `setWhy`, `reopen`, `discard`, `supersede`, `promote` (session → this host's repo, optional path prefix), `resolveConflict` (chosen + every other candidate rejected). List/get/query run the git import gate first.
- `GitStatus` on summaries and views: `Present`, `Elsewhere` (only on another branch), `Missing` (history lost: rewritten or deleted). Restoring files is a person's act outside lem (T302 D5).
- Not in the protocol: the uncommitted state (`LedgerGitFiles.uncommitted`, client-side git in the CLI), the commit that added a conflict candidate (`LedgerGitFiles.addedIn`), the current branch name (only `env/get`), a branch filter, a decision's history other than through `ledger/subscribe`.
- Grants: the TUI shows pending requests as cards with "(1 of N)" and answers once/session/repo/host. Missing: active grants with revoke (`grants/list`, `grants/revoke` exist, unused by the TUI), the request's broader `Suggestions`, and a view of all pending requests at once.

## Proposed shape

T303a Decisions panel (`/decisions`, a palette command, footer/sidebar counts):
- List: rows `status · scope · question`, with marks for Conflicted, stale, history missing, other branch and uncommitted. Filters cycled by keys: status (open / settled / conflicted / all), scope (this session / this repo (+ path prefix) / all), branch (P3).
- Detail (Enter): question, context, options, criteria, findings (with status), suggestions, settlement and note, why (effective, with its source and drafts), anchors (lost marked), git status, history (P4).
- Actions, owner only, each when the status allows it (a pure `controls` function like `RunTimeline.controls`): settle (P5), why, reopen, discard, promote (path prefix typed in an editor), resolve conflict (pick a candidate; rejected = the others, as the CLI does).
- Uncommitted indicator in the panel header and footer (P2).

T303b Grants view (`/grants`): active grants (`grants/list`, `--all` toggle) with revoke (owner), pending requests listed together with the broader `Suggestions` offered as answers. Feeds from `grants/subscribe`, which the TUI already follows.

Tests: golden screens of the panel's list, detail, conflicted, history-lost and filters at the usual sizes; key-driven tests that every action sends the right `ledger/*` / `grants/*` call; a `Lem.Tui.Live.Tests` case on an embedded host (list, settle, promote, resolve). Docs: `docs/modules/tui.md` (panel sections, remove T303 from "left to later"), `docs/modules/ledger.md` (plug-in point as built), tasks.md.

## Decisions (approved as recommended)

P1 Split. Question: one lane for the decisions panel and the grants view, or two? Options: (a) one task T303; (b) T303a decisions panel, T303b grants view (depends on T303a only for shared panel code). Recommend (b): two reviewable PRs; the grants view is independent of the ledger.

P2 Uncommitted indicator. Question: the uncommitted state is computed with git in the workspace, client-side, today. Options: (a) the host computes it (same `LedgerGitFiles.uncommitted`, at the import gate and after each export) and adds `uncommitted` to `DecisionSummary` and `ledger/get` (optional field, additive codec change), plus a field on `ledger/gitStatus`; (b) a new `ledger/workspace` method giving branch, uncommitted ids and the opt-in state; (c) the TUI runs git itself (works only embedded, not for `lem attach` from elsewhere). Recommend (b): one read for the panel's header, and the branch name comes with it (P3); no change to existing payloads.

P3 Branch filter. Question: what does the branch filter mean? Options: (a) by `GitStatus`: "this branch" (Present or not in git) vs "other branches" (Elsewhere) vs "history missing", with the current branch name shown; (b) decisions as they are on any named branch (a new host read of `git ls-tree <branch> .lem/ledger`). Recommend (a) now; (b) later if needed.

P4 Feed and history. Question: how does the panel get its data and a decision's history? Options: (a) `ledger/list` when opened and on `r`, plus a refresh every 20 s while open (as the runs panel), `ledger/get` on opening a decision, history from `ledger/subscribe {decision}` replay folded with `Decision.evolve`; (b) one `ledger/subscribe` for everything while the panel is open, folded client-side, list only for the lazy anchor checks; (c) a new `ledger/history` method. Recommend (a): reads go through the import gate (so pulls show up), the per-decision subscription gives history and live updates of the open decision; the 20 s poll costs one listing read only when nothing changed (the fingerprint gate).

P5 Settling in the panel. Question: should the panel settle open decisions, or only show them and leave settling to the cards? Options: (a) settle in the panel with the card's choice UI (choose / many / text / yes-no, note, adopt a draft); (b) no settling: open decisions in the panel jump to their card when one exists. Recommend (a): a repo decision opened by another session or clone has no card here.

P6 Supersede. Question: offer supersede (pick the decision that replaces it)? Options: (a) yes, with a picker over the listed decisions; (b) not in T303. Recommend (b): not in §19.4's list, and the CLI lacks it too; a follow-up row.

## As built (T303a)

Built as proposed with P2 b (`ledger/workspace`), P3 a, P4 a, P5 a and P6 b. Deviations and choices made while
building:

- `ledger/list` is sent with every status (`Statuses = []`) and all filtering is on the client, so every
  filter, `all` included, works on one listing.
- The scope filter starts at `all` (what needs a person anywhere); the status filter at open + conflicted.
- The scope filter has no path-prefix filter: `this repo` matches every repository decision, and each row shows
  its path prefix in the scope column (`repo:<path>`).
- The settle UI shares the decision card's logic (`App.decisionChoices`, `decisionAnswer`, `answerDigest`,
  extracted from the card code, which behaves as before) rather than a card of its own; a note is written with
  `N`, a text answer with `t`.
- Reopen sends no reason; discard asks for `x` a second time.
- Idempotency keys are `<decision>/<seq seen>/<action>[/<digest>]`, without the run's prefix, like the
  decision cards' keys; a settle's is `settle/<answer digest>/<note digest>/<draft revision>`.
- The sidebar and footer counts come from the panel's listings (no polling while it is closed), so they show once
  the panel was opened; once known, a decision card's settle or discard taken, or a panel command taken after it
  closed, lists again, so they do not go stale from this TUI's own acts (another client's still wait for the
  next opening).
- While the panel is open it has the keyboard (as the runs panel does): `/runs` and the palette are reached
  after `Esc`. A workflow started here closes it.
- The live test (`Lem.Tui.Live.Tests`) lists and settles a decision on an embedded host; promote and resolve
  are covered by the key-driven tests through `App.update` (resolving needs a conflict, which only a git
  import makes).

# T303b: the grants view

Status: plan; decisions Q1–Q5 below were approved as recommended (Q1 a, Q2 a, Q3 b, Q4 b, Q5 a).

What exists: pending requests show as permission cards, one at a time with "(1 of N)", answered once/session/repo/host with `Resource = None` (`App.sendAnswer`). The TUI follows `grants/pending` + `grants/subscribe` (Requested/Granted/Denied/Closed fold into `model.Grants`; Revoked/Expired only refresh approvals). Unused so far: `grants/list` (`All` toggle, `GrantEntry` with status), `grants/revoke` (owner), `grants/grant` (`GrantDraft`), and each request's `Suggestions` (broader patterns for a persistent answer). Viewers may see the grants view, only owners revoke (identity.md:78-80).

Proposed: `/grants` opens a panel built like the decisions panel. Its first section lists the pending requests, oldest first, with their summary, requester and age. The second section lists grants: active ones by default, all with `a`. Each row shows effect, action, resource, scope, who made it, and when it expires. `grants/list` runs when the panel opens; after that, the grants log's events (already subscribed) keep the list live, with no polling. Enter on a grant shows its details. `R` revokes it (owner only, confirmed with a second press), with an optional reason.

## Decisions (approved as recommended)

Q1 Broader patterns. Question: where can a person answer with a request's `Suggestions` (e.g. `npm run *` instead of `npm run build`)? Options: (a) on the permission card and in the panel: a persistent answer (session/repo/host) first picks the exact resource or one of the suggestions (`Tab` cycles them, the card shows which), sent as `GrantAnswer.Resource`; (b) only in the panel; (c) not in T303b. Recommend (a): the card is where people answer, and a broader answer lets `Await` close sibling requests as `Covered` (grants.md:214-216), which is the batching the host already does.

Q2 Batched pending requests. Question: what does "batched" mean in the TUI? Options: (a) the panel lists every pending request and any one can be answered from there (out of order); the cards stay one at a time; (b) also mark several requests and answer them all with one answer (one `grants/answer` each); (c) also group them by turn/call. Recommend (a) plus Q1 (a): seeing every request at once and answering one broadly covers the common case. Answering many with one key could approve things a person never read.

Q3 Making grants directly. Question: should the panel create grants (`grants/grant`, allow/deny an action and pattern at a scope), as `lem grants allow|deny` does? Options: (a) yes, with a small form (action, pattern, effect, scope); (b) not in T303b. Recommend (b): §19.4 lists prompts, active grants with revoke, and batched requests; the CLI covers deciding beforehand.

Q4 Revoke confirmation and reason. Options: (a) `R` twice, no reason; (b) `R` opens a one-line editor for an optional reason, Enter revokes. Recommend (b): the reason is recorded in the grants log, and Enter is the confirmation.

Q5 Approvals grants. Question: `approvals.auto`/`approvals.yolo` grants are ordinary grants in the log. Should they show and be revocable in the panel? Options: (a) yes, like any other grant (revoking switches approvals off, as `/approvals` does); (b) hidden; the footer and `/approvals` manage them. Recommend (a): the view should show everything in force, and revoking already refreshes the approvals footer.

## As built (T303b)

Built as proposed with Q1 a, Q2 a, Q3 b, Q4 b and Q5 a. Choices made while building:

- The panel keeps every grant it has seen (`GrantsPanel.Entries`) and changes their status in place; which ones
  show (in force, or all) is decided when drawing, so a grant revoked while shown in detail stays there with its
  revocation. `a` lists again with the other `all`; an answer to the earlier list is ignored.
- Events fold only after the list's sequence number; while the list is on its way they are not folded, and a list
  older than the events the TUI already folded (`Model.GrantsSeq`) is asked for again, so no event is lost or
  applied twice.
- Grants are sorted oldest first (by time made, then id); `grants/list` gives them by id.
- Answering from the panel goes through the card's own code (`App.choices`, `answer`, `sendAnswer` with the
  request's `Card.Grant`), so the keys, the `Answering` guard and the answer are the card's; the panel goes back to
  the list at once, where the request shows `sending…` until the grants log settles it.
- The suggestion picked is one per pending request (`Model.Broader`, a map by request id, pruned when a request
  closes), shared by the card and the panel; Shift+Tab cycles back. Tab keeps moving among options on cards without suggestions (or that offer only
  once), so those cards and their goldens are unchanged.
- Viewers can open a request or a grant read-only. The permission cards themselves still answer for anyone, as
  before T303b (unchanged here).
- While the grants view is open, permission cards wait (they are listed and answered in the view; their keys mean
  other things there); other cards show as under the runs and decisions panels.
- A failed `grants/list` stops loading and shows why on the panel's line; events fold from then on, `a` lists again.
- When the grant whose revoke reason is being written stops being in force, the editor closes and the panel's line
  says so.

| Follow-up | Why |
|---|---|
| Viewers answering through permission cards: guard the card (`Setup.Owner`) or enforce on the host | identity.md gives answering to owners; the grants view blocks viewers, the cards do not |
- Revoke has no idempotency key (`RevokeParams` has none; the host keys it `revoke/<grant>/<person>`). A revoke's
  result shows on the panel's line (`revoked <id>`, or the host's message); after the panel closed, only a refusal
  shows, as a notice.
- No sidebar or footer count: pending requests already show as cards with `(1 of N)`.
- The live test (`Lem.Tui.Live.Tests`) grants a card's suggestion for the session on an embedded host, sees it in
  `/grants`, and revokes it there with a reason.
