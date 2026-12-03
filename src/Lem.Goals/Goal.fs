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

    /// A goal's problems: an empty objective, no checks, checks with the same name, stop rules whose
    /// minimum is above their maximum.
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

    /// The evidence of a goal whose checks passed: each check, and how many iterations it took.
    let evidence (iterations: Iteration list) : Evidence list =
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
                                "checkpoint", Json.String last.Checkpoint.Commit
                                "iterations", Json.int last.Number
                            ]
                }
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
                Verdict.Complete(evidence iterations)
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

    /// What an iteration's worker is told (spec §8.2): the objective, how it is verified, what it must not
    /// change, and with a fresh handoff the progress so far (each iteration's outcome and its checks).
    /// In a continued session, only the last iteration's checks follow the first prompt.
    let handoff (spec: GoalSpec) (iterations: Iteration list) : string =
        let lines =
            [
                match spec.Context, List.tryLast iterations with
                | GoalContext.Continue, Some last ->
                    $"The checks ran after iteration {last.Number} and did not all pass:"
                    yield! resultLines last

                    if not last.Checkpoint.Restored.IsEmpty then
                        "Your changes to protected paths were put back: "
                        + String.concat ", " last.Checkpoint.Restored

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

                        "Never change these paths (changes to them are put back): "
                        + String.concat ", " spec.Protect

                    if not spec.Notes.IsEmpty then
                        ""
                        "Constraints:"
                        yield! spec.Notes |> List.map (fun n -> "- " + n)

                    if not iterations.IsEmpty then
                        ""
                        "Progress so far (the workspace keeps every earlier iteration's changes):"

                        for iteration in iterations do
                            let changed =
                                match iteration.Checkpoint.Changed.Length with
                                | 0 -> "no files changed"
                                | 1 -> "1 file changed"
                                | n -> $"{n} files changed"

                            $"- Iteration {iteration.Number}: {workLine iteration.Work}; {changed}."

                            if not iteration.Checkpoint.Restored.IsEmpty then
                                "  Changes to protected paths were put back: "
                                + String.concat ", " iteration.Checkpoint.Restored

                        match List.tryLast iterations with
                        | Some last ->
                            ""
                            $"The checks after iteration {last.Number}:"
                            yield! resultLines last
                        | None -> ()

                    ""
                    "Make progress on what still fails, keep what works, then finish your turn with a summary."
            ]

        String.concat "\n" lines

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
