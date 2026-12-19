namespace Lem.CodeAct

open System
open Lem.Contracts
open Lem.Effects
open Lem.Variants
open Lem.Prompt
open Lem.Sdk

/// What a reply without a tool call does (spec §4.5: explicit policies for text-only replies).
[<RequireQualifiedAccess>]
type TextOnlyPolicy =
    /// The next call reminds the model how a turn ends; a second text-only reply in the turn is a
    /// question to the user (`Ask`).
    | Nudge
    /// The reply is a question to the user: the turn ends `NeedInput` on a question request.
    | Ask
    /// The reply is the turn's result: `Done` with the text as its summary and no evidence.
    | Done

    override this.ToString() =
        match this with
        | Nudge -> "nudge"
        | Ask -> "ask"
        | Done -> "done"

/// Where the agent's questions go (T301g, `codeact.questions`).
[<RequireQualifiedAccess>]
type QuestionsMode =
    /// An `agent.question` request of the session, answered with text by a client that answers them.
    | Request
    /// A text-only reply's question is a `Text` decision of the ledger, in the session's scope, asked
    /// as `lem.ledger.ask` asks (its `ledger.decision` request); without a ledger in the hands, a request.
    /// The loop guard's and budgets' questions stay requests.
    | Decision

    override this.ToString() =
        match this with
        | Request -> "request"
        | Decision -> "decision"

/// What a reply cut at the output limit does.
[<RequireQualifiedAccess>]
type LengthPolicy =
    /// Its complete calls run, and the next call tells the model to go on in smaller pieces, up to
    /// `LengthRetries` cuts in a row.
    | Continue
    /// The turn fails.
    | Fail

    override this.ToString() =
        match this with
        | Continue -> "continue"
        | Fail -> "fail"

/// Whether `Done` must point to evidence (spec §4.5, §6.5).
[<RequireQualifiedAccess>]
type EvidencePolicy =
    | Optional
    | Required

    override this.ToString() =
        match this with
        | Optional -> "optional"
        | Required -> "required"

/// When the strategy compacts a conversation (spec §5 compaction).
[<RequireQualifiedAccess>]
type CompactionMode =
    /// When the prompt reaches `codeact.compaction.threshold` of the model's window (prepared in the
    /// background while the step's actions run), when the window overflows, and when the model asks.
    | Auto
    /// Only when the window overflows, and when the model asks.
    | Overflow
    /// Never: a conversation that does not fit fails the turn, and the model cannot ask.
    | Off

    override this.ToString() =
        match this with
        | Auto -> "auto"
        | Overflow -> "overflow"
        | Off -> "off"

