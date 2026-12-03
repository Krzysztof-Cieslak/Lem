namespace Lem.Components

open System
open Lem.Contracts
open Lem.Sdk

/// A filter on the items of an array in a selector.
[<RequireQualifiedAccess>]
type SelectorFilter =
    /// `[*]`: every item.
    | All
    /// `[name=value]`: items whose member is the value.
    | Equals of name: string * value: string
    /// `[name^=value]`: items whose member starts with the value.
    | StartsWith of name: string * value: string
    /// `[name$=value]`: items whose member ends with the value.
    | EndsWith of name: string * value: string

    override this.ToString() =
        match this with
        | All -> "[*]"
        | Equals(name, value) -> $"[{name}={value}]"
        | StartsWith(name, value) -> $"[{name}^={value}]"
        | EndsWith(name, value) -> $"[{name}$={value}]"

/// One step of a selector: a member, then filters on its items if it is an array.
type SelectorSegment =
    {
        Member: string
        Filters: SelectorFilter list
    }

    override this.ToString() =
        this.Member + (this.Filters |> List.map string |> String.concat "")

/// Finding an archive in a vendor's release index (spec §6.1 `ReleaseIndex`). Pure: the installer
/// fetches the index and gives it here.
///
/// A selector is members separated by `.`, each followed by filters on the items of the array it
/// holds: `[*]` (every item), `[name=value]`, `[name^=value]` (starts with), `[name$=value]` (ends
/// with); several filters must all hold. A member without filters is taken as it is (an array is not
/// entered). Values are compared with strings and numbers as written. Exactly one entry must match
/// (identical entries count once).
[<RequireQualifiedAccess>]
module ReleaseIndex =

    /// The values `${...}` in a release index method's index and selector may use, for a version
    /// and a target.
    let values (version: SemVer) (target: TargetTriple) : (string * string) list =
        [
            "version", string version
            "major", string version.Major
            "minor", string version.Minor
            "patch", string version.Patch
            "rid", TargetTriple.toRid target
            "target", string target
        ]

    let private filter (text: string) : Result<SelectorFilter, string> =
        if text = "*" then
            Ok SelectorFilter.All
        else
            let at (op: string) =
                text.IndexOf(op, StringComparison.Ordinal)

            let split (index: int) (length: int) =
                text.Substring(0, index), text.Substring(index + length)

            let named (name: string) make value =
                if name.Length = 0 then
                    Error $"[{text}] names no member"
                else
                    Ok(make (name, value))

            match at "^=", at "$=", at "=" with
            | s, _, _ when s >= 0 && s + 1 = at "=" -> split s 2 ||> fun n v -> named n SelectorFilter.StartsWith v
            | _, e, _ when e >= 0 && e + 1 = at "=" -> split e 2 ||> fun n v -> named n SelectorFilter.EndsWith v
            | _, _, eq when eq >= 0 -> split eq 1 ||> fun n v -> named n SelectorFilter.Equals v
            | _ -> Error $"[{text}] is not a filter: expected [*], [name=value], [name^=value] or [name$=value]"

    /// Parses a selector (with any `${...}` already expanded).
    let parseSelector (text: string) : Result<SelectorSegment list, string> =
        let segments = ResizeArray<SelectorSegment>()
        let mutable error = None
        let mutable i = 0

        let fail message =
            if error.IsNone then
                error <- Some $"selector {Json.quote text}: {message}"

        while error.IsNone && i <= text.Length do
            let start = i

            while i < text.Length && text[i] <> '.' && text[i] <> '[' do
                i <- i + 1

            let name = text.Substring(start, i - start)
            let filters = ResizeArray<SelectorFilter>()

            while error.IsNone && i < text.Length && text[i] = '[' do
                match text.IndexOf(']', i) with
                | -1 -> fail "a [ is not closed"
                | close ->
                    match filter (text.Substring(i + 1, close - i - 1)) with
                    | Ok f -> filters.Add f
                    | Error e -> fail e

                    i <- close + 1

            if error.IsNone then
                if name.Length = 0 then
                    fail "a member name is missing"
                else
                    segments.Add
                        {
                            Member = name
                            Filters = List.ofSeq filters
                        }

                if i < text.Length && text[i] <> '.' then
                    fail $"unexpected {Json.quote (string text[i])} at {i}"

            // Past the '.', or past the end.
            i <- i + 1

        match error with
        | Some e -> Error e
        | None -> Ok(List.ofSeq segments)

    let private scalar (json: Json) : string option =
        match json with
        | Json.String s -> Some s
        | Json.Number n -> Some(string n)
        | Json.Bool b -> Some(if b then "true" else "false")
        | _ -> None

    let private field (name: string) (json: Json) : Json option =
        match json with
        | Json.Object members -> members |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd
        | _ -> None

    let private keeps (item: Json) (filter: SelectorFilter) : bool =
        let test name (check: string -> bool) =
            field name item |> Option.bind scalar |> Option.exists check

        match filter with
        | SelectorFilter.All -> true
        | SelectorFilter.Equals(name, value) -> test name (fun s -> s = value)
        | SelectorFilter.StartsWith(name, value) -> test name (fun s -> s.StartsWith(value, StringComparison.Ordinal))
        | SelectorFilter.EndsWith(name, value) -> test name (fun s -> s.EndsWith(value, StringComparison.Ordinal))

    /// The entries of the index the selector picks.
    let matches (selector: SelectorSegment list) (index: Json) : Json list =
        selector
        |> List.fold
            (fun (nodes: Json list) segment ->
                nodes
                |> List.collect (fun node ->
                    match field segment.Member node with
                    | None -> []
                    | Some value when segment.Filters.IsEmpty -> [ value ]
                    | Some(Json.Array items) ->
                        items |> List.filter (fun item -> segment.Filters |> List.forall (keeps item))
                    | Some _ -> []))
            [ index ]
        |> List.distinctBy Json.serializeCanonical

    /// The archive a release index method picks from the index (JSON text) the installer fetched:
    /// the one entry the selector matches, with its URL and its digest (from the index, or the pinned
    /// one, which the index's must equal when it has one).
    let select (spec: ReleaseIndexSpec) (indexText: string) : Result<ArchiveSpec, string> =
        let describe (json: Json) =
            let text = Json.serializeCanonical json

            if text.Length > 160 then
                text.Substring(0, 160) + "…"
            else
                text

        match Json.parse indexText with
        | Error e -> Error $"the index {spec.Index} is not JSON: {e}"
        | Ok index ->
            match parseSelector spec.Select with
            | Error e -> Error e
            | Ok selector ->
                match matches selector index with
                | [] -> Error $"nothing in the index {spec.Index} matches {Json.quote spec.Select}"
                | [ entry ] ->
                    let text name =
                        match field name entry with
                        | Some(Json.String s) when s.Length > 0 -> Ok s
                        | _ -> Error $"the entry {describe entry} has no {Json.quote name} string"

                    match text spec.UrlField, text spec.DigestField with
                    | Error e, _
                    | _, Error e -> Error e
                    | Ok url, _ when not (url.StartsWith("https://", StringComparison.Ordinal)) ->
                        Error $"the index gives {Json.quote url}, not an https:// URL"
                    | Ok url, Ok hex ->
                        match Digest.ofHex spec.Algorithm (hex.ToLowerInvariant()) with
                        | Error e -> Error $"the index's digest for {url}: {e}"
                        | Ok listed ->
                            match spec.Trust, spec.Digest with
                            | _, Some pinned when pinned <> listed ->
                                Error $"the index lists {listed} for {url}, but {pinned} is pinned"
                            | IndexTrust.Pinned, None -> Error "pinned trust needs the archive's digest"
                            | _ ->
                                Ok
                                    {
                                        Url = url
                                        Digest = listed
                                        Format = spec.Format
                                        Strip = spec.Strip
                                    }
                | several ->
                    let shown = several |> List.truncate 3 |> List.map describe |> String.concat "; "

                    Error
                        $"{several.Length} entries of the index {spec.Index} match {Json.quote spec.Select}, expected one: {shown}"
