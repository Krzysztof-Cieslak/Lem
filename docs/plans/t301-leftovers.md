# T301 leftovers: CI flakes, orphaned questions, portable repository id

Leftovers of the T301 stack (docs/plans/t301-ledger-core.md, docs/plans/t301-followups.md), built as lanes stacked on T301i in the order T156a, T156b, T156c, T301j, T302a. The decisions at the end were approved as recommended; Q6 and Q9 defer the host why-drafter (T301k, after T404) and the JS hash check (T508).

## T156a: the envd-in-Docker kill test checks the child in the container's PID namespace
Now: yes (test only).
Cause: envd runs in a container started without `--pid=host` (Harness.fs:167-169). `$!` is a PID in the container's namespace, but `alive` (ShellConformance.fs:66) reads `/proc/<pid>` on the test host. If an unrelated host process has that PID number, the check sees it alive, so the test reports 'the child (N) was killed too' even though the child was killed. It fails only when PIDs collide.
Change: after `Shell.wait`, read `/proc/<pid>/stat` (or `Get-Process` on Windows) through the shell under test, which runs in the same namespace, and keep the zombie rule: the container's PID 1 is `sleep`, which never reaps. Alternative: a `probe` parameter that Docker implements with `docker exec`.
Code map: tests/Lem.Effects.Live.Tests/Conformance/ShellConformance.fs:66 and 257, linked into Lem.Envd.Live.Tests (LiveTests.fs:103).
Done when: it passes for LocalShell, envd child and envd in Docker, and fails if the kill stops taking the whole tree (check by setting `entireProcessTree = false` once).

## T156b: the T304k wall-time test waits for the host call to start
Now: yes (test; code only if (b) shows a real leak).
The failure: `Cancelled` was 0, but `Abandoned` was 1 and the receipt named agent-1. Those two do not prove the call reached the host: `Blocking.Abandon` names agent-1 even if nothing was invoked.
Likely causes: (a) the 300 ms wall time starts in `Run` (Kernels.fs:1006), before the kernel sends `agents.reviewer`, and pauses only once the call is in the guard (Kernels.fs:774). On slow CI it runs out before the call reaches the host, so `Invoke` never runs. (b) A race: the kernel answers `Cancelled` right after sending `$/cancelRequest`, and the turn goes on before the handler's continuation increments the count.
Change: `Blocking` signals `Invoked` and `Cancelled` with TaskCompletionSources. The test asserts `Invoked` happened, then awaits `Cancelled` for up to 10 s, and uses `timeoutMs` 2000 (or a FakeClock advanced after `Invoked`, if `createOn` allows). If it was invoked and is never cancelled, the leak is real: then fix `Kernels.Call` so a stopped cell cancels its in-flight `agents.*` calls.
Code map: tests/Lem.CodeAct.Tests/WallTimeTests.fs:30-70 and 133; src/Lem.CodeAct/Kernels.fs:761-870 and 1006-1275.
Done when: the failure message tells 'never invoked' from 'not cancelled', and the test passes 50 times in a row under load.