/// The CodeAct strategy's variant slots (spec §15): its policies, budgets and bounds. Core slots defined
/// next to the code that reads them: the host registers `CodeActSlots.all` (with `PromptSlots.all`,
/// `Slots.all` and `ContentExclusions.slots`). Defaults are provisional until evals decide.
[<RequireQualifiedAccess>]
module CodeActSlots =
    let private count (low: int) = Codec.int |> Codec.atLeast low

    /// `codeact.policy.textOnly`: `nudge`, `ask` or `done`.
    let textOnly: Slot<TextOnlyPolicy> =
        Slot.enum
            "codeact.policy.textOnly"
            "What a reply without a tool call does: nudge (remind the model once how a turn ends, then treat it as a question), ask (a question to the user), done (the turn's result)."
            [
                TextOnlyPolicy.Nudge, "nudge"
                TextOnlyPolicy.Ask, "ask"
                TextOnlyPolicy.Done, "done"
            ]
            TextOnlyPolicy.Nudge

    /// `codeact.questions`: `request` or `decision` (T301g).
    let questions: Slot<QuestionsMode> =
        Slot.enum
            "codeact.questions"
            "Where the agent's questions go: decision (a question a reply without a tool call asks is a decision of the ledger, answered from the decision card or lem ledger settle; without a ledger, a request) or request (an agent.question request, answered with text). The loop guard's and budgets' questions are always requests."
            [ QuestionsMode.Request, "request"; QuestionsMode.Decision, "decision" ]
            QuestionsMode.Decision

    /// `codeact.policy.lengthCut`: `continue` or `fail`.
    let lengthCut: Slot<LengthPolicy> =
        Slot.enum
            "codeact.policy.lengthCut"
            "What a reply cut at the output limit does: continue (run its complete calls and ask for smaller steps) or fail the turn."
            [ LengthPolicy.Continue, "continue"; LengthPolicy.Fail, "fail" ]
            LengthPolicy.Continue

    /// `codeact.policy.lengthRetries`: how many cut replies in a row a turn continues after.
    let lengthRetries: Slot<int> =
        Slot.create
            "codeact.policy.lengthRetries"
            "How many replies in a row may be cut at the output limit before the turn fails."
            (count 0)
            2

    /// `codeact.policy.emptyRetries`: how often an empty reply is asked for again.
    let emptyRetries: Slot<int> =
        Slot.create
            "codeact.policy.emptyRetries"
            "How often an empty reply (no text and no tool call) is asked for again before the turn fails."
            (count 0)
            2

    /// `codeact.policy.refusalRetries`: how often a refused or filtered reply is asked for again (T150).
    let refusalRetries: Slot<int> =
        Slot.create
            "codeact.policy.refusalRetries"
            "How often a reply the model refused or the provider's content filter stopped is asked for again (the same request) before the turn fails on it."
            (count 0)
            2

    /// `codeact.policy.modelRetries`: how often a retryable model error is retried.
    let modelRetries: Slot<int> =
        Slot.create
            "codeact.policy.modelRetries"
            "How often a call that failed with a retryable error (rate limit, overload, server or connection error) is tried again."
            (count 0)
            4

    /// `codeact.policy.retryDelayMs`: the first wait before a retry; it doubles with each attempt.
    let retryDelayMs: Slot<int> =
        Slot.create
            "codeact.policy.retryDelayMs"
            "Milliseconds before the first retry of a model call; each further retry waits twice as long (at most a minute), or as long as the provider asked."
            (count 0)
            1000

    /// `codeact.loopGuard.repeats`: how many identical actions with identical results stop a turn.
    let loopRepeats: Slot<int> =
        Slot.create
            "codeact.loopGuard.repeats"
            "How many times the same action with the same result may happen in a turn before it stops and asks the user (one fewer warns the model); 0 turns the guard off."
            (count 0)
            3

    /// `codeact.budget.steps`: the model calls a turn may make.
    let maxSteps: Slot<int> =
        Slot.create
            "codeact.budget.steps"
            "How many model calls a turn may make before it stops and asks the user to go on."
            (count 1)
            100

    /// `codeact.budget.tokens`: the tokens (input and output, over every call) a turn may use.
    let maxTokens: Slot<int option> =
        Slot.create
            "codeact.budget.tokens"
            "How many tokens (input plus output, summed over the turn's model calls) a turn may use before it stops and asks the user to go on; null for no limit."
            (Codec.option (count 1))
            None

    /// `codeact.budget.seconds`: how long a turn may take (T155).
    let timeBudget: Slot<int option> =
        Slot.create
            "codeact.budget.seconds"
            "How many seconds a turn may take, from its start (a turn that resumes after waiting for background jobs goes on with the time its work had left): the model is told what is left at each step, a cell's timeout is at most what is left, and once the time is up the turn stops and asks the user to go on; null for no limit."
            (Codec.option (count 1))
            None

    /// `codeact.maxOutputTokens`: the output limit of each call.
    let maxOutputTokens: Slot<int option> =
        Slot.create
            "codeact.maxOutputTokens"
            "The most tokens one model reply may have; null for the model's own limit."
            (Codec.option (count 1))
            None

    /// `codeact.cell.timeoutMs`: how long a cell may run (its own time; its commands get as much again).
    let cellTimeoutMs: Slot<int> =
        Slot.create
            "codeact.cell.timeoutMs"
            "Milliseconds a cell may run before the kernel stops it. Time its host calls take does not count (a person's approval may take long); the commands it runs share as much again."
            (count 1)
            600000

    /// `codeact.cell.wallMs` (T304k): how long a cell may take in all, host calls included.
    let cellWallMs: Slot<int> =
        Slot.create
            "codeact.cell.wallMs"
            "Milliseconds a cell may take in all, host calls included (waits for runs, agents and workflows), but not while a person is asked for a grant or approval; then the host stops the cell, and the runs it started go on. A cell's own timeoutMs argument overrides it."
            (count 1)
            1800000

    /// `codeact.cell.maxTimeoutMs` (T304k): the most a cell's `timeoutMs` argument may ask.
    let cellMaxTimeoutMs: Slot<int> =
        Slot.create
            "codeact.cell.maxTimeoutMs"
            "The most milliseconds a cell's timeoutMs argument may ask for (its wall time, and its own time when larger); larger values are capped."
            (count 1)
            7200000

    /// `codeact.cell.typeCheck`: whether cells with type errors are refused.
    let typeCheck: Slot<bool> =
        Slot.create
            "codeact.cell.typeCheck"
            "Whether a cell with type errors is refused (not run), where the interpreter can check cells."
            Codec.bool
            false
        |> Slot.withChoices [ false; true ]

    /// `codeact.output.maxChars`: what the model is shown of a cell's output and of a command's.
    let outputChars: Slot<int> =
        Slot.create
            "codeact.output.maxChars"
            "Characters the model is shown of a cell's output and of each output stream of a command (the head and the tail)."
            (count 256)
            16000

    /// `codeact.output.keepChars`: what a command's result keeps of each stream for cells (T148).
    let outputKeepChars: Slot<int> =
        Slot.create
            "codeact.output.keepChars"
            "Characters a command's result keeps of each output stream for cells to process (the head and the tail; beyond, all of it goes to the environment's blob store); never fewer than codeact.output.maxChars. At most a million, so a result stays within a host call's message."
            (Codec.int |> Codec.between 256 1_000_000)
            1_000_000

    /// `codeact.receipt.maxChars`: the length of a receipt.
    let receiptChars: Slot<int> =
        Slot.create
            "codeact.receipt.maxChars"
            "Characters of an action's result the model sees (the head and the tail)."
            (count 256)
            20000

    /// `codeact.read.maxLines`: the lines one hybrid `read` shows.
    let readLines: Slot<int> =
        Slot.create
            "codeact.read.maxLines"
            "The most lines one read (hybrid action surface) shows; read further with an offset."
            (count 1)
            2000

    /// `codeact.read.maxChars`: the characters of a file one read or a cell's file value shows.
    let readChars: Slot<int> =
        Slot.create
            "codeact.read.maxChars"
            "The most characters of a file one read (or a cell ending with a file) shows: a larger file shows its head and tail, the lines left out and how to read them, and a Markdown file its headings."
            (count 256)
            16000

    /// `codeact.finish.evidence`: `optional` or `required`.
    let evidence: Slot<EvidencePolicy> =
        Slot.enum
            "codeact.finish.evidence"
            "Whether a done result must point to evidence: optional or required."
            [ EvidencePolicy.Optional, "optional"; EvidencePolicy.Required, "required" ]
            EvidencePolicy.Optional

    /// `codeact.journal.snapshots`: whether each step records the workspace before its actions, and
    /// each action but `read` after it, so its receipt says which files it changed (T205a).
    let snapshots: Slot<bool> =
        Slot.create
            "codeact.journal.snapshots"
            "Whether each step records a snapshot of the workspace before its actions and after each action but read, where the environment has snapshots, so that receipts say which files an action changed and a call in doubt after the host stopped shows what it changed."
            Codec.bool
            true
        |> Slot.withChoices [ true; false ]

    /// `codeact.recall.maxBytes`: the largest value (its JSON) the journal keeps for `recall`.
    let recallMaxBytes: Slot<int> =
        Slot.create
            "codeact.recall.maxBytes"
            "The most bytes of JSON of a cell's value the journal keeps for recall after a kernel restart (values beyond values.inlineMaxBytes go to the host's blob store); 0 keeps none."
            (count 0)
            (4 * 1024 * 1024)

    /// `codeact.recall.restore`: how many kept values a new kernel gets back as `Out[cell]`.
    let recallRestore: Slot<int> =
        Slot.create
            "codeact.recall.restore"
            "How many of the latest kept values a new kernel gets back as Out[cell] when it starts after another (lem.recall gives back any kept value)."
            (count 0)
            20

    /// `codeact.compaction.mode`: `auto`, `overflow` or `off`.
    let compactionMode: Slot<CompactionMode> =
        Slot.enum
            "codeact.compaction.mode"
            "When the conversation's oldest part is replaced by a summary the model writes: auto (when the prompt reaches codeact.compaction.threshold of the model's context window, when the window overflows, and when the model asks), overflow (only when the window overflows, and when the model asks), or off."
            [
                CompactionMode.Auto, "auto"
                CompactionMode.Overflow, "overflow"
                CompactionMode.Off, "off"
            ]
            CompactionMode.Auto

    /// `codeact.compaction.threshold`: the share of the window that starts a compaction.
    let compactionThreshold: Slot<int> =
        Slot.create
            "codeact.compaction.threshold"
            "The percentage of the model's context window the prompt may fill before it is compacted (mode auto)."
            (Codec.int |> Codec.atLeast 10 |> Codec.atMost 95)
            80

    /// `codeact.compaction.keep`: the share of the window the newest history keeps as it is.
    let compactionKeep: Slot<int> =
        Slot.create
            "codeact.compaction.keep"
            "The percentage of the model's context window the newest part of the conversation keeps as it is when the part before it is summarized."
            (Codec.int |> Codec.atLeast 0 |> Codec.atMost 90)
            30

    /// `codeact.compaction.summaryTokens`: the output limit of a summary.
    let summaryTokens: Slot<int> =
        Slot.create
            "codeact.compaction.summaryTokens"
            "The most tokens the model may write for a summary of the conversation's oldest part."
            (count 256)
            8192

    /// `codeact.prompt.style`: `concise` or `kernel-first` (spec §6.10). It selects the instructions'
    /// text and the interpreter's prompt pack; `concise` is the prompt as it was before T146a.
    let promptStyle: Slot<PromptStyle> =
        Slot.enum
            "codeact.prompt.style"
            "How much the prompt teaches working in the kernel: concise (how to write cells, with examples of single steps) or kernel-first (also why to keep results in variables and pass them on by name, and to read, search and edit through the bridge rather than the shell, with examples that carry values across cells)."
            [ PromptStyle.Concise, "concise"; PromptStyle.KernelFirst, "kernel-first" ]
            PromptStyle.KernelFirst

    /// `codeact.hints.retypedChars`: how much retyped receipt text earns a cell the retyped-text hint.
    let retypedChars: Slot<int> =
        Slot.create
            "codeact.hints.retypedChars"
            "A cell whose code and texts retype at least this many characters of what an earlier receipt in the history showed gets one line at the end of its receipt naming the value that holds them (Out[...]), to use by name instead; 0 turns the hint off."
            (count 0)
            200

    /// The strategy's slots, for the host's registry.
    let all: SlotInfo list =
        [
            Slot.info textOnly
            Slot.info questions
            Slot.info lengthCut
            Slot.info lengthRetries
            Slot.info emptyRetries
            Slot.info refusalRetries
            Slot.info modelRetries
            Slot.info retryDelayMs
            Slot.info loopRepeats
            Slot.info maxSteps
            Slot.info maxTokens
            Slot.info timeBudget
            Slot.info maxOutputTokens
            Slot.info cellTimeoutMs
            Slot.info cellWallMs
            Slot.info cellMaxTimeoutMs
            Slot.info typeCheck
            Slot.info outputChars
            Slot.info outputKeepChars
            Slot.info receiptChars
            Slot.info readLines
            Slot.info readChars
            Slot.info evidence
            Slot.info snapshots
            Slot.info recallMaxBytes
            Slot.info recallRestore
            Slot.info compactionMode
            Slot.info compactionThreshold
            Slot.info compactionKeep
            Slot.info summaryTokens
            Slot.info promptStyle
            Slot.info retypedChars
        ]

    /// Every slot a turn reads: the core's, the render's, content exclusions', the strategy's and its
    /// grants guard's.
    let read: SlotInfo list =
        Slots.all @ PromptSlots.all @ ContentExclusions.slots @ all @ GrantSlots.all

