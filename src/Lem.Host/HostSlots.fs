namespace Lem.Host

open Lem.Contracts
open Lem.Variants
open Lem.Prompt
open Lem.CodeAct
open Lem.Identity.Host
open Lem.Auth

/// How hard the host's stores work to keep what they committed (`Durability` of Lem.Store.Live).
[<RequireQualifiedAccess>]
type StoreDurability =
    | Full
    | Normal

    override this.ToString() =
        match this with
        | Full -> "full"
        | Normal -> "normal"

/// The host's own variant slots: what the composition root reads when it opens its stores and starts
/// its sessions (docs/modules/host.md). Read from the host's resolution (host config, explicit flags,
/// policy), never from a session's profile.
[<RequireQualifiedAccess>]
module HostSlots =
    /// `host.store.durability`: `full` (commits on disk before they return) or `normal` (commits
    /// survive a process crash, not an OS crash). Privileged: a project must not weaken it.
    let durability: Slot<StoreDurability> =
        Slot.enum
            "host.store.durability"
            "How hard the host's event and blob stores work to keep what they committed: full (synced on every commit) or normal (survives a process crash, not power loss)."
            [ StoreDurability.Full, "full"; StoreDurability.Normal, "normal" ]
            StoreDurability.Full
        |> Slot.privileged

    /// `sessions.snapshotEvery`: a session's snapshot is saved once this many events were appended.
    let snapshotEvery: Slot<int> =
        Slot.create
            "sessions.snapshotEvery"
            "A session's state is saved as a snapshot once this many events were appended after the last one."
            (Codec.int |> Codec.between 1 1_000_000)
            256

    /// `sessions.subscribeMaxGap`: a subscriber further behind gets the latest snapshot first.
    let subscribeMaxGap: Slot<int> =
        Slot.create
            "sessions.subscribeMaxGap"
            "A client that subscribes more than this many events behind gets the session's latest snapshot first."
            (Codec.int |> Codec.between 1 1_000_000)
            1024

    /// `sessions.profileAttempts`: how often an override is resolved again when another client
    /// changed the session's profile meanwhile.
    let profileAttempts: Slot<int> =
        Slot.create
            "sessions.profileAttempts"
            "How often a session override is resolved again when another client changed the session's profile meanwhile."
            (Codec.int |> Codec.between 1 20)
            3

    /// `agent.interpreter`: the interpreter cells run on (an `interpreter` contribution's id).
    let interpreter: Slot<string> =
        Slot.create
            "agent.interpreter"
            "The interpreter the agent's cells run on: the id of an interpreter an extension contributes (bun-ts)."
            (Codec.string |> Codec.pattern "^[a-z][a-z0-9-]*$")
            "bun-ts"

    /// `ledger.anchors.follow`: `turn` follows decisions' code spans through the files each turn changed
    /// (T301i: `Reanchored`, `AnchorLost`); `off` leaves them to the lazy checks of `relevant` and `check`.
    let anchorsFollow: Slot<Lem.Ledger.Host.FollowMode> =
        Slot.enum
            "ledger.anchors.follow"
            "When decisions' code-span anchors follow edits: turn (at the end of each turn, through the files it changed: moved spans are reanchored, broken ones lost) or off (only the read-only checks of relevant and check)."
            [
                Lem.Ledger.Host.FollowMode.Turn, "turn"
                Lem.Ledger.Host.FollowMode.Off, "off"
            ]
            Lem.Ledger.Host.FollowMode.Turn

    /// `ledger.anchors.git`: `follow` follows the repository's decisions' code spans over the commits HEAD moves
    /// through (T302h: pulls, merges, commits and checkouts made outside lem, noticed when the git store's
    /// fingerprint changed); `off` leaves them to turns' ends and the lazy checks. Read once, by the host.
    let anchorsGit: Slot<Lem.Ledger.Host.GitFollow> =
        Slot.enum
            "ledger.anchors.git"
            "Whether the repository's decisions' code-span anchors follow git: follow (pulls, merges, commits and checkouts made outside lem, in a workspace whose ledger is in git: moved spans are reanchored, broken ones lost, and a switch to a branch that does not descend only moves them) or off (only turns' ends and the read-only checks of relevant and check)."
            [
                Lem.Ledger.Host.GitFollow.Follow, "follow"
                Lem.Ledger.Host.GitFollow.Off, "off"
            ]
            Lem.Ledger.Host.GitFollow.Follow

    /// The host's slots.
    let all: SlotInfo list =
        [
            Slot.info durability
            Slot.info snapshotEvery
            Slot.info subscribeMaxGap
            Slot.info profileAttempts
            Slot.info interpreter
            Slot.info anchorsFollow
            Slot.info anchorsGit
        ]

    /// Every core slot a host registers: the variants module's, the prompt render's, the CodeAct
    /// strategy's and its grants guard's, identity's, service credentials', the sandbox's, recording's,
    /// the TUI's and the host's. Extensions contribute theirs (content exclusions among them, from
    /// `lem.egress.exclusions`).
    let core: SlotInfo list =
        Slots.all
        @ PromptSlots.all
        @ CodeActSlots.all
        @ GrantSlots.all
        @ IdentitySlots.all
        @ AuthSlots.all
        @ Lem.Environments.SandboxSlots.all
        @ Lem.Environments.VariableSlots.all
        @ Lem.Replay.RecordingSlots.all
        @ Lem.Tui.TuiSlots.all
        @ all
