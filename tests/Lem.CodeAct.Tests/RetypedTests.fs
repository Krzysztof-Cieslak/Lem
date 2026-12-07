/// The retyped-text hint (T146b, T154): the detector on its own (thresholds, names, sources the kernel no
/// longer holds, content exclusions, the old texts of edits left out, bounded work), and turns on the
/// session host where a cell retypes what an earlier receipt showed.
module Lem.CodeAct.Tests.RetypedTests

open System
open System.Diagnostics
open System.Text
open Expecto
open Lem.Contracts
open Lem.Machines
open Lem.Models
open Lem.Prompt
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private q (text: string) = Json.quote text

/// Text no earlier receipt shows by chance: eight lines of about 80 characters.
let private notes =
    [
        for i in 1..8 ->
            $"Note {i}: the retry loop in src/Retry.fs waits {i * 100} ms before attempt {i + 1} of the upload."
    ]
    |> String.concat "\n"

/// Other text of the same kind.
let private plan =
    [
        for i in 1..6 -> $"Step {i}: move the parser's {i}th case into Parse.fs and keep its {i * 3} tests green."
    ]
    |> String.concat "\n"

/// A receipt of turn 1, step `step`, as a context event: the cell `t1-s<step>-1`, or a direct tool.
let private returned (step: int) (name: string) (restarted: bool) (pieces: Piece list) : ContextEvent =
    ContextEvent.Returned
        {
            Turn = 1
            Step = step
            Call = Some $"c{step}"
            Name = name
            Pieces = pieces
            IsError = false
            Restarted =
                if restarted then
                    Some
                        {
                            Launch = 2
                            Reason = "the previous kernel was killed by the host"
                        }
                else
                    None
            Approvals = []
            Jobs = []
            JobsEnded = []
            Changed = None
            Activity = []
        }

/// A cell's receipt whose value is a string.
let private valueReceipt (step: int) (text: string) : ContextEvent =
    returned
        step
        "cell"
        false
        [
            Piece.Text $"Value of Out[\"t1-s{step}-1\"] (string, {text.Length} chars):\n{text}"
        ]

let private transcriptOf (events: ContextEvent list) : Transcript =
    events
    |> List.indexed
    |> List.fold
        (fun t (i, event) ->
            Transcript.applyContext (EventRef.create (StreamId.create "context" "s1") (int64 (i + 1))) event t)
        Transcript.empty

/// What step `step` of turn 1 sees of these receipts, without exclusions.
let private shownAt (step: int) (events: ContextEvent list) : ShownText list =
    Retyped.shown Exclusions.none (transcriptOf events) 1 step

let private cell (code: string) : CellInput =
    {
        Code = code
        Texts = []
        TimeoutMs = None
    }

let private about (chars: int) = (chars + 5) / 10 * 10

let private named (chars: int) (name: string) =
    $"[Hint: this cell retyped about {about chars} characters that {name} already holds; use that value by name (or the variable that held it) instead of copying its text.]"

let private elsewhere (chars: int) =
    $"[Hint: this cell retyped about {about chars} characters that an earlier result showed; get such text in a cell and keep it in a variable, then use it by name instead of copying it.]"

/// Text of `length` characters that repeats nothing of length 8 or more (a linear congruential walk over
/// letters and spaces), from `seed`.
let private noise (seed: uint32) (length: int) : string =
    let sb = StringBuilder(length)
    let mutable state = seed

    while sb.Length < length do
        state <- state * 1664525u + 1013904223u
        let n = int (state >>> 24) % 27
        sb.Append(if n = 26 then ' ' else char (int 'a' + n)) |> ignore

    sb.ToString()

let private hintOf (receipt: Receipt) : string option =
    match List.tryLast receipt.Pieces with
    | Some(Piece.Text text) when text.StartsWith "[Hint:" -> Some text
    | _ -> None

