/// The JSON of the ledger: a scenario that stores every kind of event, kept as version 1 wrote it
/// (stored events are facts kept forever, and git stores commit them: readers must read them, and
/// their hashes must hold, in every later version), and its final state.
module Lem.Ledger.Tests.CodecTests

open Expecto
open FsCheck
open FsCheck.FSharp
open Lem.Contracts
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private id = idOf request

let private every: Anchor list =
    [
        Anchor.CodeSpan("src/billing/retry.fs", { Start = 10; End = 24 }, "sha256:" + String.replicate 64 "a")
        Anchor.Symbol("fsharp", "Billing.Retry.policy")
        Anchor.PathGlob "src/billing/**"
        Anchor.Commit "0123456789abcdef0123456789abcdef01234567"
        Anchor.SessionAt("s1", 42L)
        Anchor.RunStep("run1", "plan")
        Anchor.Related(DecisionId "d-00000000000000ff", Relation.Refines)
        Anchor.Topic "billing"
    ]

/// The main decision: opened by an agent from a session turn, through every decided event.
let private first: LedgerCommand list =
    let main = { request with Anchors = every }
    let id = idOf main

    [
        command agent id (at 1) (LedgerOp.Open main)
        command
            agent
            id
            (at 2)
            (LedgerOp.AppendOption
                {
                    Key = Key "c"
                    Title = "Queue and retry later"
                    Body = None
                    Preview = None
                })
        command
            agent
            id
            (at 3)
            (LedgerOp.AppendCriterion
                {
                    Key = Key "cost"
                    Title = "Cost"
                    Body = None
                })
        command agent id (at 4) (LedgerOp.Suggest(Answer.Choose(Key "a"), "Fewer failed charges."))
        command
            agent
            id
            (at 5)
            (LedgerOp.AddFinding
                {
                    Id = FindingId "f1"
                    Text = "Backoff halves failed charges."
                    Evidence =
                        [
                            {
                                Label = "bench"
                                Text = "50% fewer over 10k charges"
                            }
                        ]
                    Option = Some(Key "a")
                    Criterion = Some(Key "cost")
                    By = agent
                })
        command (person alice) id (at 6) (LedgerOp.SettleFinding(FindingId "f1", FindingStatus.Confirmed))
        command (person alice) id (at 7) (LedgerOp.Settle(Answer.Choose(Key "a"), Some "Go with backoff.", 0))
        command (person alice) id (at 8) (LedgerOp.SetWhy "Backoff wins on cost; latency stays in budget.")
        command
            (person alice)
            id
            (at 9)
            (LedgerOp.Promote
                {
                    Repo = "r1"
                    Path = Some "src/billing"
                })
        command (person bob) id (at 10) (LedgerOp.Reopen(Some "New failure numbers."))
        command (person bob) id (at 11) (LedgerOp.Settle(Answer.Choose(Key "c"), None, 0))
        command (person alice) id (at 12) (LedgerOp.Supersede(DecisionId "d-00000000000000ff"))
    ]

let private manyRequest =
    { request with
        Key = Key "regions"
        Question = "Which regions get the new retry policy first?"
        Response = Response.ManyOf
        Scope = Scope.Repo { Repo = "r1"; Path = None }
        Anchors = []
        Origin = Origin.RunStep("run1", "rollout")
        Criteria = []
    }

/// A repository decision a run step waits for, answered with several options.
let private second: LedgerCommand list =
    let id = idOf manyRequest

    [
        command agent id (at 20) (LedgerOp.Open manyRequest)
        command agent id (at 21) (LedgerOp.Suggest(Answer.ChooseMany [ Key "a"; Key "b" ], ""))
        command (person alice) id (at 22) (LedgerOp.Settle(Answer.ChooseMany [ Key "a" ], None, 0))
    ]

let private textRequest =
    { request with
        Key = Key "naming"
        Question = "What do we call the retry queue?"
        Context = ""
        Response = Response.Text
        Scope = Scope.Session "s2"
        Anchors = []
        Origin = Origin.Direct
        Options = []
        Criteria = []
    }

