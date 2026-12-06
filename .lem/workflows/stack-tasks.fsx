// .lem/workflows/stack-tasks.fsx: tasks (ids from tasks.md, or free text) → planner → units built in
// parallel lanes → reviewed until approved (a person decides after `reviewRounds`) → one PR per unit, all in
// one new GitHub stack (`gh stack link`).
//
// Run it in a lane of its own, which is the stack's working branch:
//   lane new stack-<name>     (then, in the lane's worktree)
//   lem workflow run stack-tasks --input 'tasks=["T407d", "Make lem workflow list show F# issues"]'
//
// Helpers (prepare, finish, stack, and the scheduling code the script nodes run) are in
// scripts/stack-tasks.ts. lem caches this script's IR by its text: after editing the helpers' scheduling
// functions, restart the host (or touch this file) so the script nodes pick them up.
#nowarn "3886"
#load "lem.fsx"

open System.IO
open Microsoft.FSharp.Reflection
open Lem.Workflows.FSharp

// ---- what flows between the nodes ----

/// A unit of work: one lane, one review loop, one commit, one PR.
type WorkUnit =
    {
        /// The task id (T407d) or subtask id (T407e) in tasks.md; a short id of your own for free text.
        Id: Expr<string>
        /// The tasks.md task whose row this unit's PR marks done, or "-".
        Task: Expr<string>
        Title: Expr<string>
        /// The PR's branch: the lowercase id and a short slug (t407d-fsharp-steps).
        Branch: Expr<string>
        /// What to do and how to tell it is done, for the implementer and the reviewer.
        Brief: Expr<string>
        /// Ids of units of this run it builds on.
        DependsOn: Expr<Expr<string> list>
    }

/// The planner's answer for one task.
type TaskPlan =
    {
        Task: Expr<string>
        Units: Expr<WorkUnit list>
    }

type Schedule =
    {
        Waves: Expr<Expr<WorkUnit list> list>
        Count: Expr<int>
    }

type Pick =
    {
        Units: Expr<WorkUnit list>
        Skipped: Expr<Expr<string> list>
        Last: Expr<bool>
    }

type Tally = { Failed: Expr<Expr<string> list> }

/// What a wave leaves for the next one.
type WaveResult =
    {
        Last: Expr<bool>
        Failed: Expr<Expr<string> list>
    }

/// What a review round leaves for the next one.
type Round =
    {
        Verdict: Expr<string>
        Summary: Expr<string>
        Findings: Expr<Finding list>
        Round: Expr<int>
    }

type Inputs =
    {
        [<Doc "Tasks: ids from tasks.md (T407d) or free-text descriptions, one per item">]
        Tasks: Expr<Expr<string> list>
        [<Doc "The branch the stack is based on"; Default "main">]
        Base: Expr<string>
    }

// ---- settings the library has no words for ----

/// Review rounds before a person is asked to accept or reject a unit.
let reviewRounds = 3
/// Units built at once in a wave.
let concurrency = 4
/// Waves at most (a wave is a set of units that do not depend on each other).
let maxWaves = 12

