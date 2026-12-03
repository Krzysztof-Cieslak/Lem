# T407: F# workflows (`.fsx` files, typed, a computation expression)

Spec §8.3, §8.4 (every authoring form compiles to the IR), §6.1 (components), §16 (extensions). Follows
T304c (extension points: `workflow-format`) and T305a (the catalog).

The goal: put `fix-ci.fsx` in `.lem/workflows/` and lem uses it like any workflow (`/fix-ci`,
`/workflow fix-ci run_id=42`, `lem workflow run fix-ci`, `sub: {workflow: "fix-ci"}`), written with a
typed F# API, so references between nodes are checked by the F# compiler (and the editor) instead of
when the workflow loads.

## The script

```fsharp
// .lem/workflows/fix-ci.fsx
#r "nuget: Lem.Workflows.FSharp"
open Lem.Workflows.FSharp

type Inputs = { RunId: string; Strict: bool }

let fixCi =
    workflow "fix-ci" {
        description "Fix a failing CI run"
        command                                              // offered as /fix-ci
        let! inputs = inputs<Inputs> ()
        let! logs = run $"gh run view {inputs.RunId} --log-failed"
        let! fix = goal { objective "CI passes"; verify (command "test" "dotnet test") } |> needs logs
        let! review = agent<ReviewRequest, Review> "reviewer" { Diff = fix.Diff; Intent = "fix CI" }
        let! _ = run $"echo {review.Verdict}" |> whenever (review.Verdict <> Expr.lit "approve" ||. inputs.Strict)
        return {| verdict = review.Verdict |}
    }
```

- A script defines one or more workflows (top-level values of type `Workflow`); each joins the catalog by
  its name.
- `let!` binds a node and gives a typed view of its value (`RunValue`, `GoalValue`, an agent's output
  record, an extension node's declared output). Its fields are expressions (`Expr<'T>`): used in a later
  node they write `${{ review.verdict }}` and make an edge. The CE only records nodes and what they read:
  independent nodes still run in parallel (the IR's waves).
- Control flow as combinators: `fanOut` over an `Expr<'T list>`, `loop`, `sub`, `isolated "lane"`,
  `retry`, `continueOnError`, `whenever`.

## How lem reads it

lem is Native AOT and cannot carry the F# compiler, so a bundled `fsx` workflow format (a `workflow-format`
contribution for `.fsx`) compiles scripts out of process:

- **`dotnet fsi`** from a **pinned .NET SDK component** (as built in T407b: an SDK of the system in
  range, or .NET's archive from its release index, installed when the format first needs it once its
  first install is allowed).
- **The package from lem's own feed**: `Lem.Workflows.FSharp` (and the SDK it uses) ship with lem as
  `.nupkg` files in its data directory; the format runs the script through a small driver that adds that
  source, `#load`s the script, finds its `Workflow` values by reflection, and prints their IR. No network.
  Editors resolve `#r "nuget: Lem.Workflows.FSharp"` through the same packages (nuget.org once published,
  or a `NuGet.config` source lem writes on request).
- **Cached by content**: the script's text, the files it `#load`s and the package version key the IR, so
  the catalog does not start `dotnet fsi` (seconds) each time it is read; a changed script compiles again.
- **Errors** (F# compile errors, a script that throws) are the catalog's issues, with file and line.
- **Trust**: a project's scripts run only once the project is trusted (as the catalog reads
  `.lem/workflows` only then); they run with the user's rights, like a project's hooks.

## Open questions

- **F# code at run time.** This plan compiles a script to the IR: what runs is the IR's nodes (commands,
  agents, goals, extension nodes). Running F# functions as nodes (`step "parse" (fun logs -> ...)`) needs
  the script's process during the run and deterministic replay (journaled results), as T403 plans for
  TypeScript. A later task, if wanted.
- How agents' handoff types are shared as F# records (generated from the catalog, or hand-written in the
  package).

## Tests

- The CE compiles to the expected IR for each construct; the IR validates; typed references give the
  right `${{ }}` paths and edges.
- The `fsx` format: a script in `.lem/workflows` appears in the catalog and runs in the host (with the
  pinned SDK where available); a compile error is an issue with its line; the cache avoids a second
  compile.