/// A text decision suggested and discarded, then the deferred events, stored directly (as a later
/// version, or a git store, would): version 1 has every case.
let private third: LedgerCommand list =
    let id = idOf textRequest

    [
        command (person bob) id (at 30) (LedgerOp.Open textRequest)
        command agent id (at 31) (LedgerOp.Suggest(Answer.Text "dunning", "The industry term."))
        command (person bob) id (at 32) LedgerOp.Discard
    ]

let private yesNoRequest =
    { textRequest with
        Key = Key "ship"
        Question = "Ship the retry queue this week?"
        Response = Response.YesNo
    }

let private fourth: LedgerCommand list =
    let id = idOf yesNoRequest

    [
        command agent id (at 40) (LedgerOp.Open yesNoRequest)
        command (person alice) id (at 41) (LedgerOp.Settle(Answer.Confirm true, None, 0))
    ]

let private fallbackRequest =
    { request with
        Key = Key "fallback"
        Question = "What happens when every retry fails?"
        Scope = Scope.Session "s3"
        Anchors =
            [
                Anchor.Related(DecisionId "d-00000000000000a1", Relation.DependsOn)
                Anchor.Related(DecisionId "d-00000000000000a2", Relation.Conflicts)
                Anchor.Related(DecisionId "d-00000000000000a3", Relation.Relates)
            ]
        Origin = Origin.Session("s3", None)
        Criteria = []
    }

/// Added after the first four (the kept file grows only at its end): the other relations, a finding
/// refuted by a person and one withdrawn by its author, a session origin without a turn, and a
/// settlement with a non-zero draft revision (stored directly: since T301h, `decide` refuses a revision
/// above the latest draft's generation, and this decision has none; readers still fold it).
let private fifth: LedgerCommand list =
    let id = idOf fallbackRequest

    let finding (n: string) =
        {
            Id = FindingId n
            Text = "Finding " + n
            Evidence = []
            Option = Some(Key "b")
            Criterion = None
            By = agent
        }

    [
        command agent id (at 50) (LedgerOp.Open fallbackRequest)
        command agent id (at 51) (LedgerOp.AddFinding(finding "f1"))
        command (person alice) id (at 52) (LedgerOp.SettleFinding(FindingId "f1", FindingStatus.Refuted))
        command agent id (at 53) (LedgerOp.AddFinding(finding "f2"))
        command agent id (at 54) (LedgerOp.SettleFinding(FindingId "f2", FindingStatus.Withdrawn))
    ]

/// Fifth's settlement, as version 1 stored it: draft revision 2.
let private fifthSettled (state: DecisionState) : StoredEvent list =
    Hash.chain
        state.Head
        (idOf fallbackRequest)
        alice.Value
        (at 55)
        [
            DecisionEvent.Settled(
                {
                    Answer = Answer.Choose(Key "b")
                    By = alice
                    Note = None
                },
                2
            )
        ]

let private stored (commands: LedgerCommand list) =
    let state, events, outcomes = run Decision.initial commands

    match outcomes |> List.tryFind Result.isError with
    | Some(Error e) -> failwith ("the scenario was refused: " + string e)
    | _ -> state, events

let private deferred (state: DecisionState) : StoredEvent list =
    let hash (n: int) =
        EventHash("sha256:" + String.replicate 64 (string n))

    Hash.chain
        state.Head
        (idOf textRequest)
        bob.Value
        (at 33)
        [
            DecisionEvent.WhyDrafted(1, "The industry calls it dunning.")
            DecisionEvent.Reanchored [ Anchor.PathGlob "src/dunning/**" ]
            DecisionEvent.AnchorLost(Anchor.PathGlob "src/billing/**")
            DecisionEvent.ConflictResolved(hash 1, [ hash 2 ], bob)
        ]

let private scenario =
    let s1, e1 = stored first
    let _, e2 = stored second
    let s3, e3 = stored third
    let _, e4 = stored fourth
    let s5, e5 = stored fifth
    let e5 = e5 @ fifthSettled s5
    // Appended at the end, so the kept lines before stay as written.
    s1, e1 @ e2 @ e3 @ deferred s3 @ e4 @ e5

let private final = fst scenario
let private events = snd scenario