/// When and how a conversation is compacted (`codeact.compaction.*`).
type CompactionSettings =
    {
        Mode: CompactionMode
        /// Percent of the model's context window.
        Threshold: int
        /// Percent of the model's context window.
        Keep: int
        SummaryTokens: int
    }

    override this.ToString() =
        $"compaction {this.Mode} (at {this.Threshold} percent, keep {this.Keep} percent, summary {this.SummaryTokens} tokens)"

/// What a turn runs with, read once at its start through `IVariants` (recorded and replayable).
type CodeActSettings =
    {
        /// `agent.actionSurface`; a conversation keeps the surface its frame recorded.
        Surface: ActionSurface
        /// `edit.guard`: whether `fs.edit` checks the lines it changes were seen (spec §6.8).
        EditGuard: Lem.Variants.EditGuard
        /// `model.role.main`.
        Model: string option
        Prompt: PromptSettings
        Exclusions: ExclusionSettings
        TextOnly: TextOnlyPolicy
        /// The turn's variants, for the slots read only where they matter: `codeact.questions` is read only when a
        /// reply's question could be a decision (a ledger in the hands), so recordings made before T301g, which
        /// never read it, replay unchanged.
        Profile: Variants option
        LengthCut: LengthPolicy
        LengthRetries: int
        EmptyRetries: int
        /// `codeact.policy.refusalRetries`.
        RefusalRetries: int
        ModelRetries: int
        RetryDelay: TimeSpan
        LoopRepeats: int
        MaxSteps: int
        MaxTokens: int option
        /// `codeact.budget.seconds`: how long the turn may take.
        TimeBudget: TimeSpan option
        MaxOutputTokens: int option
        CellTimeoutMs: int
        /// `codeact.cell.wallMs` (T304k).
        CellWallMs: int
        /// `codeact.cell.maxTimeoutMs` (T304k).
        CellMaxTimeoutMs: int
        TypeCheck: bool
        OutputChars: int
        /// `codeact.output.keepChars`.
        KeepChars: int
        ReceiptChars: int
        ReadLines: int
        ReadChars: int
        Evidence: EvidencePolicy
        /// `values.previewLimits`: previews of cells' values.
        PreviewLimits: Limits
        /// `values.inlineMaxBytes`: the largest value a kernel copies inline.
        InlineBytes: int
        /// `values.argumentMaxBytes`: the largest argument of a host call a kernel passes inline.
        ArgumentBytes: int
        /// `codeact.journal.snapshots`.
        Snapshots: bool
        /// `codeact.recall.maxBytes`.
        RecallMaxBytes: int
        /// `codeact.recall.restore`.
        RecallRestore: int
        /// `codeact.compaction.*`.
        Compaction: CompactionSettings
        /// `codeact.prompt.style`: the instructions' text and the interpreter's prompt pack.
        PromptStyle: PromptStyle
        /// `codeact.hints.retypedChars`: 0 turns the retyped-text hint off.
        RetypedChars: int
    }

    override this.ToString() =
        $"codeact settings ({this.Surface}, steps {this.MaxSteps}, text-only {this.TextOnly}, length {this.LengthCut})"

