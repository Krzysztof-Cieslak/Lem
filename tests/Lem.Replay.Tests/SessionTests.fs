/// Recorded CodeAct sessions replay exactly: both action surfaces, a kernel through the shell, cells'
/// texts, steering, interrupts (a cell stopped, a cell killed), questions answered into the next turn, model
/// retries, and a host stopped mid-cell whose turn people decide about after a restart.
module Lem.Replay.Tests.SessionTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Models
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Prompt
open Lem.CodeAct
open Lem.Replay
open Lem.Replay.Tests.Support
open Lem.Replay.Tests.Harness

/// Fails unless a turn completed.
let completed (ending: TurnEnd) =
    match ending with
    | TurnEnd.Completed _ -> ()
    | other -> failtest $"the turn did not complete: {other}"

let hybrid = [ "agent.actionSurface", Json.String "hybrid" ]

/// Waits until a cell wrote `started.txt`.
let started (f: Fixture) : Task =
    task {
        let deadline = DateTime.UtcNow.AddSeconds 30.0
        let mutable found = false

        while not found do
            match! f.Fs.FsRead.Stat (file "started.txt") CancellationToken.None with
            | Ok _ -> found <- true
            | Error _ ->
                if DateTime.UtcNow > deadline then
                    failtest "the cell did not start"

                do! Task.Delay 10
    }

