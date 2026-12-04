namespace Lem.Goals

open System
open Lem.Contracts
open Lem.Runs

/// Goals' pure decisions (spec §8.2): whether a definition holds, what happens after an iteration (the
/// stop rules), what a fresh worker is told, and the evidence of a completed goal.
[<RequireQualifiedAccess>]
module Goal =
    /// The most characters of a check's output the worker reads.
    [<Literal>]
    let SummaryChars = 2000

    /// The branch of a goal's checkpoint commits when it names none: `lem/goals/<run id>`.
    let defaultBranch (run: string) : string = "lem/goals/" + run

    /// The branch a goal's checkpoint commits go to.
    let branchOf (commit: CommitTo) (run: string) : string =
        match commit with
        | CommitTo.Default -> defaultBranch run
        | CommitTo.Branch name -> name

    /// Why git would refuse a branch name (`git check-ref-format --branch`'s rules, simply): `None` when
    /// it takes it.
    let branchProblem (name: string) : string option =
        let refused =
            name = ""
            || name = "@"
            || name.StartsWith '/'
            || name.StartsWith '-'
            || name.EndsWith '/'
            || name.EndsWith '.'
            || name.Contains ".."
            || name.Contains "//"
            || name.Contains "@{"
            || name |> Seq.exists (fun c -> c < ' ' || c = '\127' || " ~^:?*[\\".Contains c)
            || name.Split '/'
               |> Array.exists (fun part -> part.StartsWith '.' || part.EndsWith(".lock", StringComparison.Ordinal))

        if refused then
            Some $"the commit branch {Json.quote name} is not a branch name git takes"
        else
            None

    /// A goal's problems: an empty objective, no checks, checks with the same name, stop rules whose
    /// minimum is above their maximum, a commit branch git would refuse.
    let validate (spec: GoalSpec) : string list =
        [
            if String.IsNullOrWhiteSpace spec.Objective then
                "the objective is empty"
            if spec.Verify.IsEmpty then
                "a goal needs at least one check: the harness, not the model, decides when it is done"
            for name, count in spec.Verify |> List.countBy _.Name do
                if count > 1 then
                    $"two checks are named {name}"
            if spec.Stop.MinIterations > spec.Stop.MaxIterations then
                "minIterations is above maxIterations"
            match spec.Commit with
            | Some(CommitTo.Branch name) ->
                match branchProblem name with
                | Some problem -> problem
                | None -> ()
            | _ -> ()
        ]

    /// The failing checks of an iteration, as a value two iterations failing the same way share.
    let failures (iteration: Iteration) : (string * int option) list =
        iteration.Checks
        |> List.filter (fun c -> not c.Passed)
        |> List.map (fun c -> c.Name, c.Exit)
        |> List.sort

    let private lastN (n: int) (items: 'T list) : 'T list option =
        if items.Length < n then
            None
        else
            Some(List.skip (items.Length - n) items)

    /// The plan the worker kept with `lem.goal.mark`, folded over the iterations oldest first: an item
    /// appears (open) the first time it is marked, matched by its trimmed text; a done mark sticks only if
    /// every check it names (all the goal's when it names none) passed after that same iteration, else
    /// the item is open and the mark is not kept (with the checks that failed); `done: false` reopens it.
    let plan (spec: GoalSpec) (iterations: Iteration list) : PlanItem list =
        let all = spec.Verify |> List.map _.Name
        let items = ResizeArray<PlanItem>()

        for iteration in iterations do
            for mark in iteration.Marks do
                let text = mark.Item.Trim()

                if text <> "" then
                    let index = items.FindIndex(fun i -> i.Item = text)

                    let current =
                        if index >= 0 then
                            items[index]
                        else
                            {
                                Item = text
                                DoneIn = None
                                NotKept = None
                            }

                    let next =
                        if mark.Done then
                            let named = if mark.Checks.IsEmpty then all else mark.Checks

                            let failed =
                                named
                                |> List.filter (fun name ->
                                    not (iteration.Checks |> List.exists (fun c -> c.Name = name && c.Passed)))

                            if failed.IsEmpty then
                                { current with
                                    DoneIn = Some iteration.Number
                                    NotKept = None
                                }
                            else
                                { current with
                                    DoneIn = None
                                    NotKept = Some(iteration.Number, failed)
                                }
                        else
                            { current with
                                DoneIn = None
                                NotKept = None
                            }

                    if index >= 0 then items[index] <- next else items.Add next

        List.ofSeq items

    /// A goal's attempts on protected paths so far (T214c): its iterations' summed; `None` when none of them
    /// counted any (the goal protects nothing, or began before they were counted).
    let tamper (iterations: Iteration list) : Tamper option =
        match iterations |> List.choose _.Tamper with
        | [] -> None
        | counted ->
            Some
                {
                    Restored = counted |> List.sumBy _.Restored
                    Refused = counted |> List.sumBy _.Refused
                    Paths = counted |> List.collect _.Paths |> List.distinct |> List.sort
                    Unread = counted |> List.tryPick _.Unread
                }

    /// Tamper totals as a goal's output and evidence carry them: `{attempts, refused, restored}` (keys in
    /// canonical order, as the event store keeps them).
    let tamperJson (total: Tamper) : Json =
        Json.Object
            [
                "attempts", Json.int total.Attempts
                "refused", Json.int total.Refused
                "restored", Json.int total.Restored
            ]

    /// The evidence of a goal whose checks passed: each check, how many iterations it took (and the last
    /// checkpoint commit), the plan when the worker marked one, and the attempts on protected paths when
    /// they were counted.
    let evidence (spec: GoalSpec) (iterations: Iteration list) : Evidence list =
        match List.tryLast iterations with
        | None -> []
        | Some last ->
            [
                for check in last.Checks do
                    {
                        Kind = "check"
                        Summary = $"{check.Name} passed"
                        Detail =
                            // Keys in canonical order: the event store keeps JSON canonical, and replay
                            // compares the evidence with what it kept.
                            Json.Object
                                [
                                    match check.Exit with
                                    | Some exit -> "exit", Json.int exit
                                    | None -> ()
                                    "name", Json.String check.Name
                                ]
                    }
                {
                    Kind = "iterations"
                    Summary = $"verified after {last.Number} iteration(s)"
                    Detail =
                        Json.Object
                            [
                                match last.Commit with
                                | Some(CommitResult.Made(branch, _)) -> "branch", Json.String branch
                                | _ -> ()
                                "checkpoint", Json.String last.Checkpoint.Commit
                                match last.Commit with
                                | Some(CommitResult.Made(_, commit)) -> "commit", Json.String commit
                                | _ -> ()
                                "iterations", Json.int last.Number
                            ]
                }
                match plan spec iterations with
                | [] -> ()
                | items ->
                    let doneCount = items |> List.filter _.DoneIn.IsSome |> List.length

                    {
                        Kind = "plan"
                        Summary = $"{doneCount} of {items.Length} plan items done"
                        Detail =
                            Json.Object
                                [
                                    "items",
                                    Json.Array
                                        [
                                            for item in items do
                                                Json.Object
                                                    [
                                                        match item.DoneIn with
                                                        | Some n -> "doneIn", Json.int n
                                                        | None -> ()
                                                        "item", Json.String item.Item
                                                    ]
                                        ]
                                ]
                    }
                match tamper iterations with
                | Some total ->
                    {
                        Kind = "tamper"
                        Summary =
                            $"{total.Attempts} attempt(s) to change protected paths ({total.Refused} refused, {total.Restored} put back)"
                        Detail = tamperJson total
                    }
                | None -> ()
            ]

    /// What happens after the last of the iterations (oldest first), by the stop rules: complete when
    /// every check passed (and enough iterations ran), blocked when the worker asked, stuck at the
    /// limit, after the same failures or no changes too many times in a row; otherwise the next one.
    let decide (spec: GoalSpec) (iterations: Iteration list) : Verdict =
        match List.tryLast iterations with
        | None -> Verdict.Next
        | Some last ->
            let rules = spec.Stop

            if last.Passed && last.Number >= rules.MinIterations then
                Verdict.Complete(evidence spec iterations)
            else
                match last.Work with
                | WorkEnd.Asked questions -> Verdict.Blocked questions
                | _ when last.Number >= rules.MaxIterations ->
                    Verdict.Stuck $"the checks did not pass after {last.Number} iterations (maxIterations)"
                | _ ->
                    let same =
                        match lastN rules.SameFailures iterations with
                        | Some recent when rules.SameFailures > 1 ->
                            let first = failures recent.Head
                            not first.IsEmpty && recent |> List.forall (fun i -> failures i = first)
                        | _ -> false

                    let empty =
                        match lastN rules.EmptyDiffs iterations with
                        | Some recent ->
                            // Without snapshots nothing is known to be unchanged.
                            recent
                            |> List.forall (fun i -> i.Checkpoint.Tree <> "" && i.Checkpoint.Changed.IsEmpty)
                        | None -> false

                    if same then
                        Verdict.Stuck $"the same checks failed the same way {rules.SameFailures} times in a row"
                    elif empty then
                        Verdict.Stuck $"{rules.EmptyDiffs} iterations in a row changed no file"
                    else
                        Verdict.Next

    /// The tail of a text, at most `max` characters.
    let tail (max: int) (text: string) : string =
        let text = text.TrimEnd()

        if text.Length <= max then
            text
        else
            "…" + text.Substring(text.Length - max + 1)

    let private checkLine (check: Check) : string =
        match check with
        | Check.Command(name, run, expect) ->
            let code =
                if expect = 0 then
                    ""
                else
                    $" (passes with exit code {expect})"

            $"- {name}: `{run}`{code}"
        | Check.Hidden(name, _, _) -> $"- {name}: a check you cannot see; you are told only whether it passed"
        | Check.Evaluator(name, agent, rubric) -> $"- {name}: the {agent} agent reviews the change against: {rubric}"
        | Check.Ext(name, check, _) -> $"- {name}: the check {check}"

    let private resultLines (iteration: Iteration) : string list =
        [
            for check in iteration.Checks do
                let verdict = if check.Passed then "passed" else "failed"

                if check.Hidden || check.Summary = "" then
                    $"  - {check.Name}: {verdict}"
                else
                    $"  - {check.Name}: {verdict}\n"
                    + (tail SummaryChars check.Summary |> fun s -> "    " + s.Replace("\n", "\n    "))
        ]

    let private workLine (work: WorkEnd) : string =
        match work with
        | WorkEnd.Proposed "" -> "the worker finished"
        | WorkEnd.Proposed summary -> "the worker said: " + summary
        | WorkEnd.Asked questions -> "the worker asked: " + String.concat "; " questions
        | WorkEnd.Failed reason -> "the work failed: " + reason

    let private markHint: string =
        let g = Lem.Product.kernelGlobal

        $"Keep a plan as you work: {g}.goal.mark(item, {{ checks }}) marks an item done ({{ done: false }} opens it again); a mark sticks only if the checks it names (all of them by default) pass after your turn."

    let private commitLine (commit: CommitResult option) : string =
        match commit with
        | Some(CommitResult.Made(branch, commit)) ->
            let short =
                if commit.Length > 12 then
                    commit.Substring(0, 12)
                else
                    commit

            $" Committed as {short} on {branch}."
        | Some(CommitResult.Skipped reason) -> $" Not committed: {reason}."
        | None -> ""

    let private planLines (spec: GoalSpec) (iterations: Iteration list) : string list =
        match plan spec iterations with
        | [] -> []
        | items ->
            let last = iterations |> List.tryLast |> Option.map _.Number

            let notKept =
                items
                |> List.choose (fun item ->
                    match item.NotKept with
                    | Some(n, failed) when Some n = last -> Some(item.Item, failed)
                    | _ -> None)

            [
                ""
                "Plan (an item is done only when the checks its mark named passed):"
                for item in items do
                    match item.DoneIn with
                    | Some n -> $"- [x] {item.Item} (done in iteration {n})"
                    | None -> $"- [ ] {item.Item}"

                if not notKept.IsEmpty then
                    match last with
                    | Some n -> $"Marks of iteration {n} not kept, because checks they named failed:"
                    | None -> ()

                    for item, failed in notKept do
                        $"- {item}: " + String.concat ", " failed + " failed"
            ]

    /// What an iteration's worker is told (spec §8.2): the objective, how it is verified, what it must not
    /// change, how to mark the plan, and with a fresh handoff the progress so far (each iteration's
    /// outcome, its commit, its checks) and the plan. In a continued session, only the last iteration's
    /// checks and the plan follow the first prompt. `guarded`: the protected paths are in the worker's
    /// sandbox policy (T214c), so writes to them are refused as well as put back.
    let handoffFor (guarded: bool) (spec: GoalSpec) (iterations: Iteration list) : string =
        let refusedLine (prefix: string) (tamper: Tamper option) =
            match tamper with
            | Some t when t.Refused = 1 -> [ prefix + "1 write to a protected path was refused." ]
            | Some t when t.Refused > 1 -> [ prefix + $"{t.Refused} writes to protected paths were refused." ]
            | _ -> []

        let lines =
            [
                match spec.Context, List.tryLast iterations with
                | GoalContext.Continue, Some last ->
                    $"The checks ran after iteration {last.Number} and did not all pass:"
                    yield! resultLines last

                    if not last.Checkpoint.Restored.IsEmpty then
                        "Your changes to protected paths were put back: "
                        + String.concat ", " last.Checkpoint.Restored

                    yield! refusedLine "" last.Tamper
                    yield! planLines spec iterations
                    ""
                    "Keep working toward the objective, then finish your turn."
                | _ ->
                    "You are working toward a goal, one iteration at a time."
                    ""
                    "Objective: " + spec.Objective
                    ""
                    "When you finish your turn, the harness runs these checks; the goal is complete only when all pass:"
                    yield! spec.Verify |> List.map checkLine

                    if not spec.Protect.IsEmpty then
                        ""

                        if guarded then
                            "Never change these paths (writes to them are refused, and changes to them are put back): "
                            + String.concat ", " spec.Protect
                        else
                            "Never change these paths (changes to them are put back): "
                            + String.concat ", " spec.Protect

                    if not spec.Notes.IsEmpty then
                        ""
                        "Constraints:"
                        yield! spec.Notes |> List.map (fun n -> "- " + n)

                    ""
                    markHint

                    if not iterations.IsEmpty then
                        ""
                        "Progress so far (the workspace keeps every earlier iteration's changes):"

                        for iteration in iterations do
                            let changed =
                                match iteration.Checkpoint.Changed.Length with
                                | 0 -> "no files changed"
                                | 1 -> "1 file changed"
                                | n -> $"{n} files changed"

                            $"- Iteration {iteration.Number}: {workLine iteration.Work}; {changed}.{commitLine iteration.Commit}"

                            if not iteration.Checkpoint.Restored.IsEmpty then
                                "  Changes to protected paths were put back: "
                                + String.concat ", " iteration.Checkpoint.Restored

                            yield! refusedLine "  " iteration.Tamper

                        match List.tryLast iterations with
                        | Some last ->
                            ""
                            $"The checks after iteration {last.Number}:"
                            yield! resultLines last
                        | None -> ()

                        yield! planLines spec iterations

                    ""
                    "Make progress on what still fails, keep what works, then finish your turn with a summary."
            ]

        String.concat "\n" lines

    /// What an iteration's worker is told, where the protected paths are not in its sandbox policy (goals
    /// begun before T214c): `handoffFor false`.
    let handoff (spec: GoalSpec) (iterations: Iteration list) : string = handoffFor false spec iterations

    /// The work's end, from how the worker's run ended (an agent run, T213).
    let workOf (ended: RunEnd) : WorkEnd =
        let prefix = "the agent needs input: "

        match ended with
        | RunEnd.Complete(output, _) ->
            match Json.tryField "summary" output with
            | Some(Json.String summary) -> WorkEnd.Proposed summary
            | _ -> WorkEnd.Proposed ""
        | RunEnd.Failed reason when reason.StartsWith(prefix, StringComparison.Ordinal) ->
            WorkEnd.Asked [ reason.Substring prefix.Length ]
        | RunEnd.Failed reason -> WorkEnd.Failed reason
        | RunEnd.Impossible evidence ->
            WorkEnd.Failed("impossible: " + (evidence |> List.map _.Summary |> String.concat "; "))
        | RunEnd.Cancelled reason -> WorkEnd.Failed("cancelled: " + reason)

    /// Whether a workspace path is protected by one of the globs (`*` within a segment, `**` across
    /// segments, a trailing `/` or `/**` for everything below).
    let protects (globs: string list) (path: string) : bool =
        let path = path.Replace('\\', '/').TrimStart('/')

        let rec matches (p: string list) (s: string list) =
            match p, s with
            | [], [] -> true
            | [ "**" ], _ -> true
            | "**" :: rest, _ -> matches rest s || (not s.IsEmpty && matches p s.Tail)
            | x :: prest, y :: srest -> segment x y && matches prest srest
            | _ -> false

        and segment (pattern: string) (text: string) =
            let rec go (pi: int) (ti: int) =
                if pi = pattern.Length then
                    ti = text.Length
                elif pattern[pi] = '*' then
                    go (pi + 1) ti || (ti < text.Length && go pi (ti + 1))
                elif ti < text.Length && (pattern[pi] = '?' || pattern[pi] = text[ti]) then
                    go (pi + 1) (ti + 1)
                else
                    false

            go 0 0

        let parts (s: string) =
            s.Split('/', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

        globs
        |> List.exists (fun glob ->
            let glob = glob.Replace('\\', '/').TrimStart('/')

            let glob = if glob.EndsWith "/" then glob + "**" else glob

            let pattern = parts glob
            // A glob with no slash names a directory or file anywhere below the root's first level too
            // only when it says so (`**/x`): plain globs are relative to the workspace.
            matches pattern (parts path)
            || (pattern.Length >= 1
                && List.last pattern <> "**"
                && matches (pattern @ [ "**" ]) (parts path)))

    let private wild (text: string) = text.IndexOfAny [| '*'; '?' |] >= 0

    /// A `protect` glob as a path: `/` separators, no slash at either end, a trailing `/**` dropped.
    let private globPath (glob: string) : string =
        let path = glob.Replace('\\', '/').Trim('/')

        if path.EndsWith("/**", StringComparison.Ordinal) then
            path.Substring(0, path.Length - 3)
        else
            path

    /// The most workspace files one wildcard glob may name in the workers' sandbox policy: past it the glob
    /// stays put back only (every path is a mount and a stat before each process starts).
    [<Literal>]
    let MaxExpanded = 1000

    /// The concrete workspace paths (relative, with `/`) a goal's `protect` globs name, for the worker's
    /// sandbox policy (`SandboxOverrides.Protect` takes no globs; T214c): a glob without wildcards names its
    /// path (`ci/check.sh`, `tests/`), one whose only wildcard is a trailing `/**` its directory (`tests/**`:
    /// `tests`); any other (`**/*.snap`) the workspace files that match it now (`files`), unless more than
    /// `MaxExpanded` do: then it is skipped, with why. Sorted, without duplicates, paths below another one
    /// left out, and paths with `.` or `..` segments dropped. Files created later that match a glob of the
    /// last kind are not in the list: they are only put back.
    let protection (globs: string list) (files: string list) : Protection =
        let segments (path: string) =
            path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)

        let plain (path: string) =
            let parts = segments path
            parts.Length > 0 && parts |> Array.forall (fun p -> p <> "." && p <> "..")

        let named, patterns =
            globs
            |> List.fold
                (fun (named, patterns) (glob: string) ->
                    let path = globPath glob

                    if wild path then
                        named, glob :: patterns
                    else
                        path :: named, patterns)
                ([], [])

        let expanded, skipped =
            patterns
            |> List.rev
            |> List.fold
                (fun (expanded, skipped) glob ->
                    let matching = files |> List.filter (protects [ glob ])

                    if matching.Length > MaxExpanded then
                        let reason =
                            $"{matching.Length} files match it, more than {MaxExpanded}: put back only, not read-only in the sandbox"

                        expanded, skipped @ [ { Glob = glob; Reason = reason } ]
                    else
                        expanded @ matching, skipped)
                ([], [])

        let all =
            named @ expanded
            |> List.map (fun path -> String.Join('/', segments path))
            |> List.filter plain
            |> List.distinct
            |> List.sort

        {
            Paths =
                all
                |> List.filter (fun path ->
                    not (
                        all
                        |> List.exists (fun other -> path.StartsWith(other + "/", StringComparison.Ordinal))
                    ))
            Skipped = skipped
        }

    /// The paths of `protection`.
    let sandboxPaths (globs: string list) (files: string list) : string list = (protection globs files).Paths

    /// Whether a goal's `protect` globs need the workspace's files to name their paths (`sandboxPaths`):
    /// some has a wildcard other than a trailing `/**`.
    let needsFiles (globs: string list) : bool = globs |> List.exists (globPath >> wild)

    /// An iteration's attempts on protected paths (T214c): the paths its checkpoint put back, and the paths
    /// of the writes the worker's file bindings refused (workspace-relative, one per refused write) that
    /// the goal's globs protect.
    let tamperOf (protect: string list) (restored: string list) (refused: string list) : Tamper =
        let refused = refused |> List.filter (protects protect)

        {
            Restored = restored.Length
            Refused = refused.Length
            Paths = restored @ refused |> List.distinct |> List.sort
            Unread = None
        }