[<RequireQualifiedAccess>]
module CodeActSettings =
    /// Reads the settings through `IVariants`.
    let read<'R when 'R :> IVariants> : Eff<'R, CodeActSettings> =
        eff {
            let! surface = Variants.get Slots.actionSurface
            let! editGuard = Variants.get Slots.editGuard
            let! model = Variants.get (Slots.modelRole "main")
            let! prompt = PromptSettings.read
            let! exclusions = ContentExclusions.read
            let! textOnly = Variants.get CodeActSlots.textOnly
            let! lengthCut = Variants.get CodeActSlots.lengthCut
            let! lengthRetries = Variants.get CodeActSlots.lengthRetries
            let! emptyRetries = Variants.get CodeActSlots.emptyRetries
            let! refusalRetries = Variants.get CodeActSlots.refusalRetries
            let! modelRetries = Variants.get CodeActSlots.modelRetries
            let! retryDelay = Variants.get CodeActSlots.retryDelayMs
            let! loopRepeats = Variants.get CodeActSlots.loopRepeats
            let! maxSteps = Variants.get CodeActSlots.maxSteps
            let! maxTokens = Variants.get CodeActSlots.maxTokens
            let! timeBudget = Variants.get CodeActSlots.timeBudget
            let! maxOutputTokens = Variants.get CodeActSlots.maxOutputTokens
            let! cellTimeout = Variants.get CodeActSlots.cellTimeoutMs
            let! cellWall = Variants.get CodeActSlots.cellWallMs
            let! cellMaxTimeout = Variants.get CodeActSlots.cellMaxTimeoutMs
            let! typeCheck = Variants.get CodeActSlots.typeCheck
            let! outputChars = Variants.get CodeActSlots.outputChars
            let! keepChars = Variants.get CodeActSlots.outputKeepChars
            let! receiptChars = Variants.get CodeActSlots.receiptChars
            let! readLines = Variants.get CodeActSlots.readLines
            let! readChars = Variants.get CodeActSlots.readChars
            let! evidence = Variants.get CodeActSlots.evidence
            let! inlineBytes = Variants.get Slots.inlineValueMaxBytes
            let! argumentBytes = Variants.get Slots.argumentMaxBytes
            let! snapshots = Variants.get CodeActSlots.snapshots
            let! recallMaxBytes = Variants.get CodeActSlots.recallMaxBytes
            let! recallRestore = Variants.get CodeActSlots.recallRestore
            let! compactionMode = Variants.get CodeActSlots.compactionMode
            let! compactionThreshold = Variants.get CodeActSlots.compactionThreshold
            let! compactionKeep = Variants.get CodeActSlots.compactionKeep
            let! summaryTokens = Variants.get CodeActSlots.summaryTokens
            let! promptStyle = Variants.get CodeActSlots.promptStyle
            let! retypedChars = Variants.get CodeActSlots.retypedChars

            return
                {
                    Surface = surface
                    EditGuard = editGuard
                    Model = model
                    Prompt = prompt
                    Exclusions = exclusions
                    TextOnly = textOnly
                    Profile = None
                    LengthCut = lengthCut
                    LengthRetries = lengthRetries
                    EmptyRetries = emptyRetries
                    RefusalRetries = refusalRetries
                    ModelRetries = modelRetries
                    RetryDelay = TimeSpan.FromMilliseconds(float retryDelay)
                    LoopRepeats = loopRepeats
                    MaxSteps = maxSteps
                    MaxTokens = maxTokens
                    TimeBudget = timeBudget |> Option.map (fun seconds -> TimeSpan.FromSeconds(float seconds))
                    MaxOutputTokens = maxOutputTokens
                    CellTimeoutMs = cellTimeout
                    CellWallMs = cellWall
                    CellMaxTimeoutMs = cellMaxTimeout
                    TypeCheck = typeCheck
                    OutputChars = outputChars
                    KeepChars = keepChars
                    ReceiptChars = receiptChars
                    ReadLines = readLines
                    ReadChars = readChars
                    Evidence = evidence
                    PreviewLimits = prompt.Limits
                    InlineBytes = inlineBytes
                    ArgumentBytes = argumentBytes
                    Snapshots = snapshots
                    RecallMaxBytes = recallMaxBytes
                    RecallRestore = recallRestore
                    Compaction =
                        {
                            Mode = compactionMode
                            Threshold = compactionThreshold
                            Keep = compactionKeep
                            SummaryTokens = summaryTokens
                        }
                    PromptStyle = promptStyle
                    RetypedChars = retypedChars
                }
        }

    type private VariantsEnv =
        {
            Variants: Variants
        }

        interface IVariants with
            member env.Variants = env.Variants

    /// The settings of a variants interpreter (a turn's profile), whatever the caller's environment.
    let ofVariants<'R> (variants: Variants) : Eff<'R, CodeActSettings> =
        fun _ ->
            (read
             |> Eff.map (fun settings ->
                 { settings with
                     Profile = Some variants
                 }))
                { Variants = variants }

    /// `codeact.questions` of the turn's variants (T301g), read when a question could be a decision.
    let questions<'R> (settings: CodeActSettings) : Eff<'R, QuestionsMode> =
        match settings.Profile with
        | Some variants -> fun _ -> Variants.get CodeActSlots.questions { Variants = variants }
        | None -> Eff.ret CodeActSlots.questions.Default