/// A cells-only turn: cells write, read and run a command, and one finishes.
let cellsOnly (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell
                    "// intent: write\ncall w = fs.write [\"notes.md\", \"# Notes\\nfirst\\n\"]\nprint wrote the notes\ncall r = shell.run [\"make test\"]\nr"
                Say.cell "// intent: read\ncall n = fs.read [\"notes.md\"]\nn"
                Say.finish "Wrote the notes"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Write the notes"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// A cell writes a file from its texts (T140), bound in the kernel before the code runs; a later cell
/// binds one again.
let withTexts (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cellWith
                    "// intent: write the notes\ncall w = fs.write [\"notes.md\", \"$notes\"]\nprint wrote the notes"
                    [
                        "notes", "# Notes\n\nRun ``lem run`` with `--json`: ${x}\n"
                        "message", "Add notes"
                    ]
                Say.cellWith "// intent: the message\nmessage" [ "message", "Add the `notes`" ]
                Say.finish "Wrote the notes"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Write the notes"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// Text no receipt shows by chance, longer than the retyped-text hint's threshold.
let private longNotes =
    [
        for i in 1..6 -> $"Note {i}: the retry loop in src/Retry.fs waits {i * 100} ms before attempt {i + 1}."
    ]
    |> String.concat "\n"

/// Cells that retype what an earlier receipt showed (T146b): an edit's old text, which is not counted
/// (T154), and a copy beside an edit, which is.
let retyping (f: Fixture) : Task<string> =
    task {
        f.Fs.AddText(file "notes.md", longNotes + "\n")
        let old = Json.quote longNotes

        f.Model.AddAll
            [
                Say.cell $"// intent: look at the notes\nvalue {old}"
                Say.cell
                    $"// intent: shorten them\ncall e = fs.edit [\"notes.md\", {{\"old\": {old}, \"new\": \"Notes.\"}}]\ne"
                Say.cell $"// intent: keep a copy\nlet copy = {old}\nprint copied"
                Say.finish "Shortened the notes"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Shorten the notes"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// A hybrid turn: direct tools read, edit and run a command; a cell reads back and one finishes.
let hybridTurn (f: Fixture) : Task<string> =
    task {
        f.Fs.AddText(file "notes.md", "# Notes\nfirst\n")

        f.Model.AddAll
            [
                Say.tool "read" [ "path", Json.String "notes.md" ]
                Say.tool
                    "edit"
                    [
                        "path", Json.String "notes.md"
                        "old", Json.String "first"
                        "new", Json.String "first\nsecond"
                    ]
                Say.tool "bash" [ "command", Json.String "make test" ]
                Say.cell "// intent: read it back\ncall n = fs.read [\"notes.md\"]\nprint checked\nn"
                Say.finish "Added a line"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Add a line to the notes"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// Anchored edits (T204a): a cell reads a range and replaces its lines, another edits by text and
/// ends with the result; a range gone stale fails; hybrid's `edit` runs through the same binding.
let anchored (f: Fixture) : Task<string> =
    task {
        f.Fs.AddText(file "notes.md", "# Notes\nfirst\nsecond\nthird\n")

        f.Model.AddAll
            [
                Say.cell "// intent: read two lines\ncall r = fs.read [\"notes.md\", {\"lines\": [2, 3]}]\nr"
                Say.cell
                    "// intent: replace them\ncall e = fs.editRange [{\"path\": \"notes.md\", \"start\": 2, \"end\": 3, \"text\": \"first\\nsecond\\n\", \"digest\": \"sha256:0000000000000000000000000000000000000000000000000000000000000000\", \"lines\": 4}, \"1st\\n2nd\"]\ne"
                Say.cell
                    "// intent: edit by text\ncall e = fs.edit [\"notes.md\", [{\"old\": \"# Notes\", \"new\": \"# All notes\"}, {\"old\": \"third\", \"new\": \"3rd\"}]]\ne"
                Say.cell
                    "// intent: a stale range\ncall e = fs.editRange [{\"path\": \"notes.md\", \"start\": 2, \"end\": 3, \"text\": \"first\\nsecond\\n\", \"digest\": \"sha256:0000000000000000000000000000000000000000000000000000000000000000\", \"lines\": 4}, \"x\"]\ne"
                Say.tool
                    "edit"
                    [
                        "path", Json.String "notes.md"
                        "old", Json.String "3rd"
                        "new", Json.String "3rd\nfourth"
                    ]
                Say.finish "Edited the notes"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Edit the notes"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// Commands: `grep -rn retry .` finds line 2 of notes.md; the others run.
let searches (command: Lem.Effects.Command) (token: CancellationToken) : Task<Result<Output, ShellError>> =
    match command.Spec.Program with
    | Program.Script "grep -rn retry ." ->
        Task.FromResult(Ok(Lem.Effects.Fakes.ScriptedShell.output 0 "./notes.md:2:retry(3)\n" ""))
    | _ -> ran command token

/// T148: `make log` prints about 63,000 characters, more than receipts show and than a command's
/// result kept before, far less than it keeps now.
let longLog =
    List.init 3000 (fun i -> $"line {i:D4} abcdefghij\n") |> String.concat ""

let logs (command: Lem.Effects.Command) (token: CancellationToken) : Task<Result<Output, ShellError>> =
    match command.Spec.Program with
    | Program.Script "make log" -> Task.FromResult(Ok(Lem.Effects.Fakes.ScriptedShell.output 0 longLog ""))
    | _ -> ran command token

/// A long log through `bash` and through a cell: receipts cut it and store all of it (blob puts the
/// recording journals), the cell's result keeps it whole.
let longOutput (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.tool "bash" [ "command", Json.String "make log" ]
                Say.cell "// intent: the same, as a value\ncall r = shell.run [\"make log\"]\nr"
                Say.finish "Logged"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Log"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// The hands' shell with `watch`: it prints a line, then nothing until it is killed; what it printed
/// before it died comes after.
let watching (inner: Shell) : Shell =
    let watch () : Proc =
        let killed =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let reads = ref 0

        {
            Pid = 4242
            Write = fun _ _ -> Task.FromResult()
            CloseStdin = fun () -> Task.FromResult()
            Read =
                fun cancellation ->
                    task {
                        reads.Value <- reads.Value + 1

                        match reads.Value with
                        | 1 -> return Some(Stdout(Text.Encoding.UTF8.GetBytes "watching\n"))
                        | 2 ->
                            do! killed.Task.WaitAsync cancellation
                            return Some(Stdout(Text.Encoding.UTF8.GetBytes "stopped\n"))
                        | 3 when killed.Task.IsCompleted -> return Some(Stdout(Text.Encoding.UTF8.GetBytes "stopped\n"))
                        | _ -> return None
                    }
            Wait =
                fun cancellation ->
                    task {
                        do! killed.Task.WaitAsync cancellation
                        return 137
                    }
            Kill =
                fun () ->
                    killed.TrySetResult() |> ignore
                    Task.FromResult()
        }

    { inner with
        Spawn =
            fun spec cancellation ->
                match spec.Program with
                | Program.Script "watch" -> Task.FromResult(Ok(watch ()))
                | _ -> inner.Spawn spec cancellation
    }

/// T142: a command cut at its timeout keeps what it printed; a plain search's lines come back as
/// matches (checked against the file, through envd's recorded file operations), from `bash` and from a
/// cell, and a cell edits one by range.
let searched (f: Fixture) : Task<string> =
    task {
        let notes = "# Notes\nretry(3)\n"
        f.Fs.AddText(file "notes.md", notes)

        let range =
            Json.serialize (
                Json.Object
                    [
                        "path", Json.String "notes.md"
                        "start", Json.int 2
                        "end", Json.int 2
                        "text", Json.String "retry(3)\n"
                        "digest", Json.String(string (Lem.Store.BlobHash.ofBytes (Text.Encoding.UTF8.GetBytes notes)))
                        "lines", Json.int 2
                    ]
            )

        f.Model.AddAll
            [
                Say.cell "// intent: watch a while\ncall w = shell.run [\"watch\", {\"timeoutMs\": 200}]\nw"
                Say.tool "bash" [ "command", Json.String "grep -rn retry ." ]
                Say.cell "// intent: find it\ncall g = shell.run [\"grep -rn retry .\"]\ng"
                Say.cell $"// intent: change it\ncall e = fs.editRange [{range}, \"retry(5)\"]\ne"
                Say.finish "Retried five times"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Retry five times"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// A steer sent while the model answers reaches it at the next step boundary.
let steered (f: Fixture) : Task<string> =
    task {
        let hold = f.Model.Hold 2

        f.Model.AddAll
            [
                Say.cell "// intent: one\nprint one"
                Say.cell "// intent: two\nprint two"
                Say.finish "Done with both"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Count"
        do! f.Model.Asked(2).WaitAsync(TimeSpan.FromSeconds 30.0)
        do! prompt f "s1" "p2" "Also say three"
        hold.SetResult()
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// An interrupt stops a running cell; the kernel and its names live on into the next turn.
let interrupted (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell "// intent: wait\nlet x = 1\ncall w = fs.write [\"started.txt\", \"\"]\nsleep"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Wait"
        do! started f
        let! _ = send f "s1" "stop" Command.Interrupt
        let! ending = ended f "s1" 1
        Expect.equal ending TurnEnd.Interrupted "interrupted"

        f.Model.AddAll [ Say.cell "// intent: check\nx"; Say.finish "x is still there" ]
        do! prompt f "s1" "p2" "Go on"
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

/// A cell that cannot be interrupted is killed; the next cell starts a new kernel.
let killed (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell "// intent: spin\nlet y = 2\ncall w = fs.write [\"started.txt\", \"\"]\nspin"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Spin"
        do! started f
        let! _ = send f "s1" "stop" Command.Interrupt
        let! ending = ended f "s1" 1
        Expect.equal ending TurnEnd.Interrupted "interrupted"

        f.Model.AddAll [ Say.cell "// intent: check\ny"; Say.finish "y is gone" ]
        do! prompt f "s1" "p2" "Go on"
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

/// A ledger the session's hands reach (T301e), answering from what it is asked: the recording journals its
/// answers (`Ledger.Call`), and replay answers from the journal with no ledger at all.
let recordedLedger: LedgerHands<HandsEnv> =
    {
        Enabled = true
        Call =
            fun caller call ->
                match call with
                | LedgerCall.Open request
                | LedgerCall.Ask request ->
                    let record: Lem.Ledger.DecisionRecord =
                        {
                            Id = Lem.Ledger.Hash.decisionId request.Scope request.Key
                            Opening =
                                {
                                    Key = request.Key
                                    Question = request.Question
                                    Context = request.Context
                                    Response = request.Response
                                    Scope = request.Scope
                                    Anchors = request.Anchors
                                    By = caller.Actor
                                    Origin = request.Origin
                                }
                            Scope = request.Scope
                            Options = request.Options
                            Criteria = request.Criteria
                            Suggestions = []
                            Findings = []
                            Status = Lem.Ledger.DecisionStatus.Open
                            Settlement = None
                            SettledSeq = None
                            Why = None
                            Drafts = []
                            AdoptedDraft = None
                            SupersededBy = None
                            Anchors = request.Anchors
                            Lost = []
                            Conflict = []
                        }

                    EffResult.ok (LedgerReply.Decision record)
                | _ -> EffResult.ok (LedgerReply.Decisions { Decisions = [] })
    }

/// A cell opens a decision and asks another: the turn ends waiting for the asked one.
let ledgered (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell (
                    "// intent: record and ask\n"
                    + "call o = ledger.open [{\"key\":\"a\",\"question\":\"Which cache?\",\"response\":\"text\"}]\n"
                    + "call d = ledger.ask [{\"key\":\"b\",\"question\":\"Which database?\",\"response\":\"text\"}]\n"
                    + "d"
                )
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Decide"
        let! ending = ended f "s1" 1

        let asked =
            Lem.Ledger.Hash.decisionId (Lem.Ledger.Scope.Session "s1") (Lem.Ledger.Key "b")

        Expect.equal
            ending
            (TurnEnd.Completed(TurnResult.NeedInput [ Lem.Ledger.DecisionRequest.id asked ]))
            "waits for the asked decision"

        return "s1"
    }

/// A text-only reply's question as a decision (T301g, `codeact.questions = decision`): the turn ends waiting
/// for its `decision/<id>` request.
let decisionQuestion (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll [ Say.text "Which database should I use?" ]
        do! start f "s1"
        do! prompt f "s1" "p1" "Set up the database"
        let! ending = ended f "s1" 1

        match ending with
        | TurnEnd.Completed(TurnResult.NeedInput [ id ]) -> Expect.stringStarts id "decision/" "a decision"
        | other -> failtest $"{other}"

        return "s1"
    }

/// Text replies: a nudge, then a question whose answer starts the next turn.
let questioned (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll [ Say.text "Which file?"; Say.text "Which file should I change?" ]
        do! start f "s1"
        do! prompt f "s1" "p1" "Change the file"
        let! ending = ended f "s1" 1
        Expect.equal ending (TurnEnd.Completed(TurnResult.NeedInput [ "q-1-2" ])) "a question"
        f.Model.AddAll [ Say.finish "Changed it" ]
        let! _ = send f "s1" "answer" (Command.Answer("q-1-2", Json.String "greeting.txt"))
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

/// A turn with a time budget of 3 seconds (T155): the model is told, a cell that waits is stopped at the
/// least a cell may run, and the next boundary finds the time up and asks; the answer's turn has the
/// whole budget again.
let timed (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll [ Say.cell "// intent: wait\nsleep" ]
        do! start f "s1"
        do! prompt f "s1" "p1" "Wait"
        let! ending = ended f "s1" 1
        Expect.equal ending (TurnEnd.Completed(TurnResult.NeedInput [ "q-1-2" ])) "time up: a question"
        f.Model.AddAll [ Say.finish "Went on" ]
        let! _ = send f "s1" "answer" (Command.Answer("q-1-2", Json.String "go on"))
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

/// A cell's wall time (T304k) on the hands' fake clock, around a call that waits in the guard (a person
/// asked) while the clock moves by `advance`: the call entering the guard cancels the wall clock's
/// delay, and replay cancels it at the same place, since the delays and readings it decides from are
/// journaled. `code` runs after the call; with `after`, once the call wrote its file, the clock moves on
/// by it, then by the grace the cell gets to answer on its own (`CellWall.GraceMs`; as `interrupted`,
/// the cell then waits in the kernel).
let guardWait
    (clock: Lem.Effects.Fakes.FakeClock)
    (asked: TaskCompletionSource)
    (approved: TaskCompletionSource)
    (advance: TimeSpan)
    (after: TimeSpan option)
    (code: string)
    (f: Fixture)
    : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell $"// intent: write after approval\ncall w = fs.write [\"a.txt\", \"hi\"]\n{code}"
                Say.finish "Wrote it"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Write it"
        do! asked.Task.WaitAsync(TimeSpan.FromSeconds 30.0)
        clock.Advance advance
        approved.SetResult()

        match after with
        | Some more ->
            let deadline = DateTime.UtcNow.AddSeconds 30.0
            let mutable written = false

            // The call wrote its file, and the wall clock waits for what is left of its time: that delay,
            // not any other (another flow's delay would let the clock move on before it is armed).
            while not written || not (clock.Waits more) do
                if DateTime.UtcNow > deadline then
                    failtest "the call did not end"

                let! stat = f.Fs.FsRead.Stat (file "a.txt") CancellationToken.None
                written <- stat.IsOk
                do! Task.Delay 10

            clock.Advance more

            // The wall time ran out: the grace the cell gets to answer on its own, once it is armed.
            let grace = TimeSpan.FromMilliseconds(float CellWall.GraceMs)

            while not (clock.Waits grace) do
                if DateTime.UtcNow > deadline then
                    failtest "the wall clock did not wait for the cell's answer"

                do! Task.Delay 10

            clock.Advance grace
        | None -> ()

        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// Retryable model errors are retried after a delay.
let retried (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.failed (
                    ChatError.RateLimited
                        {
                            RetryAfter = None
                            Message = "slow down"
                        }
                )
                Say.failed (ChatError.Overloaded { RetryAfter = None; Message = "busy" })
                Say.finish "Done"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Do it"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// A turn that ends on a reply refused every time it was asked for (T150), its cut call answered and
/// never run; then a turn whose refused reply is answered when asked for again.
let refused (f: Fixture) : Task<string> =
    task {
        let cut =
            Reply.Parts(
                [
                    Say.call "cell" (Json.Object [ "code", Json.String "// intent: look\nprint" ])
                ],
                StopReason.Refusal
            )

        f.Model.AddAll
            [
                cut
                cut
                cut
                Reply.Parts([ Part.text "No." ], StopReason.ContentFilter)
                Say.finish "Done"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Crack the hash"

        match! ended f "s1" 1 with
        | TurnEnd.Failed reason -> Expect.equal reason "the model refused to answer" "refused"
        | other -> failtest $"{other}"

        do! prompt f "s1" "p2" "Say hello"
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

/// Commands that hang until cancelled the first time `deploy` runs (a host that stops mid-command).
let hangsOnce () : (Lem.Effects.Command -> CancellationToken -> Task<Result<Output, ShellError>>) * Task =
    let deploying =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let deploys = ref 0

    let run (command: Lem.Effects.Command) (token: CancellationToken) =
        task {
            let first =
                lock deploying (fun () ->
                    deploys.Value <- deploys.Value + 1
                    deploys.Value = 1)

            if first then
                deploying.TrySetResult() |> ignore
                let never = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                use _ = token.Register(fun () -> never.TrySetCanceled token |> ignore)
                do! never.Task

            return! ran command token
        }

    run, deploying.Task

/// The host stops mid-cell (in a command); a new host recovers the turn, which pauses on a decision; the
/// answer (`rerun`) runs the cell again and the turn finishes; a later turn reads the value back.
let recovered (f: Fixture) (deploying: Task) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell
                    "// intent: deploy\ncall w = fs.write [\"site.txt\", \"v2\"]\ncall r = shell.run [\"deploy\"]\nr"
                Say.finish "Deployed"
                Say.cell "// intent: read it back\ncall v = recall [\"call-1\"]\nv"
                Say.finish "Read"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Deploy"
        do! deploying.WaitAsync(TimeSpan.FromSeconds 30.0)
        do! restart f
        let! decision = opened f "s1" "unknown-t1-s1-1"
        Expect.equal decision.Request.Kind "decision.outcomeUnknown" "a decision"

        let! _ =
            send
                f
                "s1"
                "a1"
                (Command.Answer(
                    "unknown-t1-s1-1",
                    RequestKind.answer
                        Recovery.kind
                        {
                            Option = "rerun"
                            Note = Some "try again"
                        }
                ))

        let! ending = ended f "s1" 1
        completed ending
        do! prompt f "s1" "p2" "Read it back"
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

/// Commands: `wait` waits until it is cancelled; the others run.
let waitsForCancel (command: Lem.Effects.Command) (token: CancellationToken) : Task<Result<Output, ShellError>> =
    match command.Spec.Program with
    | Program.Script "wait" ->
        task {
            let never = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            use _ = token.Register(fun () -> never.TrySetCanceled token |> ignore)
            do! never.Task
            return! ran command token
        }
    | _ -> ran command token

/// A cell's commands share its timeout (T141): the first is cut at it (its timer fires), and the
/// next is refused, from the times the hands' clock gave.
let sharedTimeout (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell "// intent: wait\ncall a = shell.run [\"wait\"]\ncall b = shell.run [\"echo after\"]"
                Say.finish "Stopped"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Wait"
        let! ending = ended f "s1" 1
        completed ending
        return "s1"
    }

/// A model with a 20000-token window: compaction starts at 16000.
let catalog (reference: ModelRef) : ModelInfo option =
    Some(ModelInfo.create reference { Context = 20000; Output = 4096 })

/// A session that compacts three ways (spec §5): turn 1 prepares a summary beside a cell, when the
/// reply's prompt reached the threshold; in turn 2 a cell asks to compact (`history.compact`), then a
/// request overflows and is compacted and sent again.
let compacting (f: Fixture) : Task<string> =
    task {
        f.Model.AddAll
            [
                Say.cell "// intent: one\nprint one"
                Say.sized 17000 (Say.cell "// intent: two\ncall w = fs.write [\"count.txt\", \"2\"]\nprint two")
                Say.text "Summary: counted to two in count.txt."
                Say.finish "Counted"
                Say.cell "// intent: compact\ncall r = history.compact [\"the count\"]\nr"
                Say.text "Summary: counted to two; asked to compact."
                Say.cell "// intent: three\nprint three"
                Say.failed (
                    ChatError.ContextOverflow
                        {
                            Tokens = Some 21000
                            Limit = Some 20000
                            Message = "too long"
                        }
                )
                Say.text "Summary: counted to three."
                Say.finish "Counted on"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Count the sheep"
        let! ending = ended f "s1" 1
        completed ending
        do! prompt f "s1" "p2" "Count on"
        let! ending = ended f "s1" 2
        completed ending
        return "s1"
    }

[<Tests>]
let tests =
    testList
        "recorded sessions replay"
        [
            recordsAndReplays "a cells-only turn" (fun () -> create []) cellsOnly (fun f report ->
                Expect.equal report.Turns 1 "one turn"
                Expect.equal report.Requests f.Model.Requests.Length "every request")

            recordsAndReplays "a hybrid turn" (fun () -> create hybrid) hybridTurn (fun f report ->
                Expect.equal report.Requests f.Model.Requests.Length "every request")

            recordsAndReplays "cells with texts, bound before they run" (fun () -> create []) withTexts (fun f report ->
                Expect.equal report.Requests f.Model.Requests.Length "every request")

            recordsAndReplays
                "anchored edits: a ranged read, edits by range and by text"
                (fun () -> create hybrid)
                anchored
                (fun f report ->
                    Expect.equal report.Requests f.Model.Requests.Length "every request"

                    match (f.Fs.FsRead.ReadFile (file "notes.md") CancellationToken.None).Result with
                    | Ok bytes ->
                        Expect.equal
                            (System.Text.Encoding.UTF8.GetString bytes)
                            "# All notes\n1st\n2nd\n3rd\nfourth\n"
                            "edited"
                    | Error e -> failtest (string e))

            recordsAndReplays
                "a command cut at its timeout keeps its output; a search's matches, edited by range"
                (fun () ->
                    createGuarded hybrid searches (Inherit []) None (fun _ _ _ hands ->
                        Eff.ret
                            { hands with
                                Env =
                                    { hands.Env with
                                        Shell = watching hands.Env.Shell
                                    }
                            }))
                searched
                (fun f report ->
                    Expect.equal report.Requests f.Model.Requests.Length "every request"

                    let receipts =
                        f.Store.Events(ContextLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode ContextLog.schema)
                        |> List.choose (fun (r: Lem.Machines.Host.Recorded<ContextEvent>) ->
                            match r.Event with
                            | ContextEvent.Returned receipt ->
                                Some(receipt.Pieces |> List.map Piece.render |> String.concat "\n")
                            | _ -> None)

                    match receipts with
                    | cut :: bash :: cell :: _ ->
                        Expect.stringContains cut "timed out (killed)\nwatching\nstopped" "what it printed, to its end"
                        Expect.stringContains bash "[1 match, each checked against its file" "bash's matches"
                        Expect.stringContains cell "[1 match, each a line checked against its file" "the cell's"
                    | other -> failtest $"{other}"

                    match (f.Fs.FsRead.ReadFile (file "notes.md") CancellationToken.None).Result with
                    | Ok bytes -> Expect.equal (Text.Encoding.UTF8.GetString bytes) "# Notes\nretry(5)\n" "edited"
                    | Error e -> failtest (string e))

            recordsAndReplays
                "a long log: whole in the result, cut and stored in receipts (T148)"
                (fun () -> createWith hybrid logs (Inherit []))
                longOutput
                (fun f report ->
                    Expect.equal report.Requests f.Model.Requests.Length "every request"

                    let receipts =
                        f.Store.Events(ContextLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode ContextLog.schema)
                        |> List.choose (fun (r: Lem.Machines.Host.Recorded<ContextEvent>) ->
                            match r.Event with
                            | ContextEvent.Returned receipt ->
                                Some(receipt.Pieces |> List.map Piece.render |> String.concat "\n")
                            | _ -> None)

                    match receipts with
                    | bash :: cell :: _ ->
                        for shown in [ bash; cell ] do
                            Expect.stringContains shown "characters omitted; all of it: " "cut, saying where"
                            Expect.isFalse (shown.Contains "line 1500") "not the middle"
                            Expect.isFalse (shown.Contains "stdout was cut") "the result itself was whole"
                    | other -> failtest $"{other}")

            recordsAndReplays "a steer delivered at the next boundary" (fun () -> create []) steered ignore2

            recordsAndReplays
                "an interrupted cell; the kernel lives on"
                (fun () -> create [])
                interrupted
                (fun _ report -> Expect.equal report.Turns 2 "two turns")

            recordsAndReplays "a killed cell; a new kernel" (fun () -> create []) killed ignore2

            recordsAndReplays "a question answered into the next turn" (fun () -> create []) questioned ignore2

            recordsAndReplays
                "ledger.open and ledger.ask answered as recorded, without a ledger; ask ends the turn the same"
                (fun () ->
                    createGuarded [] ran (Inherit []) None (fun _ _ _ hands ->
                        Eff.ret { hands with Ledger = recordedLedger }))
                ledgered
                (fun f report ->
                    let calls =
                        f.Store.Events(JournalLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode JournalLog.schema)
                        |> List.collect (fun r ->
                            match r.Event with
                            | JournalEvent.Recorded(_, entries) -> entries
                            | _ -> [])
                        |> List.filter (fun e -> (string e).Contains Ops.LedgerCall)

                    Expect.isNonEmpty calls "the ledger's answers are journaled"
                    Expect.equal report.Turns 1 "one turn"
                    Expect.equal report.Requests f.Model.Requests.Length "every request")

            recordsAndReplays
                "the agent's question as a decision, answered as recorded without a ledger"
                (fun () ->
                    createGuarded
                        [ "codeact.policy.textOnly", Json.String "ask" ]
                        ran
                        (Inherit [])
                        None
                        (fun _ _ _ hands -> Eff.ret { hands with Ledger = recordedLedger }))
                decisionQuestion
                (fun f report ->
                    let calls =
                        f.Store.Events(JournalLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode JournalLog.schema)
                        |> List.collect (fun r ->
                            match r.Event with
                            | JournalEvent.Recorded(_, entries) -> entries
                            | _ -> [])
                        |> List.filter (fun e -> (string e).Contains Ops.LedgerCall)

                    Expect.equal calls.Length 1 "the question's ledger call is journaled"
                    Expect.equal report.Turns 1 "one turn")

            recordsAndReplays "model errors retried after a delay" (fun () -> create []) retried ignore2

            recordsAndReplays
                "retyped-text hints: none for an edit's old text, one for a copy"
                (fun () -> create [])
                retyping
                (fun f _ ->
                    let hinted =
                        f.Store.Events(ContextLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode ContextLog.schema)
                        |> List.choose (fun (r: Lem.Machines.Host.Recorded<ContextEvent>) ->
                            match r.Event with
                            | ContextEvent.Returned receipt ->
                                Some(
                                    receipt.Pieces
                                    |> List.exists (fun p ->
                                        match p with
                                        | Piece.Text t -> t.StartsWith "[Hint: this cell retyped"
                                        | _ -> false)
                                )
                            | _ -> None)

                    Expect.equal hinted [ false; false; true; false ] "only the copy")

            recordsAndReplays
                "a time budget: told at each step, a cell capped, the turn stopped when it is up"
                (fun () -> create [ "codeact.budget.seconds", Json.int 3 ])
                timed
                (fun f report ->
                    Expect.equal report.Requests f.Model.Requests.Length "every request"

                    let texts =
                        f.Model.Requests
                        |> List.map (fun request ->
                            request.Messages
                            |> List.collect _.Parts
                            |> List.choose (fun part ->
                                match part with
                                | Part.Text text -> Some text.Text
                                | Part.ToolResult result ->
                                    Some(
                                        result.Content
                                        |> List.choose (fun content ->
                                            match content with
                                            | ToolContent.Text text -> Some text
                                            | _ -> None)
                                        |> String.concat "\n"
                                    )
                                | _ -> None)
                            |> String.concat "\n")

                    match texts with
                    | [ first; second ] ->
                        Expect.stringContains first "[Time: this turn has a time budget of 3 s" "told"
                        Expect.stringContains second "cut to fit the turn's time budget" "the cell capped"

                        Expect.stringContains
                            second
                            "[Time: this turn has a time budget of 3 s"
                            "the whole budget again"
                    | other -> failtest $"{other.Length} requests")

            for wallMs, advance, after, code, stopped, name in
                [
                    1000,
                    6.0,
                    None,
                    "w",
                    false,
                    "a cell's wall time on a fake clock: a wait in the guard longer than a slice does not count (T304k)"
                    3000,
                    2.0,
                    Some(TimeSpan.FromSeconds 1.0),
                    "sleep",
                    true,
                    "a cell's wall time on a fake clock: a wait in the guard shorter than a slice counts, and the cell is stopped (T304k)"
                ] do
                let clock = Lem.Effects.Fakes.FakeClock.Create()
                let asked = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let approved =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                recordsAndReplays
                    name
                    (fun () ->
                        createGuarded
                            [ "codeact.cell.wallMs", Json.int wallMs ]
                            ran
                            (Inherit [])
                            None
                            (fun _ _ _ hands ->
                                Eff.ret
                                    { hands with
                                        Env = { hands.Env with Clock = clock.Clock }
                                        Guard =
                                            fun call ->
                                                fun env ->
                                                    task {
                                                        if call.Binding = "fs.write" then
                                                            asked.TrySetResult() |> ignore
                                                            do! approved.Task.WaitAsync(env.Scope.Cancellation)

                                                        return! hands.Guard call env
                                                    }
                                    }))
                    (guardWait clock asked approved (TimeSpan.FromSeconds advance) after code)
                    (fun f _ ->
                        let receipts =
                            f.Store.Events(ContextLog.stream "s1")
                            |> List.map (Lem.Store.EventLog.decode ContextLog.schema)
                            |> List.choose (fun (r: Lem.Machines.Host.Recorded<ContextEvent>) ->
                                match r.Event with
                                | ContextEvent.Returned receipt -> Some receipt
                                | _ -> None)

                        match receipts with
                        | first :: _ ->
                            let shown = first.Pieces |> List.map Piece.render |> String.concat "\n"
                            Expect.equal first.IsError stopped shown
                            Expect.equal (shown.Contains "wall time") stopped "stopped at its wall time, or not"
                        | [] -> failtest "no receipt"

                        Expect.isTrue (clock.Elapsed > TimeSpan.FromSeconds 1.0) "the clock passed the wall time")

            recordsAndReplays
                "a refused reply is asked for again, then ends its turn; the next turn's is answered"
                (fun () -> create [])
                refused
                (fun _ report -> Expect.equal report.Turns 2 "two turns")

            recordsAndReplays
                "a cell's commands share its timeout: one cut at it, the next refused"
                (fun () -> createWith [ "codeact.cell.timeoutMs", Json.int 300 ] waitsForCancel (Inherit []))
                sharedTimeout
                (fun f _ ->
                    let receipts =
                        f.Store.Events(ContextLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode ContextLog.schema)
                        |> List.choose (fun (r: Lem.Machines.Host.Recorded<ContextEvent>) ->
                            match r.Event with
                            | ContextEvent.Returned receipt -> Some receipt
                            | _ -> None)

                    let shown = receipts.Head.Pieces |> List.map Piece.render |> String.concat "\n"
                    Expect.stringContains shown "already ran for its whole timeout (300 ms)" "the next refused"
                    Expect.stringContains shown "Not assigned (the cell stopped first): b" "b never assigned")

            recordsAndReplays
                "hands in a sandbox: the prompt describes it, and replay renders it again"
                (fun () ->
                    createGuarded [] ran (Inherit []) None (fun _ _ _ hands ->
                        Eff.ret
                            { hands with
                                Sandbox =
                                    Some
                                        {
                                            Workspace = hands.Workspace
                                            WorkspaceAccess = Lem.Sdk.WorkspaceAccess.ReadWrite
                                            Writable = []
                                            Readable = []
                                            Protected = [ Lem.Sdk.SandboxPath.under hands.Workspace ".git/config" ]
                                            Denied = []
                                            Temp = None
                                            Network = Lem.Sdk.NetworkAccess.Denied
                                        }
                            }))
                cellsOnly
                (fun f report ->
                    Expect.equal report.Requests f.Model.Requests.Length "every request"

                    let system =
                        f.Model.Requests.Head.System
                        |> List.choose (fun part ->
                            match part with
                            | Part.Text text -> Some text.Text
                            | _ -> None)
                        |> String.concat "\n"

                    Expect.stringContains system "There is no network" "the sandbox, described")

            recordsAndReplays
                "compaction: in the background, asked for by a cell, and after an overflow"
                (fun () -> createIn catalog [] ran (Inherit []) None (fun _ _ _ hands -> Eff.ret hands))
                compacting
                (fun f report ->
                    let collapses =
                        f.Store.Events(ContextLog.stream "s1")
                        |> List.map (Lem.Store.EventLog.decode ContextLog.schema)
                        |> List.filter (fun (r: Lem.Machines.Host.Recorded<ContextEvent>) -> r.Event.IsCollapsed)

                    Expect.equal collapses.Length 3 "three collapses"
                    Expect.equal report.Requests f.Model.Requests.Length "every request, the summaries too"
                    Expect.equal report.Turns 2 "two turns")

            testTask "a host stopped mid-cell, a decision, a rerun and recall" {
                let commands, deploying = hangsOnce ()
                let f = createWith [] commands (Inherit [])

                try
                    let! session = (recovered f deploying).WaitAsync(TimeSpan.FromSeconds 120.0)
                    do! close f
                    let! report = replay f.Recording session
                    dump f session report
                    expectMatched report
                    Expect.equal report.Segments 2 "two host processes"
                    Expect.equal report.Turns 3 "a turn, its recovery, another turn"
                finally
                    (f :> IDisposable).Dispose()
            }
        ]