let private lines (events: StoredEvent list) : string =
    events
    |> List.map (fun event -> Json.serializeCanonical (Codecs.storedEvent.Encode event) + "\n")
    |> String.concat ""

let private tags (schema: Schema) : string list =
    let rec find (schema: Schema) =
        match schema.Kind with
        | SchemaKind.Named named -> find named.Body
        | SchemaKind.Union union -> union.Cases |> List.map _.Tag
        | _ -> []

    find schema

let private tag (json: Json) =
    match json with
    | Json.Object(("kind", Json.String tag) :: _) -> tag
    | other -> failtest (Json.serialize other)

/// The values of an enum codec's schema.
let private values (schema: Schema) : string list =
    let rec find (schema: Schema) =
        match schema.Kind with
        | SchemaKind.Named named -> find named.Body
        | SchemaKind.Enum values -> values
        | _ -> []

    find schema

/// Every object member in a JSON value, at any depth.
let rec private members (json: Json) : (string * Json) list =
    match json with
    | Json.Object fields -> fields @ (fields |> List.collect (snd >> members))
    | Json.Array items -> items |> List.collect members
    | _ -> []

let private roundTrips (codec: Codec<'T>) (value: 'T) =
    Codec.decodeText codec (Json.serialize (codec.Encode value)) = Ok value