let private withSetting (kind: string) (name: string) (value: JsonValue) (s: Step<'V>) : Step<'V> =
    { s with
        Node =
            { s.Node with
                Members =
                    s.Node.Members
                    |> List.map (fun (k, v) ->
                        match k, v with
                        | k, JsonValue.Object fields when k = kind ->
                            k, JsonValue.Object((fields |> List.filter (fun (f, _) -> f <> name)) @ [ name, value ])
                        | _ -> k, v)
            }
    }

/// At most n items at once.
let concurrently (n: int) (s: Step<'V>) =
    withSetting "fanOut" "concurrency" (JsonValue.Number(string n)) s

/// The fan-out succeeds when one item does: its value lists each item's (`{error}` for a failed one), so
/// later nodes decide; when every item fails it fails, and `continueOnError` makes that `{error}` too.
let joinAll (s: Step<'V>) =
    withSetting "fanOut" "join" (JsonValue.Object [ "atLeast", JsonValue.Number "1" ]) s
    |> continueOnError

// ---- script nodes (T407c): TypeScript functions from scripts/stack-tasks.ts ----

let private helpers =
    let rec up (dir: string) =
        let candidate = Path.Combine(dir, "scripts", "stack-tasks.ts")

        if File.Exists candidate then
            Some candidate
        else
            match Path.GetDirectoryName dir with
            | null
            | "" -> None
            | parent -> up parent

    match up __SOURCE_DIRECTORY__ |> Option.orElse (up (Directory.GetCurrentDirectory())) with
    | Some file -> File.ReadAllText file
    | None -> failwith "scripts/stack-tasks.ts not found above the script or the working directory"

let private functionNamed (name: string) =
    let first = $"// workflow:{name}:start"
    let last = $"// workflow:{name}:end"
    let s = helpers.IndexOf first
    let e = helpers.IndexOf last

    if s < 0 || e < s then
        failwith $"scripts/stack-tasks.ts has no {first} … {last} block"

    helpers.Substring(s + first.Length, e - s - first.Length)

let rec private schema (t: System.Type) : JsonValue =
    let generic (d: System.Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = d

    if generic typedefof<Expr<obj>> then
        schema (t.GetGenericArguments()[0])
    elif generic typedefof<list<obj>> then
        JsonValue.Object
            [
                "type", JsonValue.String "array"
                "items", schema (t.GetGenericArguments()[0])
            ]
    elif t = typeof<string> then
        JsonValue.Object [ "type", JsonValue.String "string" ]
    elif t = typeof<int> then
        JsonValue.Object [ "type", JsonValue.String "integer" ]
    elif t = typeof<bool> then
        JsonValue.Object [ "type", JsonValue.String "boolean" ]
    elif Microsoft.FSharp.Reflection.FSharpType.IsRecord(t, true) then
        let fields = Microsoft.FSharp.Reflection.FSharpType.GetRecordFields(t, true)

        JsonValue.Object
            [
                "type", JsonValue.String "object"
                "properties",
                JsonValue.Object(
                    fields
                    |> Array.map (fun f -> Naming.camel f.Name, schema f.PropertyType)
                    |> List.ofArray
                )
                "required",
                JsonValue.Array(
                    fields
                    |> Array.map (fun f -> JsonValue.String(Naming.camel f.Name))
                    |> List.ofArray
                )
            ]
    else
        JsonValue.Object []

/// A script node running one of the helpers' functions on `input`; its value seen as 'Out.
let script<'Out> (id: string) (fn: string) (input: obj) : Step<'Out> =
    let code = "type Unit = any;\n" + functionNamed fn + $"\nreturn {fn}(input);\n"

    {
        Node =
            {
                Id = id
                Members =
                    [
                        "script",
                        JsonValue.Object
                            [
                                "language", JsonValue.String "typescript"
                                "code", JsonValue.String code
                                "input", JsonValue.Object [ "type", JsonValue.String "object" ]
                            ]
                        "input", Value.toJson input
                        "output",
                        JsonValue.Object(
                            [ "title", JsonValue.String typeof<'Out>.Name ]
                            @ (match schema typeof<'Out> with
                               | JsonValue.Object f -> f
                               | _ -> [])
                        )
                    ]
            }
        View = View.atOf<'Out> id
    }

// ---- one unit: implement ⇄ review in its lane, a person decides if reviews do not converge, commit ----

let buildUnit (u: WorkUnit) =
    steps {
        let! rounds =
            loop<Round>
                "rounds"
                reviewRounds
                (fun iteration previous ->
                    steps {
                        let! work =
                            agent<TaskResult>
                                "implement"
                                "implementer"
                                {|
                                    task =
                                        $"Implement {u.Id}: {u.Title}\n\n{u.Brief}\n\nThis is round {iteration} of at most {reviewRounds}. The last review (empty in round 1), verdict {previous.Verdict}: {previous.Summary}\nIts findings: {previous.Findings}\nAddress every finding, or say in your summary why one is wrong."
                                    context =
                                        "You work in a lane of your own (a git worktree): change only what this unit needs, add or update tests, and run the checks AGENTS.md lists for what you touched. Do not commit, push, or change tasks.md's statuses: the workflow commits the unit and marks its task done."
                                |}

                        let! review =
                            agent<Review>
                                "review"
                                "reviewer"
                                {|
                                    diff =
                                        $"The uncommitted changes of this worktree: git status (untracked files are part of it) and git diff HEAD. The implementer said: {work.Summary}"
                                    intent = $"{u.Id}: {u.Title}\n\n{u.Brief}"
                                |}

                        return
                            {
                                Verdict = review.Verdict
                                Summary = review.Summary
                                Findings = review.Findings
                                Round = iteration
                            }
                    })
                (fun r -> r.Verdict ==. lit "approve" ||. (r.Round >=. lit reviewRounds))
            |> titled $"Implement and review {u.Id}"

        let notApproved = rounds.Verdict <>. lit "approve"

        let! ask =
            approval
                "ask"
                $"{u.Id} ({u.Title}) is not approved after {reviewRounds} review rounds. The last review ({rounds.Verdict}): {rounds.Summary}\nFindings: {rounds.Findings}\nApprove to keep it as it is and put it in the stack; reject to drop the unit (and the units that depend on it)."
                None
            |> whenever notApproved

        // A rejected unit fails: its lane's changes do not come back.
        do!
            discard (
                run "reject" "echo 'rejected by a person at the approval gate' >&2; exit 1"
                |> whenever (Expr.not ask.Approved)
            )

        let finish =
            $"bun scripts/stack-tasks.ts finish {u.Id} {u.Branch} {u.Task} '{u.Title}'"

        do! discard (run "approved" finish |> whenever (rounds.Verdict ==. lit "approve"))
        do! discard (run "accepted" finish |> whenever (Expr.truthy ask.Approved))
        return ()
    }

// ---- the workflow ----

let stackTasks =
    workflow "stack-tasks" {
        do!
            description
                "Plan tasks (tasks.md ids or free text), build each unit in its own lane, review it, and open one PR per unit in a new GitHub stack"

        do! command

        do!
            instructions
                "Follow AGENTS.md. Units are built in lanes (lane new) that land one after another on the stack's branch with lane merge. When resolving a conflict while landing a lane: keep both sides' changes; for tasks.md, keep every status change and then run `bun scripts/tasks.ts` to regenerate the derived section; never drop a commit's Lem-Unit / Lem-Branch trailers."

        let! inputs = inputs<Inputs>()

        let! prepare = run "prepare" $"bun scripts/stack-tasks.ts prepare {inputs.Base}"

        let! plans =
            fanOut "plan" inputs.Tasks (fun (task: Expr<string>) _ ->
                steps {
                    let! plan =
                        agent<TaskPlan>
                            "plan"
                            "planner"
                            {|
                                goal = $"Plan this task as units of work, each landing as one pull request: {task}"
                                constraints =
                                    [
                                        "If the task is an id from tasks.md (like T407 or T407d), read its row, its spec sections and its subtasks. If it already has subtasks (T407a, T407b, …) that are not done, the units are those subtasks: one unit each, id and task = the subtask's id. Otherwise one unit (id and task = the task's id), unless it is too big for one lane: then split it into new subtasks named <id>a, <id>b, … (ids not used yet in tasks.md), each with task = its own id."
                                        "If the task is free text, make one unit, or a few if it is big; give each a short id (letters, digits, '-'), and task = \"-\" unless it matches a row of tasks.md."
                                        "title: a short line. branch: the lowercase id and a short slug, e.g. t407d-fsharp-steps (letters, digits, '-'). brief: what to do, where, and how to tell it is done (tests, the task's Done when)."
                                        "dependsOn: ids of other units (of any task in this run) whose changes this one needs; leave out tasks that are done already."
                                        "Read-only: change nothing."
                                    ]
                            |}

                    return plan
                })
            |> needs [ "prepare" ]

        // New subtasks the planner made become rows of tasks.md before any lane starts, so every lane sees
        // them; the commit is at the bottom of the stack (in the first unit's PR).
        do!
            discard (
                agent<TaskResult>
                    "split"
                    "implementer"
                    {|
                        task =
                            $"These are the plans of this run's tasks, as JSON: {plans}\n\nFor every unit whose task is a tasks.md id that is not a row of tasks.md yet (a new subtask, e.g. T407e of T407), add its row to the right table of tasks.md (label = its title, dependencies = its parent's plus its dependsOn, spec = its parent's, status todo, Done when from its brief), and turn the parent's row into a summary of its subtasks if AGENTS.md's tasks.md rules ask for it. Then run `bun scripts/tasks.ts` and `bun scripts/tasks.ts check`. If no unit needs a new row, change nothing."
                        context = "Edit only tasks.md. Do not commit: the next step does."
                    |}
            )

        do!
            discard (
                run
                    "split-commit"
                    "git add tasks.md && (git diff --cached --quiet || git commit -q -m 'tasks: add the subtasks planned for this stack')"
                |> needs [ "split" ]
            )

        let! schedule = script<Schedule> "schedule" "schedule" {| plans = plans |}

        let! build =
            loop<WaveResult>
                "build"
                maxWaves
                (fun iteration previous ->
                    steps {
                        let! wave =
                            script<Pick>
                                "pick"
                                "pick"
                                {|
                                    waves = schedule.Waves
                                    iteration = iteration
                                    failed = previous.Failed
                                |}

                        let! units =
                            fanOut "units" wave.Units (fun u _ -> buildUnit u)
                            |> isolatedWith "lane" {| land = "lane"; prefix = "stack" |} (Some "implementer") true
                            |> concurrently concurrency
                            |> joinAll

                        let! counted =
                            script<Tally>
                                "tally"
                                "tally"
                                {|
                                    units = wave.Units
                                    results = units
                                    skipped = wave.Skipped
                                    failed = previous.Failed
                                |}

                        return
                            {
                                Last = wave.Last
                                Failed = counted.Failed
                            }
                    })
                (fun r -> r.Last)
            |> needs [ "split-commit" ]
            |> whenever (schedule.Count >. lit 0)

        let! stack =
            run "stack" $"bun scripts/stack-tasks.ts stack {inputs.Base}"
            |> needs [ "build" ]

        return
            {|
                prs = stack.Stdout
                failed = build.Failed
                waves = schedule.Waves
            |}
    }
