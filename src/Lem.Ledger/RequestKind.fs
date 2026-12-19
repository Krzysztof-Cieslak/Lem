namespace Lem.Ledger

open Lem.Contracts

/// What a `ledger.decision` session request asks (T301d): a decision opened from the session, by its id,
/// with its question and the response it takes. Frozen when the request opens; the decision itself is in
/// the ledger.
type DecisionAsk =
    {
        Decision: DecisionId
        Question: string
        Response: Response
        /// The decision's context (Markdown), when it has one: an agent's question in full (T301g).
        Context: string option
        /// The options to choose from (`OneOf`, `ManyOf`), as the decision had them when the request opened.
        Options: Opt list
        /// Why the agent asked, when the decision is the agent's own question (T301g, `codeact.questions =
        /// decision`): `reply`. Its settlement reaches the agent as the answer's text.
        Reason: string option
    }

    override this.ToString() =
        this.Decision.Value + ": " + this.Question

/// What answers a `ledger.decision` request: the settlement in force and the event that recorded it.
/// Only the ledger answers it, when a person settles the decision (`ledger/settle`).
type DecisionSettled =
    {
        Decision: DecisionId
        Settlement: Settlement
        /// The `Settled` event.
        Settled: LedgerRef
        /// When the settlement adopted no drafted why and no person wrote one: an invitation to draft it
        /// (`DecisionRequest.invite`).
        Invite: string option
    }

    override this.ToString() =
        this.Decision.Value + " settled: " + string this.Settlement

/// The `ledger.decision` session request kind's parts (T301d): its id, the request id of a decision, and
/// the codecs of its payload and answer. The kind itself (`Lem.Ledger.Host.Delivery.kind`) is built where
/// Lem.Sessions is referenced, so this project stays free of the machine host's types.
[<RequireQualifiedAccess>]
module DecisionRequest =
    [<Literal>]
    let KindId = "ledger.decision"

    /// The id of a decision's request in its session: `decision/<decision-id>`.
    let id (decision: DecisionId) : string = "decision/" + decision.Value

    /// The topic anchoring the decisions an agent's question opened (T301g); another topic says why it asked.
    [<Literal>]
    let QuestionTopic = "agent-question"

    /// Why the agent asked, if a decision with these anchors is an agent's question: its topic besides
    /// `QuestionTopic` (`reply` when it has none).
    let reasonOf (anchors: Anchor list) : string option =
        let topics =
            anchors
            |> List.choose (fun anchor ->
                match anchor with
                | Anchor.Topic topic -> Some topic
                | _ -> None)

        if List.contains QuestionTopic topics then
            topics
            |> List.tryFind (fun topic -> topic <> QuestionTopic)
            |> Option.defaultValue "reply"
            |> Some
        else
            None

    let payload: Codec<DecisionAsk> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (a: DecisionAsk) -> a.Decision) Codecs.decisionId

            and! question =
                Codec.field "question" (fun a -> a.Question) (Codec.string |> Codec.nonEmpty)

            and! response = Codec.field "response" (fun a -> a.Response) Codecs.response
            and! context = Codec.optionalField "context" (fun a -> a.Context) Codec.string

            and! options =
                Codec.defaultField "options" (fun a -> a.Options) [] (Codec.list Codecs.opt)

            and! reason = Codec.optionalField "reason" (fun a -> a.Reason) Codec.string

            return
                {
                    Decision = decision
                    Question = question
                    Response = response
                    Context = context
                    Options = options
                    Reason = reason
                }
        }
        |> Codec.describe
            "A decision the session asked for: its id, question and the response it takes, its context and options, and why the agent asked when it is the agent's question."
        |> Codec.named "DecisionAsk"

    let answer: Codec<DecisionSettled> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (a: DecisionSettled) -> a.Decision) Codecs.decisionId

            and! settlement = Codec.field "settlement" (fun a -> a.Settlement) Codecs.settlement
            and! settled = Codec.field "settled" (fun a -> a.Settled) Codecs.ledgerRef
            and! invite = Codec.optionalField "invite" (fun a -> a.Invite) Codec.string

            return
                {
                    Decision = decision
                    Settlement = settlement
                    Settled = settled
                    Invite = invite
                }
        }
        |> Codec.describe
            "A decision's settlement, as the ledger delivers it: the answer, who settled it and the event, and an invitation to draft why when none was adopted or written."
        |> Codec.named "DecisionSettled"

    /// An invitation to draft why, for a settled decision that adopted no drafted why and has no person's why.
    let invite (decision: DecisionRecord) : string option =
        match decision.AdoptedDraft, decision.Why with
        | None, None ->
            Some(
                "No why was recorded for decision "
                + decision.Id.Value
                + ": if you know why it was settled so, draft it with ledger.draftWhy(\""
                + decision.Id.Value
                + "\", text)."
            )
        | _ -> None

    /// An answer fits a request when it settles the request's decision.
    let check (ask: DecisionAsk) (answer: DecisionSettled) : Result<unit, string> =
        if answer.Decision = ask.Decision then
            Ok()
        else
            Error("the answer settles " + answer.Decision.Value + ", not " + ask.Decision.Value)