## T156c: the RPC 'crashed peer' flake: read the CI log first, then fix
Now: yes, time-boxed.
From the code: no timeout is set (`CallOptions.defaults`) and the arguments are tiny, so the pending call can fail only with `Disconnected` (`Answer.Lost`, Connection.fs:820-850) or with a reply. So the 'other CallError' was a reply: `RpcError.cancelled` or `internalError` from `runRequest` (Connection.fs:370-402). The server sent it after `shutdown` cancelled the handlers (`ending`) but before the outbound queue was failed, on a transport whose Abort did not stop later sends at once.
Steps: (1) `gh run list --workflow ci.yml --status failure`, then `gh run view <id> --log-failed`: find the transport in the test name and the printed error. (2) Reproduce it in a loop under load. (3) Likely fix: `runRequest` sends no response once shutdown has begun (`closeReason.IsSome`). 'A peer that closes its output still gets its answers' must keep passing. If the log shows something else, fix that and leave a `Why:` note on Connection.fs.
Code map: src/Lem.Rpc/Connection.fs (~370, ~820, ~1004); tests/Lem.Rpc.Tests/Conformance/RpcConformance.fs:1153; TransportTests.fs (each transport's Crash).
Done when: the PR names the transport and the error, and the loop passes 200 times.

## T301j: a reply question's decision is never orphaned
Now: yes (the default `codeact.questions = decision` can ask a question twice).
How it happens: the hands' Ask (LedgerBindings.fs:270-290) opens the decision, then `Delivery.askOpen`. If `askOpen` fails (e.g. Stopped), the hands return `Unavailable`, and CodeAct.ask (CodeAct.fs:504-552) falls back to `agent.question`. But `Decision.react` on Opened still emits Ask, so the reactor or `Delivery.recover` opens `decision/<id>` too. The decision stays Open, and the person sees two requests for one question.
Fix (Q1 (b)): a new `LedgerError.AskPending of DecisionId * reason` (Model.fs ~647, codec `ledger.ask-pending`), returned when the decision opened for this session but `askOpen` failed transiently. On it, CodeAct.ask ends the turn `NeedInput [decision/<id>]` with no fallback. The session keeps only open requests (Session.fs:216), so it goes idle; the reactor's keyed Ask or recover opens the request, and the settlement starts the next turn (as T301d tested). The fallback stays only for when nothing opened. Cells' `lem.ledger.ask` gets the same code (LedgerBindings.fs ~869). Docs: codeact.md 'Questions' (drop 'asked twice'), ledger.md 'Delivery'.
Tests: TurnTests: an askOpen that fails with Stopped gives one `decision/<id>` and no `agent.question`, and a failed open still falls back. DeliveryTests: recover opens it once after a restart and its settlement starts one turn. Host e2e: a session that refuses the first OpenRequest. Replay and codec goldens unchanged.
Done when: no path makes both requests for one question.
As built (T301j):
- `Delivery.askOpen` tells why it failed (`AskFailure`). Only a transient failure once the decision opened for the asking session gives `AskPending` (`AskFailure.Stopped`, or the host's sessions have not started), traced as the warning `ledger.ask-pending`: the `Ask` intent or `recover` at the next start opens the request then. A session's refusal (`AskFailure.Refused`) is deterministic: the `Ask` intent and `recover` are refused too (the reactor only traces it, with no retry), so the hands give `Unavailable` and the question falls back to an `agent.question`. A failed open (nothing opened) still falls back.
- Cells' `lem.ledger.ask` on `AskPending` ends the turn waiting for `decision/<id>` (`SessionKernel.Await`) and fails `askPending` ("do not ask again").
- Tests: Lem.CodeAct.Tests LedgerTests (the T301g question tests live there, not in TurnTests): the hands ask through a stopped host process (`Fixture.AskThrough`); sessions without the `ledger.decision` kind (`createLedgerWith`) refuse the request, and the question falls back, one request in all, also after a restart; DeliveryTests: recover asks once after a restart, the settlement starts one turn. Not built: a Lem.Host.Tests e2e with a session that refuses the first OpenRequest: the host has no seam to make a session refuse one command (a failed append faults the session's actor instead), so the CodeAct fixture (real session host, ledger, kernels and restarts) covers both paths.
- `ledger.d.ts` (Lem.Ledger.Tests golden) gained the `askPending` case; the event, session and replay goldens are unchanged.

## T302a: a portable repository id for Repo-scope decisions
Now: yes, before T302. Every promotion until then puts the absolute workspace path (`HostRepo.id`, EnvConsent.fs:14) into hashed events, and T302 copies those into git byte for byte: they leak local paths and differ between clones.
Fix: a `LedgerRepo.id` separate from `HostRepo.id`, which grants keep. It reads `.lem/repo.json` `{id: r-<16 hex>}`. The first promotion (or `lem ledger init`) creates the file, deriving the id from the root commit when there is one, else from IIds; the person commits it, and the file wins from then on, also in shallow clones. Old absolute-path scopes match through an alias at comparison time and are never exported; T302 refuses path-shaped repository ids.
Code map: Host.fs:1053/1114, ClientServer.fs:1007, LedgerProtocol.promotion (105-121), LedgerBindings.visible (~193), LedgerIndex.fs:399, Lem.Sdk/Ledger.fs:124, LedgerCommand (CLI promote). Spec §12.3 and §12.7, ledger.md, and the T302 row.
Tests: Host: the file is created on first promotion; the same root commit gives the same id; an existing file wins; an old path-scoped decision is still visible. QueryTests: the alias. Ledger goldens unchanged.
Done when: new ledger events never contain an absolute path.

## Deferred: T301k, the host why-drafter
Now: no. Add a T301k row (deps T301h, T404).
Why defer: agents already draft (`draftWhy`, plus the invite at delivery). A host drafter would be the first model call outside CodeAct, and nothing owns cost there today.
If built: each draft is a root run of kind `ledger.draft` (`RunProgram.create`, one recorded step), keyed `<stream>#<seq>/draft` and attributed to the person who settled. Its budget comes from a privileged slot `ledger.whyDrafter.budget`. The step makes one `Llm.complete` with `model.role.summarizer` (falling back to main) through `ModelAccess.llm` (Host.fs:878-901), charges `Usage.Cost`, and sends DraftWhy as `Agent ledger.drafter`. `ledger.whyDrafter` is off by default and privileged (HostSlots.fs). Replay reads the recorded step output and the event, never the model. Better, after T404: a ledger trigger on Settled that runs a small agent, whose run already budgets and charges.
Tests then: one WhyDrafted per settlement across a restart; none when off; the budget is charged.

## Deferred: the JS check of Lem.Ledger's hashes stays on T508
Now: no. There is no Fable toolchain: dotnet-tools.json has only fantomas and fsharp-analyzers, and no package.json uses fable. A Bun/WebCrypto test would only repeat HashTests (HashTests.fs:37-68, which compares with .NET's SHA-256); it would not test Fable's compiled `Sha256`, canonical JSON, `Decision.id` or `Hash.ofEvent`, which is the real risk.
Now, in T301j: ledger.md names the oracles: golden/events-v1.jsonl (hashes and ids) and HashTests' vectors.
On T508: build Lem.Ledger with Fable, and add a JS test that recomputes every hash and id in events-v1.jsonl.

## Decisions to make
Q1 Orphaned question: (a) only retry askOpen; (b) `AskPending`: end on decision/<id>, no fallback; (c) a new agent event `AskAbandoned` (§12.4 change). Recommend (b): one request per question, no new event.
Q2 The pending shape: (a) `LedgerError.AskPending`; (b) Ok with a pending flag. Recommend (a).
Q3 Repository id: (a) a committed `.lem/repo.json`, derived from the root commit when first written; (b) the origin remote; (c) the root commit each time; (d) a 'this repository' constant. Recommend (a): (b) changes with remotes, (c) fails in shallow clones, (d) fails because the working store is shared across repositories.
Q4 Old absolute-path scopes: (a) alias on read, never exported; (b) rewrite them (breaks hashes). Recommend (a).
Q5 Move grants and env consent to the new id: (a) no; (b) yes. Recommend (a): they never leave the host.
Q6 Why-drafter: (a) now, as a host reactor; (b) after T404, as a trigger plus agent; (c) never. Recommend (b).
Q7 Who pays for a draft: (a) a run per draft, the settling person, a privileged budget slot; (b) the origin session; (c) a host-wide daily budget. Recommend (a).
Q8 RPC flake: (a) no reply after shutdown begins; (b) relax the test. Recommend (a), once the log confirms it.
Q9 JS hash check: (a) stays on T508; (b) a Bun WebCrypto test now. Recommend (a).
Q10 Ids: T156a-c, T301j, T302a, T301k. Recommend as named.
