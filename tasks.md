# lem — implementation task graph

Derived from [`spec.md`](spec.md) (roadmap §21). Each task is sized for **one lane** — independent tasks run in parallel lanes.

## How to use

1. Run `bun scripts/tasks.ts ready` to list tasks whose status is `todo` and whose dependencies are all `done`. Prefer tasks on the critical path; phases are only a grouping — **dependencies are the gate**.
2. Start a lane named after the task: `lane new t101-codecs` (lowercase id + short slug).
3. Set the task's status to `in-progress` in the tables below as the first commit of the lane, and to `done` when it lands.
4. Read the referenced spec sections first. If a task is too big, split it in the tables (e.g. `T110a`, `T110b`) with explicit dependencies and keep each piece lane-sized.
5. If implementation reveals a design change, update `spec.md` in the same lane.
6. A task is done when its *Done when* holds, all CI gates pass, and the relevant conformance / parity / replay suites pass.
7. The **task tables are the source of truth**. After editing them, run `bun scripts/tasks.ts` to regenerate the waves and graph sections (`bun scripts/tasks.ts check` verifies they are current).

Statuses: `todo` · `in-progress` · `done` · `blocked`

<!-- tasks:generated -->

## Parallel waves

Earliest wave in which each task can start (longest dependency chain). Tasks in the same wave are independent of each other.

- **Wave 0:** T001 Scaffold
- **Wave 1:** T002 Analyzers, T003 AOT gates, T009 Spike: Bun kernel
- **Wave 2:** T004 Spike: Kestrel/WS/SSE, T005 Spike: PTY, T006 Spike: SQLite, T007 Spike: keychains, T008 Spike: tree-sitter, T010 Spike: envd bootstrap, T101 Codecs + JSON, T103 Eff + capabilities
- **Wave 3:** T010b Static Linux envd, T101b Codec AOT limits, T102 Schema→TS gen, T104 Machine host, T105 Event + blob store, T106 Variants + profiles, T107 JSON-RPC
- **Wave 4:** T108 Extension system, T111 envd core, T116 Kernel protocol, T125 Session machine, T156c Flake: RPC crashed-peer conformance
- **Wave 5:** T109 Public SDKs, T110 Component installer, T112 Env provider + local, T113 Sandbox drivers, T118 Canonical model, T121 Auth + credential stores, T122 Identity + tokens, T123 Grants log, T301a Ledger model, T504 Relay + Dialback
- **Wave 6:** T109b Extension host capabilities, T113b envd paths beneath roots, T114 lem.runtime.bun, T119 anthropic.messages, T120 openai.responses, T124 Egress hooks, T126 Prompt render, T137 Sandbox opt-in, T207 openai.chat, T208 Catalog + probes + roles, T211a Install methods: release index and system, T216b envd on other machines, T301b Ledger working store + service, T401 Decision adapters, T505 Device pairing, T506 GitHub OAuth + OIDC, T509 Cloud model routes, T511 AppContainer sandbox
- **Wave 7:** T115 lem.exthost.bun, T117 bun-ts kernel, T144 Prompt cache across pauses, T209 Sign in with ChatGPT, T210 Copilot provider, T211b Install methods: script and package, T211c Mirrors and offline bundles, T216c Docker provider core, T216d Components on other machines, T301c Ledger RPC + CLI, T512 Sandbox: copy-on-write home, T601 Egress redaction
- **Wave 8:** T115b Bun extension host in the host, T127 CodeAct strategy, T156a Flake: envd-in-Docker kill test, T201a Values: blobs and output overflow, T301d Ledger delivery, T501 SSH provider, T502 Docker provider, T503 Materialize/export, T602 fsi interpreter, T603 python + monty, T607 LSP components
- **Wave 9:** T115c Extension packages in the CLI host, T127b CodeAct grants, T128 Crash recovery, T131 Record + replay, T135 CodeAct: a kernel that stays, T150 Refusals end the turn, T201b Values: handles and history, T203a Readable results, T205a Step snapshots and per-cell diffs, T206 Steering + compaction, T301e `lem.ledger` kernel API, T510 First cloud env (E2B), T604 Memory, T605 MCP bridge
- **Wave 10:** T129a Host composition + headless run, T138 Environments: chosen variables, T139 Cells: large arguments, T141 Cells: outcomes that say why, T143 Background jobs, T151 File bindings without a sandbox, T201c Values: context pins, T203b Smart previews, T204a Anchored edits, T205b Diffs and two-phase undo, T205c Activity events, T212a Run machine, T213 Agents, T221 Replay: partial, forks, full-host, T301g Agent questions as decisions, T301h Drafted why, T301i Anchors and staleness, T402 Judgments
- **Wave 11:** T129b Client protocol + `lem serve`, T140 Cells: text without escaping, T142 Shell results with structure, T145 Jobs: notices for ends nobody saw, T155 A turn's time budget, T202 Repo search, T212b Run host, T213b Agent runs after a host restart, T216a Harbor baseline, T301j Questions never asked twice, T302a Portable repository id, T608 Agent teams
- **Wave 12:** T129c Client protocol: session/context under load, T130 Minimal TUI, T132a Headless approvals, T146b Retyped-text hint, T153 Cells: slips caught before they run, T204b Edit guard, T205d Partial output of commands in doubt, T212c `run/*` protocol, T214 Goals, T217 Evals on Harbor, T302b Ledger git layout + export selection, T507 Multi-client + inbox, T606 ACP adapter
- **Wave 13:** T132 Milestone: lem builds lem, T133a TUI: ask once, T133d TUI: colours and themes, T134 Approval modes, T146a Kernel-first prompting, T147 A cell's working directory, T152 Edit guard: text the model typed, T154 Retyped-text hint: not for an edit's old text, T214b Goals: progress plan and commits, T214c Goals: protected paths in the sandbox, T215 Runs panel (timeline), T218 Terminal-Bench 4 + 4.1, T219 Capability tests, T220 Public dashboard, T302c Ledger causal DAG + Conflicted, T304a Workflow IR + executor, T508 Web client
- **Wave 14:** T133c TUI: Markdown, T134b Yolo approvals, T146c Prompting: values by name, T215b Runs panel: more controls, T215c Runs in the sidebar, T302d `lem.ledger.git` extension, T304b Workflow control flow, T304c Workflow extension points, T304h Workflow host tests on Windows, T304e Workflow types, T304j Workflow progress to the session, T305a Workflow catalog and runs from the TUI, T306a Wait gates: approval and timer, T307 Runs panel (graph), T403 TS workflow worker, T404 Triggers, T405 Safe outputs, T609 Desktop
- **Wave 15:** T133b TUI: transcript layout, T148 Command output whole in the kernel, T156e Flake: run/relaunch and run/fork protocol test, T213c Agents: child sessions ask for their caller, T301k Host why-drafter, T302e Ledger export to git, T304d Workflow isolation: worktrees and merge, T304i Workflow agents survive an interrupt, T304k Cells: a wall time over host calls, T305c Workflow inputs in the TUI, T305b Markdown workflows, T306b Wait gates: choice, T403b TypeScript workflow builder, T407 F# workflows (`.fsx`, typed, CE)
- **Wave 16:** T133e TUI: usage and sidebar, T133f TUI: commands, T133h TUI: scrolling, T133i TUI: full width, T133j TUI: expand one item, T149 Bindings: where the model points, T156b Flake: T304k wall-time test, T302f Ledger import from git + conflict resolution, T304g Workspace-copy providers: lane, T304f Workflow nodes' environments, T406 Templates, T407b F# workflows: a pinned .NET SDK, T407c Script nodes
- **Wave 17:** T133g TUI: start screen, T156f Flake: replay guard-wait wall-time test, T302g Ledger history rewrites, T408 `lem test`, T407d F# code in workflow nodes
- **Wave 18:** T302h Anchors over git diffs, T303a Decisions panel, T408b `lem test`: agents and outputs
- **Wave 19:** T156d Flake: ledger export temp files vs `git add`, T303b Grants view

**Critical path to dogfooding (T132):** T001 → T003 → T004 → T107 → T108 → T110 → T114 → T117 → T127 → T128 → T129a → T129b → T130 → T132

## Graph

Green = done, yellow = in progress, red = blocked.

