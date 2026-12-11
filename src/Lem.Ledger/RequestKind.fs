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

    let payload: Codec<DecisionAsk> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (a: DecisionAsk) -> a.Decision) Codecs.decisionId

            and! question =
                Codec.field "question" (fun a -> a.Question) (Codec.string |> Codec.nonEmpty)

            and! response = Codec.field "response" (fun a -> a.Response) Codecs.response

            return
                {
                    Decision = decision
                    Question = question
                    Response = response
                }
        }
        |> Codec.describe "A decision the session asked for: its id, question and the response it takes."
        |> Codec.named "DecisionAsk"

    let answer: Codec<DecisionSettled> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (a: DecisionSettled) -> a.Decision) Codecs.decisionId

            and! settlement = Codec.field "settlement" (fun a -> a.Settlement) Codecs.settlement
            and! settled = Codec.field "settled" (fun a -> a.Settled) Codecs.ledgerRef

            return
                {
                    Decision = decision
                    Settlement = settlement
                    Settled = settled
                }
        }
        |> Codec.describe
            "A decision's settlement, as the ledger delivers it: the answer, who settled it and the event."
        |> Codec.named "DecisionSettled"

    /// An answer fits a request when it settles the request's decision.
    let check (ask: DecisionAsk) (answer: DecisionSettled) : Result<unit, string> =
        if answer.Decision = ask.Decision then
            Ok()
        else
            Error("the answer settles " + answer.Decision.Value + ", not " + ask.Decision.Value)
