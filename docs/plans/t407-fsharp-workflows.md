# T407: typed F# workflows (a computation expression)

Spec §8.3, §8.4 (every authoring form compiles to the IR), §16 (extensions). Follows T304c (extension
points) and T305a (the catalog).

Workflows are JSON today; references between nodes (`${{ review.verdict }}`) are strings, checked when
the workflow loads. An F# API makes them typed: a reference to a node's value is an F# value, so a
misspelled field or a wrong type is a compile error, and the result is the same IR, so validation,
the catalog, isolation, replay and the TUI work unchanged.

## Shape (a sketch, to be settled in the task)

```fsharp
open Fx.Workflows.FSharp

type Inputs = { RunId: string; Strict: bool }

let fixCi =
    workflow "fix-ci" {
        description "Fix a failing CI run"
        budget (usd 15m)
        let! inputs = inputs<Inputs> ()                       // declares and types the inputs
        let! logs = run $"gh run view {inputs.RunId} --log-failed"
        let! fix =
            goal {
                objective "CI passes"
                verify (command "test" "dotnet test")
                protect "tests/**"
            }
            |> needs logs
        let! review = agent<ReviewRequest, Review> "reviewer" { Diff = fix.Diff; Intent = "fix CI" }
        let! report =
            run $"echo {review.Verdict}"
            |> whenever (review.Verdict <> Expr.lit "approve" ||. inputs.Strict)
        return {| verdict = review.Verdict |}
    }
```

- **Typed handles.** `let!` binds a node and gives a typed view of its value: `RunValue` (`ExitCode`,
  `Stdout`, `Output`), `GoalValue` (`Diff`, `Iterations`), an agent's output type (`Review`), an
  extension node's declared output. Fields are expressions (`Expr<'T>`), not values: using one in a later
  node writes `${{ review.verdict }}` and makes an edge. Interpolated strings over expressions become
  templates.
- **Records for agents.** An agent's input and output types are F# records whose codecs (`Codec<'T>`)
  match the agent's handoff types; the API checks the names against the agents' catalog when the
  workflow is registered, as the IR's validation does.
- **Control flow.** `fanOut items (fun item -> …)` over an `Expr<'T list>`, `loop`, `sub`, `isolated
  "lane"`, `retry`, `continueOnError`, `whenever`: combinators over node builders, compiling to the IR's
  members.
- **Output.** `Workflow.toIr : Workflow -> Json`; the IR is validated with `Validate.json` in tests.
- **Registering.** A `workflow` contribution type (data: the IR) lets F# extensions (bundled now, any
  once T115c lands) put workflows in the catalog by name; `fx workflow export <name>` writes one's IR.

## Open questions

- Whether `let!` should allow nodes to run in parallel by default (the IR's waves already do: the CE
  only records nodes and their reads, it never sequences them beyond their references).
- How much of the agents' typed outputs (handoffs) are shared as F# records in the SDK.
- A `workflow-format` for `.fsx` (compiled by the host) is out of scope: it needs the F# compiler at run
  time.

## Tests

- The CE compiles to the expected IR for each construct; the IR validates; typed references produce
  the right `${{ }}` paths and edges; a workflow from an extension appears in the catalog and runs in
  the host, replayed.