[<Tests>]
let tests =
    testList
        "Ledger codecs"
        [
            test "the scenario stores every kind of event, anchor, answer and enum value" {
                let seen =
                    events
                    |> List.map (fun e -> tag (Codecs.event.Encode e.Event))
                    |> List.distinct
                    |> List.sort

                Expect.equal seen (tags Codecs.event.Schema |> List.sort) "every event"

                Expect.equal
                    (every |> List.map (Codecs.anchor.Encode >> tag) |> List.sort)
                    (tags Codecs.anchor.Schema |> List.sort)
                    "every anchor"

                let answers =
                    events
                    |> List.choose (fun e ->
                        match e.Event with
                        | DecisionEvent.Settled(s, _) -> Some(tag (Codecs.answer.Encode s.Answer))
                        | DecisionEvent.Suggested s -> Some(tag (Codecs.answer.Encode s.Answer))
                        | _ -> None)
                    |> List.distinct
                    |> List.sort

                Expect.equal answers (tags Codecs.answer.Schema |> List.sort) "every answer"

                let stored = events |> List.collect (fun e -> members (Codecs.storedEvent.Encode e))

                let strings (name: string) =
                    stored
                    |> List.choose (fun (n, v) ->
                        match v with
                        | Json.String s when n = name -> Some s
                        | _ -> None)
                    |> List.distinct
                    |> List.sort

                Expect.equal (strings "relation") (values Codecs.relation.Schema |> List.sort) "every relation"
                Expect.equal (strings "response") (values Codecs.response.Schema |> List.sort) "every response"

                // A finding opens as `open`: only the other statuses are stored.
                Expect.equal
                    (strings "status")
                    (values Codecs.findingStatus.Schema |> List.filter ((<>) "open") |> List.sort)
                    "every settled finding status"

                let origins =
                    stored
                    |> List.choose (fun (n, v) ->
                        match n, v with
                        | "origin", Json.Object fields ->
                            match List.tryFind (fst >> (=) "kind") fields with
                            | Some(_, Json.String kind) when kind = "session" ->
                                Some(
                                    if List.exists (fst >> (=) "turn") fields then
                                        "session+turn"
                                    else
                                        "session"
                                )
                            | Some(_, Json.String kind) -> Some kind
                            | _ -> None
                        | _ -> None)
                    |> List.distinct
                    |> List.sort

                Expect.equal origins [ "direct"; "runStep"; "session"; "session+turn" ] "every origin"

                Expect.isTrue
                    (events
                     |> List.exists (fun e ->
                         match e.Event with
                         | DecisionEvent.Settled(_, revision) -> revision > 0
                         | _ -> false))
                    "a non-zero draft revision"

                Expect.isTrue
                    (events
                     |> List.exists (fun e ->
                         e.Event =
                             DecisionEvent.Promoted(
                                 Scope.Repo
                                     {
                                         Repo = "r1"
                                         Path = Some "src/billing"
                                     }
                             )))
                    "a repository scope with a path"

                Expect.equal (final.Decision |> Option.map _.Status) (Some DecisionStatus.Superseded) "superseded"
            }

            test "version 1's stored events are read as they were written, and their hashes hold, forever" {
                let kept = Golden.kept "events-v1.jsonl" (lines events)

                let read =
                    kept.Split('\n', System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        match Codec.decodeText Codecs.storedEvent line with
                        | Ok event -> event
                        | Error issues -> failtest (Issue.render issues))
                    |> List.ofArray

                Expect.equal read events "the same events"
                Expect.equal (lines read) kept "written back the same"
                Expect.isTrue (read |> List.forall Hash.verify) "every hash is its event's"

                let decisions = read |> List.map _.Decision |> List.distinct
                Expect.equal decisions.Length 5 "five decisions"

                let replayed =
                    read
                    |> List.filter (fun e -> e.Decision = List.head decisions)
                    |> Decision.replay

                Expect.equal replayed final "the same state"
            }

            test "the state's JSON" {
                Golden.expect "state.json" (Json.serializeIndented (Codecs.state.Encode final) + "\n")
                Expect.isTrue (roundTrips Codecs.state final) "round trip"
                Expect.isTrue (roundTrips Codecs.state Decision.initial) "the initial state"
            }

            test "a state with drafts: its JSON is kept, and a state without them is written as before" {
                let drafted =
                    through
                        (snd (decideOk Decision.initial (command agent (idOf request) (at 60) (LedgerOp.Open request))))
                        [
                            command agent (idOf request) (at 61) (LedgerOp.DraftWhy(1, "Backoff wins on cost."))
                            command
                                (person bob)
                                (idOf request)
                                (at 62)
                                (LedgerOp.DraftWhy(2, "Cheaper, and p99 holds."))
                            command
                                (person alice)
                                (idOf request)
                                (at 63)
                                (LedgerOp.Settle(Answer.Choose(Key "a"), None, 2))
                        ]

                let written = Json.serializeIndented (Codecs.state.Encode drafted) + "\n"
                let kept = Golden.kept "state-v1-drafts.json" written
                Expect.equal kept written "written as kept"
                Expect.equal (Codec.decodeText Codecs.state kept) (Ok drafted) "read back"

                // What version 1 wrote before drafts: no drafts, no adoption.
                let old = System.IO.File.ReadAllText(Golden.path "state.json")
                Expect.equal (Codec.decodeText Codecs.state old) (Ok final) "the old state still reads"
                Expect.isFalse (old.Contains "drafts") "no drafts written"

                // `ledger/get`'s view: the state, and the effective why beside it.
                match Codecs.state.Encode drafted, ProtocolCodecs.view.Encode drafted with
                | Json.Object state, Json.Object view ->
                    Expect.equal (view |> List.filter (fst >> (<>) "why")) state "the state's members"

                    Expect.equal
                        (view |> List.tryFind (fst >> (=) "why") |> Option.map snd)
                        (Some(
                            Codecs.effectiveWhy.Encode
                                {
                                    Text = "Cheaper, and p99 holds."
                                    Source = WhySource.Adopted
                                    Generation = 2
                                }
                        ))
                        "the adopted draft"
                | other -> failtest (string other)

                Expect.isTrue (roundTrips ProtocolCodecs.view drafted) "the view reads as the state"
            }

            test "version 1's whyDrafted events fold into drafts" {
                let s3, _ = stored third
                let replayed = List.fold Decision.evolve s3 (deferred s3)

                Expect.equal
                    (replayed.Decision |> Option.map _.Drafts)
                    (Some
                        [
                            {
                                Generation = 1
                                Text = "The industry calls it dunning."
                                By = bob.Value
                            }
                        ])
                    "one draft"
            }

            test "commands, intents and protocol messages round-trip" {
                for c in first @ second @ third @ fourth do
                    Expect.isTrue (roundTrips Codecs.command c) (string c)

                for op in
                    [
                        LedgerOp.Discard
                        LedgerOp.DraftWhy(1, "x")
                        LedgerOp.Reanchor every
                        LedgerOp.LoseAnchor(Anchor.Topic "t")
                        LedgerOp.ResolveConflict(List.head events |> _.Hash, [])
                        LedgerOp.Open textRequest
                    ] do
                    Expect.isTrue (roundTrips Codecs.op op) (string op)

                let deliver =
                    LedgerIntent.Deliver(
                        Origin.Session("s1", None),
                        {
                            Stream = Decision.streamName "local" id
                            Seq = 7L
                        }
                    )

                Expect.isTrue (roundTrips Codecs.intent deliver) "intent"

                let at: LedgerRef =
                    {
                        Stream = Decision.streamName "local" id
                        Seq = 1L
                    }

                Expect.isTrue (roundTrips Codecs.intent (LedgerIntent.Ask(Origin.RunStep("r1", "pick"), at))) "ask"

                Expect.isTrue
                    (roundTrips Codecs.intent (LedgerIntent.Withdraw(Origin.Session("s1", None), at, "discarded")))
                    "withdraw"

                let ask: DecisionAsk =
                    {
                        Decision = id
                        Question = "Which?"
                        Response = Response.OneOf
                        Context = Some "Pick **one**."
                        Options =
                            [
                                {
                                    Key = Key "a"
                                    Title = "A"
                                    Body = None
                                    Preview = None
                                }
                            ]
                        Reason = Some "reply"
                    }

                let answer: DecisionSettled =
                    {
                        Decision = id
                        Settlement =
                            {
                                Answer = Answer.Choose(Key "a")
                                By = UserId "user:alice"
                                Note = None
                            }
                        Settled = at
                        Invite = Some "Draft why."
                    }

                Expect.isTrue (roundTrips DecisionRequest.payload ask) "the request's payload"

                // T301d's payloads, without the optional fields T301g added, still decode.
                Expect.equal
                    (DecisionRequest.payload.Decode(
                        Json.Object
                            [
                                "decision", Json.String id.Value
                                "question", Json.String "Which?"
                                "response", Json.String "oneOf"
                            ]
                    ))
                    (Ok
                        { ask with
                            Context = None
                            Options = []
                            Reason = None
                        })
                    "a T301d payload"

                Expect.equal
                    (DecisionRequest.reasonOf [ Anchor.Topic DecisionRequest.QuestionTopic; Anchor.Topic "loop" ])
                    (Some "loop")
                    "an agent's question, and why"

                Expect.equal
                    (DecisionRequest.reasonOf [ Anchor.Topic DecisionRequest.QuestionTopic ])
                    (Some "reply")
                    "reply by default"

                Expect.equal (DecisionRequest.reasonOf [ Anchor.Topic "cache" ]) None "not a question"
                Expect.isTrue (roundTrips DecisionRequest.answer answer) "its answer"
                Expect.equal (DecisionRequest.check ask answer) (Ok()) "it answers the request"

                Expect.isError
                    (DecisionRequest.check
                        ask
                        { answer with
                            Decision = DecisionId "d-0000000000000000"
                        })
                    "another decision's settlement does not"

                Expect.isTrue
                    (roundTrips
                        ProtocolCodecs.settleParams
                        {
                            Decision = id
                            Answer = Answer.Choose(Key "a")
                            Note = None
                            DraftRevision = 0
                            Key = Some "settle-1"
                        })
                    "settle"

                Expect.isTrue
                    (roundTrips
                        ProtocolCodecs.promoteParams
                        {
                            Decision = id
                            Repo = Some "r1"
                            Path = Some "src"
                            Key = None
                        })
                    "promote"

                Expect.isTrue
                    (roundTrips
                        ProtocolCodecs.promoteParams
                        {
                            Decision = id
                            Repo = None
                            Path = None
                            Key = None
                        })
                    "promote to the host's repository"

                Expect.isTrue
                    (roundTrips
                        ProtocolCodecs.subscribeParams
                        {
                            Decision = None
                            After = Map.ofList [ id, 3L ]
                        })
                    "subscribe"

                Expect.equal
                    (Codec.decodeText ProtocolCodecs.subscribeParams "{}")
                    (Ok { Decision = None; After = Map.empty })
                    "from the start"

                Expect.isTrue (roundTrips ProtocolCodecs.query LedgerQuery.all) "query"

                Expect.isTrue
                    (roundTrips
                        ProtocolCodecs.appended
                        {
                            Decision = id
                            Events = events |> List.take 3
                        })
                    "appended"

                Expect.isTrue (roundTrips ProtocolCodecs.notice { Seq = 1L; Event = List.head events }) "notice"

                Expect.equal
                    (Codec.decodeText
                        ProtocolCodecs.settleParams
                        ("{\"decision\":\""
                         + id.Value
                         + "\",\"answer\":{\"kind\":\"confirm\",\"yes\":false}}"))
                    (Ok
                        {
                            Decision = id
                            Answer = Answer.Confirm false
                            Note = None
                            DraftRevision = 0
                            Key = None
                        })
                    "defaults"

                Expect.isError
                    (Codec.decodeText ProtocolCodecs.getParams "{\"decision\":\"D-1\"}")
                    "decision ids are d- and 16 hex digits"
            }

            test "ledger/workspace's result: its JSON and a round trip" {
                let decision = DecisionId "d-0123456789abcdef"

                let here: LedgerWorkspace =
                    {
                        Git = true
                        Branch = Some "main"
                        Head = Some "0123456789012345678901234567890123456789"
                        Uncommitted = [ decision ]
                    }

                Expect.equal
                    (Json.serialize (ProtocolCodecs.workspace.Encode here))
                    "{\"git\":true,\"branch\":\"main\",\"head\":\"0123456789012345678901234567890123456789\",\"uncommitted\":[\"d-0123456789abcdef\"]}"
                    "the JSON"

                Expect.isTrue (roundTrips ProtocolCodecs.workspace here) "a round trip"
                Expect.isTrue (roundTrips ProtocolCodecs.workspace LedgerWorkspace.none) "no git"

                Expect.equal
                    (Codec.decodeText ProtocolCodecs.workspace "{\"git\":false}")
                    (Ok LedgerWorkspace.none)
                    "what is left out"

                Expect.isError (Codec.decodeText ProtocolCodecs.workspace "{}") "git is required"
            }

            test "a later schema version is refused until there is an upcaster" {
                let line = Json.serializeCanonical (Codecs.storedEvent.Encode(List.head events))

                Expect.isOk (Codec.decodeText Codecs.storedEvent line) "version 1"

                Expect.isError
                    (Codec.decodeText Codecs.storedEvent (line.Replace("\"schemaVersion\":1", "\"schemaVersion\":2")))
                    "version 2"
            }

            test "errors keep their codes" {
                let errors =
                    [
                        LedgerError.Invalid "r"
                        LedgerError.UnknownDecision id
                        LedgerError.QuestionFrozen id
                        LedgerError.KeyTaken(Key "a")
                        LedgerError.UnknownOption(Key "a")
                        LedgerError.UnknownFinding(FindingId "f")
                        LedgerError.FindingTaken(FindingId "f")
                        LedgerError.FindingNotOpen(FindingId "f")
                        LedgerError.DraftTaken 2
                        LedgerError.NotAPerson "agent build"
                        LedgerError.WrongStatus(id, DecisionStatus.Settled)
                        LedgerError.InvalidAnswer "r"
                        LedgerError.NotPromotable "r"
                        LedgerError.Deferred "x"
                        LedgerError.Conflict("ledger.wrong-status", "m")
                        LedgerError.Unavailable "stopped"
                        LedgerError.AskPending(id, "the session stopped")
                    ]

                Expect.equal
                    (errors |> List.map _.Code |> List.distinct |> List.length)
                    (tags Codecs.error.Schema).Length
                    "one code per case"

                for e in errors do
                    Expect.isTrue (roundTrips Codecs.error e) e.Code
            }

            testPropertyWithConfig config "events of any script round-trip"
            <| Prop.forAll (Arb.fromGen Scripts.script) (fun commands ->
                let _, events, _ = run Decision.initial commands

                events |> List.forall (roundTrips Codecs.storedEvent)
                && commands |> List.forall (roundTrips Codecs.command))
        ]
