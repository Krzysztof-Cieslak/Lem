# T147: a cell's working directory

Dogfooding (T132): work happens in lane worktrees under the workspace
(`.lane/trees/<lane>/`), so nearly every host call carries a prefix: `lem.fs.read(`${W}/src/…`)`,
`lem.shell.run(…, { cwd: W })`, `lem.repo.grep(…, { path: `${W}/src`, hidden: true })`, in 100 and
more cells per session. Forgetting it reads or edits the parent checkout instead of the lane.

The task: a directory that relative paths and commands resolve against, set from a cell and reset
with a new kernel, rewritten into each call before the grants guard and the sandbox guard so both
check the real path. This plan settles how ranges and shown paths relate to it.

## Where things are now

- Paths in host calls are relative to the workspace (`CoreBindings.resolve`), and results show
  them relative to the workspace when they are inside it (`display`), absolute otherwise.
- The grants guard (`Permissions.*Rule`, `locate`) and the sandbox guard (`SandboxGuard.paths`)
  read paths from a call's arguments, each resolving them against the workspace.
- Everything the host keeps about files uses workspace-relative paths: `SeenRanges` (the edit
  guard), `Piece.File` (receipts, sections), content exclusions (`Withhold`, matched on
  `view.Path`), the cell's `Reads`, and journals.
- A cell's host calls all go through `SessionKernel`'s `kernel.Call` (CodeAct.fs `execute`), which
  asks `hands.Guard` and then runs the binding. Direct tools (hybrid `read`, `edit`, `bash`) use the
  same `call`.
- The kernel process runs in its own directory, not the workspace, so the working directory is the
  bindings' alone; nothing needs `process.chdir`.

## Decisions

