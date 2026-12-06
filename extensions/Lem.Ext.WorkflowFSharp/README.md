# lem.workflow.fsharp

F# workflows (spec §8.4, T407), bundled with lem: a `workflow-format` for `.fsx` files in the workflow
folders (`.lem/workflows`, the host's `workflows`).

```fsharp
// .lem/workflows/fix-ci.fsx
#load "lem.fsx"
open Lem.Workflows.FSharp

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

- `lem.fsx` is the library (`src/Lem.Workflows.FSharp`): lem writes it beside the scripts (and again
  when lem's differs), so editors see the same types lem runs with.
- Scripts run with `dotnet fsi` of the pinned .NET SDK (`dotnet-sdk` 11.0.100, a component this
  extension contributes; lem is Native AOT and carries no F# compiler). An SDK of the system in
  `~11.0.100` is used as it is; otherwise lem downloads the pinned one from .NET's release index, once
  its first install is allowed: `lem grants allow component.install dotnet-sdk@*` (the catalog's issue
  for the script says so).
- A script may define several workflows; a script that defines none (shared types other scripts
  `#load`) is not a workflow. Compile errors are the catalog's issues, with their lines.
- The IR is cached by the script's path and text within a host: an edit compiles again.
- `step "parse" logs.Stdout (fun (text: string) -> ...)` makes an F# function a node (T407d): lem keeps
  the script's process (`dotnet fsi --load:`) for the run and calls the function per node over JSON
  lines; values are journaled, so replay calls nothing, and an edited script fails the run's next new
  step.

See docs/modules/workflows.md (F# workflows).
