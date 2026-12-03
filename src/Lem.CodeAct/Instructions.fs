namespace Lem.CodeAct

open Lem
open Lem.Prompt
open Lem.Sdk
open Lem.Variants

/// A variable the hands' commands were asked to get (T138): set, or why not. Never its value.
type HandsVariable =
    {
        Name: string
        /// Why it is not set; `None` when it is.
        Missing: string option
    }

    override this.ToString() =
        match this.Missing with
        | None -> this.Name
        | Some reason -> $"{this.Name} (not set: {reason})"


/// What the strategy tells the model (pure, deterministic): the prefix's instructions and tools
/// sections, and the notes it adds to a call's suffix.
[<RequireQualifiedAccess>]
module Instructions =
    let private g = Product.kernelGlobal

    let private lines (items: string list) = String.concat "\n" items

    /// Why and how to work in the kernel (`PromptStyle.KernelFirst`, spec §6.10): language-neutral,
    /// with reasons; the interpreter's prompt pack shows it in its language.
    let private kernel: string list =
        [
            "Working in the kernel:"
            "- The kernel keeps what your cells compute, exactly, until it restarts. Your context holds what you have seen and is read again at every step, and text you retype costs output and can come out wrong. So keep results in variables and use them by name in later cells (a command's result, a file or lines you read, a search's matches, `Out[\"<cell id>\"]`), and do not retype text you have seen (file contents, command output, ids, paths): pass the variable instead."
            $"- Pass values on by name, not as text: give a variable straight to the next call (a file's text as a command's `stdin`, a search's matches to `{g}.fs.editRange`, what your cells hold to `{g}.finish`), so its text never goes through your context. What you are shown of a value is cut at a limit, but the variable keeps far more: a file you read whole, a command's output up to a much larger limit (beyond it, the result is cut too and names where all of it is: a file you can search or read by lines, or `{g}.blobs.read`). So filter long output in the cell rather than reading it."
            "- End a cell with what you need to decide the next step, not everything you have: a count, the failing tests' names, the few lines that matter. The rest stays in the kernel for the next cell."
            "- When you know the next steps, take them in one cell: read several files, loop over a search's matches, edit, then run the tests. Start a new cell where you must see a result before you can decide."
            $"- Read files with `{g}.fs.read`, a range of lines at a time, not with `sed -n`, `cat`, `head` or `tail` in the shell: it gives numbered lines and a range that `{g}.fs.editRange` takes, and lines a cell shows as its value count as seen (an edit of lines you were not shown draws a warning), which what the shell prints does not."
            $"- Search with `{g}.repo.grep` (a regular expression or plain text, in a directory, with globs), not with `grep` or `rg` piped into `head`: its matches are ranges, kept in the kernel, where you filter and count them and read around them. Run one command per `{g}.shell.run`, not chains such as `a; echo ----; b` to see several things at once: keep each result in a variable of its own."
            $"- Change the lines you read or found with `{g}.fs.editRange` and their range, so nothing is retyped; use `{g}.fs.edit` for a short text you know exactly, and do not write a whole file out again to change part of it."
        ]

    /// The system instructions of CodeAct turns in a prompt style. `Concise` is the text as it was
    /// before T146a, byte for byte (golden: tests/Lem.CodeAct.Tests/golden/instructions-concise.md).
    let text (style: PromptStyle) : string =
        lines
            [
                "You are a coding agent. You work in the user's workspace on their behalf, through the tools you are given."
                ""
                "How you work:"
                match style with
                | PromptStyle.Concise ->
                    "- Act with tool calls; each result comes back to you. Work in small steps you can check: look before you change something, and check what you changed (run the tests, or the command that shows it works)."
                | PromptStyle.KernelFirst ->
                    "- Act with tool calls; each result comes back to you. Work in steps you can check: look before you change something, and check what you changed (run the tests, or the command that shows it works). One cell can take several steps."
                "- The user may write to you while you work; their messages appear between your steps. Follow the latest ones."
                $"- End every turn by calling `await {g}.finish(result)` in a cell. When the work is done: `{{ kind: \"done\", summary, evidence?, verify? }}`: the summary says what you did and found, `evidence` lists what shows it (e.g. `{{ kind: \"command\", summary: \"bun test → 12 passed\" }}`, built from the values your cells hold), and `verify` is a command a person can run to check it. The host checks the result; if it refuses it, the call throws with the reasons: fix the result and finish again."
                "- `needInput` and `waiting` results name requests and jobs that exist. To ask the user something (a decision, missing information), reply with your question as plain text and no tool call instead: the turn waits for their answer."
                "- Some files are kept from you by content exclusions: reading one fails with `excluded`. Do not work around it."
                match style with
                | PromptStyle.Concise -> ()
                | PromptStyle.KernelFirst ->
                    ""
                    yield! kernel
            ]

    /// The tools section: which surface the conversation runs with. Its version names the surface and
    /// the version of the tools' schemas (`Tools.sectionVersion`), so a conversation keeps the tools its
    /// frame recorded.
    let tools (surface: ActionSurface) : string =
        match surface with
        | ActionSurface.CellsOnly ->
            lines
                [
                    "Your tool is `cell`: each call runs one cell in the kernel described below. Everything you do (reading, editing, running commands, finishing) happens in cells."
                ]
        | ActionSurface.Hybrid ->
            lines
                [
                    "Your tools:"
                    "- `cell` runs a cell in the kernel described below: use it for work of several steps, for values you want to keep, and to finish the turn."
                    "- `read` shows a file with line numbers; `edit` replaces text in a file; `bash` runs a command line."
                    $"`read`, `edit` and `bash` do what `{g}.fs.read`, `{g}.fs.edit` and `{g}.shell.run` do in a cell, with the same checks."
                ]

    /// What the sandbox the hands' processes run in keeps from the model (spec §9.1, §18), so that a
    /// command it refuses fails understandably: what stays read-only in the workspace (git's config
    /// and hooks: a `git config` fails with `Device or resource busy` under bubblewrap), that
    /// credentials are hidden, that the home is read-only (tools that keep state there can fail), and
    /// the network. Only when a driver confines them (the sandbox is opt-in: unsandboxed hands get no
    /// section). From the policy only, with paths relative to the workspace, so environments with the
    /// same policy share the text.
    let sandbox (policy: SandboxPolicy) : string =
        let workspace = SandboxPath.trim policy.Workspace

        let inWorkspace (paths: string list) =
            paths
            |> List.map SandboxPath.trim
            |> List.filter (fun path -> path <> workspace && SandboxPath.isUnder workspace path)
            |> List.map (fun path ->
                let relative = path.Substring(workspace.Length).TrimStart('/', '\\')
                "`" + relative.Replace('\\', '/') + "`")
            |> List.distinct

        let listed (items: string list) =
            match List.rev items with
            | [] -> ""
            | [ one ] -> one
            | last :: rest -> String.concat ", " (List.rev rest) + " and " + last

        let kept = inWorkspace policy.Protected
        let hidden = inWorkspace policy.Denied

        lines
            [
                "Your commands and cells run in a sandbox that the host set up. It is a boundary: do not try to get around it; when it keeps you from a step, say so and leave the step to the user."
                match policy.WorkspaceAccess with
                | WorkspaceAccess.ReadOnly -> "- The workspace is read-only: you can read it, not change it."
                | WorkspaceAccess.ReadWrite when kept.IsEmpty -> "- You can change files in the workspace."
                | WorkspaceAccess.ReadWrite ->
                    $"- You can change files in the workspace, except {listed kept}: they stay read-only, because what is there runs later outside the sandbox. Commands that write them fail: `git config`, `git remote add`, setting an upstream or installing hooks fail with errors such as `could not write config file .git/config: Device or resource busy` or `Operation not permitted`."
                if not hidden.IsEmpty then
                    $"- {listed hidden} cannot be read."
                "- Outside the workspace only temporary files (`$TMPDIR`), the environment's caches and paths the host made writable can be written; the rest of the machine, the home directory included, is read-only. Common tools' caches (`XDG_CACHE_HOME`, Bun, npm, Yarn, pip, Go modules) are the environment's own, so they may download again; tools that keep state in the home directory (NuGet's packages, Cargo's registry, build servers such as MSBuild's) can fail. When one does, say so: the user can make its directory writable (`sandbox.writable`) or run the step."
                "- Credentials are hidden: SSH and GPG keys, cloud and package registry tokens and the files that hold them (such as `~/.nuget/NuGet/NuGet.Config`, `~/.npmrc`, `~/.yarnrc.yml`), logins of tools such as `gh`. What needs them (pushing, signing commits, publishing, logging in) fails, and so can a tool that reads one of those files."
                match policy.Network with
                | NetworkAccess.Allowed -> "- The network is available."
                | NetworkAccess.Denied -> "- There is no network: downloads and other connections fail."
            ]

    /// What the variables a person chose for the environment's commands give the model (T138): which
    /// are set (never their values, which are redacted), and which were asked for and left out.
    let variables (chosen: HandsVariable list) : string =
        let quoted (names: string list) =
            names |> List.map (fun name -> "`" + name + "`") |> String.concat ", "

        let set = chosen |> List.filter (fun v -> v.Missing.IsNone) |> List.map _.Name
        let verb = if set.Length = 1 then "is" else "are"


        let github =
            set |> List.exists (fun name -> name = "GH_TOKEN" || name = "GITHUB_TOKEN")

        String.concat
            "\n"
            [
                if not set.IsEmpty then
                    $"{quoted set} {verb} set for your commands (shell commands and terminals; not for a cell's own process), chosen by the user."

                    if github then
                        "- `gh` is authenticated, and `git` can push and fetch over HTTPS through it (`gh auth setup-git` if git asks for a password)."

                    "- Credentials among them are replaced by `[redacted NAME]` in everything you read: never print, encode or copy them; use them through the tools that read them."
                for variable in chosen do
                    match variable.Missing with
                    | Some reason ->
                        $"- `{variable.Name}` was asked for but is not set ({reason}). If a step needs it, say so and leave it to the user."
                    | None -> ()
            ]

    /// The prefix's sections: the instructions in the prompt style, the tools (their version names the
    /// surface and the tools' schemas), the interpreter's prompt (its pack for the same style), the
    /// sandbox's description when one confines the hands' processes, and the chosen variables. The
    /// same profile gives the same sections at every step; a changed style reaches a conversation as
    /// an `Updated` frame.
    let sections
        (style: PromptStyle)
        (toolSet: ToolSet)
        (interpreter: string)
        (sandboxPolicy: SandboxPolicy option)
        (chosen: HandsVariable list)
        : Block list =
        Sections.ordered
            [
                Sections.instructions (text style)
                {
                    Id = "tools"
                    Version = Some(Tools.sectionVersion toolSet)
                    Pieces = [ Piece.Text(tools toolSet.Surface) ]
                }
                Sections.interpreter interpreter
                {
                    Id = "sandbox"
                    Version = None
                    Pieces =
                        match sandboxPolicy with
                        | Some policy -> [ Piece.Text(sandbox policy) ]
                        | None -> []
                }
                {
                    Id = "variables"
                    Version = None
                    Pieces =
                        if chosen.IsEmpty then
                            []
                        else
                            [ Piece.Text(variables chosen) ]
                }
            ]

    /// The tools a conversation's frame recorded (surface and schemas' version), if it has one.
    let recordedTools (current: Block list) : ToolSet option =
        current
        |> List.tryFind (fun block -> block.Id = "tools")
        |> Option.bind (fun block -> block.Version)
        |> Option.bind Tools.ofSectionVersion

    let private note (id: string) (text: string) : Block =
        {
            Id = "note:" + id
            Version = None
            Pieces = [ Piece.Text text ]
        }

    /// After a reply without a tool call (policy `nudge`).
    let nudge: Block =
        note
            "text-only"
            $"[Note: your last reply had no tool call. If the work is done, end the turn with `await {g}.finish({{ kind: \"done\", … }})` in a cell. If you need the user, reply with your question as plain text again.]"

    /// After a reply cut at the output limit.
    let lengthCut: Block =
        note
            "length"
            "[Note: your last reply was cut at the output limit, and a call it was writing did not run. Go on in smaller steps: shorter replies, smaller cells.]"

    /// When the loop guard sees the same action with the same result again.
    let loopWarning (count: int) : Block =
        note
            "loop"
            $"[Note: you did the same thing {count} times with the same result. Try something different, or reply with a question for the user.]"

    /// When a turn has few steps left.
    let budgetWarning (left: int) : Block =
        note "budget" $"[Note: this turn has {left} steps left. Finish, or reply with what is left to do.]"

    /// What is left of the turn's time budget (T155), at every step: at the first, the budget and how
    /// to plan for it; when little is left, to finish.
    let timeLeft (budget: System.TimeSpan) (left: System.TimeSpan) (first: bool) : Block =
        let total = TimeBudget.describe budget
        let remaining = TimeBudget.describe left

        let text =
            String.concat
                ""
                [
                    if first then
                        $"[Time: this turn has a time budget of {total}, with {remaining} left. When it runs out, a cell running then is stopped with the commands it runs, and the turn stops. Plan for it: give commands timeouts within the time left, run work that may take long (a large build, a download, a training run) as a background job and check on it between steps, so you see how far it got and can decide in time, and finish before the time runs out, saying what is left if the work is not done."
                    else
                        $"[Time: {remaining} left of this turn's {total}."
                    if TimeBudget.isShort budget left then
                        $" Finish now: end the turn with `await {g}.finish({{ kind: \"done\", … }})`, saying what you did and what is left."
                    "]"
                ]

        note "time" text

    /// What a summary request asks after the conversation (compaction, spec §5): a summary that
    /// replaces the conversation so far in the model's context, written as plain text.
    let summarize (focus: string option) : string =
        lines
            [
                "[Compaction: your context is filling up. Everything above this note will be replaced in your context by a summary you write now; what comes after it stays as it is. Reply with that summary only, as plain text, and call no tool.]"
                ""
                "Write it for yourself, to go on with the work without the details:"
                "- the user's requests and instructions (quote short ones), and decisions made and why;"
                "- what you did and found: the files you read and changed (their paths), the commands that mattered and what they showed, errors and how they were solved;"
                "- the current state, and what is left to do, in order;"
                $"- the cells and tool calls whose values or results you may need again, by id: `{g}.recall(id)` gives back a cell's value."
                match focus with
                | Some focus when not (System.String.IsNullOrWhiteSpace focus) ->
                    ""
                    "Keep in particular: " + focus.Trim()
                | _ -> ()
            ]

    /// After the model asked to compact and it did not happen (nothing to summarize yet, or the summary
    /// failed).
    let compactionFailed (reason: string) : Block =
        note "compaction" $"[Note: the conversation was not compacted: {reason}.]"
