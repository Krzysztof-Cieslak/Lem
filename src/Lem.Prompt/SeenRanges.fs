namespace Lem.Prompt

open Lem.Contracts
open Lem.Models

/// What of one version of a file has entered the context.
type Seen =
    {
        /// The whole file was shown.
        Whole: bool
        /// The lines shown, sorted and merged (`LineRange.normalize`); empty when `Whole`.
        Lines: LineRange list
    }

    override this.ToString() =
        if this.Whole then
            "whole"
        else
            this.Lines |> List.map string |> String.concat ","

/// Which file ranges, of which versions, entered the context (spec §5, §6.8): a pure projection of
/// what a prompt shows, read by the edit guard (T204) to tell edits of lines the agent has seen from
/// edits of lines it has not. Keyed by normalized path, then by the digest of the version.
///
/// Rules:
/// - every `Piece.File` a rendered prompt shows adds its lines (or the whole file) to its path and
///   digest; withheld (excluded) files and pieces hidden by a collapsed range add nothing;
/// - ranges of one version merge (overlapping and adjacent lines join); the whole file covers any
///   range;
/// - versions never mix, except through an edit the session made (`Piece.Edit`): it carries what was
///   seen of the version it changed to the lines it did not touch, moved to where they are in the version
///   it left, and the lines it wrote count as seen (the agent wrote them).
type SeenRanges =
    {
        Files: Map<string, Map<string, Seen>>
    }

    override this.ToString() =
        let versions = this.Files |> Map.toSeq |> Seq.sumBy (fun (_, v) -> v.Count)
        $"seen({this.Files.Count} files, {versions} versions)"

