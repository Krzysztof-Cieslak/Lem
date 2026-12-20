namespace Lem.Tui

open System

/// What a command does.
[<RequireQualifiedAccess>]
type CommandAction =
    /// A new session in this workspace.
    | NewSession
    /// Pick another session of this host.
    | Sessions
    /// The session's main model (`model.role.main`), from the next turn on.
    | Model
    /// Cycle the transcript's detail.
    | Detail
    /// Pick the theme.
    | Theme
    /// Switch between asking for commands and auto approvals, or to yolo approvals.
    | Approvals
    /// Yolo approvals: everything runs without asking.
    | Yolo
    /// What the context holds: how full it is, and what is pinned with what each pin costs (T201c).
    | Context
    /// Start a goal (spec §8.2): an objective and the command that verifies it.
    | Goal
    /// Run a workflow of the catalog: pick one, or name it with its inputs (`name key=value…`).
    | Workflow
    /// Run this workflow of the catalog, with its inputs (`key=value…`).
    | RunWorkflow of name: string
    /// The runs panel (T215): the host's runs, a run's timeline and its controls.
    | Runs
    /// The decisions panel (T303a): the ledger's decisions, filtered, one in detail, and what a person does to them.
    | Decisions
    /// The grants view (T303b): the pending requests and the grants, answered and revoked there.
    | Grants
    | Exit

    override this.ToString() =
        match this with
        | NewSession -> "new"
        | Sessions -> "sessions"
        | Model -> "model"
        | Detail -> "detail"
        | Theme -> "theme"
        | Approvals -> "approvals"
        | Yolo -> "yolo"
        | Context -> "context"
        | Goal -> "goal"
        | Workflow -> "workflow"
        | RunWorkflow name -> "workflow " + name
        | Runs -> "runs"
        | Decisions -> "decisions"
        | Grants -> "grants"
        | Exit -> "exit"

/// A command of the palette (`Ctrl+P`) and of the prompt (`/name`): values, so later screens add
/// their own.
type TuiCommand =
    {
        /// The name typed after `/`.
        Name: string
        /// What it does, for people.
        Title: string
        /// The keys that also run it, if any.
        Keys: string option
        /// What it takes after its name, if anything (`provider/model`).
        Argument: string option
        Action: CommandAction
    }

    override this.ToString() = "/" + this.Name

[<RequireQualifiedAccess>]
module Commands =
    let all: TuiCommand list =
        [
            {
                Name = "new"
                Title = "Start a new session"
                Keys = None
                Argument = None
                Action = CommandAction.NewSession
            }
            {
                Name = "context"
                Title = "How full the context is, and the pins"
                Keys = None
                Argument = None
                Action = CommandAction.Context
            }
            {
                Name = "goal"
                Title = "Work toward an objective until its check passes"
                Keys = None
                Argument = Some "objective -- check command"
                Action = CommandAction.Goal
            }
            {
                Name = "workflow"
                Title = "Run a workflow"
                Keys = None
                Argument = Some "name key=value…"
                Action = CommandAction.Workflow
            }
            {
                Name = "runs"
                Title = "Watch and control runs (goals, workflows)"
                Keys = None
                Argument = None
                Action = CommandAction.Runs
            }
            {
                Name = "decisions"
                Title = "Settle, resolve and promote the ledger's decisions"
                Keys = None
                Argument = None
                Action = CommandAction.Decisions
            }
            {
                Name = "grants"
                Title = "Answer pending permissions, see and revoke grants"
                Keys = None
                Argument = None
                Action = CommandAction.Grants
            }
            {
                Name = "sessions"
                Title = "Switch to another session"
                Keys = None
                Argument = None
                Action = CommandAction.Sessions
            }
            {
                Name = "model"
                Title = "Use another model from the next turn on"
                Keys = None
                Argument = Some "provider/model"
                Action = CommandAction.Model
            }
            {
                Name = "detail"
                Title = "Show more or less of each turn"
                Keys = Some "Ctrl+O"
                Argument = None
                Action = CommandAction.Detail
            }
            {
                Name = "theme"
                Title = "Change the colours"
                Keys = None
                Argument = Some "auto|dark|light|ansi16"
                Action = CommandAction.Theme
            }
            {
                Name = "approvals"
                Title = "Ask for commands, or auto-approve workspace ones"
                Keys = Some "Shift+Tab"
                Argument = Some "ask|auto|yolo"
                Action = CommandAction.Approvals
            }
            {
                Name = "yolo"
                Title = "Approve everything without asking (Shift+Tab goes back to ask)"
                Keys = None
                Argument = None
                Action = CommandAction.Yolo
            }
            {
                Name = "exit"
                Title = "Leave (the session stays)"
                Keys = Some "Ctrl+C×2"
                Argument = None
                Action = CommandAction.Exit
            }
        ]

    /// The commands of workflows that ask for one (`command: true`): `/<name>`, unless a command of the
    /// TUI has the name.
    let forWorkflows (workflows: (string * string) list) : TuiCommand list =
        workflows
        |> List.filter (fun (name, _) -> not (all |> List.exists (fun c -> c.Name = name)))
        |> List.map (fun (name, description) ->
            {
                Name = name
                Title =
                    (if description = "" then
                         "Run the workflow " + name
                     else
                         description)
                Keys = None
                Argument = Some "key=value…"
                Action = CommandAction.RunWorkflow name
            })

    /// How well `query` matches `text`: its characters in order (case ignored), better when they
    /// are together and early; `None` when they are not all there.
    let score (query: string) (text: string) : int option =
        let query = query.Trim().ToLowerInvariant()
        let text = text.ToLowerInvariant()

        if query = "" then
            Some 0
        else
            let mutable at = 0
            let mutable total = 0
            let mutable last = -2
            let mutable missing = false

            for c in query do
                if not missing then
                    let found = text.IndexOf(c, at)

                    if found < 0 then
                        missing <- true
                    else
                        // Together is better than apart, early better than late.
                        total <- total + (if found = last + 1 then 3 else 1) - min 2 (found / 8)
                        last <- found
                        at <- found + 1

            if missing then None else Some total

    /// The commands that match a query, best first (a name's match counts more than a title's).
    let search (query: string) (commands: TuiCommand list) : TuiCommand list =
        commands
        |> List.choose (fun command ->
            match score query command.Name, score query command.Title with
            | Some name, Some title -> Some(command, max (name * 2) title)
            | Some name, None -> Some(command, name * 2)
            | None, Some title -> Some(command, title)
            | None, None -> None)
        |> List.sortByDescending snd
        |> List.map fst

    /// The command a prompt names (`/name argument`): `None` when the prompt is not a command,
    /// `Error` when it names none of them.
    let parse (commands: TuiCommand list) (text: string) : Result<TuiCommand * string, string> option =
        let text = text.Trim()

        if not (text.StartsWith('/')) || text.StartsWith("//", StringComparison.Ordinal) then
            None
        else
            let rest = text.Substring 1
            let space = rest.IndexOf ' '

            let name, argument =
                if space < 0 then
                    rest, ""
                else
                    rest.Substring(0, space), rest.Substring(space + 1).Trim()

            match commands |> List.tryFind (fun c -> c.Name = name.ToLowerInvariant()) with
            | Some command -> Some(Ok(command, argument))
            | None -> Some(Error("/" + name))