[<Tests>]
let units =
    testList
        "Retyped-text hint"
        [
            test "a cell retyping a value an earlier receipt showed gets one line naming it, never the text" {
                let shown = shownAt 2 [ valueReceipt 1 notes ]
                let code = $"// intent: keep a copy\nlet copy = {q notes}\nprint copied"

                Expect.equal
                    (Retyped.find Retyped.MinRun shown [ Retyped.unescape code ])
                    {
                        Chars = notes.Length
                        Names = [ "Out[\"t1-s1-1\"]" ]
                        Elsewhere = false
                    }
                    "the escaped literal compares with the text it stands for, exactly"

                let hint = Retyped.hint 200 (cell code) shown
                Expect.equal hint [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ] "one line, naming the value"

                for line in notes.Split '\n' do
                    Expect.isFalse ((Piece.join hint).Contains(line.Substring(0, 20))) "it never quotes the text"

                Expect.equal (Retyped.hint 200 (cell code) shown) hint "the same inputs give the same hint"
            }

            test "texts count as the code does; line endings do not matter" {
                let shown = shownAt 2 [ valueReceipt 1 (notes.Replace("\n", "\r\n")) ]

                let input =
                    {
                        Code = "// intent: write it\ncall w = fs.write [\"copy.txt\", \"$body\"]"
                        Texts = [ "body", notes ]
                        TimeoutMs = None
                    }

                Expect.equal
                    (Retyped.hint 200 input shown)
                    [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ]
                    "a text retyped from a receipt"
            }

            test "below the threshold, short runs, and the slot at 0 give no hint" {
                let shown = shownAt 2 [ valueReceipt 1 notes ]
                let part = notes.Substring(0, 150)
                let code = $"let part = {q part}"

                Expect.equal
                    (Retyped.find Retyped.MinRun shown [ Retyped.unescape code ]).Chars
                    150
                    "150 characters retyped"

                Expect.isEmpty (Retyped.hint 200 (cell code) shown) "under 200: no hint"

                Expect.equal
                    (Retyped.hint 150 (cell code) shown)
                    [ Piece.Text(named 150 "Out[\"t1-s1-1\"]") ]
                    "a threshold of 150 counts them"

                Expect.isEmpty (Retyped.hint 0 (cell $"let all = {q notes}") shown) "0 turns it off"

                // Runs shorter than `MinRun` (ids, paths, command lines) never count, however many.
                let lines = notes.Split '\n'

                let short =
                    lines
                    |> Array.mapi (fun i line -> $"let l{i} = {q (line.Substring(0, 60))}")
                    |> String.concat "\n"

                Expect.equal (Retyped.find Retyped.MinRun shown [ Retyped.unescape short ]).Chars 0 "short runs"
                Expect.isEmpty (Retyped.hint 200 (cell short) shown) "480 characters in runs of 60: no hint"
            }

            test "several values are named, the most retyped first" {
                let shown = shownAt 3 [ valueReceipt 1 notes; valueReceipt 2 plan ]
                let some = notes.Substring(0, 300)
                let code = $"let a = {q some}\nlet b = {q plan}"
                let chars = some.Length + plan.Length

                Expect.equal
                    (Retyped.hint 200 (cell code) shown)
                    [
                        Piece.Text
                            $"[Hint: this cell retyped about {about chars} characters that Out[\"t1-s2-1\"] and Out[\"t1-s1-1\"] already hold; use those values by name (or the variables that held them) instead of copying their text.]"
                    ]
                    "both, the larger first"

                let mixed =
                    shownAt 3 [ valueReceipt 1 notes; returned 2 "bash" false [ Piece.Text plan ] ]

                let both = $"let a = {q notes}\nlet b = {q plan}"

                Expect.equal
                    (Retyped.hint 200 (cell both) mixed)
                    [
                        Piece.Text
                            $"[Hint: this cell retyped about {about (notes.Length + plan.Length)} characters that Out[\"t1-s1-1\"] and an earlier result showed; use values by name (or the variables that held them) instead of copying their text.]"
                    ]
                    "a value and a command's output"

                let many =
                    shownAt
                        6
                        [
                            for step in 1..5 -> valueReceipt step ($"{step}: " + noise (uint32 step) 400)
                        ]

                let all =
                    many
                    |> List.map (fun s -> $"let s{s.Receipt} = {q (s.Text.Substring(s.Text.IndexOf '\n' + 1))}")
                    |> String.concat "\n"

                match Retyped.hint 200 (cell all) many with
                | [ Piece.Text line ] -> Expect.stringContains line "and 2 more already hold" "at most three names"
                | other -> failtest $"{other}"
            }

            test
                "what a cell printed, a direct tool's result, and a value of a kernel since restarted are an earlier result" {
                let code = $"let copy = {q notes}"

                // Printed before the value's label: not the value.
                let printed =
                    shownAt
                        2
                        [
                            returned 1 "cell" false [ Piece.Text(notes + "\nValue of Out[\"t1-s1-1\"] (number): 3") ]
                        ]

                Expect.equal (Retyped.hint 200 (cell code) printed) [ Piece.Text(elsewhere notes.Length) ] "printed"

                // `read`'s file piece: compared without its line numbers.
                let numbered = Receipts.numbered 1 (List.ofArray (notes.Split '\n'))

                let read =
                    shownAt
                        2
                        [
                            returned
                                1
                                "read"
                                false
                                [
                                    Piece.File
                                        {
                                            Path = "notes.txt"
                                            Digest = "sha256:00"
                                            Lines = []
                                            Text = numbered
                                            Shown = None
                                        }
                                ]
                        ]

                Expect.equal (Retyped.hint 200 (cell code) read) [ Piece.Text(elsewhere notes.Length) ] "read"

                // A cell's file value: its lines are the value.
                let fileValue =
                    shownAt
                        2
                        [
                            returned
                                1
                                "cell"
                                false
                                [
                                    Piece.Text "Value of Out[\"t1-s1-1\"] (FileText): notes.txt, 8 lines, sha256:00"
                                    Piece.File
                                        {
                                            Path = "notes.txt"
                                            Digest = "sha256:00"
                                            Lines = []
                                            Text = numbered
                                            Shown = None
                                        }
                                ]
                        ]

                Expect.equal
                    (Retyped.hint 200 (cell code) fileValue)
                    [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ]
                    "a file value"

                // A new kernel after it: the value is gone unless its note says it came back.
                let note (restored: string) =
                    Piece.Text
                        $"[A new kernel started for this cell (the previous kernel was killed by the host): names from earlier cells are gone. The values earlier cells returned are back as {restored}; `lem.recall(id)` gives back others that were kept.]"

                let gone =
                    shownAt
                        3
                        [
                            valueReceipt 1 notes
                            returned 2 "cell" true [ note "Out[\"t1-s0-1\"]"; Piece.Text "(no output)" ]
                        ]

                Expect.equal (Retyped.hint 200 (cell code) gone) [ Piece.Text(elsewhere notes.Length) ] "gone"

                let back =
                    shownAt
                        3
                        [
                            valueReceipt 1 notes
                            returned 2 "cell" true [ note "Out[\"t1-s1-1\"]"; Piece.Text "(no output)" ]
                        ]

                Expect.equal
                    (Retyped.hint 200 (cell code) back)
                    [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ]
                    "restored"

                // The cell itself ran in a new kernel.
                let held = shownAt 2 [ valueReceipt 1 notes ]

                let restarted: KernelRestart =
                    {
                        Launch = 2
                        Reason = "the previous kernel exited"
                    }

                Expect.equal
                    (Retyped.afterRestart (Some restarted) [ note "Out[\"t0-s0-0\"]" ] held
                     |> Retyped.hint 200 (cell code))
                    [ Piece.Text(elsewhere notes.Length) ]
                    "its own kernel is new"

                Expect.equal
                    (Retyped.afterRestart None [ Piece.Text "(no output)" ] held
                     |> Retyped.hint 200 (cell code))
                    [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ]
                    "the same kernel"
            }

            test "a label in printed text names nothing unless it is the receipt's own cell" {
                let shown =
                    shownAt
                        2
                        [
                            returned 1 "cell" false [ Piece.Text("Value of Out[\"t7-s7-7\"] (string):\n" + notes) ]
                        ]

                Expect.equal
                    (Retyped.hint 200 (cell $"let copy = {q notes}") shown)
                    [ Piece.Text(elsewhere notes.Length) ]
                    "another cell's label"
            }

            test "only receipts the cell's prompt showed count: not its own step's, nor excluded files" {
                let events = [ valueReceipt 1 notes ]
                let code = $"let copy = {q notes}"
                Expect.isEmpty (Retyped.hint 200 (cell code) (shownAt 1 events)) "the cell's own step"

                let exclusions =
                    match
                        Exclusions.create
                            [
                                {
                                    Origin = "host"
                                    Patterns = [ "*.env" ]
                                }
                            ]
                    with
                    | Ok e -> e
                    | Error issues -> failtest $"{issues}"

                let read =
                    transcriptOf
                        [
                            returned
                                1
                                "read"
                                false
                                [
                                    Piece.File
                                        {
                                            Path = "prod.env"
                                            Digest = "sha256:00"
                                            Lines = []
                                            Text = notes
                                            Shown = None
                                        }
                                ]
                            returned
                                2
                                "cell"
                                false
                                [
                                    Piece.Quote
                                        {
                                            Text = plan
                                            Sources = [ ContentSource.file "prod.env" ]
                                        }
                                ]
                        ]

                let shown = Retyped.shown exclusions read 1 3
                Expect.isEmpty shown "withheld: nothing to compare"
                Expect.isEmpty (Retyped.hint 200 (cell $"let a = {q notes}\nlet b = {q plan}") shown) "no hint"
            }

            // Harbor (November 29): 84 of the 125 hints were on cells that edit with `fs.edit`, whose `old`
            // texts an edit by text must retype.
            test "an fs.edit change's old text is not counted; retyping elsewhere in the cell still is" {
                let shown = shownAt 3 [ valueReceipt 1 notes; valueReceipt 2 plan ]

                let edit =
                    $"// intent: shorten the notes\nawait lem.fs.edit(\"notes.md\", [{{ old: {q notes}, new: \"Notes: see Retry.fs\" }}])"

                Expect.isEmpty (Retyped.hint 200 (cell edit) shown) "its old text"

                let alsoPlan = edit + $"\nconst copy = {q plan}"

                Expect.equal
                    (Retyped.hint 200 (cell alsoPlan) shown)
                    [ Piece.Text(named plan.Length "Out[\"t1-s2-1\"]") ]
                    "the plan retyped elsewhere: only it counts"

                let inNew =
                    $"await lem.fs.edit(\"notes.md\", {{ old: \"Note 1\", new: {q (plan + notes)} }})"

                Expect.equal
                    (Retyped.find Retyped.MinRun shown (Retyped.probed (cell inNew))).Chars
                    (plan.Length + notes.Length)
                    "a new text is not an old one"

                // The same literal, without an fs.edit call: counted.
                let noEdit = $"const changes = [{{ old: {q notes}, new: \"x\" }}]"

                Expect.equal
                    (Retyped.hint 200 (cell noEdit) shown)
                    [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ]
                    "no edit"

                let range = $"await lem.fs.editRange(r, {q notes})"
                Expect.isNonEmpty (Retyped.hint 200 (cell range) shown) "editRange's text is new text"
            }

            test "an old text given as a cell's text or a name is not counted either" {
                let shown = shownAt 2 [ valueReceipt 1 notes ]

                let byText =
                    {
                        Code = "await lem.fs.edit(\"notes.md\", { old: before, new: \"short\" })"
                        Texts = [ "before", notes ]
                        TimeoutMs = None
                    }

                Expect.isEmpty (Retyped.hint 200 byText shown) "a text given as old"

                Expect.equal
                    (Retyped.hint
                        200
                        { byText with
                            Texts = [ "before", "x"; "body", notes ]
                            TimeoutMs = None
                        }
                        shown)
                    [ Piece.Text(named notes.Length "Out[\"t1-s1-1\"]") ]
                    "another text still counts"

                let declared =
                    $"const old = {q notes}\nawait lem.fs.edit(\"notes.md\", {{ old, new: \"short\" }})"

                Expect.isEmpty (Retyped.hint 200 (cell declared) shown) "a variable named old, as a shorthand"

                let joined =
                    let lines = notes.Split '\n'
                    let first = String.concat "\n" lines[0..3] + "\n"
                    let rest = String.concat "\n" lines[4..]
                    $"let gone = {q first} +\n  {q rest}\nawait lem.fs.edit(\"notes.md\", {{ old: gone, new: \"\" }})"

                Expect.isEmpty (Retyped.hint 200 (cell joined) shown) "a name assigned literals joined with +"
            }

            test "editOld reads the forms of literals and keys, and nothing else" {
                let spansOf (code: string) =
                    (Retyped.editOld code).Spans
                    |> List.map (fun (start, finish) -> code.Substring(start, finish - start))

                let call = "lem.fs.edit(p, "

                Expect.equal (spansOf (call + "{ old: \"a\\\"b\", new: 'c' })")) [ "\"a\\\"b\"" ] "double quotes"
                Expect.equal (spansOf (call + "{ old: 'a', new: 'c' })")) [ "'a'" ] "single quotes"

                Expect.equal
                    (spansOf (call + "{ old: `a ${x.map(y => `${y}}`)} b`, new: `c` })"))
                    [ "`a ${x.map(y => `${y}}`)} b`" ]
                    "back quotes, with what their ${…} hold"

                Expect.equal (spansOf (call + "[{ \"old\": \"a\", \"new\": \"b\" }])")) [ "\"a\"" ] "a quoted key"
                Expect.equal (spansOf (call + "{ old: \"a\" + 'b' + c, new: d })")) [ "\"a\""; "'b'" ] "joined"

                Expect.equal (spansOf "lem.fs.editRange(r, { old: \"a\" })") [] "editRange is not edit"
                Expect.equal (spansOf (call + "{ x: y.old, z: { old: \"a\" } })")) [ "\"a\"" ] "a property read"

                Expect.equal
                    (spansOf (
                        "// fs.edit(p, { old: \"a\" })\nconst s = \"fs.edit({ old: 'b' })\"\n"
                        + call
                        + "{ old: \"c\" })"
                    ))
                    [ "\"c\"" ]
                    "comments and strings that look like a call"

                Expect.equal
                    (spansOf ("const r = /[\"`]/g\n" + call + "{ old: \"c\", new: s.replace(r, \"\") })"))
                    [ "\"c\"" ]
                    "a regular expression with quotes in it"

                Expect.equal
                    (spansOf (call + "{ old: \"unclosed\n, new: 'x' }) // it's\n" + call + "{ old: 'd' })"))
                    [ "\"unclosed"; "'d'" ]
                    "an unclosed literal ends with its line"

                Expect.equal (Retyped.editOld (call + "{ old: before, new: after })")).Names [ "before" ] "a name"

                Expect.equal
                    (Retyped.editOld (call + "{ old: lines.join(\"\\n\"), new: x })")).Names
                    []
                    "an expression is not a name"

                Expect.equal (Retyped.editOld "lem.fs.edit(p, {old})").Names [ "old" ] "a shorthand"
            }

            test "the work is bounded: only the input's first characters are probed, in linear time" {
                let shownText = noise 7u 1_000_000
                let shown = shownAt 2 [ returned 1 "bash" false [ Piece.Text shownText ] ]
                let retyped = shownText.Substring(500_000, 5_000)

                // Retyped text past what is probed does not count.
                let late = noise 11u Retyped.MaxProbedChars + retyped
                Expect.equal (Retyped.find Retyped.MinRun shown [ late ]).Chars 0 "past the probed characters"

                let early = retyped + "|" + noise 11u (4 * Retyped.MaxProbedChars)
                let clock = Stopwatch.StartNew()
                let found = Retyped.find Retyped.MinRun shown [ early ]
                clock.Stop()
                Expect.equal found.Chars retyped.Length "within them"
                Expect.isLessThan clock.Elapsed.TotalSeconds 5.0 "a million characters compared quickly"

                // Unescaping and probing a large cell stays linear.
                let big = String.replicate 20_000 "let x = \"a\\nb\"\n"
                let clock = Stopwatch.StartNew()
                let none = Retyped.hint 200 (cell big) shown
                clock.Stop()
                Expect.isEmpty none "nothing retyped"
                Expect.isLessThan clock.Elapsed.TotalSeconds 5.0 "quickly"
            }
        ]

