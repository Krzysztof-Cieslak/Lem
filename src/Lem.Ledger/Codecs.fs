namespace Lem.Ledger

open Lem.Contracts

/// The JSON of the ledger: its events and stored events (version 1 of the event schema: events are
/// kept forever and git stores commit them, so change their JSON only through a new schema version
/// with an upcaster; spec §12.5), its commands, state, intents and errors.
[<RequireQualifiedAccess>]
module Codecs =
    /// The schema version stored events carry.
    [<Literal>]
    let SchemaVersion = 1

    /// The longest key or id.
    [<Literal>]
    let MaxId = 256

    let private time: Codec<int64> =
        Codec.int64 |> Codec.describe "Microseconds since the Unix epoch, UTC."

    let private text: Codec<string> = Codec.string |> Codec.nonEmpty

    let private textOr (value: string) : Codec<string> = Codec.string |> Codec.describe value

    let decisionId: Codec<DecisionId> =
        Codec.string
        |> Codec.pattern "^d-[0-9a-f]{16}$"
        |> Codec.map DecisionId (fun id -> id.Value)
        |> Codec.describe "A decision's id: `d-` and 16 hex digits of the SHA-256 of its scope and key."

    let key: Codec<Key> =
        text
        |> Codec.maxLength MaxId
        |> Codec.map Key (fun key -> key.Value)
        |> Codec.describe "A key: what makes opening and appending idempotent."

    let userId: Codec<UserId> =
        text
        |> Codec.map UserId (fun user -> user.Value)
        |> Codec.describe "A person's principal id, e.g. `user:alice`."

    let eventHash: Codec<EventHash> =
        Codec.string
        |> Codec.pattern "^sha256:[0-9a-f]{64}$"
        |> Codec.map EventHash (fun hash -> hash.Value)
        |> Codec.describe "A stored event's hash: `sha256:` and the SHA-256 of its canonical JSON."

    let findingId: Codec<FindingId> =
        text
        |> Codec.maxLength MaxId
        |> Codec.map FindingId (fun id -> id.Value)
        |> Codec.describe "A finding's id within its decision."

    let repoScope: Codec<RepoScope> =
        Codec.record {
            let! repo = Codec.field "repo" (fun (r: RepoScope) -> r.Repo) text
            and! path = Codec.optionalField "path" (fun r -> r.Path) text
            return { Repo = repo; Path = path }
        }
        |> Codec.describe "A repository, or a repo-relative path prefix in it."
        |> Codec.named "LedgerRepoScope"

    let scope: Codec<Scope> =
        Codec.union "kind" {
            let! session = Codec.case1 "session" Scope.Session (Field.required "session" text)

            and! repo =
                Codec.case2
                    "repo"
                    (fun repo path -> Scope.Repo { Repo = repo; Path = path })
                    (Field.required "repo" text)
                    (Field.optional "path" text)

            return
                fun value ->
                    match value with
                    | Scope.Session id -> session id
                    | Scope.Repo r -> repo r.Repo r.Path
        }
        |> Codec.describe "Where a decision applies: a session, or a repository (or a path prefix in it)."
        |> Codec.named "DecisionScope"

    let span: Codec<Span> =
        Codec.record {
            let! start =
                Codec.field "start" (fun (s: Span) -> s.Start) (Codec.int |> Codec.atLeast 1)

            and! finish = Codec.field "end" (fun s -> s.End) (Codec.int |> Codec.atLeast 1)
            return { Start = start; End = finish }
        }
        |> Codec.describe "Lines of a file, 1-based and inclusive."
        |> Codec.named "LineSpan"

    let relation: Codec<Relation> =
        Codec.enum
            [
                Relation.DependsOn, "dependsOn"
                Relation.Refines, "refines"
                Relation.Conflicts, "conflicts"
                Relation.Relates, "relates"
            ]
        |> Codec.describe "How a decision relates to another."
        |> Codec.named "DecisionRelation"

    let anchor: Codec<Anchor> =
        Codec.union "kind" {
            let! codeSpan =
                Codec.case3
                    "codeSpan"
                    (fun path span digest -> Anchor.CodeSpan(path, span, digest))
                    (Field.required "path" text)
                    (Field.required "span" span)
                    (Field.required "digest" text)

            and! symbol =
                Codec.case2
                    "symbol"
                    (fun lang name -> Anchor.Symbol(lang, name))
                    (Field.required "lang" text)
                    (Field.required "name" text)

            and! pathGlob = Codec.case1 "pathGlob" Anchor.PathGlob (Field.required "glob" text)
            and! commit = Codec.case1 "commit" Anchor.Commit (Field.required "sha" text)

            and! sessionAt =
                Codec.case2
                    "sessionAt"
                    (fun session seq -> Anchor.SessionAt(session, seq))
                    (Field.required "session" text)
                    (Field.required "seq" (Codec.int64 |> Codec.atLeast 1L))

            and! runStep =
                Codec.case2
                    "runStep"
                    (fun run step -> Anchor.RunStep(run, step))
                    (Field.required "run" text)
                    (Field.required "step" text)

            and! related =
                Codec.case2
                    "related"
                    (fun decision relation -> Anchor.Related(decision, relation))
                    (Field.required "decision" decisionId)
                    (Field.required "relation" relation)

            and! topic = Codec.case1 "topic" Anchor.Topic (Field.required "topic" text)

            return
                fun value ->
                    match value with
                    | Anchor.CodeSpan(path, s, digest) -> codeSpan path s digest
                    | Anchor.Symbol(lang, name) -> symbol lang name
                    | Anchor.PathGlob glob -> pathGlob glob
                    | Anchor.Commit sha -> commit sha
                    | Anchor.SessionAt(session, seq) -> sessionAt session seq
                    | Anchor.RunStep(run, step) -> runStep run step
                    | Anchor.Related(decision, r) -> related decision r
                    | Anchor.Topic t -> topic t
        }
        |> Codec.describe "What a decision is about."
        |> Codec.named "DecisionAnchor"

    let response: Codec<Response> =
        Codec.enum
            [
                Response.OneOf, "oneOf"
                Response.ManyOf, "manyOf"
                Response.Text, "text"
                Response.YesNo, "yesNo"
            ]
        |> Codec.describe "The kind of answer a decision asks for."
        |> Codec.named "DecisionResponse"

    let answer: Codec<Answer> =
        Codec.union "kind" {
            let! choose = Codec.case1 "choose" Answer.Choose (Field.required "option" key)

            and! chooseMany =
                Codec.case1 "chooseMany" Answer.ChooseMany (Field.required "options" (Codec.list key))

            and! answerText = Codec.case1 "text" Answer.Text (Field.required "text" text)
            and! confirm = Codec.case1 "confirm" Answer.Confirm (Field.required "yes" Codec.bool)

            return
                fun value ->
                    match value with
                    | Answer.Choose k -> choose k
                    | Answer.ChooseMany keys -> chooseMany keys
                    | Answer.Text t -> answerText t
                    | Answer.Confirm yes -> confirm yes
        }
        |> Codec.describe "An answer to a decision: an option, options, text, or yes or no."
        |> Codec.named "DecisionAnswer"

    let opt: Codec<Opt> =
        Codec.record {
            let! k = Codec.field "key" (fun (o: Opt) -> o.Key) key
            and! title = Codec.field "title" (fun o -> o.Title) text
            and! body = Codec.optionalField "body" (fun o -> o.Body) Codec.string
            and! preview = Codec.optionalField "preview" (fun o -> o.Preview) Codec.string

            return
                {
                    Key = k
                    Title = title
                    Body = body
                    Preview = preview
                }
        }
        |> Codec.describe "An option of a decision."
        |> Codec.named "DecisionOption"

    let criterion: Codec<Criterion> =
        Codec.record {
            let! k = Codec.field "key" (fun (c: Criterion) -> c.Key) key
            and! title = Codec.field "title" (fun c -> c.Title) text
            and! body = Codec.optionalField "body" (fun c -> c.Body) Codec.string
            return { Key = k; Title = title; Body = body }
        }
        |> Codec.describe "A criterion options are weighed by."
        |> Codec.named "DecisionCriterion"

    let evidence: Codec<Evidence> =
        Codec.record {
            let! label = Codec.field "label" (fun (e: Evidence) -> e.Label) text
            and! body = Codec.field "text" (fun e -> e.Text) Codec.string
            return { Label = label; Text = body }
        }
        |> Codec.describe "Something the person deciding sees with a finding."
        |> Codec.named "FindingEvidence"

    let actor: Codec<Actor> =
        Codec.union "kind" {
            let! agent = Codec.case1 "agent" Actor.Agent (Field.required "agent" text)
            and! person = Codec.case1 "person" Actor.Person (Field.required "user" userId)

            return
                fun value ->
                    match value with
                    | Actor.Agent a -> agent a
                    | Actor.Person u -> person u
        }
        |> Codec.describe "Who does something to a decision: an agent or a person."
        |> Codec.named "LedgerActor"

    let finding: Codec<Finding> =
        Codec.record {
            let! id = Codec.field "id" (fun (f: Finding) -> f.Id) findingId
            and! body = Codec.field "text" (fun f -> f.Text) text

            and! evidence =
                Codec.defaultField "evidence" (fun f -> f.Evidence) [] (Codec.list evidence)

            and! option = Codec.optionalField "option" (fun f -> f.Option) key
            and! criterion = Codec.optionalField "criterion" (fun f -> f.Criterion) key
            and! by = Codec.field "by" (fun f -> f.By) actor

            return
                {
                    Id = id
                    Text = body
                    Evidence = evidence
                    Option = option
                    Criterion = criterion
                    By = by
                }
        }
        |> Codec.describe "A fact about a decision's options or criteria, with evidence."
        |> Codec.named "DecisionFinding"

    let findingStatus: Codec<FindingStatus> =
        Codec.enum
            [
                FindingStatus.Open, "open"
                FindingStatus.Confirmed, "confirmed"
                FindingStatus.Refuted, "refuted"
                FindingStatus.Withdrawn, "withdrawn"
            ]
        |> Codec.describe "Where a finding stands."
        |> Codec.named "FindingStatus"

    let settlement: Codec<Settlement> =
        Codec.record {
            let! a = Codec.field "answer" (fun (s: Settlement) -> s.Answer) answer
            and! by = Codec.field "by" (fun s -> s.By) userId
            and! note = Codec.optionalField "note" (fun s -> s.Note) Codec.string
            return { Answer = a; By = by; Note = note }
        }
        |> Codec.describe "A person's answer to a decision."
        |> Codec.named "DecisionSettlement"

    let why: Codec<Why> =
        Codec.record {
            let! body = Codec.field "text" (fun (w: Why) -> w.Text) text
            and! by = Codec.field "by" (fun w -> w.By) userId
            return { Text = body; By = by }
        }
        |> Codec.describe "Why a decision was settled, as a person wrote it."
        |> Codec.named "DecisionWhy"

    let draftedWhy: Codec<DraftedWhy> =
        Codec.record {
            let! generation =
                Codec.field "generation" (fun (d: DraftedWhy) -> d.Generation) (Codec.int |> Codec.atLeast 1)

            and! body = Codec.field "text" (fun d -> d.Text) text
            and! by = Codec.field "by" (fun d -> d.By) text

            return
                {
                    Generation = generation
                    Text = body
                    By = by
                }
        }
        |> Codec.describe "A drafted why: its generation, its text (Markdown) and the principal who sent it."
        |> Codec.named "DecisionDraftedWhy"

    let whySource: Codec<WhySource> =
        Codec.enum
            [
                WhySource.Person, "person"
                WhySource.Adopted, "adopted"
                WhySource.Draft, "draft"
            ]
        |> Codec.describe
            "Where a why comes from: a person wrote it, the settlement adopted a draft, or an unreviewed draft."
        |> Codec.named "DecisionWhySource"

    let effectiveWhy: Codec<EffectiveWhy> =
        Codec.record {
            let! body = Codec.field "text" (fun (w: EffectiveWhy) -> w.Text) text
            and! source = Codec.field "source" (fun w -> w.Source) whySource

            and! generation =
                Codec.field
                    "generation"
                    (fun w -> w.Generation)
                    (Codec.int
                     |> Codec.atLeast 0
                     |> Codec.describe "The draft's generation; 0 for a person's why.")

            return
                {
                    Text = body
                    Source = source
                    Generation = generation
                }
        }
        |> Codec.describe
            "A decision's effective why: a person's, else the adopted draft, else the latest draft; with its source."
        |> Codec.named "DecisionEffectiveWhy"

    let suggestion: Codec<Suggestion> =
        Codec.record {
            let! a = Codec.field "answer" (fun (s: Suggestion) -> s.Answer) answer
            and! rationale = Codec.field "rationale" (fun s -> s.Rationale) Codec.string
            and! by = Codec.field "by" (fun s -> s.By) actor

            return
                {
                    Answer = a
                    Rationale = rationale
                    By = by
                }
        }
        |> Codec.describe "An answer suggested, and why."
        |> Codec.named "DecisionSuggestion"

    let origin: Codec<Origin> =
        Codec.union "kind" {
            let! session =
                Codec.case2
                    "session"
                    (fun session turn -> Origin.Session(session, turn))
                    (Field.required "session" text)
                    (Field.optional "turn" text)

            and! runStep =
                Codec.case2
                    "runStep"
                    (fun run step -> Origin.RunStep(run, step))
                    (Field.required "run" text)
                    (Field.required "step" text)

            and! direct = Codec.case0 "direct" Origin.Direct

            return
                fun value ->
                    match value with
                    | Origin.Session(s, turn) -> session s turn
                    | Origin.RunStep(run, step) -> runStep run step
                    | Origin.Direct -> direct
        }
        |> Codec.describe "Where a settled answer is delivered: a session, a run step, or nowhere."
        |> Codec.named "DecisionOrigin"

    let opening: Codec<Opening> =
        Codec.record {
            let! k = Codec.field "key" (fun (o: Opening) -> o.Key) key
            and! question = Codec.field "question" (fun o -> o.Question) text

            and! context =
                Codec.defaultField "context" (fun o -> o.Context) "" (textOr "Markdown.")

            and! r = Codec.field "response" (fun o -> o.Response) response
            and! s = Codec.field "scope" (fun o -> o.Scope) scope

            and! anchors =
                Codec.defaultField "anchors" (fun o -> o.Anchors) [] (Codec.list anchor)

            and! by = Codec.field "by" (fun o -> o.By) actor
            and! o = Codec.field "origin" (fun o -> o.Origin) origin

            return
                {
                    Key = k
                    Question = question
                    Context = context
                    Response = r
                    Scope = s
                    Anchors = anchors
                    By = by
                    Origin = o
                }
        }
        |> Codec.describe "A decision's question, frozen once opened."
        |> Codec.named "DecisionOpening"

    /// The ledger's events: version 1 of its event schema, with every case of spec §12.4.
    let event: Codec<DecisionEvent> =
        Codec.union "kind" {
            let! opened = Codec.caseOf "opened" DecisionEvent.Opened opening

            and! optionAppended =
                Codec.case1 "optionAppended" DecisionEvent.OptionAppended (Field.required "option" opt)

            and! criterionAppended =
                Codec.case1 "criterionAppended" DecisionEvent.CriterionAppended (Field.required "criterion" criterion)

            and! suggested = Codec.caseOf "suggested" DecisionEvent.Suggested suggestion

            and! findingAdded =
                Codec.case1 "findingAdded" DecisionEvent.FindingAdded (Field.required "finding" finding)

            and! findingSettled =
                Codec.case2
                    "findingSettled"
                    (fun f status -> DecisionEvent.FindingSettled(f, status))
                    (Field.required "finding" findingId)
                    (Field.required "status" findingStatus)

            and! settled =
                Codec.case2
                    "settled"
                    (fun s revision -> DecisionEvent.Settled(s, revision))
                    (Field.required "settlement" settlement)
                    (Field.required "draftRevision" (Codec.int |> Codec.atLeast 0))

            and! whyDrafted =
                Codec.case2
                    "whyDrafted"
                    (fun generation t -> DecisionEvent.WhyDrafted(generation, t))
                    (Field.required "generation" (Codec.int |> Codec.atLeast 1))
                    (Field.required "text" text)

            and! whySet = Codec.case1 "whySet" DecisionEvent.WhySet (Field.required "why" why)

            and! promoted =
                Codec.case1 "promoted" DecisionEvent.Promoted (Field.required "scope" scope)

            and! reanchored =
                Codec.case1 "reanchored" DecisionEvent.Reanchored (Field.required "anchors" (Codec.list anchor))

            and! anchorLost =
                Codec.case1 "anchorLost" DecisionEvent.AnchorLost (Field.required "anchor" anchor)

            and! reopened =
                Codec.case2
                    "reopened"
                    (fun by reason -> DecisionEvent.Reopened(by, reason))
                    (Field.required "by" userId)
                    (Field.optional "reason" Codec.string)

            and! superseded =
                Codec.case1 "superseded" DecisionEvent.Superseded (Field.required "by" decisionId)

            and! discarded =
                Codec.case1 "discarded" DecisionEvent.Discarded (Field.required "by" userId)

            and! conflictResolved =
                Codec.case3
                    "conflictResolved"
                    (fun chosen rejected by -> DecisionEvent.ConflictResolved(chosen, rejected, by))
                    (Field.required "chosen" eventHash)
                    (Field.required "rejected" (Codec.list eventHash))
                    (Field.required "by" userId)

            return
                fun value ->
                    match value with
                    | DecisionEvent.Opened o -> opened o
                    | DecisionEvent.OptionAppended o -> optionAppended o
                    | DecisionEvent.CriterionAppended c -> criterionAppended c
                    | DecisionEvent.Suggested s -> suggested s
                    | DecisionEvent.FindingAdded f -> findingAdded f
                    | DecisionEvent.FindingSettled(f, status) -> findingSettled f status
                    | DecisionEvent.Settled(s, revision) -> settled s revision
                    | DecisionEvent.WhyDrafted(generation, t) -> whyDrafted generation t
                    | DecisionEvent.WhySet w -> whySet w
                    | DecisionEvent.Promoted s -> promoted s
                    | DecisionEvent.Reanchored anchors -> reanchored anchors
                    | DecisionEvent.AnchorLost a -> anchorLost a
                    | DecisionEvent.Reopened(by, reason) -> reopened by reason
                    | DecisionEvent.Superseded by -> superseded by
                    | DecisionEvent.Discarded by -> discarded by
                    | DecisionEvent.ConflictResolved(chosen, rejected, by) -> conflictResolved chosen rejected by
        }
        |> Codec.describe "An event of a decision (spec §12.4)."
        |> Codec.named "DecisionEvent"

    /// The members a stored event's hash covers: every member but the hash itself.
    let hashed
        (version: int)
        (parents: EventHash list)
        (decision: DecisionId)
        (e: DecisionEvent)
        (by: string)
        (at: int64)
        : Json =
        Json.Object
            [
                "schemaVersion", Json.int version
                "parents", (Codec.list eventHash).Encode parents
                "decision", decisionId.Encode decision
                "event", event.Encode e
                "by", Json.String by
                "at", Json.int64 at
            ]

    /// A stored event: what the working store and git stores keep (`.lem/ledger/<decision>/<hash>.json`).
    let storedEvent: Codec<StoredEvent> =
        Codec.record {
            let! version =
                Codec.field
                    "schemaVersion"
                    (fun (s: StoredEvent) -> s.SchemaVersion)
                    (Codec.int
                     |> Codec.atLeast 1
                     // A later version's events need an upcaster before this version reads them.
                     |> Codec.atMost SchemaVersion)

            and! hash = Codec.field "hash" (fun s -> s.Hash) eventHash
            and! parents = Codec.field "parents" (fun s -> s.Parents) (Codec.list eventHash)
            and! decision = Codec.field "decision" (fun s -> s.Decision) decisionId
            and! e = Codec.field "event" (fun s -> s.Event) event
            and! by = Codec.field "by" (fun s -> s.By) text
            and! at = Codec.field "at" (fun s -> s.At) time

            return
                {
                    SchemaVersion = version
                    Hash = hash
                    Parents = parents
                    Decision = decision
                    Event = e
                    By = by
                    At = at
                }
        }
        |> Codec.describe "A decision's event as stores keep it, with its hash and causal parents."
        |> Codec.named "StoredDecisionEvent"

    /// The upcasters of stored events' JSON, oldest first: the one at index `i` turns version `i + 1`'s
    /// JSON (every member, the hash too) into version `i + 2`'s. None yet: version 1 is the only one.
    /// An upcast event keeps its hash, which `readStored` checked on the members it was written with.
    let private upcasters: (Json -> Result<Json, string>) list = []

    /// `sha256:` and the SHA-256 of a value's canonical JSON.
    let private sha256Of (json: Json) : string =
        "sha256:" + Sha256.ofText (Json.serializeCanonical json)

    /// Whether an object anywhere in a value has a member twice (`Json.serializeCanonical` refuses it).
    let rec private duplicated (json: Json) : bool =
        match json with
        | Json.Object members ->
            let names = members |> List.map fst

            List.length (List.distinct names) <> List.length names
            || members |> List.exists (snd >> duplicated)
        | Json.Array items -> items |> List.exists duplicated
        | _ -> false

    /// Reads a stored event from JSON a store kept (the working store's, a git store's file, spec §12.5):
    /// its hash must be the hash of the members it was written with (every member but `hash`, as they
    /// are, unknown ones too), then the upcasters bring it to this version, and it decodes. An event of
    /// this version must also hash the same as decoded (no member dropped or rewritten). A later version
    /// than this one (`SchemaVersion`) is refused: this host cannot read it.
    let readStored (json: Json) : Result<StoredEvent, string> =
        let decodeWith (codec: Codec<'T>) (what: string) (value: Json) : Result<'T, string> =
            Codec.decode codec value
            |> Result.mapError (fun issues -> what + ": " + Issue.render issues)

        let memberOf (members: (string * Json) list) (name: string) : Result<Json, string> =
            match members |> List.filter (fst >> (=) name) with
            | [ _, value ] -> Ok value
            | [] -> Error("no member " + name)
            | _ -> Error("member " + name + " twice")

        match json with
        | Json.Object members ->
            memberOf members "schemaVersion"
            |> Result.bind (decodeWith Codec.int "schemaVersion")
            |> Result.bind (fun version ->
                if version < 1 then
                    Error("schema version " + string version + " does not exist")
                elif version > SchemaVersion then
                    Error(
                        "schema version "
                        + string version
                        + " is newer than this host reads ("
                        + string SchemaVersion
                        + ")"
                    )
                else
                    memberOf members "hash"
                    |> Result.bind (decodeWith eventHash "hash")
                    |> Result.bind (fun hash ->
                        let written = Json.Object(members |> List.filter (fst >> (<>) "hash"))

                        if duplicated written then
                            Error "a member is there twice: the event has no canonical form"
                        else
                            let computed = sha256Of written

                            if computed <> hash.Value then
                                Error("the hash " + hash.Value + " is not its members' (" + computed + ")")
                            else
                                upcasters
                                |> List.skip (version - 1)
                                |> List.fold (fun current upcaster -> Result.bind upcaster current) (Ok json)
                                |> Result.bind (decodeWith storedEvent "the event")
                                |> Result.bind (fun stored ->
                                    let decoded =
                                        sha256Of (
                                            hashed
                                                stored.SchemaVersion
                                                stored.Parents
                                                stored.Decision
                                                stored.Event
                                                stored.By
                                                stored.At
                                        )

                                    if version = SchemaVersion && decoded <> hash.Value then
                                        Error
                                            "the event does not read back as it was written (unknown or rewritten members)"
                                    else
                                        Ok stored)))
        | other -> Error("a stored event is an object, not " + Json.describe other)

    let status: Codec<DecisionStatus> =
        Codec.enum
            [
                DecisionStatus.Open, "open"
                DecisionStatus.Settled, "settled"
                DecisionStatus.Discarded, "discarded"
                DecisionStatus.Superseded, "superseded"
                DecisionStatus.Conflicted, "conflicted"
            ]
        |> Codec.describe "Where a decision stands."
        |> Codec.named "DecisionStatus"

    let findingEntry: Codec<FindingEntry> =
        Codec.record {
            let! f = Codec.field "finding" (fun (e: FindingEntry) -> e.Finding) finding
            and! s = Codec.field "status" (fun e -> e.Status) findingStatus
            return { Finding = f; Status = s }
        }
        |> Codec.describe "A finding and where it stands."
        |> Codec.named "FindingEntry"

    let candidate: Codec<Candidate> =
        Codec.record {
            let! event = Codec.field "event" (fun (c: Candidate) -> c.Event) eventHash
            and! sq = Codec.field "seq" (fun c -> c.Seq) (Codec.int64 |> Codec.atLeast 1L)
            and! s = Codec.field "settlement" (fun c -> c.Settlement) settlement

            and! revision =
                Codec.defaultField "draftRevision" (fun c -> c.DraftRevision) 0 (Codec.int |> Codec.atLeast 0)

            and! at = Codec.field "at" (fun c -> c.At) Codec.int64

            return
                {
                    Event = event
                    Seq = sq
                    Settlement = s
                    DraftRevision = revision
                    At = at
                }
        }
        |> Codec.describe "A settlement a conflicted decision could take: a settled event no later one follows."
        |> Codec.named "ConflictCandidate"

    let record: Codec<DecisionRecord> =
        Codec.record {
            let! id = Codec.field "id" (fun (d: DecisionRecord) -> d.Id) decisionId
            and! o = Codec.field "opening" (fun d -> d.Opening) opening
            and! s = Codec.field "scope" (fun d -> d.Scope) scope
            and! options = Codec.field "options" (fun d -> d.Options) (Codec.list opt)
            and! criteria = Codec.field "criteria" (fun d -> d.Criteria) (Codec.list criterion)

            and! suggestions =
                Codec.field "suggestions" (fun d -> d.Suggestions) (Codec.list suggestion)

            and! findings =
                Codec.field "findings" (fun d -> d.Findings) (Codec.list findingEntry)

            and! st = Codec.field "status" (fun d -> d.Status) status
            and! settled = Codec.optionalField "settlement" (fun d -> d.Settlement) settlement

            and! settledSeq =
                Codec.optionalField "settledSeq" (fun d -> d.SettledSeq) (Codec.int64 |> Codec.atLeast 1L)

            and! w = Codec.optionalField "why" (fun d -> d.Why) why

            and! supersededBy =
                Codec.optionalField "supersededBy" (fun d -> d.SupersededBy) decisionId

            // Optional, and left out when empty: a state without drafts is written as version 1 wrote it.
            and! drafts =
                Codec.optionalField
                    "drafts"
                    (fun d -> if d.Drafts.IsEmpty then None else Some d.Drafts)
                    (Codec.list draftedWhy)

            and! adopted =
                Codec.optionalField "adoptedDraft" (fun d -> d.AdoptedDraft) (Codec.int |> Codec.atLeast 1)

            // Optional (T301i): the current anchors only when a code span moved, the lost ones only when any.
            and! anchors =
                Codec.optionalField
                    "anchors"
                    (fun d ->
                        if d.Anchors = d.Opening.Anchors then
                            None
                        else
                            Some d.Anchors)
                    (Codec.list anchor
                     |> Codec.describe "The current anchors, when code spans moved; the opening's otherwise.")

            and! lost =
                Codec.optionalField
                    "lost"
                    (fun d -> if d.Lost.IsEmpty then None else Some d.Lost)
                    (Codec.list anchor
                     |> Codec.describe "The code spans that were lost: their lines changed, or their file is gone.")

            // Optional (T302c): only while conflicted.
            and! conflict =
                Codec.optionalField
                    "conflict"
                    (fun d -> if d.Conflict.IsEmpty then None else Some d.Conflict)
                    (Codec.list candidate
                     |> Codec.describe "While conflicted: the concurrent settlements a person chooses from.")

            return
                {
                    Id = id
                    Opening = o
                    Scope = s
                    Options = options
                    Criteria = criteria
                    Suggestions = suggestions
                    Findings = findings
                    Status = st
                    Settlement = settled
                    SettledSeq = settledSeq
                    Why = w
                    Drafts = Option.defaultValue [] drafts
                    AdoptedDraft = adopted
                    SupersededBy = supersededBy
                    Anchors = Option.defaultValue o.Anchors anchors
                    Lost = Option.defaultValue [] lost
                    Conflict = Option.defaultValue [] conflict
                }
        }
        |> Codec.describe "An opened decision: the fold of its events."
        |> Codec.named "Decision"

    let state: Codec<DecisionState> =
        Codec.record {
            let! decision =
                Codec.optionalField "decision" (fun (s: DecisionState) -> s.Decision) record

            and! seq = Codec.field "seq" (fun s -> s.Seq) (Codec.int64 |> Codec.atLeast 0L)
            and! head = Codec.optionalField "head" (fun s -> s.Head) eventHash

            // Optional (T302c): only when they are not the head alone (a fork was imported).
            and! heads =
                Codec.optionalField
                    "heads"
                    (fun s ->
                        if s.Heads = Option.toList s.Head then
                            None
                        else
                            Some s.Heads)
                    (Codec.list eventHash
                     |> Codec.describe "The events no other names as a parent, when not the head alone.")

            return
                {
                    Decision = decision
                    Seq = seq
                    Head = head
                    Heads = heads |> Option.defaultWith (fun () -> Option.toList head)
                    History = DecisionHistory.Empty
                }
        }
        |> Codec.describe "One decision's state: the fold of its stored events."
        |> Codec.named "DecisionState"

    let openRequest: Codec<OpenRequest> =
        Codec.record {
            let! k = Codec.field "key" (fun (o: OpenRequest) -> o.Key) key
            and! question = Codec.field "question" (fun o -> o.Question) text

            and! context =
                Codec.defaultField "context" (fun o -> o.Context) "" (textOr "Markdown.")

            and! r = Codec.field "response" (fun o -> o.Response) response
            and! s = Codec.field "scope" (fun o -> o.Scope) scope

            and! anchors =
                Codec.defaultField "anchors" (fun o -> o.Anchors) [] (Codec.list anchor)

            and! o = Codec.defaultField "origin" (fun o -> o.Origin) Origin.Direct origin
            and! options = Codec.defaultField "options" (fun o -> o.Options) [] (Codec.list opt)

            and! criteria =
                Codec.defaultField "criteria" (fun o -> o.Criteria) [] (Codec.list criterion)

            return
                {
                    Key = k
                    Question = question
                    Context = context
                    Response = r
                    Scope = s
                    Anchors = anchors
                    Origin = o
                    Options = options
                    Criteria = criteria
                }
        }
        |> Codec.describe "What opening a decision asks."
        |> Codec.named "OpenDecision"

    let op: Codec<LedgerOp> =
        Codec.union "kind" {
            let! opening = Codec.caseOf "open" LedgerOp.Open openRequest

            and! appendOption =
                Codec.case1 "appendOption" LedgerOp.AppendOption (Field.required "option" opt)

            and! appendCriterion =
                Codec.case1 "appendCriterion" LedgerOp.AppendCriterion (Field.required "criterion" criterion)

            and! suggest =
                Codec.case2
                    "suggest"
                    (fun a rationale -> LedgerOp.Suggest(a, rationale))
                    (Field.required "answer" answer)
                    (Field.withDefault "rationale" "" Codec.string)

            and! addFinding =
                Codec.case1 "addFinding" LedgerOp.AddFinding (Field.required "finding" finding)

            and! settleFinding =
                Codec.case2
                    "settleFinding"
                    (fun f s -> LedgerOp.SettleFinding(f, s))
                    (Field.required "finding" findingId)
                    (Field.required "status" findingStatus)

            and! settle =
                Codec.case3
                    "settle"
                    (fun a note revision -> LedgerOp.Settle(a, note, revision))
                    (Field.required "answer" answer)
                    (Field.optional "note" Codec.string)
                    (Field.withDefault "draftRevision" 0 (Codec.int |> Codec.atLeast 0))

            and! setWhy = Codec.case1 "setWhy" LedgerOp.SetWhy (Field.required "text" text)

            and! promote =
                Codec.case2
                    "promote"
                    (fun repo path -> LedgerOp.Promote { Repo = repo; Path = path })
                    (Field.required "repo" text)
                    (Field.optional "path" text)

            and! reopen =
                Codec.case1 "reopen" LedgerOp.Reopen (Field.optional "reason" Codec.string)

            and! supersede =
                Codec.case1 "supersede" LedgerOp.Supersede (Field.required "by" decisionId)

            and! discard = Codec.case0 "discard" LedgerOp.Discard

            and! draftWhy =
                Codec.case2
                    "draftWhy"
                    (fun generation t -> LedgerOp.DraftWhy(generation, t))
                    (Field.required "generation" Codec.int)
                    (Field.required "text" Codec.string)

            and! reanchor =
                Codec.case1 "reanchor" LedgerOp.Reanchor (Field.required "anchors" (Codec.list anchor))

            and! loseAnchor =
                Codec.case1 "loseAnchor" LedgerOp.LoseAnchor (Field.required "anchor" anchor)

            and! resolveConflict =
                Codec.case2
                    "resolveConflict"
                    (fun chosen rejected -> LedgerOp.ResolveConflict(chosen, rejected))
                    (Field.required "chosen" eventHash)
                    (Field.required "rejected" (Codec.list eventHash))

            return
                fun value ->
                    match value with
                    | LedgerOp.Open o -> opening o
                    | LedgerOp.AppendOption o -> appendOption o
                    | LedgerOp.AppendCriterion c -> appendCriterion c
                    | LedgerOp.Suggest(a, rationale) -> suggest a rationale
                    | LedgerOp.AddFinding f -> addFinding f
                    | LedgerOp.SettleFinding(f, s) -> settleFinding f s
                    | LedgerOp.Settle(a, note, revision) -> settle a note revision
                    | LedgerOp.SetWhy t -> setWhy t
                    | LedgerOp.Promote r -> promote r.Repo r.Path
                    | LedgerOp.Reopen reason -> reopen reason
                    | LedgerOp.Supersede by -> supersede by
                    | LedgerOp.Discard -> discard
                    | LedgerOp.DraftWhy(generation, t) -> draftWhy generation t
                    | LedgerOp.Reanchor anchors -> reanchor anchors
                    | LedgerOp.LoseAnchor a -> loseAnchor a
                    | LedgerOp.ResolveConflict(chosen, rejected) -> resolveConflict chosen rejected
        }
        |> Codec.describe "What happens to a decision."
        |> Codec.named "LedgerOp"

    let command: Codec<LedgerCommand> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (c: LedgerCommand) -> c.Decision) decisionId

            and! o = Codec.field "op" (fun c -> c.Op) op
            and! a = Codec.field "actor" (fun c -> c.Actor) actor
            and! by = Codec.field "by" (fun c -> c.By) text
            and! at = Codec.field "at" (fun c -> c.At) time

            return
                {
                    Decision = decision
                    Op = o
                    Actor = a
                    By = by
                    At = at
                }
        }
        |> Codec.describe "A command to a decision, with its sender and time."
        |> Codec.named "LedgerCommand"

    /// The same JSON as `Lem.Store.Codecs.eventRef`: `{"stream", "seq"}`.
    let ledgerRef: Codec<LedgerRef> =
        Codec.record {
            let! stream =
                Codec.field
                    "stream"
                    (fun (r: LedgerRef) -> r.Stream)
                    (Codec.string |> Codec.nonEmpty |> Codec.describe "An event stream, `kind/id`.")

            and! seq = Codec.field "seq" (fun r -> r.Seq) (Codec.int64 |> Codec.atLeast 1L)
            return { Stream = stream; Seq = seq }
        }
        |> Codec.named "LedgerRef"
        |> Codec.describe "The position of an event: its stream and sequence number."

    let intent: Codec<LedgerIntent> =
        Codec.union "kind" {
            let! deliver =
                Codec.case2
                    "deliver"
                    (fun o settled -> LedgerIntent.Deliver(o, settled))
                    (Field.required "origin" origin)
                    (Field.required "settled" ledgerRef)

            and! ask =
                Codec.case2
                    "ask"
                    (fun o opened -> LedgerIntent.Ask(o, opened))
                    (Field.required "origin" origin)
                    (Field.required "opened" ledgerRef)

            and! withdraw =
                Codec.case3
                    "withdraw"
                    (fun o ended reason -> LedgerIntent.Withdraw(o, ended, reason))
                    (Field.required "origin" origin)
                    (Field.required "ended" ledgerRef)
                    (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | LedgerIntent.Deliver(o, settled) -> deliver o settled
                    | LedgerIntent.Ask(o, opened) -> ask o opened
                    | LedgerIntent.Withdraw(o, ended, reason) -> withdraw o ended reason
        }
        |> Codec.describe "What a decision asks the host to do."
        |> Codec.named "LedgerIntent"

    let error: Codec<LedgerError> =
        Codec.union "kind" {
            let! invalid =
                Codec.case1 "invalid" LedgerError.Invalid (Field.required "reason" Codec.string)

            and! unknownDecision =
                Codec.case1 "unknownDecision" LedgerError.UnknownDecision (Field.required "decision" decisionId)

            and! questionFrozen =
                Codec.case1 "questionFrozen" LedgerError.QuestionFrozen (Field.required "decision" decisionId)

            and! keyTaken =
                Codec.case1 "keyTaken" LedgerError.KeyTaken (Field.required "key" key)

            and! unknownOption =
                Codec.case1 "unknownOption" LedgerError.UnknownOption (Field.required "key" key)

            and! unknownFinding =
                Codec.case1 "unknownFinding" LedgerError.UnknownFinding (Field.required "finding" findingId)

            and! findingTaken =
                Codec.case1 "findingTaken" LedgerError.FindingTaken (Field.required "finding" findingId)

            and! findingNotOpen =
                Codec.case1 "findingNotOpen" LedgerError.FindingNotOpen (Field.required "finding" findingId)

            and! draftTaken =
                Codec.case1 "draftTaken" LedgerError.DraftTaken (Field.required "generation" Codec.int)

            and! notAPerson =
                Codec.case1 "notAPerson" LedgerError.NotAPerson (Field.required "actor" Codec.string)

            and! wrongStatus =
                Codec.case2
                    "wrongStatus"
                    (fun d s -> LedgerError.WrongStatus(d, s))
                    (Field.required "decision" decisionId)
                    (Field.required "status" status)

            and! invalidAnswer =
                Codec.case1 "invalidAnswer" LedgerError.InvalidAnswer (Field.required "reason" Codec.string)

            and! notPromotable =
                Codec.case1 "notPromotable" LedgerError.NotPromotable (Field.required "reason" Codec.string)

            and! deferred =
                Codec.case1 "deferred" LedgerError.Deferred (Field.required "what" Codec.string)

            and! conflict =
                Codec.case2
                    "conflict"
                    (fun c m -> LedgerError.Conflict(c, m))
                    (Field.required "code" Codec.string)
                    (Field.required "message" Codec.string)

            and! unavailable =
                Codec.case1 "unavailable" LedgerError.Unavailable (Field.required "reason" Codec.string)

            and! askPending =
                Codec.case2
                    "askPending"
                    (fun d r -> LedgerError.AskPending(d, r))
                    (Field.required "decision" decisionId)
                    (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | LedgerError.Invalid r -> invalid r
                    | LedgerError.UnknownDecision d -> unknownDecision d
                    | LedgerError.QuestionFrozen d -> questionFrozen d
                    | LedgerError.KeyTaken k -> keyTaken k
                    | LedgerError.UnknownOption k -> unknownOption k
                    | LedgerError.UnknownFinding f -> unknownFinding f
                    | LedgerError.FindingTaken f -> findingTaken f
                    | LedgerError.FindingNotOpen f -> findingNotOpen f
                    | LedgerError.DraftTaken g -> draftTaken g
                    | LedgerError.NotAPerson a -> notAPerson a
                    | LedgerError.WrongStatus(d, s) -> wrongStatus d s
                    | LedgerError.InvalidAnswer r -> invalidAnswer r
                    | LedgerError.NotPromotable r -> notPromotable r
                    | LedgerError.Deferred what -> deferred what
                    | LedgerError.Conflict(c, m) -> conflict c m
                    | LedgerError.Unavailable r -> unavailable r
                    | LedgerError.AskPending(d, r) -> askPending d r
        }
        |> Codec.describe "Why the ledger refused a command."
        |> Codec.named "LedgerError"
