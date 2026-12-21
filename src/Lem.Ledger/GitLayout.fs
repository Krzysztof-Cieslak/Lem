namespace Lem.Ledger

open Lem.Contracts

/// Where and how a git store keeps stored events (spec §12.5, T302): one file per event,
/// `.lem/ledger/<decision id>/<hex>.json` (`<hex>`: the 64 hex digits of the event's hash, without
/// `sha256:`), the stored event as indented JSON and a final `\n`. The hash is over the canonical form, so
/// the layout of a file never changes what it holds. Paths are repository-relative, `/`-separated.
[<RequireQualifiedAccess>]
module GitLayout =
    /// The directory a git store keeps its files in, relative to the repository (its existence opts in).
    [<Literal>]
    let Directory = ".lem/ledger"

    /// The store's `.gitignore`, in `Directory`: it keeps the store's temporary files (an event's
    /// `.<name>.tmp` before its move into place, and the `.<name>.<random>.tmp` the host's file writes make
    /// on the way) out of `git add`, which could otherwise list one and fail when it is gone before git reads
    /// it. Not an event's file (`parsePath` refuses it), as the README is not.
    [<Literal>]
    let IgnoreFile = ".gitignore"

    /// What `IgnoreFile` holds: `*.tmp` (gitignore's `*` also matches a leading `.`), at every depth.
    let ignoreText: string =
        "# lem writes each file of the ledger under a temporary name first: never stage those.\n*.tmp\n"

    [<Literal>]
    let private HashPrefix = "sha256:"

    [<Literal>]
    let private Extension = ".json"

    let private hex (c: char) =
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')

    let private allHex (text: string) = text |> Seq.forall hex

    /// Whether a text starts with a prefix, ordinally (no culture, as Fable compares).
    let private startsWith (prefix: string) (text: string) =
        text.Length >= prefix.Length && text.Substring(0, prefix.Length) = prefix

    let private endsWith (suffix: string) (text: string) =
        text.Length >= suffix.Length
        && text.Substring(text.Length - suffix.Length) = suffix

    /// Whether a name is a decision id: `d-` and 16 lowercase hex digits.
    let private isDecisionId (name: string) =
        name.Length = 18 && startsWith "d-" name && allHex (name.Substring 2)

    /// The file of an event of a decision: `.lem/ledger/<decision id>/<hex>.json`.
    let path (decision: DecisionId) (hash: EventHash) : string =
        let digits =
            if startsWith HashPrefix hash.Value then
                hash.Value.Substring HashPrefix.Length
            else
                hash.Value

        Directory + "/" + decision.Value + "/" + digits + Extension

    /// The decision and event hash a file's path names; anything else under `.lem/ledger` (a README,
    /// a temporary file, upper-case hex, another depth, `\` separators) is not an event's file.
    let parsePath (path: string) : Result<DecisionId * EventHash, string> =
        let prefix = Directory + "/"

        if not (startsWith prefix path) then
            Error(path + " is not under " + Directory)
        else
            let rest = path.Substring prefix.Length
            let slash = rest.IndexOf '/'

            let parts =
                if slash < 0 then
                    [ rest ]
                else
                    [ rest.Substring(0, slash); rest.Substring(slash + 1) ]

            match parts with
            | [ decision; file ] when
                isDecisionId decision
                && file.Length = 64 + Extension.Length
                && endsWith Extension file
                && allHex (file.Substring(0, 64))
                ->
                Ok(DecisionId decision, EventHash(HashPrefix + file.Substring(0, 64)))
            | _ -> Error(path + " is not " + Directory + "/<decision id>/<64 hex digits>.json")

    /// A stored event's file text: its JSON (`Codecs.storedEvent`), indented, and a final `\n`.
    let render (stored: StoredEvent) : string =
        Json.serializeIndented (Codecs.storedEvent.Encode stored) + "\n"

    /// Reads a file's text (strict JSON; a byte order mark and `\r\n` line breaks are fine): its hash
    /// must be its members' (`Codecs.readStored`, which also upcasts older versions and refuses later ones).
    let parse (text: string) : Result<StoredEvent, string> =
        match Json.parse text with
        | Error e -> Error("not JSON: " + string e)
        | Ok json -> Codecs.readStored json

    /// Reads the file at a path: as `parse`, and the event must be the one its path names.
    let parseAt (path: string) (text: string) : Result<StoredEvent, string> =
        parsePath path
        |> Result.bind (fun (decision, hash) ->
            parse text
            |> Result.bind (fun stored ->
                if stored.Decision <> decision then
                    Error(path + " holds an event of " + stored.Decision.Value)
                elif stored.Hash <> hash then
                    Error(path + " holds the event " + stored.Hash.Value)
                else
                    Ok stored))