[<Tests>]
let turns =
    testList
        "Retyped-text hint in turns"
        [
            testTask
                "a cell that retypes an earlier value's text ends its receipt with the hint, and the next request shows it" {
                do!
                    within
                        "retyped"
                        []
                        (fun f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.cell $"// intent: look at the notes\nvalue {q notes}"
                                        Say.cell $"// intent: keep a copy\nlet copy = {q notes}\nprint copied"
                                        Say.cellWith
                                            "// intent: again, from texts\nprint copied again"
                                            [ "body", notes ]
                                        Say.cell
                                            "// intent: a short quote\nprint Note 1: the retry loop in src/Retry.fs"
                                        Say.finish "Copied the notes"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Copy the notes"
                                let! ending = ended f "s1" 1
                                completed ending |> ignore

                                let rs = receipts f "s1"
                                Expect.equal rs.Length 5 "a receipt a cell"
                                let hint = named notes.Length "Out[\"t1-s1-1\"]"
                                Expect.isNone (hintOf rs[0]) "the value itself"
                                Expect.equal (hintOf rs[1]) (Some hint) "the code retyped it: the receipt's last line"
                                Expect.equal (hintOf rs[2]) (Some hint) "its texts retyped it"
                                Expect.isNone (hintOf rs[3]) "a short quote"
                                Expect.isNone (hintOf rs[4]) "finish"

                                let request = f.Model.Requests[2]
                                Expect.stringContains (requestText request) hint "the next request shows it"
                                do! expectReplays f "s1"
                            })
                        ()
            }

            testTask "an edit by text that retypes its old text gets no hint; one that also retypes elsewhere does" {
                do!
                    within
                        "retyped-edit"
                        []
                        (fun f ->
                            task {
                                f.Write("notes.md", notes + "\n")

                                let edit (extra: string) =
                                    Say.cell
                                        $"// intent: shorten the notes\ncall e = fs.edit [\"notes.md\", {{\"old\": {q notes}, \"new\": \"Notes: see Retry.fs\"}}]\n{extra}e"

                                f.Model.AddAll
                                    [
                                        Say.cell $"// intent: look at the notes\nvalue {q notes}"
                                        Say.cell $"// intent: and the plan\nvalue {q plan}"
                                        edit ""
                                        // The notes are gone by now, so this edit fails: the hint is the same.
                                        edit $"let copy = {q plan}\n"
                                        Say.finish "Shortened the notes"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Shorten the notes"
                                let! ending = ended f "s1" 1
                                completed ending |> ignore

                                let rs = receipts f "s1"
                                Expect.equal rs.Length 5 "a receipt a cell"
                                Expect.isNone (hintOf rs[2]) "only its old text retyped: no hint"

                                Expect.equal
                                    (hintOf rs[3])
                                    (Some(named plan.Length "Out[\"t1-s2-1\"]"))
                                    "the plan retyped beside the edit: counted alone"

                                do! expectReplays f "s1"
                            })
                        ()
            }

            testTask "codeact.hints.retypedChars at 0 turns the hint off" {
                do!
                    within
                        "retyped-off"
                        [ "codeact.hints.retypedChars", Json.int 0 ]
                        (fun f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.cell $"// intent: look at the notes\nvalue {q notes}"
                                        Say.cell $"// intent: keep a copy\nlet copy = {q notes}\nprint copied"
                                        Say.finish "Copied the notes"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Copy the notes"
                                let! _ = ended f "s1" 1

                                for receipt in receipts f "s1" do
                                    Expect.isNone (hintOf receipt) "no hint"
                            })
                        ()
            }
        ]
