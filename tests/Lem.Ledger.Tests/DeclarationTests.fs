/// The TypeScript types of the decision ledger and its client protocol (spec §17: generated types for
/// clients), from the codecs. `bun scripts/declarations.ts` type-checks the golden file.
module Lem.Ledger.Tests.DeclarationTests

open Expecto
open Lem.Contracts.TypeScript
open Lem.Ledger

let private file: DeclarationFile =
    {
        Layout = Layout.Module
        Types =
            [
                Codecs.storedEvent.Schema
                Codecs.state.Schema
                Codecs.error.Schema
                DecisionRequest.payload.Schema
                DecisionRequest.answer.Schema
                ProtocolCodecs.listParams.Schema
                ProtocolCodecs.decisionList.Schema
                ProtocolCodecs.getParams.Schema
                ProtocolCodecs.view.Schema
                ProtocolCodecs.decisionView.Schema
                ProtocolCodecs.query.Schema
                ProtocolCodecs.settleParams.Schema
                ProtocolCodecs.setWhyParams.Schema
                ProtocolCodecs.reopenParams.Schema
                ProtocolCodecs.discardParams.Schema
                ProtocolCodecs.supersedeParams.Schema
                ProtocolCodecs.promoteParams.Schema
                ProtocolCodecs.resolveConflictParams.Schema
                ProtocolCodecs.appended.Schema
                ProtocolCodecs.subscribeParams.Schema
                ProtocolCodecs.notice.Schema
                ProtocolCodecs.gitStatuses.Schema
                ProtocolCodecs.workspace.Schema
            ]
        Members = []
    }

[<Tests>]
let tests =
    testList
        "Ledger declarations"
        [
            test "the ledger's and its protocol's types are generated from the codecs" {
                Golden.expect "ledger.d.ts" (DeclarationFile.render file)
            }
        ]
