namespace Lem.Sdk

open Lem.Contracts
open Lem.Effects

/// What a goal's extension check gets (spec §8.2: `Check.Ext`): the workspace and the check's settings
/// from the goal.
type GoalCheckInput =
    {
        /// The workspace's directory (absolute).
        Workspace: string
        Settings: Json
    }

    override this.ToString() = $"check in {this.Workspace}"

/// What a goal's extension check answers: whether it passed, and what the worker reads.
type GoalCheckOutput =
    {
        Passed: bool
        Summary: string
    }

    override this.ToString() =
        if this.Passed then "passed" else "failed"

/// A check of goals an extension contributes (`goal-check`): goals name it as `{"kind": "check",
/// "check": "<id>"}` (or `<extension>/<id>`). The harness runs it after each iteration, as it runs
/// commands; the worker never calls it.
type GoalCheck =
    {
        Description: string
        Run: GoalCheckInput -> Eff<IExtensionEnv, GoalCheckOutput>
    }

    override this.ToString() = "goal check: " + this.Description

/// The `goal-check` contribution type (T214): code, served by extension processes as JSON in and out,
/// so F# and TypeScript extensions contribute checks the same way.
[<RequireQualifiedAccess>]
module GoalChecks =
    let input: Codec<GoalCheckInput> =
        Codec.record {
            let! workspace =
                Codec.field "workspace" (fun (i: GoalCheckInput) -> i.Workspace) Codec.string

            and! settings =
                Codec.defaultField "settings" (fun i -> i.Settings) Json.Null Codec.json

            return
                {
                    Workspace = workspace
                    Settings = settings
                }
        }
        |> Codec.named "GoalCheckInput"

    let output: Codec<GoalCheckOutput> =
        Codec.record {
            let! passed = Codec.field "passed" (fun (o: GoalCheckOutput) -> o.Passed) Codec.bool
            and! summary = Codec.defaultField "summary" (fun o -> o.Summary) "" Codec.string
            return { Passed = passed; Summary = summary }
        }
        |> Codec.named "GoalCheckOutput"

    let private settings: Codec<string> =
        Codec.record {
            let! description = Codec.defaultField "description" id "" Codec.string
            return description
        }

    let contributionType: ContributionType<GoalCheck> =
        let name = "goal-check"

        {
            Name = name
            Description = "A check goals can name: runs against the workspace and says whether it passed."
            Kind = ContributionKind.Code
            Privileged = false
            Schema = Some settings.Schema
            ToJson = fun check -> Some(settings.Encode check.Description)
            OfJson =
                fun json remote ->
                    match remote with
                    | None -> ContributionType.needsCode name
                    | Some remote ->
                        settings.Decode(json |> Option.defaultValue (Json.Object []))
                        |> Result.map (fun description ->
                            {
                                Description = description
                                Run =
                                    fun value ->
                                        Remote.invoke remote (input.Encode value)
                                        |> Eff.map (Remote.decodeOutput remote output)
                            })
            Serve =
                Some(fun check json ->
                    match input.Decode json with
                    | Error issues -> Eff.ret (Error issues)
                    | Ok value -> check.Run value |> Eff.map (output.Encode >> Ok))
        }
