# fx.workflow.fsharp

F# workflows (spec §8.4, T407), bundled with fx: a `workflow-format` for `.fsx` files in the workflow
folders (`.fx/workflows`, the host's `workflows`).

```fsharp
// .fx/workflows/fix-ci.fsx
#load "fx.fsx"
open Fx.Workflows.FSharp

type Inputs = { RunId: Expr<string> }

let fixCi =
    workflow "fix-ci" {
        do! description "Fix a failing CI run"
        do! command
        let! inputs = inputs<Inputs> ()
        let! logs = run "logs" $"gh run view {inputs.RunId} --log-failed"
        let! fix = goal "fix" $"CI passes. The failure: {logs.Output}" [ Check.command "test" "dotnet test" ]
        let! review = agent<Review> "review" "reviewer" {| diff = fix.Diff; intent = "fix CI" |}
        return review.Verdict
    }
```

- `fx.fsx` is the library (`src/Fx.Workflows.FSharp`): fx writes it beside the scripts (and again
  when fx's differs), so editors see the same types fx runs with.
- Scripts run with `dotnet fsi`: the .NET SDK must be installed. fx is Native AOT and carries no F#
  compiler.
- A script may define several workflows; a script that defines none (shared types other scripts
  `#load`) is not a workflow. Compile errors are the catalog's issues, with their lines.
- The IR is cached by the script's text within a host: an edit compiles again.

See docs/modules/workflows.md (F# workflows).