[<RequireQualifiedAccess>]
module SeenRanges =
    let empty: SeenRanges = { Files = Map.empty }

    let private combine (a: Seen) (b: Seen) : Seen =
        if a.Whole || b.Whole then
            { Whole = true; Lines = [] }
        else
            {
                Whole = false
                Lines = LineRange.normalize (a.Lines @ b.Lines)
            }

    /// Records what a file view shows.
    let add (view: FileView) (seen: SeenRanges) : SeenRanges =
        let path = Paths.normalize view.Path

        let shown =
            match view.Lines with
            | [] -> { Whole = true; Lines = [] }
            | lines ->
                {
                    Whole = false
                    Lines = LineRange.normalize lines
                }

        if not shown.Whole && shown.Lines.IsEmpty then
            seen
        else
            let versions = seen.Files |> Map.tryFind path |> Option.defaultValue Map.empty

            let merged =
                match versions |> Map.tryFind view.Digest with
                | Some before -> combine before shown
                | None -> shown

            {
                Files = seen.Files |> Map.add path (versions |> Map.add view.Digest merged)
            }

    /// Where the lines of a version are in the version an edit left: each line the hunks did not touch,
    /// moved by the lines added and removed before it; touched lines are gone.
    let private moveThrough (hunks: Hunk list) (lines: LineRange list) : LineRange list =
        let hunks = hunks |> List.sortBy _.Line

        [
            for range in lines do
                let mutable next = range.First
                let mutable shift = 0

                for h in hunks do
                    let removedLast = h.Line + h.Removed - 1

                    // The part of the range before this hunk.
                    if next <= range.Last && next < h.Line then
                        let last = min range.Last (h.Line - 1)
                        yield LineRange.create (next + shift) (last + shift)
                        next <- last + 1

                    // Lines the hunk removed are gone.
                    if next <= removedLast then
                        next <- removedLast + 1

                    shift <- shift + h.Added - h.Removed

                if next <= range.Last then
                    yield LineRange.create (next + shift) (range.Last + shift)
        ]

    /// Where the lines an edit wrote are in the version it left.
    let private written (hunks: Hunk list) : LineRange list =
        hunks
        |> List.sortBy _.Line
        |> List.mapFold
            (fun shift (h: Hunk) ->
                let first = h.Line + shift

                (if h.Added > 0 then
                     [ LineRange.create first (first + h.Added - 1) ]
                 else
                     []),
                shift + h.Added - h.Removed)
            0
        |> fst
        |> List.concat

    /// Records an edit the session made: what was seen of the version it changed, on the lines it did
    /// not touch, and the lines it wrote count as seen in the version it left. The whole of a version
    /// seen makes the whole of the next one seen.
    let carry (edit: FileEdit) (seen: SeenRanges) : SeenRanges =
        let path = Paths.normalize edit.Path

        let carried =
            match seen.Files |> Map.tryFind path |> Option.bind (Map.tryFind edit.From) with
            | Some s when s.Whole -> { Whole = true; Lines = [] }
            | Some s ->
                {
                    Whole = false
                    Lines = LineRange.normalize (moveThrough edit.Hunks s.Lines @ written edit.Hunks)
                }
            | None ->
                {
                    Whole = false
                    Lines = LineRange.normalize (written edit.Hunks)
                }

        if not carried.Whole && carried.Lines.IsEmpty then
            seen
        else
            let versions = seen.Files |> Map.tryFind path |> Option.defaultValue Map.empty

            let merged =
                match versions |> Map.tryFind edit.To with
                | Some before -> combine before carried
                | None -> carried

            {
                Files = seen.Files |> Map.add path (versions |> Map.add edit.To merged)
            }

    /// Records the files the pieces show, and the edits they carry through.
    let addPieces (pieces: Piece list) (seen: SeenRanges) : SeenRanges =
        pieces
        |> List.fold
            (fun seen piece ->
                match piece with
                | Piece.File view -> add view seen
                | Piece.Edit edit -> carry edit seen
                | _ -> seen)
            seen

    /// Everything either has seen.
    let union (a: SeenRanges) (b: SeenRanges) : SeenRanges =
        b.Files
        |> Map.fold
            (fun (acc: SeenRanges) path versions ->
                versions
                |> Map.fold
                    (fun (acc: SeenRanges) digest seen ->
                        let current = acc.Files |> Map.tryFind path |> Option.defaultValue Map.empty

                        let merged =
                            match current |> Map.tryFind digest with
                            | Some before -> combine before seen
                            | None -> seen

                        {
                            Files = acc.Files |> Map.add path (current |> Map.add digest merged)
                        })
                    acc)
            a

    /// What has been seen of one version of a file.
    let tryFind (path: string) (digest: string) (seen: SeenRanges) : Seen option =
        seen.Files
        |> Map.tryFind (Paths.normalize path)
        |> Option.bind (Map.tryFind digest)

    /// The versions (digests) of a file that have been seen, in digest order.
    let versions (path: string) (seen: SeenRanges) : string list =
        seen.Files
        |> Map.tryFind (Paths.normalize path)
        |> Option.map (fun v -> v |> Map.toList |> List.map fst)
        |> Option.defaultValue []

    /// The lines of `range` in this version that have not been seen, as ranges (empty: all seen).
    let unseen (path: string) (digest: string) (range: LineRange) (seen: SeenRanges) : LineRange list =
        match LineRange.normalize [ range ] with
        | [] -> []
        | [ range ] ->
            match tryFind path digest seen with
            | Some s when s.Whole -> []
            | Some s ->
                let mutable next = range.First
                let gaps = ResizeArray<LineRange>()

                for r in s.Lines do
                    if r.Last >= next && r.First <= range.Last then
                        if r.First > next then
                            gaps.Add
                                {
                                    First = next
                                    Last = min range.Last (r.First - 1)
                                }

                        next <- max next (r.Last + 1)

                if next <= range.Last then
                    gaps.Add { First = next; Last = range.Last }

                List.ofSeq gaps
            | None -> [ range ]
        | _ -> [ range ]

    /// Whether every line of `range` in this version has been seen.
    let covers (path: string) (digest: string) (range: LineRange) (seen: SeenRanges) : bool =
        (unseen path digest range seen).IsEmpty

    let private seenCodec: Codec<Seen> =
        Codec.record {
            let! whole = Codec.defaultField "whole" (fun (s: Seen) -> s.Whole) false Codec.bool

            and! lines =
                Codec.defaultField "lines" (fun s -> s.Lines) [] (Codec.list LineRange.codec)

            return { Whole = whole; Lines = lines }
        }
        |> Codec.named "Seen"

    /// `{"src/a.fs": {"sha256:…": {"whole": false, "lines": [{"first": 1, "last": 20}]}}}`: for the
    /// prompt and seen-range viewer (spec §15).
    let codec: Codec<SeenRanges> =
        Codec.stringMap (Codec.stringMap seenCodec)
        |> Codec.map (fun files -> { Files = files }) (fun seen -> seen.Files)
        |> Codec.describe "The file ranges, per path and version (digest), that entered the context."
        |> Codec.named "SeenRanges"