The person who owns lem took the proposed answers to the open questions below ("go with
defaults"): direct tools follow the directory, it stays inside the workspace, and the bindings are
`lem.cd` / `lem.cwd` at the top level.

1. **Setting it: `lem.cd(path?)`**, a host binding, plus `lem.cwd()` to read it. `path` resolves
   against the current working directory. It must be a directory inside the workspace (`notFound`,
   `notADirectory`, and `outsideWorkspace` refusals). Without an argument it goes back to the
   workspace. It returns the new directory, relative to the workspace (`"."` for the workspace).
   Staying inside the workspace keeps the grants model unchanged: "in the workspace" still means
   what it does today, and auto approvals still apply.
2. **Its lifetime is the kernel's.** The state is kept per launch in `SessionKernel`, so a new
   launch (a restart, a crash recovery) starts in the workspace. The restart notice names the
   directory that was lost ("names from earlier cells are gone, and the working directory is the
   workspace again"). It lasts across cells and turns while the kernel lives, as variables do.
3. **One rewrite, before both guards** (`WorkingDir.rewrite: string -> HostCall -> HostCall`, pure).
   With the directory set, the path arguments of known bindings become workspace-relative (or stay
   absolute) before `hands.Guard` and the binding see the call. So `Permissions`, `SandboxGuard`,
   `CoreBindings`, journals and replay get exactly what they get today. The table of path arguments
   is explicit, and tests cover each binding:
   - the first argument of `fs.read/write/edit/list/stat`;
   - `FileRange.path` of `fs.editRange`;
   - every `FilePatch` path of `fs.patch`;
   - `options.cwd` of `shell.run` and `jobs.start`, which also default to the working directory
     instead of the workspace;
   - `options.path` of `repo.grep` and `repo.files`;
   - the path of `context.pinFile`.
   Bindings not in the table are passed through unchanged. An extension binding that takes paths
   must declare them to get the rewrite (none does yet).
4. **What the model sees is relative to the working directory** (`WorkingDir.present`, the inverse,
   applied only to the value handed back to the kernel). Paths in results become relative to the
   working directory: `src/a.fs`; `../other/x` for workspace paths outside it, as a shell prints
   them; absolute outside the workspace, as now. Without this, `lem.fs.read(match.path)` after a
   `repo.grep` would get the prefix twice. A range is passed back by name to `editRange` and
   resolves where it came from. The fields this covers: `FileText.path`, `FileRange.path`,
   `GrepMatch.path` (and its context's), `GrepFile.path`, `FileEntry.path`, `RepoFiles.files`,
   `Edited.path` (and its ranges'), `Written.path`, `RunResult.matches[].path`.
5. **The host keeps workspace-relative paths.** Receipts are built from the cell's value, so the
   receipt builder maps the paths of `Piece.File` back with the cell's working directory (journaled
   with the cell) before content exclusions (`Withhold`), `SeenRanges` and sections see them. An
   excluded file must never pass the check because its path was written relative to the working
   directory. The header of a file a receipt shows uses the path the model would type (relative to
   the working directory); the block key stays workspace-relative.
6. **After a `cd`, earlier relative paths are relative to the old directory**, as in a shell. A
   range kept from before resolves in the new directory: at worst its file is missing (`notFound`)
   or its lines differ (`stale`), so an edit never goes to the wrong file. The `cd` result and the
   docs say so.
7. **The model is told.** When the working directory is not the workspace, each cell's receipt
   starts with one line, `[cwd: .lane/trees/t147-cell-cwd]`, recorded with the receipt so it is
   never re-rendered. The bindings' declarations say "Relative to the working directory (the
   workspace unless lem.cd changed it)". The kernel-first prompt gets one sentence on `lem.cd`. The
   prompt change re-records goldens (`instructions-*.md`, `prompt.md`, `session-v1.jsonl`).
8. **Direct tools follow it too** (open question 1): `read`, `edit` and `bash` go through the same
   `call`, and a transcript that mixes two bases would be confusing.
9. **Replay.** `lem.cd` is a host call, journaled like the others, so replay reaches the same state
   by running the same calls. The rewrite is pure. The cell's working directory is journaled with
   its receipt for point 5.

## Work, in commits

1. `WorkingDir` (Lem.CodeAct): `resolveDir`, `rewrite`, `present`, pure, with unit tests per
   binding: relative, `..`, absolute, outside the workspace, Windows separators and case.
2. `lem.cd` / `lem.cwd` bindings and the per-launch state in `SessionKernel`. The rewrite goes before
   `Permissions.attribute` / `hands.Guard`, and `present` on the result. Tests: the grants and
   sandbox guards see workspace paths (a protected path reached by `../.git/x` from a lane still
   asks; an excluded file read relative to the working directory is still refused).
3. Receipts: map paths back for exclusions, `SeenRanges` and blocks; the `[cwd: …]` line; the
   restart notice. Edit guard tests across a `cd`.
4. Prompt and declaration text, goldens re-recorded; spec §6.5 (kernel behaviour), §6.8 (ranges),
   `docs/modules/codeact.md` and `interpreters.md`, AGENTS.md.
5. Replay test of a session that changes directory; then tasks: T147 done.

## Found on the way

- A search rooted in a lane's worktree found nothing: the workspace's `.git/info/exclude` ignores
  `.lane/trees/`, and the walk applied the workspace's rules to the root's path. Like git, the
  rules now start at the deepest repository (a directory holding `.git`) between the workspace and
  the root (`Search.repositoryBase`), so a worktree is searched by its own rules.
- The hybrid tools' descriptions still say "Relative to the workspace": changing them is a new
  version of the tools, and only cells set a directory.

## Open questions (answered)

1. Should direct tools (hybrid `read`/`edit`/`bash`) follow the working directory, or only cells
   (the task's title says "a cell's")? Proposed: they follow it (point 8).
2. Inside the workspace only (point 1), or also outside it with grants? Proposed: inside only; the
   lanes that motivated this are inside it.
3. Name: `lem.cd`/`lem.cwd` at the top level, or `lem.shell.cd` / `lem.fs.cd`? Proposed: top level,
   since it affects every group.