```mermaid
flowchart LR
  subgraph P0["Phase 0 — Foundations & spikes"]
    T001["T001 Scaffold"]
    T002["T002 Analyzers"]
    T003["T003 AOT gates"]
    T004["T004 Spike: Kestrel/WS/SSE"]
    T005["T005 Spike: PTY"]
    T006["T006 Spike: SQLite"]
    T007["T007 Spike: keychains"]
    T008["T008 Spike: tree-sitter"]
    T009["T009 Spike: Bun kernel"]
    T010["T010 Spike: envd bootstrap"]
    T010b["T010b Static Linux envd"]
  end
  subgraph P1["Phase 1 — Core (usable for building lem with lem)"]
    T101["T101 Codecs + JSON"]
    T101b["T101b Codec AOT limits"]
    T102["T102 Schema→TS gen"]
    T103["T103 Eff + capabilities"]
    T104["T104 Machine host"]
    T105["T105 Event + blob store"]
    T106["T106 Variants + profiles"]
    T107["T107 JSON-RPC"]
    T108["T108 Extension system"]
    T109["T109 Public SDKs"]
    T109b["T109b Extension host capabilities"]
    T110["T110 Component installer"]
    T111["T111 envd core"]
    T112["T112 Env provider + local"]
    T113["T113 Sandbox drivers"]
    T113b["T113b envd paths beneath roots"]
    T114["T114 lem.runtime.bun"]
    T115["T115 lem.exthost.bun"]
    T115b["T115b Bun extension host in the host"]
    T115c["T115c Extension packages in the CLI host"]
    T116["T116 Kernel protocol"]
    T117["T117 bun-ts kernel"]
    T118["T118 Canonical model"]
    T119["T119 anthropic.messages"]
    T120["T120 openai.responses"]
    T121["T121 Auth + credential stores"]
    T122["T122 Identity + tokens"]
    T123["T123 Grants log"]
    T124["T124 Egress hooks"]
    T125["T125 Session machine"]
    T126["T126 Prompt render"]
    T127["T127 CodeAct strategy"]
    T127b["T127b CodeAct grants"]
    T128["T128 Crash recovery"]
    T129a["T129a Host composition + headless run"]
    T129b["T129b Client protocol + `lem serve`"]
    T129c["T129c Client protocol: session/context under load"]
    T130["T130 Minimal TUI"]
    T131["T131 Record + replay"]
    T132a["T132a Headless approvals"]
    T132["T132 Milestone: lem builds lem"]
    T133a["T133a TUI: ask once"]
    T133d["T133d TUI: colours and themes"]
    T133c["T133c TUI: Markdown"]
    T133b["T133b TUI: transcript layout"]
    T133e["T133e TUI: usage and sidebar"]
    T133f["T133f TUI: commands"]
    T133g["T133g TUI: start screen"]
    T133h["T133h TUI: scrolling"]
    T133i["T133i TUI: full width"]
    T133j["T133j TUI: expand one item"]
    T134["T134 Approval modes"]
    T134b["T134b Yolo approvals"]
    T135["T135 CodeAct: a kernel that stays"]
    T137["T137 Sandbox opt-in"]
    T138["T138 Environments: chosen variables"]
    T139["T139 Cells: large arguments"]
    T140["T140 Cells: text without escaping"]
    T141["T141 Cells: outcomes that say why"]
    T142["T142 Shell results with structure"]
    T143["T143 Background jobs"]
    T144["T144 Prompt cache across pauses"]
    T145["T145 Jobs: notices for ends nobody saw"]
    T146a["T146a Kernel-first prompting"]
    T146b["T146b Retyped-text hint"]
    T146c["T146c Prompting: values by name"]
    T148["T148 Command output whole in the kernel"]
    T147["T147 A cell's working directory"]
    T149["T149 Bindings: where the model points"]
    T150["T150 Refusals end the turn"]
    T151["T151 File bindings without a sandbox"]
    T152["T152 Edit guard: text the model typed"]
    T153["T153 Cells: slips caught before they run"]
    T154["T154 Retyped-text hint: not for an edit's old text"]
    T155["T155 A turn's time budget"]
    T156a["T156a Flake: envd-in-Docker kill test"]
    T156b["T156b Flake: T304k wall-time test"]
    T156c["T156c Flake: RPC crashed-peer conformance"]
    T156d["T156d Flake: ledger export temp files vs `git add`"]
    T156e["T156e Flake: run/relaunch and run/fork protocol test"]
    T156f["T156f Flake: replay guard-wait wall-time test"]
  end
  subgraph P2["Phase 2 — Agent quality, UX, models, agents, goals, evals"]
    T201a["T201a Values: blobs and output overflow"]
    T201b["T201b Values: handles and history"]
    T201c["T201c Values: context pins"]
    T202["T202 Repo search"]
    T203a["T203a Readable results"]
    T203b["T203b Smart previews"]
    T204a["T204a Anchored edits"]
    T204b["T204b Edit guard"]
    T205a["T205a Step snapshots and per-cell diffs"]
    T205b["T205b Diffs and two-phase undo"]
    T205c["T205c Activity events"]
    T205d["T205d Partial output of commands in doubt"]
    T206["T206 Steering + compaction"]
    T207["T207 openai.chat"]
    T208["T208 Catalog + probes + roles"]
    T209["T209 Sign in with ChatGPT"]
    T210["T210 Copilot provider"]
    T211a["T211a Install methods: release index and system"]
    T211b["T211b Install methods: script and package"]
    T211c["T211c Mirrors and offline bundles"]
    T212a["T212a Run machine"]
    T212b["T212b Run host"]
    T212c["T212c `run/*` protocol"]
    T213["T213 Agents"]
    T213b["T213b Agent runs after a host restart"]
    T213c["T213c Agents: child sessions ask for their caller"]
    T214["T214 Goals"]
    T214b["T214b Goals: progress plan and commits"]
    T214c["T214c Goals: protected paths in the sandbox"]
    T215["T215 Runs panel (timeline)"]
    T215b["T215b Runs panel: more controls"]
    T215c["T215c Runs in the sidebar"]
    T216a["T216a Harbor baseline"]
    T216b["T216b envd on other machines"]
    T216c["T216c Docker provider core"]
    T216d["T216d Components on other machines"]
    T217["T217 Evals on Harbor"]
    T218["T218 Terminal-Bench 4 + 4.1"]
    T219["T219 Capability tests"]
    T220["T220 Public dashboard"]
    T221["T221 Replay: partial, forks, full-host"]
  end
  subgraph P3["Phase 3 — Decision ledger & workflows"]
    T301a["T301a Ledger model"]
    T301b["T301b Ledger working store + service"]
    T301c["T301c Ledger RPC + CLI"]
    T301d["T301d Ledger delivery"]
    T301e["T301e `lem.ledger` kernel API"]
    T301g["T301g Agent questions as decisions"]
    T301h["T301h Drafted why"]
    T301i["T301i Anchors and staleness"]
    T301j["T301j Questions never asked twice"]
    T301k["T301k Host why-drafter"]
    T302a["T302a Portable repository id"]
    T302b["T302b Ledger git layout + export selection"]
    T302c["T302c Ledger causal DAG + Conflicted"]
    T302d["T302d `lem.ledger.git` extension"]
    T302e["T302e Ledger export to git"]
    T302f["T302f Ledger import from git + conflict resolution"]
    T302g["T302g Ledger history rewrites"]
    T302h["T302h Anchors over git diffs"]
    T303a["T303a Decisions panel"]
    T303b["T303b Grants view"]
    T304a["T304a Workflow IR + executor"]
    T304b["T304b Workflow control flow"]
    T304c["T304c Workflow extension points"]
    T304d["T304d Workflow isolation: worktrees and merge"]
    T304g["T304g Workspace-copy providers: lane"]
    T304h["T304h Workflow host tests on Windows"]
    T304f["T304f Workflow nodes' environments"]
    T304e["T304e Workflow types"]
    T304i["T304i Workflow agents survive an interrupt"]
    T304j["T304j Workflow progress to the session"]
    T304k["T304k Cells: a wall time over host calls"]
    T305a["T305a Workflow catalog and runs from the TUI"]
    T305c["T305c Workflow inputs in the TUI"]
    T305b["T305b Markdown workflows"]
    T306a["T306a Wait gates: approval and timer"]
    T306b["T306b Wait gates: choice"]
    T307["T307 Runs panel (graph)"]
  end
  subgraph P4["Phase 4 — Judgments & automation"]
    T401["T401 Decision adapters"]
    T402["T402 Judgments"]
    T403["T403 TS workflow worker"]
    T403b["T403b TypeScript workflow builder"]
    T404["T404 Triggers"]
    T405["T405 Safe outputs"]
    T406["T406 Templates"]
    T408["T408 `lem test`"]
    T408b["T408b `lem test`: agents and outputs"]
    T407["T407 F# workflows (`.fsx`, typed, CE)"]
    T407b["T407b F# workflows: a pinned .NET SDK"]
    T407c["T407c Script nodes"]
    T407d["T407d F# code in workflow nodes"]
  end
  subgraph P5["Phase 5 — Distribution & teams"]
    T501["T501 SSH provider"]
    T502["T502 Docker provider"]
    T503["T503 Materialize/export"]
    T504["T504 Relay + Dialback"]
    T505["T505 Device pairing"]
    T506["T506 GitHub OAuth + OIDC"]
    T507["T507 Multi-client + inbox"]
    T508["T508 Web client"]
    T509["T509 Cloud model routes"]
    T510["T510 First cloud env (E2B)"]
    T511["T511 AppContainer sandbox"]
    T512["T512 Sandbox: copy-on-write home"]
  end
  subgraph P6["Phase 6 — Ecosystem"]
    T601["T601 Egress redaction"]
    T602["T602 fsi interpreter"]
    T603["T603 python + monty"]
    T604["T604 Memory"]
    T605["T605 MCP bridge"]
    T606["T606 ACP adapter"]
    T607["T607 LSP components"]
    T608["T608 Agent teams"]
    T609["T609 Desktop"]
  end
  T001 --> T002
  T001 --> T003
  T003 --> T004
  T003 --> T005
  T003 --> T006
  T003 --> T007
  T003 --> T008
  T001 --> T009
  T003 --> T010
  T010 --> T010b
  T002 --> T101
  T101 --> T101b
  T101 --> T102
  T002 --> T103
  T103 --> T104
  T006 --> T105
  T101 --> T105
  T101 --> T106
  T103 --> T106
  T004 --> T107
  T101 --> T107
  T103 --> T108
  T107 --> T108
  T102 --> T109
  T108 --> T109
  T109 --> T109b
  T104 --> T110
  T105 --> T110
  T108 --> T110
  T005 --> T111
  T104 --> T111
  T107 --> T111
  T108 --> T112
  T111 --> T112
  T108 --> T113
  T111 --> T113
  T113 --> T113b
  T009 --> T114
  T110 --> T114
  T109 --> T115
  T114 --> T115
  T115 --> T115b
  T110 --> T115b
  T123 --> T115b
  T115b --> T115c
  T101 --> T116
  T107 --> T116
  T109 --> T117
  T111 --> T117
  T114 --> T117
  T116 --> T117
  T101 --> T118
  T101b --> T118
  T108 --> T118
  T118 --> T119
  T118 --> T120
  T007 --> T121
  T108 --> T121
  T108 --> T122
  T104 --> T123
  T105 --> T123
  T108 --> T123
  T108 --> T124
  T118 --> T124
  T101b --> T125
  T104 --> T125
  T105 --> T125
  T107 --> T125
  T118 --> T126
  T125 --> T126
  T106 --> T127
  T117 --> T127
  T119 --> T127
  T120 --> T127
  T123 --> T127
  T124 --> T127
  T126 --> T127
  T127 --> T127b
  T125 --> T128
  T127 --> T128
  T112 --> T129a
  T121 --> T129a
  T122 --> T129a
  T125 --> T129a
  T127 --> T129a
  T128 --> T129a
  T129a --> T129b
  T129b --> T129c
  T129b --> T130
  T105 --> T131
  T106 --> T131
  T127 --> T131
  T127b --> T132a
  T129b --> T132a
  T113 --> T132
  T121 --> T132
  T127b --> T132
  T128 --> T132
  T130 --> T132
  T131 --> T132
  T132a --> T132
  T130 --> T133a
  T130 --> T133d
  T133d --> T133c
  T133a --> T133b
  T133c --> T133b
  T133b --> T133e
  T133b --> T133f
  T133b --> T133g
  T133e --> T133g
  T133b --> T133h
  T133b --> T133i
  T133b --> T133j
  T127b --> T134
  T132a --> T134
  T134 --> T134b
  T127 --> T135
  T113 --> T137
  T112 --> T138
  T121 --> T138
  T123 --> T138
  T131 --> T138
  T137 --> T138
  T127 --> T139
  T135 --> T139
  T139 --> T140
  T127b --> T141
  T135 --> T141
  T204a --> T142
  T127b --> T143
  T131 --> T143
  T203a --> T143
  T119 --> T144
  T126 --> T144
  T143 --> T145
  T140 --> T146a
  T141 --> T146a
  T143 --> T146a
  T202 --> T146a
  T204b --> T146a
  T140 --> T146b
  T203a --> T146b
  T146a --> T146c
  T201a --> T146c
  T201b --> T146c
  T142 --> T148
  T201a --> T148
  T146c --> T148
  T204b --> T147
  T202 --> T149
  T148 --> T149
  T127 --> T150
  T127b --> T151
  T137 --> T151
  T204b --> T152
  T117 --> T153
  T140 --> T153
  T146b --> T154
  T127 --> T155
  T141 --> T155
  T143 --> T155
  T216c --> T156a
  T304k --> T156b
  T107 --> T156c
  T302h --> T156d
  T215b --> T156e
  T304k --> T156f
  T156b --> T156f
  T117 --> T201a
  T126 --> T201a
  T201a --> T201b
  T201b --> T201c
  T111 --> T202
  T204a --> T202
  T126 --> T203a
  T127 --> T203a
  T201a --> T203b
  T203a --> T203b
  T203a --> T204a
  T201b --> T204b
  T202 --> T204b
  T126 --> T204b
  T204a --> T204b
  T111 --> T205a
  T127 --> T205a
  T205a --> T205b
  T205a --> T205c
  T205a --> T205d
  T142 --> T205d
  T126 --> T206
  T127 --> T206
  T118 --> T207
  T106 --> T208
  T118 --> T208
  T123 --> T208
  T120 --> T209
  T121 --> T209
  T119 --> T210
  T120 --> T210
  T121 --> T210
  T124 --> T210
  T207 --> T210
  T110 --> T211a
  T113 --> T211a
  T211a --> T211b
  T211a --> T211c
  T104 --> T212a
  T131 --> T212a
  T212a --> T212b
  T212b --> T212c
  T123 --> T212c
  T129b --> T212c
  T109 --> T213
  T113 --> T213
  T115 --> T213
  T127 --> T213
  T201b --> T213
  T213 --> T213b
  T213b --> T213c
  T134b --> T213c
  T205a --> T214
  T212b --> T214
  T213 --> T214
  T214 --> T214b
  T214 --> T214c
  T113 --> T214c
  T130 --> T215
  T212c --> T215
  T215 --> T215b
  T215 --> T215c
  T129a --> T216a
  T010b --> T216b
  T112 --> T216b
  T216b --> T216c
  T216b --> T216d
  T110 --> T216d
  T216a --> T217
  T106 --> T217
  T131 --> T217
  T217 --> T218
  T217 --> T219
  T217 --> T220
  T131 --> T221
  T105 --> T301a
  T125 --> T301a
  T301a --> T301b
  T301b --> T301c
  T301c --> T301d
  T301d --> T301e
  T301e --> T301g
  T301e --> T301h
  T301e --> T301i
  T301g --> T301j
  T301h --> T301k
  T404 --> T301k
  T301i --> T302a
  T302a --> T302b
  T302b --> T302c
  T302c --> T302d
  T302d --> T302e
  T302e --> T302f
  T302f --> T302g
  T302g --> T302h
  T301i --> T302h
  T130 --> T303a
  T302g --> T303a
  T303a --> T303b
  T212b --> T304a
  T213 --> T304a
  T214 --> T304a
  T304a --> T304b
  T304a --> T304c
  T115b --> T304c
  T304b --> T304d
  T304d --> T304g
  T304a --> T304h
  T304d --> T304f
  T304a --> T304e
  T304a --> T304i
  T215b --> T304i
  T304a --> T304j
  T143 --> T304j
  T212c --> T304j
  T141 --> T304k
  T155 --> T304k
  T304j --> T304k
  T304a --> T305a
  T305a --> T305c
  T215 --> T305c
  T304c --> T305b
  T305a --> T305b
  T123 --> T306a
  T304a --> T306a
  T301d --> T306b
  T306a --> T306b
  T215 --> T307
  T304a --> T307
  T118 --> T401
  T106 --> T402
  T123 --> T402
  T301e --> T402
  T401 --> T402
  T115 --> T403
  T304a --> T403
  T403 --> T403b
  T301b --> T404
  T304a --> T404
  T123 --> T405
  T304a --> T405
  T214 --> T406
  T304b --> T406
  T304d --> T406
  T304e --> T406
  T305a --> T406
  T305b --> T406
  T306a --> T406
  T403 --> T406
  T405 --> T406
  T406 --> T408
  T403 --> T408
  T408 --> T408b
  T304c --> T407
  T305a --> T407
  T407 --> T407b
  T211a --> T407b
  T407 --> T407c
  T403 --> T407c
  T403b --> T407c
  T407c --> T407d
  T407 --> T407d
  T216b --> T501
  T216d --> T501
  T110 --> T501
  T112 --> T501
  T216c --> T502
  T216d --> T502
  T112 --> T503
  T211c --> T503
  T107 --> T504
  T111 --> T504
  T122 --> T505
  T122 --> T506
  T129b --> T507
  T505 --> T507
  T507 --> T508
  T118 --> T509
  T121 --> T509
  T112 --> T510
  T115 --> T510
  T503 --> T510
  T113 --> T511
  T137 --> T512
  T124 --> T601
  T116 --> T602
  T211b --> T602
  T116 --> T603
  T211b --> T603
  T108 --> T604
  T127 --> T604
  T108 --> T605
  T127 --> T605
  T129b --> T606
  T211b --> T607
  T213 --> T608
  T508 --> T609
  classDef done fill:#c8e6c9,stroke:#2e7d32
  classDef inprogress fill:#fff3c4,stroke:#f9a825
  classDef blocked fill:#ffcdd2,stroke:#c62828
  class T001,T002,T003,T004,T005,T006,T007,T008,T009,T010,T010b,T101,T101b,T102,T103,T104,T105,T106,T107,T108,T109,T109b,T110,T111,T112,T113,T113b,T114,T115,T115b,T115c,T116,T117,T118,T119,T120,T121,T122,T123,T124,T125,T126,T127,T127b,T128,T129a,T129b,T129c,T130,T131,T132a,T132,T133a,T133d,T133c,T133b,T133e,T133f,T133g,T133h,T133i,T133j,T134,T134b,T135,T137,T138,T139,T140,T141,T142,T143,T144,T145,T146a,T146b,T146c,T148,T147,T149,T150,T151,T152,T153,T154,T155,T156a,T156b,T156c,T156d,T201a,T201b,T201c,T202,T203a,T203b,T204a,T204b,T205a,T205b,T205c,T205d,T206,T211a,T211b,T212a,T212b,T212c,T213,T213b,T213c,T214,T214b,T214c,T215,T215b,T215c,T216a,T216b,T216c,T216d,T301a,T301b,T301c,T301d,T301e,T301g,T301h,T301i,T301j,T302a,T302b,T302c,T302d,T302e,T302f,T302g,T302h,T303a,T303b,T304a,T304b,T304c,T304d,T304g,T304h,T304f,T304e,T304i,T304j,T304k,T305a,T305c,T305b,T306a,T403,T403b,T405,T406,T408,T408b,T407,T407b,T407c,T407d done
  class T156e,T156f inprogress
```

<!-- /tasks:generated -->

## Tasks

### Phase 0 — Foundations & spikes

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T001 | Scaffold | — | §20 | done | Solution layout, `global.json` (.NET 11), `Directory.Build.props` (Native AOT, warnings-as-errors), single naming constant module, CI skeleton (Linux/macOS/Windows matrix), build/test commands recorded in AGENTS.md. |
| T002 | Analyzers | T001 | §20 | done | Custom F# analyzers in CI: ban `%A`, printf format specifiers, runtime reflection; initial 'no I/O outside `Eff`' lint. Failing samples prove each rule. |
| T003 | AOT gates | T001 | §20 | done | CI publishes Native AOT on all three OSes; JIT-vs-native diff harness runs the same scenario both ways and fails on any output difference. |
| T004 | Spike: Kestrel/WS/SSE | T003 | §17, §20 | done | Kestrel `CreateSlimBuilder` + `RequestDelegate` endpoints + WebSocket + SSE work under AOT on all OSes; findings written to `docs/spikes/`. |
| T005 | Spike: PTY | T003 | §6.5, §20 | done | PTY spawn/resize/read under AOT on Linux/macOS (forkpty) and Windows (ConPTY); PowerShell 7 launch verified. |
| T006 | Spike: SQLite | T003 | §20 | done | Statically linked SQLite via `DllImport`/`NativeLibrary` works under AOT on all targets incl. musl. |
| T007 | Spike: keychains | T003 | §11.4 | done | Keychain, CredMan/DPAPI and Secret Service read/write via P/Invoke/D-Bus under AOT; headless fallback behaviour documented. |
| T008 | Spike: tree-sitter | T003 | §6.7 | done | Native tree-sitter with a few grammars (F#, TS, C#, Python) under AOT; outline extraction prototype. Works, not adopted: no evidence it helps and ~25 MB of grammars; code kept on the branch `spike/t008-tree-sitter`. Findings: [docs/spikes/tree-sitter.md](docs/spikes/tree-sitter.md). |
| T009 | Spike: Bun kernel | T001 | §6.3 | done | TS prototype: pinned Bun with hardened flags, `node:vm` context + `Bun.Transpiler` replMode persistence, top-level await, `bun check` against a `.d.ts`. |
| T010 | Spike: envd bootstrap | T003 | §9.2 | done | Upload + exec a native binary into a Docker container and talk to it over stdio JSON-RPC. |
| T010b | Static Linux envd | T010 | §9.2 | done | Fully static builds of `lem` for linux-musl-x64 and linux-musl-arm64 (`-p:LemStaticLinux=true`, `native/static/Static.targets`: `StaticExecutable`, OpenSSL linked in, every `libc` P/Invoke bound at link time; macOS-only imports under macOS's library name) are what providers upload to Linux machines; CI's `static` job (full tier) builds them in the Alpine SDK image, runs `DOCKER_TESTS=1` with them in `buildpack-deps` (all suites), `debian:bookworm-slim` (no OpenSSL), `ubuntu:20.04` (glibc 2.31) and Alpine, and keeps them as artifacts ([spike](docs/spikes/envd-bootstrap.md)). |

### Phase 1 — Core (usable for building lem with lem)

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T101 | Codecs + JSON | T002 | §4.1 | done | Own JSON AST + AOT-safe reader/writer; `Codec<'T>` combinators (record, union, list, option, refinements), `Schema` ADT, `Validation` with model-readable issues, `Preview` with limits. Property tests for round-trips. |
| T101b | Codec AOT limits | T101 | §4.1 | done | Codec.union and Codec.record compile and run under Native AOT for any realistic number of cases/fields (≥ 16 cases, ≥ 24 fields, nested unions/records); JIT-vs-native scenarios prove it; the documented limits are removed. |
| T102 | Schema→TS gen | T101 | §4.1, §17 | done | Generator emitting TypeScript types/codecs (`.d.ts`) from `Schema`; golden tests. |
| T103 | Eff + capabilities | T002 | §4.2 | done | `Eff<'R,'T>`, `eff`/`effResult` builders, 'has' interface conventions, core capability interfaces (`IClock`, `IIds`, …) with test doubles. |
| T104 | Machine host | T103 | §4.4 | done | `Machine` type, actor runner (single writer, serialized + attributed inputs), process managers across streams; deterministic tests. |
| T105 | Event + blob store | T006, T101 | §5 | done | Append-only typed event streams with sequence numbers, subscribe(afterSeq), snapshots; content-addressed blob store. |
| T106 | Variants + profiles | T101, T103 | §15 | done | `IVariants` registry, typed variant slots, profile hashing and recording on every record. |
| T107 | JSON-RPC | T004, T101 | §17 | done | Own JSON-RPC 2.0 over stdio, WebSocket and in-process; binary channels; capability negotiation; `_meta` and extension methods; backpressure. |
| T108 | Extension system | T103, T107 | §16 | done | Manifest schema, contribution registry (replayed transforms), hook algebra (gate/transform/contribute/observe/interpret), declarative/native/process runtimes, bootstrap order, transport-parity harness, architecture test (built-ins use public SDK only). |
| T109 | Public SDKs | T102, T108 | §16.1 | done | `Lem.Sdk` (F#) and `@lem/sdk` (TS) packages generated from contracts; a sample extension in each passes parity tests. |
| T109b | Extension host capabilities | T109 | §4.2, §16.1 | done | `IExtensionEnv` capabilities beyond the clock, attenuated to the manifest's `capabilities` (unknown names rejected at admission); `host/*` requests from extension processes in both SDKs (`IVariants` reads of the extension's own slots first); `IPackages`; the parity and server conformance suites cover them. |
| T110 | Component installer | T104, T105, T108 | §6.1 | done | `Component`/`InstallMethod` types, planner + `lem.components.lock`, installer machine with `Archive` method (verify, stage, atomic activate, probe, prune); installer conformance suite v1. |
| T111 | envd core | T005, T104, T107 | §3, §9 | done | envd mode: exec/PTY with sequenced resumable output, fs ops (batch stat, read/write, apply-patch, search, watch), blob store, shadow-git snapshots, environment protocol. |
| T112 | Env provider + local | T108, T111 | §9.1–9.2 | done | `EnvProvider` contract + `lem.env.local` built-in (embedded, in-process transport); provider conformance suite v1. |
| T113 | Sandbox drivers | T108, T111 | §9.1 | done | `lem.sandbox.bubblewrap`, `lem.sandbox.seatbelt`, `lem.sandbox.none` (+ persistent Windows warning); per-agent overrides (read-only workspace). |
| T113b | envd paths beneath roots | T113 | §9.1, §18 | done | envd's file operations take a root and resolve paths beneath it without following symbolic links (`openat2` `RESOLVE_BENEATH` on Linux, `O_NOFOLLOW_ANY` on macOS, reparse-point checks on Windows), so the bindings' sandbox check (`SandboxGuard`) cannot be raced by a sandboxed process swapping a directory for a link; the fs conformance suites cover links. |
| T114 | lem.runtime.bun | T009, T110 | §6.2–6.3 | done | Bun `RuntimeSpec` with pinned digests for all targets and hardened `LaunchSpec` as data; installed through the component installer. |
| T115 | lem.exthost.bun | T109, T114 | §6.3, §16.1 | done | `ExtensionRuntime "bun"`: TS extension host speaking the extension protocol; TS sample extension passes parity tests. |
| T115b | Bun extension host in the host | T115, T110, T123 | §6.3, §16.1, §16.4 | done | `lem.exthost.bun` among the built-ins (`Builtins.candidates`): its files (`ExthostBun.files`, carried in the binary) written into the data directory with hash checks (spec §16.4), the pinned Bun it requires installed in the bootstrap's components phase (`HostSettings.InstallComponents` on the host's installer; a first install is a person's grant), the installed Bun's path in its launch (`${bin.bun}`); a Bun package from host config loads through it; the built-ins test in `tests/Lem.Host.Tests` no longer leaves `Lem.Ext.ExthostBun` out; host tests with a fake installer, and the host's live tests on the pinned Bun. |
| T115c | Extension packages in the CLI host | T115b | §16.1, §16.4 | done | Third-party extension packages (F# process, TypeScript on `bun`) loaded by the CLI's host from host config and, once trusted, the project (`extensions.packages`: a directory with its manifest), with privileged contributions only from host config; today only built-ins load (`Live.options` passes no packages).  Done: `extensions.packages` in host config and a trusted project's (paths from the config file), each package's `lem.extension.json` read and checked when the host starts (a bad one stops it, naming the config file), loaded as `HostConfig` or `Project` candidates after the built-ins; tested with a TypeScript package on bun giving a workflow a node. |
| T116 | Kernel protocol | T101, T107 | §6.4 | done | Kernel protocol spec (`cell/*`, `value/*`, `host/call`, `finish`, `recall`) + kernel conformance suite v1 (runs on all OSes). |
| T117 | bun-ts kernel | T109, T111, T114, T116 | §6.3–6.5 | done | `lem.interpreter.bun-ts`: persistent cells, transpile, bounded output, host bridge (`lem.*` stubs from codecs), `lem.finish`; passes kernel conformance. |
| T118 | Canonical model | T101, T101b, T108 | §10.2–10.3 | done | Canonical chat model (typed parts, `ProviderState`), `ChatWire` contract, typed errors, wire-conformance harness over recorded streams. |
| T119 | anthropic.messages | T118 | §10.1 | done | Anthropic Messages adapter (streaming, thinking signatures, cache_control mapping); passes wire conformance. |
| T120 | openai.responses | T118 | §10.1 | done | OpenAI Responses adapter (streaming, encrypted reasoning replay, prompt_cache_key); passes wire conformance. |
| T121 | Auth + credential stores | T007, T108 | §11.3–11.4 | done | `AuthMethod` contract with `api_key`/`env`; `lem.store.keyring|file|ephemeral`; `secret:` references; credential-store conformance. |
| T122 | Identity + tokens | T108 | §11.2 | done | `IdentityProvider` contract, `lem.identity.local-os-user`, principals, host-issued session tokens. |
| T123 | Grants log | T104, T105, T108 | §13 | done | Grant machine, host-local `GrantStore`, effective-rules projection (deny wins, most specific, else ask), grant request/answer protocol. |
| T124 | Egress hooks | T108, T118 | §18 | done | Model-egress hook kind (transform + gate) on every model-bound payload; built-in `lem.egress.exclusions` (path/glob content exclusions). |
| T125 | Session machine | T101b, T104, T105, T107 | §5 | done | Session machine: commands with idempotency keys, steer/queue/interrupt, serialized attributed multi-client inputs, durable pending requests, subscribe(afterSeq). |
| T126 | Prompt render | T118, T125 | §5 | done | Pure render (prefix/history/suffix), stable receipts, cache-breakpoint mapping, `SeenRanges`, content-exclusion filtering; prefix-stability property tests. |
| T127 | CodeAct strategy | T106, T117, T119, T120, T123, T124, T126 | §4.5, §6.9 | done | CodeAct loop with both action surfaces (`cells-only`, `hybrid`) as variants; `TurnResult` + `Ensure` validation; loop guard; text-only/length/empty policies. |
| T127b | CodeAct grants | T127 | §6.9, §13, §18 | done | Sensitive host calls of cells and the hybrid tools ask `IGrants` through `Hands.Guard` with keys from the tool call (`shell.exec` with compound commands split for sh and PowerShell, `fs.write`/`fs.patch` outside the workspace, `net.connect`); a pending grant request is shown in the turn and withdrawn by an interrupt; denials come back as `denied` errors; tests for both surfaces. |
| T128 | Crash recovery | T125, T127 | §5 | done | Journaled steps; in-flight tool calls become `OutcomeUnknown`, run pauses and opens a session decision with evidence; `lem.recall`. |
| T129a | Host composition + headless run | T112, T121, T122, T125, T127, T128 | §3, §11.3–11.4, §16.1, §16.4–16.5, §18, §19.5 | done | The host's composition root (`src/Lem.Host`): data directory with a single-host lock, SQLite event and blob stores, host/project config and policy into variant layers, host-local project trust (`lem trust`), the static list of built-ins bootstrapped with the component installer (approvals via the grants log), grants, identity, environments, `ModelAccess` with egress exclusions, replay policies and credentials from T121's `AuthService` (`lem auth login\|list\|logout\|status`), the session host with the CodeAct runner and T128's step journal and recovery (sessions with work in flight started at boot); embedded mode; `lem run -p … [--json]` runs a turn headless in the current directory; `lem variants`; e2e tests with a scripted model and the bun-ts kernel, restart and resume. |
| T129b | Client protocol + `lem serve` | T129a | §3, §17, §18, §19.5 | done | `session/*` (create, list, get, prompt steer/queue, interrupt, answer with capability checks, subscribe(afterSeq) replay-then-live, fork, overrides, close), `grants/*`, `identity/*`, `env/*`, `ext/<id>/*` with least roles per group over Lem.Rpc on WebSocket (local listener: Unix socket/named pipe, loopback with the token file) and in process for embedded mode; connections end on token revocation; generated TypeScript declarations (golden); `lem serve`; e2e over the protocol (reconnect with afterSeq, a grant answered, host restart); JIT-vs-native scenarios. |
| T129c | Client protocol: session/context under load | T129b | §17 | done | Seen while verifying T304a: under a full `dotnet test --solution Lem.slnx` run, `Client protocol.session/context` sometimes fails with "never: the streamed text" after 60 s (it passes alone and in the host tests' own runs). Find what the streamed text waits on under load (a delta lost between the log replay and the live subscription, or the bound), fix it, and keep the test's wait bounded.  Done: the handler subscribed to the session's stream inside its race, after the log branch could already be live, so under load a piece published then was lost (streams are not durable); it now subscribes before the race. 24 of 24 parallel runs under a CPU hog pass. |
| T130 | Minimal TUI | T129b | §19.2 | done | Elm-style F# TUI: chat, streaming activity lines, result card, steer/queue/interrupt keys, grant prompts, Windows unsandboxed banner. |
| T131 | Record + replay | T105, T106, T127 | §15 | done | Journal by blob hash, `ReplayEnv`, exact replay of recorded sessions; replay test harness. |
| T132a | Headless approvals | T127b, T129b | §13, §19 | done | A grant request nobody could answer (no terminal) never becomes a final answer for a later run that asks again (installs and the CodeAct guard alike); `lem grants list\|allow\|revoke` lets the local OS user grant beforehand, and the headless message names the exact command; `lem run` checks the model's credentials before installing components; install prompts show human sizes; host.md documents running unattended. Host tests with a scripted model in both orders; e2e with the native binary. |
| T132 | Milestone: lem builds lem | T113, T121, T127b, T128, T130, T131, T132a | §21 | done | lem is used to develop lem (Anthropic + OpenAI APIs); dogfooding notes captured as follow-up tasks. |
| T133a | TUI: ask once | T130 | §19.2, §19.4 | done | A question shows once: the agent's own reply is not repeated by the request line, the result card and the question card; replies a text-only nudge superseded are hidden at normal detail (verbose shows them); the agent's questions show as their text, never the generic request title. Golden renders. |
| T133d | TUI: colours and themes | T130 | §19.6 | done | 256-colour and true-colour styles lowered to what the terminal supports (detected from the process's variables, `NO_COLOR` honoured); a pure `Theme` of colour roles; `tui.theme` (`auto`, `dark`, `light`, `ansi16`) read through `IVariants`; golden renders per depth. |
| T133c | TUI: Markdown | T133d | §19.2 | done | A pure Markdown renderer for the TUI (headings, emphasis, lists, quotes, inline code, fenced blocks with keyword highlighting for F#, TS/JS, JSON and shell, links, tables as text) over `Text` widths, themed; replies rendered with it; golden renders at narrow widths. |
| T133b | TUI: transcript layout | T133a, T133c | §19.2 | done | Prompts as panels with an accent bar, indented replies with a footer line (model · time), the transcript from the top, the prompt in a box with its info line (model · surface · variant), a footer (workspace, environment, sandbox, hints) instead of the header bar, restyled cards; the unsandboxed warning stays on every screen. |
| T133e | TUI: usage and sidebar | T133b | §5, §17, §19.2 | done | Replies record their usage and model (optional fields, old events still read); the host gives clients the model's context window and prices and the workspace's branch; session titles (`--title`, else the first prompt); a sidebar on wide terminals (title, context used, cost) and the same in the footer on narrow ones; tokens per second on each reply's footer. |
| T133f | TUI: commands | T133b | §19.5 | done | Commands as values (name, keys, `Cmd`); a Ctrl+P palette with fuzzy search; `/` commands in the prompt (`/new`, `/sessions`, `/model`, `/detail`, `/theme`, `/exit`). |
| T133g | TUI: start screen | T133b, T133e | §19.2 | done | A session with no turns shows the product's wordmark (drawn from the naming constant), a centred prompt box with its info line, the workspace and branch and the keys; the first prompt turns it into the transcript. |
| T133h | TUI: scrolling | T133b | §19.2 | done | Dogfooding (T132): the transcript cannot be scrolled. `PgUp`/`PgDn` (and the mouse wheel where the terminal reports it) scroll the transcript as tui.md documents; new output keeps the view pinned to the bottom only while it is at the bottom; an indicator shows when it is scrolled up. Golden renders and update tests. |
| T133i | TUI: full width | T133b | §19.2 | done | Dogfooding (T132): characters go missing at the right edge, which looks like an off-by-one in sizing. Lines, panels, boxes and the sidebar use exactly the terminal's columns (wide and combining characters counted by their display width, nothing clipped, nothing wrapped by the terminal); golden renders at several widths that assert every line's display width. |
| T133j | TUI: expand one item | T133b | §19.2 | done | Dogfooding (T132): `Ctrl+O` only cycles the detail for everything. Single items (a cell, an activity line, a result card) can be selected and expanded or collapsed on their own, with the keys in the footer and tui.md; the global detail stays. Update tests and golden renders. |
| T134 | Approval modes | T127b, T132a | §13, §19.4 | done | Dogfooding (T132): asking for every shell command is tiring. A mode (a variant slot, e.g. `grants.mode`: `ask`, `auto`) where commands that stay in the workspace run without asking, sandbox or not (T137 made the sandbox opt-in; one makes the mode stronger, clients say when it is off), closer to opencode; writes outside the workspace, network and installs still ask; policy can forbid the mode; the TUI shows the mode and can switch it. spec §13 updated; host tests with a scripted model. |
| T134b | Yolo approvals | T134 | §13.3 | done | Even more aggressive than auto: everything is approved without asking, sandbox or not (any command, downloads, installs, writes and reads outside the workspace, the network, first installs of components); deny grants and policy still refuse. The mode `off` (checked nothing, config only) becomes `yolo`; a person switches a session to it (`session/setApprovals` takes `ask \| auto \| yolo`; the TUI's `/yolo`, `/approvals yolo`; `Shift+Tab` never lands on it) with a session grant of `approvals.yolo`; policy forbids it. spec §13.3 updated; guard, protocol and TUI tests. |
| T135 | CodeAct: a kernel that stays | T127 | §6.9 | done | Dogfooding (T132): the kernel restarted between turns and between cells of one turn, so names from earlier cells were lost. Find the cause; a kernel lives for the session unless it is killed or the host restarts, and a restart is logged with its reason. Tests for a kernel kept across turns. |
| T137 | Sandbox opt-in | T113 | §9.1, §18 | done | Dogfooding (T132): the sandbox kept ordinary tools from working (NuGet could not read `~/.nuget/NuGet/NuGet.Config`, a credential location; Cargo, Yarn Berry and the MSBuild server write or read under `~`), and per-tool variables (T136, dropped) were a growing list of special cases; mainstream agents run without an OS sandbox, with permission prompts as the control. The sandbox becomes opt-in: `sandbox.driver` defaults to `none` (privileged: host config or the command line turn it on with `auto` or a driver; a project cannot); the default carries no warning (`sandbox: off` in the TUI and `lem run`), while a requested sandbox that cannot run still warns (`auto`) or fails the environment (a driver). Seatbelt lets the environment's own unix sockets through; the prompt describes the sandbox when one confines. spec §9.1, §18 and the docs say what each mode leaves open and what breaks. Host tests: the default, opting in, `auto`'s fallback, a project's config. Replaces T136. |
| T138 | Environments: chosen variables | T112, T121, T123, T131, T137 | §9.4, §11, §13, §18 | done | Dogfooding (T132): lem's agent cannot use `gh` or push, because the host scrubs credential-like variables (`GH_TOKEN`). A person chooses the variables an environment's commands get: the privileged slot `env.variables` (`host:<NAME>`, `secret:<name>` or a literal for plain names; `env.deny`), and an environment spec's `variables`, where a project's credentials need the person's consent (`env.credential`, `secret.read`, repo-scoped). Values are redacted from everything the model, logs and the journal see; names shown and recorded. Plan: [docs/plans/t138-env-variables.md](docs/plans/t138-env-variables.md). |
| T139 | Cells: large arguments | T127, T135 | §6.6 | done | Dogfooding (T132): a cell cannot pass more than 16 KiB to a host call (`fs.write` of a 43 KB file failed, while results have no cap), so sessions wrote files in chunks through `cat >>`. Host-call arguments travel inline up to `values.argumentMaxBytes` (a new core slot, 8 MiB; an optional kernel limit, so an older kernel keeps 16 KiB); `values.inlineMaxBytes` still bounds kept values and `finish`; journals keep only digests and previews of arguments. Kernel conformance on both kernels; a cell writes a 200 KB file with one `fs.write`. Blob arguments stay T201's. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T140 | Cells: text without escaping | T139 | §6.9, §6.10 | done | Dogfooding (T132): F# and Markdown backticks end TypeScript template literals, and the model's workaround corrupted a file. The `cell` tool takes optional `texts` (names to text), bound as constants before the code runs, for file bodies, commit messages and stdin; a new version of the tools section (conversations keep the one their frame recorded); the prompt pack teaches it. A 50 KB F# file with backticks is written byte for byte in one cell. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T141 | Cells: outcomes that say why | T127b, T135 | §6.4, §6.5, §13 | done | Dogfooding (T132): cells were stopped at the 600 s timeout while a host call waited for a person's approval, and the receipt said only "timed out"; a failed cell leaves names declared but unassigned. Kernels count only a cell's own time (the clock stops while its host calls are in flight), and the host gives a cell's `shell.run` calls at most the cell's timeout between them, timed after the grants guard, so a person's wait never counts (a planned `cell/hold` notification was dropped: replay answers the guard from one journal entry without running it, so the notification would be missing there); a timed-out or cancelled cell names the calls it stopped while they waited for approval, whose requests are withdrawn with that reason; receipts list the names a stopped cell never assigned (`unassigned`, optional in protocol 1). Kernel conformance on both kernels; CodeAct tests. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T142 | Shell results with structure | T204a | §6.5, §6.7 | done | A command that times out keeps the output it printed (today `shell.run` returns none) and is killed with its children; a plain search (`grep -n`, `rg -n` or `git grep -n`, one command, no pipes, nothing cut) also returns `matches`, ranges that `fs.editRange` takes, attached only when every line checks against its file; the receipt says how to edit one. Hybrid's `bash` gets the same. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T143 | Background jobs | T127b, T131, T203a | §5, §6.5 | done | Dogfooding (T132): sessions polled test runs and CI with `setsid nohup` and sleep loops. `lem.jobs` (`start`, `list`, `status`, `output`, `wait`, `kill`): commands in the environment's shell, sandboxed and granted as `shell.run` is, in a table per session on the host; a job's end reaches the session as `JobFinished` (a running turn sees it between steps, a turn that ended `waiting` on it resumes); `waiting` results name jobs that exist; jobs are journaled and replay; after a host restart, jobs that were running are reported lost. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T144 | Prompt cache across pauses | T119, T126 | §5, §10.3 | done | Dogfooding (the sessions of November 28, `scripts/cells.ts`): 34–46% of a session's cost was calls that rewrote the whole cached history (up to 500k tokens, about $2.40 each) after more than five minutes without a call: a person between turns, a build waited on in a cell. Every breakpoint had the 5-minute lifetime (only the prefix could be long, and `prompt.cache.prefixTtl` defaulted to `short`). The history's breakpoints get the 1-hour lifetime where the model offers it (`prompt.cache.historyTtl`, `long` by default; the prefix's default becomes `long` too): a 1-hour write costs more per token, but a step writes only what it added. Render and adapter tests; `scripts/cells.ts` reports cost and rewrites. |
| T145 | Jobs: notices for ends nobody saw | T143 | §5, §6.5 | done | Dogfooding: models start a build as a job and wait for it in the same cell (19 of 19 jobs in one session), and every job's end then also arrives as a notice between steps, repeating its last lines. A job's end a cell already saw (a `jobs.*` answer said it ended, recorded in the receipt's `jobsEnded`) is left out of the prompt between steps (the notice is still recorded and shown to people; at a turn's start it is cut to its first line), decided at delivery from the log so earlier prompts never change and replay agrees; the prompt says what jobs are for (work that runs while you do something else, or longer than a cell) and that a build you wait on now is a `shell.run`. CodeAct and replay tests. |
| T146a | Kernel-first prompting | T140, T141, T143, T202, T204b | §6.9, §6.10, §15 | done | [docs/research/kernel-first-prompting.md](docs/research/kernel-first-prompting.md) §4.1, §4.2, §4.4, sharpened by the sessions after T139–T143 (§2.4): a "working in the kernel" section in the instructions, with its reasons, behind `codeact.prompt.style` (`concise` or `kernel-first`): keep results in variables and pass them on by name, end a cell with what you need to decide, take known steps in one cell; read with `lem.fs.read(path, {lines})` (ranges that `editRange` takes, counted as seen by the edit guard) and search with `lem.repo.grep` (matches), not `sed`/`cat`/`grep` pipelines; edit lines you read with `editRange`. Prompt-pack examples that carry values across cells. Compared on dogfooding sessions with `scripts/cells.ts`. |
| T146b | Retyped-text hint | T140, T203a | §5, §6.6 | done | [docs/research/kernel-first-prompting.md](docs/research/kernel-first-prompting.md) §4.3: a cell whose code or `texts` retype at least `codeact.hints.retypedChars` (200) characters that an earlier receipt showed gets one line naming that receipt (`Out["…"]`) and asking to use the value by name instead; pure, recorded with the receipt, never quoting text, never blocking; 0 turns it off. Turn and replay tests. |
| T146c | Prompting: values by name | T146a, T201a, T201b | §6.6, §6.10 | done | The kernel-first prompt (T146a) said to keep results in variables and use them by name, but not how values move: a variable given straight to the next call (a file's text as a command's `stdin`, a search's matches to `lem.fs.editRange`, what cells hold to `lem.finish`) never goes through the model's context, while what the model is shown is cut at a limit (a file read stays whole in its variable; a command's output beyond its own limit is cut in its result too, and names where all of it is: T201a). Worded as NOOA's prompt does, as moves, never "by reference": the kernel and the host copy values (only handles and blob hashes are references), so `fs.write(path, run.stdout)` would write a cut file. Dogfooding: `blobs`, `history` and `context` were used 0–7 times a session. A bullet in the kernel-first instructions, the pack's line on cut text, and an example that passes a file's text to a command; `concise` unchanged. Compared on dogfooding sessions with `scripts/cells.ts`. |
| T148 | Command output whole in the kernel | T142, T201a, T146c | §6.5, §6.6 | done | `shell.run` cut each output stream to `codeact.output.maxChars` (16,000 characters, head and tail) in its result, the same bound as what the model is shown, so processing output in the kernel (T146a: "find the lines you need in TypeScript, not with pipes") silently saw only the head and tail of a long test log, and `lem.fs.write(path, run.stdout)` wrote a cut file. A command's result keeps each stream up to `codeact.output.keepChars` (1,000,000 characters by default; beyond, cut with its overflow as before); what the model is shown stays `codeact.output.maxChars`, a cell's and `bash`'s receipt naming where all of it is; `matches` only for output within the shown bound; `codeact.recall.maxBytes` 4 MiB, so a long result still shows as one. The kernel-first prompt says the variable keeps it. Bindings, receipts and replay tests. |
| T147 | A cell's working directory | T204b | §6.5, §13 | done | Dogfooding: work happens in lane worktrees under the workspace, so nearly every call carries a path prefix (`${W}/src/…`, `{ cwd: W }`; 100 and more cells per session). A directory that relative paths and commands resolve against, set from a cell and reset with a new kernel, rewritten into each call before the grants guard and the sandbox guard so both check the real path. Plan first: how ranges and shown paths relate to it. |
| T149 | Bindings: where the model points | T202, T148 | §6.5, §6.7 | done | Harbor runs (November 29: 526 sessions of SWE-bench Verified and Terminal-Bench 2.0): `lem.repo.grep` with `path` naming a file failed `notADirectory` in 360 cells of 280 sessions (9% of SWE-bench cells, each one a wasted model call); `options.context` above 20 was refused (asked 22–40, 16 cells); `lem.fs.read` refused a 1.6 MB data file the model meant to process in the kernel, as T148's prompt advises. `repo.grep` with a file's `path` searches that file (refused as `fs.read` would refuse it: outside the workspace, excluded); `context` up to 50; `fs.read`, and the files `repo.grep` searches, up to a larger bound that host calls and kernel values carry. Bindings tests; replay. |
| T150 | Refusals end the turn | T127 | §5, §10.3 | done | Harbor runs (November 29): 28 of 180 Terminal-Bench 2.0 trials (all attempts of six tasks on cryptanalysis, XSS filters and DNA) ended "the model gave 3 empty replies in a row": the reply was Anthropic's `stop: refusal` with no output, on the first call, and the same request was sent three times. A reply that stops with `refusal` or `contentFilter` is never retried as an empty reply: it is asked for again at most `codeact.policy.refusalRetries` times (2; of 65 repeats in the archive 3 were answered, and a repeat costs little), then the turn ends failed at once, its reason saying the model refused (with what it said, if anything), which `lem run --json` and clients show. CodeAct tests; replay. |
| T151 | File bindings without a sandbox | T127b, T137 | §7.1, §9.1, §13 | done | Harbor runs (November 29): with the sandbox off (the default), `lem.fs.write` to `/tmp` or `/etc` was refused as "the sandbox does not let this session change …", while a command wrote the same file freely; 56 of 526 sessions hit it and went around it through the shell, losing what the bindings give (edits, ranges, the edit guard). Where no driver confines, the bindings' writes outside the policy's writable roots are the grants guard's to decide, as a command's are (a person is asked; auto approvals still ask outside the workspace; yolo runs them); reads of the credential locations and the data directory, and writes to protected paths, stay refused; a refusal never names a sandbox that does not confine. Sandbox, CodeAct and replay tests. |
| T152 | Edit guard: text the model typed | T204b | §6.8 | done | Harbor runs (November 29): the edit guard (T204b) warned 485 times in 222 of 346 SWE-bench Verified sessions, mostly about lines the model had typed exactly as an `lem.fs.edit` change's `old` text (after seeing them as a string such as `t.text`, or in search results), so the warning said nothing new and taught the model to ignore it. The lines a change's `old` text covers whole count as seen when the change has no `all` (the exact match proves the model had them); lines it matches only in part, and `all` replacements, are checked as before. Guard tests; measured on the archive. |
| T153 | Cells: slips caught before they run | T117, T140 | §6.5, §6.9 | done | Harbor runs (November 29): a line starting with `[`, `(` or a template literal continues the line before it (JavaScript inserts no semicolon there), so `const r = await lem.shell.run(…)` followed by a line `[r.exitCode, …]` ran the command and then failed with `TypeError: undefined is not an object`, its result lost (27 SWE-bench Verified cells); the model sent the cell tool's `texts` as a JSON string holding the object, was refused, and sent the whole file again each time (5 Terminal-Bench cells, one a 30 KB program). The bun-ts kernel refuses such a cell before anything runs, naming the line and the `;` that ends the statement before it (never for text in strings, templates, comments or regular expressions); `texts` given as a string that holds a JSON object of strings is read as that object. Kernel and CodeAct tests. |
| T154 | Retyped-text hint: not for an edit's old text | T146b | §5, §6.6 | done | Harbor runs (November 29): 84 of the 125 retyped-text hints (T146b) were on the `old` texts of `lem.fs.edit` changes, which an edit by text must retype: "use that value by name" cannot be followed there, so the hint only cost tokens. The retyped measure leaves out the `old` texts of `lem.fs.edit` changes (in a cell's code and its `texts`); everything else is as T146b decided. Hint tests; replay. |
| T155 | A turn's time budget | T127, T141, T143 | §5, §6.5 | done | Harbor runs (November 29): 12 of 180 Terminal-Bench 2.0 trials ran out of the task's time: the model did not know the limit and let cells run up to the 600 s cell timeout (one killed a dataset download mid-way, all five attempts of two tasks timed out). A turn can have a time budget (a CodeAct slot read once per turn; `lem run --time-limit <duration>` sets it): the model is told it when the turn starts and how much is left as it runs out, a cell's timeout (and its commands') is capped at what is left, and a turn whose time is up ends saying so. All times from the turn's journaled clock, so replay agrees. The Harbor agent passes the task's agent timeout. Plan: [docs/plans/t155-time-budget.md](docs/plans/t155-time-budget.md). CodeAct, host and replay tests. |
| T156a | Flake: envd-in-Docker kill test | T216c | §9 | done | The ShellConformance 'killing a spawned process kills its children' test run against envd in Docker checks the child's PID on the test host, where an unrelated process can hold the same number: probe it in the container's PID namespace instead. Plan: docs/plans/t301-leftovers.md. |
| T156b | Flake: T304k wall-time test | T304k | §6.5 | done | The wall-time test tells 'never invoked' from 'not cancelled' (signals instead of counters, a wall time that starts counting once the call is in), and a real leak, if found, is fixed in `Kernels.Call`. |
| T156c | Flake: RPC crashed-peer conformance | T107 | §17 | done | 'a crashed peer fails pending calls and channels' (in-process, on CI) got the cancelled handler's reply (`request cancelled`, -32001) instead of `Disconnected`: a connection that failed sends no more answers, and the in-process Abort stops sending before reads fail; the loop passes 200 times. |
| T156d | Flake: ledger export temp files vs `git add` | T302h | §12.5 | done | On Windows CI, 'the workspace's first anchored decision is followed over the next commit made outside lem' (LedgerGitTests) failed: `git add -A` listed the exporter's `.lem/ledger/<d>/.<name>.tmp` and it was renamed away before git read it (`unable to index file`). A person's `git add -A` while lem exports hits the same: the store's temporary files must be invisible to git. |
| T156e | Flake: run/relaunch and run/fork protocol test | T215b | §19.3 | in-progress | On Windows CI (#209), 'run/relaunch and run/fork: a new root run from a finished workflow; a fork replays the steps before its step' (tests/Lem.Host.Tests/ProtocolTests.fs:3004) failed at 'a child run' (a `Result` that was an error, or not yet there). Find the timing assumption and make the test (or the host, if it is a real race) deterministic. |
| T156f | Flake: replay guard-wait wall-time test | T304k, T156b | §6.5, §15 | in-progress | On Linux CI (main, 'tasks: T302h done'), Lem.Replay.Tests 'a cell's wall time on a fake clock: a wait in the guard shorter than a slice counts, and the cell is stopped (T304k)' failed with 'the call did not end' (SessionTests.fs:518, after 30 s). Find why the call can fail to end (fake clock advanced before the wait was registered, or a real leak) and fix it. |

### Phase 2 — Agent quality, UX, models, agents, goals, evals

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T201a | Values: blobs and output overflow | T117, T126 | §6.6 | done | `Value.Blob` in practice for output: a command's stream beyond `OutputChars`, a cell's printed output beyond `outputChars` (the kernel protocol's optional `overflowChars` and `output.whole`) and a string or command result its receipt cuts are stored whole in the environment's blob store, and the marker names where (a grep-able file under envd's store, `Overflow {hash, bytes, path?}`); reads there need no grant; `lem.blobs.read(hash, {from, maxChars})`; kernel conformance covers `whole`. Values as blobs in kernels and host-call arguments as blobs moved to T501. |
| T201b | Values: handles and history | T201a | §6.6, §5 | done | `Value.Handle` in practice: bindings hand out and take back handles (`HandleKind`, `Arg.valueOrHandle`, `HostBinding.createHandle1`; ids from the hands' journaled `IIds`), kept handles journaled by reference and back in a new kernel while the host's table has them, `Piece.Ref` in receipts; `lem.history.list`, `lem.history.read` (an id or a `HistoryRange`) and `lem.history.open` read collapsed originals back (`Originals`). Handles inside data moved to T213. |
| T201c | Values: context pins | T201b | §6.6, §5 | done | `lem.context.pin(name, value)`, `lem.context.pinFile(name, path, {lines})` (a live view: read through the hands before each call), `lem.context.unpin(name)` and `lem.context.pins()` (each pin's cost); the strategy records the asks as `Pinned`/`Unpinned` context events after the cell's receipt, the `pins` view shows them; the TUI shows pins as activity lines and `/context` lists them with their cost. Pins needed no `IContext` capability. |
| T202 | Repo search | T111, T204a | §6.7 | done | `lem.repo.grep(pattern, {path, glob, ignoreCase, context, max})`: search by lem itself (ripgrep semantics, `.gitignore` respected), results always as `FileRange` matches `lem.fs.editRange` takes, bounded (a cap with counts per file), content exclusions and the sandbox applied by construction; works where the shell has no `rg` or `grep` (PowerShell). `lem.repo.files({glob, path})`: the repository's files, recursive, `.gitignore` respected. Outlines and symbols are out (T008: tree-sitter deferred); language-server navigation is T607's. |
| T203a | Readable results | T126, T127 | §6.6, §6.7 | done | Dogfooding (T132): a cell's string value was cut at 120 characters, so cells printed it again. A string a cell ends with is shown as text (cut in the middle at `codeact.output.maxChars`); values a binding returned are shown as hybrid's tools show them (`RunResult` as command, output and exit code; `FileText` as numbered lines that count as seen), through an optional `from` on completion values; larger default previews; the prompt pack updated. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T203b | Smart previews | T201a, T203a | §6.7 | done | Files as previews (narrowed from type-aware previews after looking at the latest sessions: cuts came from large files shown whole; no log or data preview was a problem): small files in full; larger ones as head and tail within `codeact.read.maxLines` and the new `codeact.read.maxChars`, the lines left out and the ranged read that gets them; long lines cut; Markdown files add their headings with line numbers. Logs and data wait for evidence. |
| T204a | Anchored edits | T203a | §6.8 | done | `lem.fs.read(path, {lines})` returns a range; `lem.fs.edit(path, {old, new, all?} or a list)`, checked against the digest read, and `lem.fs.editRange(range, text)`, stale if the lines changed; both return fresh ranges. Hybrid's `edit` becomes a host call of it; grants, the sandbox guard, content exclusions and replay cover it. Dogfooding sessions stop defining their own replace helpers. Plan: [docs/plans/t139-cells-and-bridge.md](docs/plans/t139-cells-and-bridge.md). |
| T204b | Edit guard | T201b, T202, T126, T204a | §6.8 | done | Edit guard over `SeenRanges` with off/warn/require modes; `lem.repo` matches as anchors. |
| T205a | Step snapshots and per-cell diffs | T111, T127 | §5, §6.5 | done | A snapshot before each step and after each action but `read` (`codeact.journal.snapshots`); each receipt keeps the files its action changed (`Receipt.Changed`, excluded files neither named nor counted) and ends with a line the model reads; replayed; codeact.md "Changed files". Plan: [docs/plans/workflows-and-goals.md](docs/plans/workflows-and-goals.md). |
| T205b | Diffs and two-phase undo | T205a | §5, §19.2 | done | `lem.diff` for the model (a step's, an action's or the turn's changes, from the snapshots); two-phase undo of agent-attributed changes (preview, then `Restore` with paths, only files the agent changed and nobody changed since); snapshot retention (the shadow repository pruned past what undo can reach); `[d]iff [u]ndo [r]eview` on the TUI's result card. |
| T205c | Activity events | T205a | §6.5, §19.2 | done | Semantic activity events (kernel-side wrappers around bindings: Read, Refs, Edit, Run, Test, Agent); `Read` activity as provenance for content exclusions; activity lines in the TUI's turn view. |
| T205d | Partial output of commands in doubt | T205a, T142 | §5, §6.5 | done | Commands in doubt after a restart (`shell.run`, `bash` as envd processes): journal the process and its output as it runs (throttled, the latest kept), and give the decision about the call in doubt the process and its partial output (TUI, `lem run`). Re-attaching after a restart waits for an envd that outlives hosts (T501, T504). |
| T206 | Steering + compaction | T126, T127 | §5 | done | Steer vs queue at step boundaries; `Collapsed` compaction with cache-sharing summaries, background preparation, model-callable APIs. |
| T207 | openai.chat | T118 | §10.1 | todo | Chat Completions adapter for local models and gateways; passes wire conformance. |
| T208 | Catalog + probes + roles | T106, T118, T123 | §10.4 | todo | Bundled catalog + live discovery, `lem connect` probes, model roles as variant slots, fallback chains (paid fallback = grant); agents' `model: { role }` resolves through the roles (from T213: until then an agent's role keeps the session's model). |
| T209 | Sign in with ChatGPT | T120, T121 | §10.5 | todo | `oauth_pkce` method + SIWC provider with enforced request constraints and per-host ID. |
| T210 | Copilot provider | T119, T120, T121, T124, T207 | §10.6 | todo | `lem.model.copilot`: identity profiles (`vscode-chat`, `copilot-cli`), switching, device flow, endpoint discovery, routing, content-exclusion fetch, premium-request usage. On by default. |
| T211a | Install methods: release index and system | T110, T113 | §6.1 | done | `ReleaseIndex` (a vendor's release index: fetched, an asset selected for the target and version, its digest taken from the index by default (vendor-index trust) or required pinned in the lockfile (`pinned`), then installed as an archive) and read-only `System` (a probe run, its version parsed and checked against the constraint; the component points at the system's files and nothing is installed), in the planner, the lockfile and the installer, with conformance cases. Split from T211.  Done: `ReleaseIndex` (JSON indexes, a selector that picks one entry, `sha256`/`sha512` digests, `vendor-index` and `pinned` trust) and `System` (the host's `PATH`, the version printed in range, a fallback locked from the definition's next method), with conformance cases on fakes and on disk and an AOT scenario. Indexes are read at install time: the lockfile records the index and the selector, not the vendor's digest. |
| T211b | Install methods: script and package | T211a | §6.1 | done | Sandboxed `Script` (fetched, digest checked, run by its runner in the sandbox into the staging directory; can be turned off by policy) and `Package` (a package manager that is itself a component installs a spec into the staging directory).  Done: `Script` (fetched and digest-checked, run by its runner from the system into staging, only confined: in the sandbox of the environment whose components need it, staging its only writable path; refused where nothing confines, saying how to allow it) and `Package` (its manager a dependency installed first, its exported program run into staging, confined where the environment's sandbox confines); what either leaves is checked, probed and activated as an archive is; conformance cases on fakes and on disk, and the environment's confinement tested with bubblewrap. `Custom` stays refused until an extension needs it. |
| T211c | Mirrors and offline bundles | T211a | §6.1 | todo | Mirrors for component downloads (URL rewrites from config), `lem runtime bundle\|import` for offline machines. |
| T212a | Run machine | T104, T131 | §8.1, §19.3 | done | Pure `Lem.Runs` (Fable): a run's steps as a tree with recorded outputs (a done step never runs again), statuses of §19.3, atomic budgets (USD, tokens, steps, wall clock: reserve before spending, checked with the append), carved child budgets with depth limits, raises recorded with their grant; the codecs, version 1 of the event schema. Plan: `docs/plans/t212-run-kernel.md`. |
| T212b | Run host | T212a | §8.1, §5, §15 | done | `Lem.Runs.Host`: run actors on the event store with snapshots, durable steps that resume by replay (`IRuns`: a step's recorded output answers a program run again; in-doubt steps after a crash), child runs created and reported to their parent, the wall-clock timer, cancellation, recovery; replaying a run from its journal. |
| T212c | `run/*` protocol | T212b, T123, T129b | §17, §19.3 | done | `run/get`, `run/list`, `run/subscribe` (replay then live), `run/pause`, `run/resume`, `run/cancel`, `run/extendBudget` (a `budget.raise` grant); generated TypeScript; `answer`, `attach`, `fork`, `relaunch` with their owners (T306, T213, later). |
| T213 | Agents | T109, T113, T115, T127, T201b | §7 | done | `Agent` values; Markdown + TS authoring; typed handoffs; capability attenuation (types + sandbox); child sessions; built-ins (implementer, reviewer, qa, planner, explorer); Claude Code/OpenCode import; handles inside data (from T201b: an inline value with the paths of the references it holds, so look-alike data never becomes one). |
| T213b | Agent runs after a host restart | T213 | §7.4, §8.1 | done | Found by T304a's tests: an agent run whose child session's turn was cut short by a host restart is driven again (its `session` step in doubt, a new attempt prompts the session), but under load the new turn's end is sometimes never seen and the run stays active (the host tests' agent-restart scenario: `agent-…` run `[session #2 running]` for 5 minutes). Find the race (the turn counted before the session recovered its cut turn, or the subscription start), fix it, and add the scenario back to the workflow tests with an agent node.  Found: after a restart the run's step prompted the child session while it was still recovering the cut turn; the prompt waited in the queue and the session, held after the abandoned turn (nothing auto-resumes), never started it. The harness now waits for the recovered turn to end (`idleTurn`); the scenario is back in the workflow tests. |
| T213c | Agents: child sessions ask for their caller | T213b, T134b | §7, §13 | done | An agent's child session asks and is checked as the session it acts for (the first caller up its chain that is no agent's): its grant requests reach the person attached to that session (TUI, headless runs) and that session's approvals (auto, yolo) and session grants apply to it; the requests still name the agent and its own session. Kernels of an agent's session stop when its run ends. Found when two implementer runs waited for hours on requests nobody was shown. |
| T214 | Goals | T205a, T212b, T213 | §8.2 | done | Goal runs (kind `goal`): verify checks (command, hidden, evaluator, extension `goal-check`), protected paths put back after each iteration, stop rules, FreshHandoff default, a progress log in each handoff and a snapshot checkpoint per iteration; `goal/start`, `lem goal`, `/goal`; docs/modules/goals.md. Left: T214b, T214c, T306b (blocked goals as decisions). |
| T214b | Goals: progress plan and commits | T214 | §8.2 | done | `lem.goal.mark`: a structured plan whose items stick only when the goal's checks pass, shown in each handoff; an optional checkpoint commit per iteration in the user's repository (a branch the goal owns, never the user's current one). |
| T214c | Goals: protected paths in the sandbox | T214, T113 | §8.2, §9.1 | done | Where a sandbox confines the workers, protected paths are mounted read-only for them (bubblewrap, Seatbelt), not only put back after each iteration; tamper metrics (attempts recorded per goal). |
| T215 | Runs panel (timeline) | T130, T212c | §19.3 | done | `RunView` projection shared via Fable; TUI timeline layout with run/step controls.  Done: `RunTimeline` in `Lem.Runs` (pure, Fable-compatible); `/runs` in the TUI: the host's runs, a run's timeline with child runs expandable, pause/resume/cancel, `y`/`n` on approval gates. Left: T215b, T307. |
| T215b | Runs panel: more controls | T215 | §19.3 | done | From the runs panel: attach to a step's session, fork and relaunch a run, raise its budget (a `budget.raise` grant, as `run/extendBudget`); the timeline projection (`RunTimeline`) shared with other clients (Fable, the web UI). |
| T215c | Runs in the sidebar | T215 | §19.3 | done | The TUI's sidebar shows the workspace's workflows and goals (active ones live, this session's first, what one waits on; the last three that ended), the footer a summary without it; `run/list` gives each run's status, spend and what it waits on, and runs record their workspace and starting session. |
| T216a | Harbor baseline | T129a | §15 | done | Closed without the full baseline: SWE-bench Verified and Terminal-Bench 2.0 no longer give the model comparisons we need; later evals run newer suites (Terminal-Bench 4, 4.1). lem as a Harbor agent (`evals/harbor`: the published binary uploaded into each task's container, `lem run -p` headless with yolo approvals, the data directory kept with the trial, tokens and cost from the event store); fixed stratified subsets; a 20-task pilot with measured cost per task, then a first baseline of the current defaults on Claude Opus 5.5 (TB2 in full, SWE-bench Verified on the 50-task dev subset or in full), next to other harnesses' published numbers for the same model. Plan: `docs/plans/t216a-harbor-baseline.md`. |
| T216b | envd on other machines | T010b, T112 | §9.2 | done | The host finds an envd for a machine's target (for Linux the static build: the host's own when it is one, else next to the binary, in the data directory, or where config says) and the bootstrap uploads it with the provider's `Upload` (a versioned path in the machine's data directory) and starts it with `Exec`, so an environment on a machine that is not the host's reaches Ready over the piped transport; checked with a provider whose machine is not the host's. |
| T216c | Docker provider core | T216b | §9 | done | `lem.env.docker` (`extensions/Lem.Ext.EnvDocker`, a built-in): a container per environment from the spec's image, idling (`sleep infinity`, configurable) with the workspace the image's (`existing`) or a host directory mounted at its path (`mount`); `Platform` from the image (architecture, C library), `Upload` with `docker cp` and a rename, `Exec` with `docker exec -i`, `Destroy`, `List` by label; the provider conformance suite against real containers with `DOCKER_TESTS=1` (CI's `static` job). Images without a shell moved to T502. |
| T216d | Components on other machines | T216b, T110 | §6.1, §9.2 | done | Environments on machines that are not the host's get their lockfile's components (the bun-ts kernel's Bun): envd's own installer on that machine, served over the environment protocol (`components/ensure`, `RemoteComponents.over`), planned for its target by the host, first installs approved by the host's grants (envd answers `NeedsApproval`, the host asks and calls again); an agent's turn runs its kernel in a Docker container (CI's `static` job). Install scripts there are refused (no sandbox driver in envd's installer yet). |
| T217 | Evals on Harbor | T216a, T106, T131 | §15 | todo | Evals run on Harbor (`evals/harbor`); lem has no task runner of its own (the benchmark-task environment provider, T216, was dropped: Harbor runs the tasks, their containers and their verifiers). Profile matrices: one Harbor job per combination of variant selections (`--ak variants=…`), API-key routes only, every trial's profile id in the archive's `trials` table and results keyed by it; metrics as folds over the archived sessions' logs (spec §15) next to Harbor's reward; a difference counts only beyond the spread of repeats. |
| T218 | Terminal-Bench 4 + 4.1 | T217 | §15 | todo | Terminal-Bench 4 and 4.1 on Harbor (`terminal-bench/terminal-bench@4.1.0`, and the CPU-only `terminal-bench/terminal-bench-cpu@4.1.0` where tasks need GPUs we lack): fixed subsets, baseline runs for both action surfaces, next to other harnesses' published numbers for the same model. (Was SWE-bench Verified and Terminal-Bench 2.0: they no longer give the model comparisons we need, see T216a.) |
| T219 | Capability tests | T217 | §15 | todo | NOOA-style capability/stress tests for harness features (pass-by-reference, finish validation, previews, …), written as Harbor-format tasks and run like the suites. |
| T220 | Public dashboard | T217 | §15 | todo | Continuous publishing of scores, profiles and cost for every eval run, from the eval archive. |
| T221 | Replay: partial, forks, full-host | T131 | §15 | todo | Partial replay (replay up to a turn or step, then go live), counterfactual forks (replay up to a point, then change a variant or an input) and full-host replay (the session machine re-run with its inputs re-delivered), over recorded sessions, eval trials included; `lem replay`. Split from T217 when the eval harness was dropped for Harbor. |

### Phase 3 — Decision ledger & workflows

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T301a | Ledger model | T105, T125 | §12.2, §12.4 | done | Pure `Lem.Ledger` (Fable-safe): decisions, scopes, anchors, every §12.4 event in the v1 codec, role rules (only people settle/reopen/discard/supersede/promote), stored events with canonical hashes and parents, ids from scope + key; golden v1 events. Plan: docs/plans/t301-ledger-core.md. |
| T301b | Ledger working store + service | T301a | §12.5, §12.6 | done | `Lem.Ledger.Host`: decision machine, host-local working store (per-decision streams, index, scope/path/anchor/topic/word projections), `LedgerStore` SDK contribution type and conformance, service (idempotent open, await, watch). |
| T301c | Ledger RPC + CLI | T301b | §12.2, §12.6 | done | Host wiring; `ledger/*` client methods (owner-only settle, reopen, discard, supersede, promote; subscribe); `lem ledger` CLI. |
| T301d | Ledger delivery | T301c | §12.2 | done | Exactly-once delivery of a settlement: a `ledger.decision` session request answered as the next turn's input; run steps await the service (wired by T306b); redelivery at startup. |
| T301e | `lem.ledger` kernel API | T301d | §12.6 | done | `lem.ledger.relevant/open/ask/suggest/addFinding/check` bindings (no settle), `ledger.read`/`ledger.write` capabilities, docs/modules/ledger.md and spec §12 updated. |
| T301g | Agent questions as decisions | T301e | §12.1, §12.2 | done | `agent.question` requests (CodeAct's text-only question) opened as ledger decisions with `Origin.Session`, answered through `ledger/settle` and delivered as T301d does; clients show them in the decisions view. |
| T301h | Drafted why | T301e | §12.2, §12.4 | done | `WhyDrafted` decided: agents draft a settled decision's why (generations, `draftRevision` checked at settle); a person's `WhySet` wins. |
| T301i | Anchors and staleness | T301e | §12.4, §12.6 | done | `Reanchored`/`AnchorLost` decided: code-span anchors followed across edits (digests), lost anchors flagged, stale decisions surfaced by `relevant`/`check`. |
| T301j | Questions never asked twice | T301g | §12.2 | done | When a reply question's decision opens but its session request does not, the turn ends on `decision/<id>` (`LedgerError.AskPending`) instead of falling back to `agent.question`; recovery opens the request once. |
| T301k | Host why-drafter | T301h, T404 | §12.2 | todo | Deferred (D5 b): a ledger trigger on Settled runs a small agent that drafts the why, its run budgeted and charged; off by default, privileged. |
| T302a | Portable repository id | T301i | §12.3, §12.5 | done | Repo-scope decisions carry a portable id from a committed `.lem/repo.json` (created on first promotion or `lem ledger init`, derived from the root commit) instead of the absolute workspace path; old path scopes match through an alias and are never exported; grants keep `HostRepo.id`. |
| T302b | Ledger git layout + export selection | T302a | §12.5 | done | Pure `Lem.Ledger`: `.lem/ledger/<decision-id>/<event-hash>.json` layout (indented JSON, hash over the canonical form), what is exported (the working chain prefix up to each settle/reopen/supersede/discard/resolution, byte for byte; never open decisions; path-shaped repo ids refused), reading with hash verification and upcasters. Plan: docs/plans/t302-ledger-git.md. |
| T302c | Ledger causal DAG + Conflicted | T302b | §12.4, §12.5 | done | Decisions as a DAG (local parents = all heads; forks imported when their parents are known); Conflicted = concurrent Settled with different answers (same answer merges); `ConflictResolved` decided (people only, names every candidate); `ledger/resolveConflict`; no delivery while Conflicted. |
| T302d | `lem.ledger.git` extension | T302c | §12.5, §16 | done | SDK `LedgerStoreProvider` (IFs + IShell, minor SDK bump) and the `lem.ledger.git` built-in extension on Lem.Sdk only: opt-in on `.lem/ledger/`, temp file + move, never overwrite, read with verification, watch by own appends + listing changes; passes LedgerStoreConformance. |
| T302e | Ledger export to git | T302d | §12.5 | done | The host exports exportable prefixes of Repo-scope decisions into an opted-in workspace as working-tree files (never staged or committed), keyed `InGit` index entries, idempotent restarts; `lem ledger init` writes `.lem/ledger/README.md`. |
| T302f | Ledger import from git + conflict resolution | T302e | §12.5 | done | Import at host start, turn start and client reads (HEAD + listing fingerprint), forks become Conflicted, `lem ledger resolve`, agents not bound by Conflicted decisions; two-clone merge tests. |
| T302g | Ledger history rewrites | T302f | §12.5, §19.4 | done | Settled events missing from git after a rebase/squash/force-pull are flagged (present/elsewhere/missing), never restored; another branch's settlements do not bind; `git` fields and `ledger/gitStatus` for T303; docs and spec. |
| T302h | Anchors over git diffs | T302g, T301i | §12.4, §12.6 | done | `Anchors.follow` over git diffs (pulls, merges, commits) for decisions that travel through git. |
| T303a | Decisions panel | T130, T302g | §19.4 | done | `/decisions`: open, settled, Conflicted and history-lost decisions; status, scope and branch (git status) filters; detail with history, why, findings, criteria, anchors; settle, why, reopen, discard, promote, resolve conflicts (owner); a `ledger/workspace` method (branch, uncommitted decisions) for the uncommitted indicator. Plan: docs/plans/t303-decisions-panel.md. |
| T303b | Grants view | T303a | §19.4 | done | `/grants`: active grants (`grants/list`, all toggle) with revoke (owner); pending requests listed together, the request's broader suggestions offered as answers. |
| T304a | Workflow IR + executor | T212b, T213, T214 | §8.3 | done | The workflow IR as JSON (inputs, budget, instructions, nodes, outputs), `${{ }}` expressions and `when` predicates, load-time validation (unknown nodes, cycles, references only to upstream nodes, typed edges against inputs' types and nodes' output schemas), the executor (runs of kind `workflow`: ready nodes in waves, each a durable step or child run; `run`, `agent` and `goal` nodes; `needs`, `when`, `retry`, `continueOnError`, per-node budgets; outputs), resume by replay; `workflow/start`, `lem workflow run|validate`; kinds of later tasks rejected at load naming them. `workflow/validate`; docs/modules/workflows.md. Plan: [docs/plans/t304-workflows.md](docs/plans/t304-workflows.md). Left: T304b-e, T213b (agent runs after a restart). |
| T304b | Workflow control flow | T304a | §8.3 | done | `fanOut` with a number of items decided at run time (`items: ${{ plan.steps }}`, checked at load against the list's type): a body (a node, or nodes) run per item with `item` and `index` in scope, `concurrency`, `join` (`all`, `any`, or `{ atLeast }`), a list value; each item its own steps and child runs, so a restart resumes only unfinished items. `loop` (a body run until `until` holds, at most `max` times, with `iteration` and `previous` in scope) and `sub` (a workflow as a child run with a carved budget). Plan: [docs/plans/t304b-control-flow.md](docs/plans/t304b-control-flow.md). |
| T304c | Workflow extension points | T304a, T115b | §8.3, §8.4, §16 | done | `workflow-node` (extension node kinds: settings, input and output schemas, run as a step) and `workflow-format` (a file format compiled to the IR, chosen by file extension in `lem workflow`) contribution types in F# and TypeScript, tested with a TypeScript extension. Done: kinds' settings and outputs in JSON Schema (`JsonSchemaLite`: settings checked at load, typed edges into outputs), steps of kind `node`; formats read into the catalog and by `lem workflow run|validate <file>`; a TypeScript extension on the `bun` runtime called through the F# contribution types. Third-party packages need T115c. |
| T304d | Workflow isolation: worktrees and merge | T304b | §8.3, §9 | done | `isolation` on a node, and per item on a fan-out: its work happens in a copy of the workspace from a `workspace-copy` provider (an extension point in F# and TypeScript: prepare, collect, merge, discard; the built-in `worktree` with `sandbox` and `network` settings), with an environment on the copy; the host fixes the merge order (node order after a wave, item order before a join), calls a resolver agent on a conflict, and records each call as a step; `merge: none` keeps the copy. Plan: [docs/plans/t304d-isolation.md](docs/plans/t304d-isolation.md). |
| T304g | Workspace-copy providers: lane | T304d | §8.3 | done | `lem.copy.lane`, a bundled extension contributing the `lane` provider (bundled because the CLI loads no third-party extension packages yet: T115c; `worktree` moved to `lem.copy.worktree` too, providers running with the workspace's shell through `ICopyEnv`): each copy is a lane (`lane new`) branched from a commit of the workspace's current state (uncommitted and untracked work included, also from inside a lane), its work committed on the lane's branch; changes come back as a patch (default: works into a dirty workspace, main checkout or lane), or with `lane merge` (`land: "lane"`, into a clean branch, the worktree brought up to date); `merge: none` keeps the lane and its branch for review; conflicts keep the lane. Tested end to end with the real `lane` where it is installed. |
| T304h | Workflow host tests on Windows | T304a | §8.3, §19 | done | The workflow host tests run their `run` commands in `sh`; on Windows `run` commands go to PowerShell 7, so 14 of them skip there (`posixOnly`). Give them commands per shell (or a POSIX shell choice on Windows, e.g. `shell.windows: bash`), so the engine's Windows behaviour (paths, line endings in copies, restarts) is covered.  Done: the 14 tests run everywhere again: multi-word `echo`s quoted, POSIX-only commands given per shell (`command`, `portable`: `Test-Path`, `$env:`, `Add-Content`, `Start-Sleep`), files read with `\n` line ends. |
| T304f | Workflow nodes' environments | T304d | §8.3, §9 | done | Per-node environments (`env: "<name>"`, a spec from host or project config): a node's commands, agents and goals run in that environment (a container, a remote machine), its changes brought back like an isolated node's.  Done: `env` on any node (bodies inherit it), an environment made or found again from the named spec by a recorded `<node>/env` step (the workspace's directory unless the spec names one), isolation laid over the named spec; F# `inEnvironment`. Left: copies on another machine (T501, T509). |
| T304e | Workflow types | T304a | §8.3, §7.3 | done | Custom output types for agent nodes (`output:` a named type the workflow declares, or a schema), so branches test typed fields (`classify.kind == 'flaky'`); declared types checked at load.  Done: `types` (JSON Schemas by name) and `output` (a name or an inline schema) on agent nodes; the invocation carries the type, the agent is told it and its output checked (asked again when it does not fit); F# `agent<'Out>` derives the schema from your record; Markdown frontmatter `types`. |
| T304i | Workflow agents survive an interrupt | T304a, T215b | §7, §8.3, §19.3 | done | Dogfooding: attaching to a workflow's agent step (runs panel `a`) and interrupting its session failed the agent run, then its node, then the whole workflow, because `HostAgents.work` took every turn end but `Completed` as an error. A person's interrupt is not a failure: when an agent's turn ends `Interrupted`, the invocation waits for the session's next turn, which the person starts by prompting the session, and that turn's result is the step's. Cancelling the step or the run still ends it.  Done: `HostAgents.work` waits on the next turn after `Interrupted` without prompting. The step stays `running`, because a waiting step without a child is not recovered after a restart. Documented in docs/modules/agents.md. Test: `agents: a person who interrupts an agent's turn pauses it…` (ProtocolTests). |
| T304j | Workflow progress to the session | T304a, T143, T212c | §6.5, §8.4, §19.3 | done | Dogfooding: a workflow started from a cell showed nothing until it ended. Fix: runs that a session's cell starts are linked to that session, and the TUI follows them right away instead of after the `run/list` poll. `lem.notify(text)` in workflow code and in an agent's kernel records a progress note on its run (a run event, shown live in the runs panel). Notes reach the starting session's inbox as passive notices: they never start a turn, and are delivered at the turn's next step or with the next turn's inputs. The run's end as a notice, and turns waiting on runs, are T304k. Done: runs record the session that started them (cells' `lem.workflow.run`, agents a session invokes, the TUI's `/workflow` and `/goal`); `Note`/`Noted` on runs (the latest per run and step in `RunState`, the timeline and `run/list`); `lem.notify` in TS workflows (a durable `notify` step, recorded once) and in agents' kernels (`notify`, journaled `Runs.Notify`); the host sends the session the run acts for a passive `RunNoted` input (keyed by run and event, never starting a turn), shown in the prompt, activity, headless output and the TUI; the TUI polls `run/list` every 2 s during a turn and follows its session's runs. Not included: notices of a run's end and `waiting` on runs (a `waiting` result still names jobs only); left to T304k. |
| T304k | Cells: a wall time over host calls | T141, T155, T304j | §6.4, §6.5 | done | Dogfooding: a cell blocked in `lem.workflow.run` or `lem.agents.*` waited forever, because the cell's own clock stops during host calls and nothing bounds those. Fix: a cell's wall time is bounded, host calls included but not waits for a person, by a new slot with a default. The cell tool takes an optional `timeoutMs` to override it, capped by a maximum slot. When the time runs out, the cell is cancelled and the runs it started go on. The receipt names them. When such a run ends, that reaches the session's inbox as a notice that wakes it, as a job's end does, and a turn can end `waiting` on those runs. So the agent notices and keeps going. Done: a cell's wall time, host calls included (`codeact.cell.wallMs`, 30 min; one journaled delay to the deadline, cancelled while a call of the cell is in its grants guard and armed again with what is left afterwards; a stretch in the guard counts only if shorter than 5 s, so a person's wait does not); the cell tool's optional `timeoutMs` (tools version 3) overrides it and raises the own time, capped by `codeact.cell.maxTimeoutMs` (2 h) and the turn's budget; a cell stopped at it ends `timedOut`, its receipt naming the runs that go on (`Agents.Abandon`, journaled); `workflow.run` and `agents.*` wait with their call's cancellation, so a stopped cell leaves its runs going, its session watches them (`WatchRun`/`RunWatched`) and is told once when each ends (`NotifyRunEnded`/`RunEndNotified`, `InputContent.RunEnded`, keyed `runs/<run>/ended`, followed again after a restart), which wakes it like a job's end; `finish({ kind: "waiting", runs })` waits on watched runs (`jobs` and `runs` optional, old results unchanged). Not included: requests the awaited runs open (a workflow's gate, an agent's grant) do not pause the wall clock. |
| T305a | Workflow catalog and runs from the TUI | T304a | §8.4, §19 | done | Workflows by name: a catalog of the host's (`<data>/workflows`) and, in a trusted project, the project's (`.lem/workflows`) workflow files, each read by the format its file extension names (JSON now; Markdown T305b, extensions' T304c), with a name, a description, typed inputs, and problems; `workflow/list`, `workflow/start` by name, `lem workflow run <name>`, `sub` by name (inlined when a run starts); in the TUI `/workflow` (a picker; `/workflow <name> key=value…`, the missing inputs named with their types), `/<name>` for workflows with `command: true`, the run's steps and end as notices until the runs panel (T215). Left: T305c. |
| T305c | Workflow inputs in the TUI | T305a, T215 | §8.4, §19 | done | A form for a workflow's inputs when it is picked (one field per input, typed: text, numbers, booleans, JSON), defaults filled in, validated as typed; and runs started from the TUI shown in the runs panel instead of notices. |
| T305b | Markdown workflows | T304c, T305a | §8.4 | done | `.lem/workflows/*.md`: a frontmatter (the IR's members) and a body (the instructions, or nodes written as sections) compiled to the IR, registered as a `workflow-format`; in the catalog like any workflow. Done as the bundled `lem.workflow.markdown` (`extensions/Lem.Ext.WorkflowMarkdown`): `##` sections with members (`key: value` lines or a yaml fence), sh fences as commands, text as agents' inputs and goals' objectives, `###` sections as fan-out and loop bodies, problems with lines; Frontmatter moved to the SDK. |
| T306a | Wait gates: approval and timer | T123, T304a | §8.3, §13 | done | Durable `Approval` (a grant request) and `Timer` waits that survive restarts; `run/answer` for approvals.  Done: `wait: {approval, timeout?}` (a `workflow.approval` grant request on `<workflow>/<node>`, answered where grants are, or with `run/answer`; denial and timeout are values) and `wait: {seconds}`/`{until}`; the gate recorded first, the step waiting durably, `Gates.resume` finishing waiting gates when the host starts; F# `approval`, `timer`, `timerUntil`. |
| T306b | Wait gates: choice | T301d, T306a | §8.3, §12 | todo | Durable `Choice` waits answered by a ledger decision, delivered exactly once to the run step; a blocked goal's questions (T214: kept on the run until then) become ledger decisions answered with `run/answer`, and the resumed goal's worker is told the answer. |
| T307 | Runs panel (graph) | T215, T304a | §19.3 | todo | Graph layout for runs; `Tab` toggles timeline/graph. |

### Phase 4 — Judgments & automation

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T401 | Decision adapters | T118 | §10.1 | todo | `decisions.typesafe|openai|openrouter` wire adapters with validation. |
| T402 | Judgments | T106, T123, T301e, T401 | §14 | todo | Judgment points, applicative questions, modes (off/shadow/advise/enforce), records, labels, circuit breakers. |
| T403 | TS workflow worker | T115, T304a | §8.4 | done | Host-side deterministic workflow worker (journaled steps, Date/random blocked); model-authored workflows via `lem.workflow.run`.  Done: the kernel's deterministic mode; `script` workflows (IR) and `.ts` files of the catalog; the worker runs the code as a cell, each `lem.*` call a one-node graph under its call-order id (`<id>/call` records `after`), replayed by running the code again; `lem.workflow.run` from cells behind a `workflow.run` grant. Left: T403b (builder), `script` nodes in IR workflows (with T407c). |
| T403b | TypeScript workflow builder | T403 | §8.4 | done | `.lem/workflows/*.ts` may export a builder workflow (as the F# library: `node`, `run`, `agent`, `when`, `needs`, typed outputs) compiled to the IR, so its graph is known before it runs; plain-code workflows (T403) keep the graph of what ran.  Done: `export function graph(w)` files built in the deterministic worker at catalog load (`WorkflowTools.Worker`); references become templates and conditions; run, agent, goal, workflow, approval, timer, until, node, fanOut and loop nodes. |
| T404 | Triggers | T301b, T304a | §8.5 | todo | `lem.triggers.core`: manual, cron, webhook (untrusted payload), file, ledger, run; overlap/rate policies. |
| T405 | Safe outputs | T123, T304a | §8.5 | done | Safe outputs as extension points (plan: workflows-and-goals.md): `safe-output-kind` (provider-neutral intent and result schemas; bundled pull request, issue, comment, branch push) and privileged `safe-output-applier` (validate, preview, idempotent apply, matched by kind and target); `ISafeOutputs` intents with max/schema/staged mode, `lem.outputs.<kind>` bindings for the kinds a workflow declares; deterministic apply stage behind a `safeOutput.apply` grant; `lem.outputs.github` on the public SDK only, and a TypeScript test applier that passes the same tests.  Done: kinds and appliers in both SDKs; `outputs:` with max, target, staged, approval; `lem.outputs.<kind>` recorded in the run (slots keep max); resolve before nodes, validate all, preview, approval gate, idempotent apply, evidence; bundled `lem.outputs` and `lem.outputs.github`; one conformance suite on a TS forge and on GitHub over a fake gh. |
| T406 | Templates | T214, T304b, T304d, T304e, T305a, T305b, T306a, T403, T405 | §8.6 | done | `ralph`, `implement-review-qa`, `implement-parallel` (planner → N implementers in their own worktrees → merge → review), `spec`, `fix-ci` templates.  Done: the `workflow` contribution type (extensions ship workflow files; the host's and a project's of a name replace one); `lem.workflow.templates` with the five as Markdown workflows; tested in the host suite (all validate; implement-review-qa, ralph and spec run end to end). `lem test`: T408. |
| T408 | `lem test` | T406, T403 | §15, §21 | done | Agent and workflow unit tests on replayed or fake environments (spec §15): `lem test` runs test files (a workflow or agent, scripted model answers and fake commands, expectations on steps and results), deterministic, in CI; the bundled templates get theirs (implement-parallel and fix-ci included).  Done: `lem test` over `*.test.json` (workflow, inputs, files, fakes for commands/agents/goals/nodes, approvals, expectations on status, failure, result, ran/skipped/notRan, approvals asked); each test in a fresh git workspace and data directory, through `HostOptions.WorkflowFake`; the templates' tests. Left: T408b. |
| T408b | `lem test`: agents and outputs | T408 | §15 | done | Agent unit tests (an agent with scripted model replies in a fake workspace, expectations on its output and changes); safe-output intents in workflow tests (fakes that ask for outputs, expectations on what would be applied); fakes checked against agents' and nodes' declared output types.  Done: agent tests (`agent`, `input`, `model` script; `ScriptedModel` answers the Claude API's Messages requests); `$outputs` in agents' fakes, checked against the workflow's outputs and the kinds' schemas, recorded as intents; expectations `output`, `files`, `outputs` (and `max`); agents' fakes checked against the node's or the agent's output type. |
| T407 | F# workflows (`.fsx`, typed, CE) | T304c, T305a | §8.3, §8.4, §6.1, §16 | done | Workflows written as F# scripts in the workflow folders (`.lem/workflows/*.fsx`, `<data>/workflows`), usable by lem like any workflow (the catalog, `/workflow`, `/<name>`, `lem workflow run <name>`, `sub` by name): a `workflow { }` computation expression in a new `Lem.Workflows.FSharp` package (on the SDK only) whose `let!` binds typed node handles, so references between nodes are checked by the F# compiler; a bundled `fsx` workflow format (`workflow-format`, `.fsx`) that compiles the script with `dotnet fsi` (lem is Native AOT and cannot carry the F# compiler: a pinned .NET SDK component, installed with a person's grant like Bun, or a matching installed one), the package from lem's own local feed, and caches the IR by the script's content; compile errors as the catalog's issues with file and line. Plan: [docs/plans/t407-fsharp-workflows.md](docs/plans/t407-fsharp-workflows.md). |
 Done: the library is carried as source and written beside scripts as `lem.fsx` (no packages, no network); scripts run with an installed `dotnet fsi`; workflow formats became privileged and compile in a format environment (the host's files and shell). Left: T407b, T407c. |
| T407b | F# workflows: a pinned .NET SDK | T407, T211a | §6.1, §8.4 | done | F# workflows run with `dotnet fsi` from an installed .NET SDK today; a pinned SDK component (installed by the components phase with a person's grant, as Bun is) so `.fsx` workflows work where no SDK is installed, with the format's message saying how to allow it.  Done: the `dotnet-sdk` 11.0.100 component (contributed by `lem.workflow.fsharp`): the system's SDK in `~11.0.100`, else .NET's archive for the target from its release index (SHA-512, vendor-index trust); formats get `IFormatEnv.Require` (components planned and installed by the host for the format's extension, a first install refused with how to allow it rather than asked); scripts compile with the SDK's `dotnet` and its variables. Tested on the trimmed real index for every target, without an SDK (the issue says how to allow it), and with `NETWORK_TESTS=1` by installing the real SDK and compiling with it. |
| T407c | Script nodes | T407, T403, T403b | §8.4 | done | `script` nodes in IR workflows: inline TypeScript run by T403's deterministic worker, typed input and output checked at load, each call a durable step so replay reads its value from the log and never runs the code again; `w.script` in TypeScript builder workflows; fakes for script nodes in `lem test`. Split from the former T407c; the F# half is T407d. Done so far: the `script` node kind (`{language: typescript, code, input?}`, `input`, `output`; other languages refused at load until T407d), validated and typed (literal and whole-template inputs); executed as a `script` step through `WorkflowServices.Script` (TypeScript in the worker, `WorkerMode.Node`, a kernel per node, bounded by `wallSeconds` or a minute), its value checked against `output` before it is journaled; `w.script`; `lem test` fakes by id (unfaked ones run). Left: T407d. |
| T407d | F# code in workflow nodes | T407c, T407 | §8.4 | done | F# functions as nodes in `.fsx` workflows (`step "parse" input (fun logs -> ...)`): the script's process kept for the run and called per node over JSON lines, the results journaled as T407c's script nodes are, so replay is exact; an edited script fails the next new step. |

### Phase 5 — Distribution & teams

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T501 | SSH provider | T216b, T216d, T110, T112 | §9 | todo | `lem.env.ssh` with envd bootstrap over SSH; values that live as blobs in kernels (`value/encode` giving `Value.Blob`, kept by reference) and host-call arguments as blobs, so content stays in the remote environment (from T201a); `recall` keeps data that holds references (`Value.Data`, from T213: today such a value is lost when a kernel restarts). |
| T502 | Docker provider | T216c, T216d | §9 | todo | `lem.env.docker` beyond the core (T216c): images without a shell (envd as the container's main process), mounts from Windows hosts, volumes, networks, resource limits, devcontainer images; suspend and provider snapshots. |
| T503 | Materialize/export | T112, T211c | §9.3, §6.1 | todo | Workspace materialize (`existing|mount|git|upload|snapshot`) and export (`patch|branch|pr|download`); `host-push`/`prebaked` component placement. |
| T504 | Relay + Dialback | T107, T111 | §3, §17 | todo | Relay service, Dialback transport, Noise end-to-end encryption. |
| T505 | Device pairing | T122 | §11.2 | todo | `lem.identity.device-pairing` (QR / one-time code, per-device keys). |
| T506 | GitHub OAuth + OIDC | T122 | §11.2 | todo | Identity plugins for GitHub OAuth and generic OIDC. |
| T507 | Multi-client + inbox | T129b, T505 | §17, §19.5 | todo | Roles, epoch-fenced takeover, attention inbox across sessions and runs. |
| T508 | Web client | T507 | §3 | todo | Fable web client sharing `Evolve` projections; a JS-side test of `Lem.Ledger`'s `Sha256` vectors, decision ids and event hashes against the host's. |
| T509 | Cloud model routes | T118, T121 | §11.3 | todo | `command` + `sigv4` auth, Bedrock / Agent Platform / Azure routes, auth-flow forwarding, mTLS gateways. |
| T510 | First cloud env (E2B) | T112, T115, T503 | §9.1 | todo | E2B environment provider as a Bun extension. |
| T511 | AppContainer sandbox | T113 | §9.1 | todo | `lem.sandbox.appcontainer` for Windows: opt-in like the other drivers (`auto` picks it there), so `auto` on Windows no longer falls back to `none` with a warning. |
| T512 | Sandbox: copy-on-write home | T137 | §9.1, §18 | todo | Dogfooding (T132, T137): in the sandbox, tools that keep state under `~` fail (NuGet's packages, Cargo, Yarn Berry, the MSBuild server's runtime directory), and so do tools that read a config on the credential list (`~/.nuget/NuGet/NuGet.Config`, `.yarnrc.yml`), because it is unreadable rather than absent. Each environment gets a copy-on-write home: the real home as a read-only lower layer, a private upper layer the sandbox writes, and credential paths as whiteouts (absent, so tools fall back to their defaults), with no per-tool variables. Findings: unprivileged overlayfs works (Linux 6.12); bubblewrap's `--overlay` arrived in 0.10, and Ubuntu 24.04 ships 0.9 (probe for it, or mount the overlay in a user namespace of our own); Seatbelt cannot remap paths on macOS (find another way or leave macOS as it is); Windows comes with T511. Done when the sandbox conformance suite covers the home's layers and this repository's restore and build (and a Cargo build) pass in the sandbox with the user's real home. |

### Phase 6 — Ecosystem

| ID | Task | Depends on | Spec | Status | Done when |
|---|---|---|---|---|---|
| T601 | Egress redaction | T124 | §18 | todo | `lem.egress.redaction` secret-redaction policy extension. |
| T602 | fsi interpreter | T116, T211b | §6.11 | todo | `lem.runtime.dotnet` + `lem.interpreter.fsi`; passes kernel conformance. |
| T603 | python + monty | T116, T211b | §6.2 | todo | Python (python-build-standalone) and Monty interpreters as eval candidates. |
| T604 | Memory | T108, T127 | §16.4 | todo | `lem.memory` extension (agent-written, decaying; distinct from the ledger). |
| T605 | MCP bridge | T108, T127 | §16.4 | todo | `lem.mcp`: MCP servers exposed as capabilities (deferred by default). |
| T606 | ACP adapter | T129b | §17 | todo | `lem.acp` adapter for editors (Zed, JetBrains). |
| T607 | LSP components | T211b | §6.7 | todo | Language servers installed as components; diagnostics in activity; an LSP proxy for definitions, references and document symbols (moved from T202), only if measurements show agents need it. |
| T608 | Agent teams | T213 | §7.4 | todo | Peer messaging and shared task board between agents. |
| T609 | Desktop | T508 | §3 | todo | Tauri desktop shell around the web client. |
