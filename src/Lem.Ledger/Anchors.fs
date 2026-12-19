namespace Lem.Ledger

/// Where a code span is after its file changed (T301i, `Anchors.follow`).
[<RequireQualifiedAccess>]
type Followed =
    /// The span's lines are still there, with the same digest.
    | Unchanged
    /// The same lines are now at another span.
    | Moved of span: Span
    /// The file is gone, or the lines changed and are found nowhere else in it.
    | Lost

    override this.ToString() =
        match this with
        | Unchanged -> "unchanged"
        | Moved span -> "moved to " + string span
        | Lost -> "lost"

/// Code-span anchors across edits (spec §12.4, T301i; D8: a span's digest is the SHA-256 of its lines,
/// line endings normalised to `\n`). Pure and Fable-safe: the host follows anchors at the end of a turn
/// (`Lem.Ledger.Host.Anchoring`), the hands check them lazily against the workspace, and the git store
/// (T302) follows them over commits with the same functions.
[<RequireQualifiedAccess>]
module Anchors =
    /// The most cells of the line table `follow` builds to map a span through a change; above it, a span
    /// in the changed region is found by its digest alone.
    let MaxDiffCells = 1000000

    /// The most lines of a file searched for a span's digest.
    let MaxSearchLines = 50000

    let private trimCr (line: string) : string =
        if line.Length > 0 && line[line.Length - 1] = '\r' then
            line.Substring(0, line.Length - 1)
        else
            line

    /// The lines of a text: split at `\n`, without a `\r` before it; a final line ending ends the last line
    /// (no empty line after it), so a file and a range of all of its lines have the same lines.
    let lines (text: string) : string array =
        let rec split (from: int) (acc: string list) =
            match text.IndexOf('\n', from) with
            | -1 ->
                let acc =
                    if from < text.Length then
                        trimCr (text.Substring from) :: acc
                    else
                        acc

                List.rev acc
            | at -> split (at + 1) (trimCr (text.Substring(from, at - from)) :: acc)

        split 0 [] |> Array.ofList

    let private digestOfSlice (lines: string array) (start: int) (count: int) : string =
        let text =
            Array.sub lines start count
            |> Array.map (fun line -> line + "\n")
            |> String.concat ""

        "sha256:" + Sha256.ofText text

    /// The digest of lines: `sha256:` and the SHA-256 of each line followed by `\n`.
    let digestOfLines (lines: string array) : string = digestOfSlice lines 0 lines.Length

    /// A span's digest from its text (a range's lines, as `lem.fs.read` gives them): CRLF and LF give the
    /// same digest, and so do a last line with and without its line ending.
    let spanDigest (text: string) : string = digestOfLines (lines text)

    /// The digest of a span of a file's lines; `None` when the file is shorter.
    let digestAt (lines: string array) (span: Span) : string option =
        if span.Start >= 1 && span.End >= span.Start && span.End <= lines.Length then
            Some(digestOfSlice lines (span.Start - 1) (span.End - span.Start + 1))
        else
            None

    /// The span of `length` lines with the digest nearest to line `near` (the earlier one of two as near),
    /// among starts `allowed` (1-based). With the lines `expected` (whose digest is `digest`), windows are
    /// compared line by line, first line first, and nothing is hashed; without them, each window is hashed.
    /// Files of more than `MaxSearchLines` lines are not searched.
    let find
        (lines: string array)
        (length: int)
        (digest: string)
        (near: int)
        (allowed: int -> bool)
        (expected: string array option)
        : Span option =
        let last = lines.Length - length + 1

        if length < 1 || last < 1 || lines.Length > MaxSearchLines then
            None
        else
            let matches (start: int) =
                match expected with
                | Some expected ->
                    let rec same (k: int) =
                        k >= length || (lines[start - 1 + k] = expected[k] && same (k + 1))

                    same 0
                | None ->
                    let window =
                        {
                            Start = start
                            End = start + length - 1
                        }

                    digestAt lines window = Some digest

            let at (start: int) =
                start >= 1 && start <= last && allowed start && matches start

            let near = max 1 (min near last)
            let reach = max (near - 1) (last - near)

            let rec search (distance: int) =
                if distance > reach then
                    None
                elif at (near - distance) then
                    Some(near - distance)
                elif distance > 0 && at (near + distance) then
                    Some(near + distance)
                else
                    search (distance + 1)

            search 0
            |> Option.map (fun start ->
                {
                    Start = start
                    End = start + length - 1
                })

    /// Where each line of `before` is in `after` (0-based; -1 for a line the change removed or replaced):
    /// the lines before and after the changed region map one to one, and in it the longest common
    /// subsequence's, when the region is small enough (`MaxDiffCells`).
    let lineMap (before: string array) (after: string array) : int array =
        let b = before.Length
        let a = after.Length
        let mutable prefix = 0

        while prefix < b && prefix < a && before[prefix] = after[prefix] do
            prefix <- prefix + 1

        let mutable suffix = 0

        while suffix < b - prefix
              && suffix < a - prefix
              && before[b - 1 - suffix] = after[a - 1 - suffix] do
            suffix <- suffix + 1

        let map = Array.create b (-1)

        for i in 0 .. prefix - 1 do
            map[i] <- i

        for k in 1..suffix do
            map[b - k] <- a - k

        let mb = b - prefix - suffix
        let ma = a - prefix - suffix

        // `mb <= MaxDiffCells / ma`, not `mb * ma`: the product overflows int for large regions.
        if mb > 0 && ma > 0 && mb <= MaxDiffCells / ma then
            // The longest common subsequence of the changed region, by its suffix lengths.
            let width = ma + 1
            let table = Array.zeroCreate<int>((mb + 1) * width)

            for i in mb - 1 .. -1 .. 0 do
                for j in ma - 1 .. -1 .. 0 do
                    table[i * width + j] <-
                        if before[prefix + i] = after[prefix + j] then
                            table[(i + 1) * width + j + 1] + 1
                        else
                            max table[(i + 1) * width + j] table[i * width + j + 1]

            let mutable i = 0
            let mutable j = 0

            while i < mb && j < ma do
                if before[prefix + i] = after[prefix + j] then
                    map[prefix + i] <- prefix + j
                    i <- i + 1
                    j <- j + 1
                elif table[(i + 1) * width + j] >= table[i * width + j + 1] then
                    i <- i + 1
                else
                    j <- j + 1

        map

    /// A span through a line map (`lineMap`): where its lines are when the change left them all, in order
    /// and together.
    let carried (map: int array) (span: Span) : Span option =
        if span.Start < 1 || span.End < span.Start || span.End > map.Length then
            None
        else
            let first = map[span.Start - 1]

            let together =
                first >= 0
                && Seq.forall (fun line -> map[line - 1] = first + (line - span.Start)) (seq { span.Start .. span.End })

            if together then
                Some
                    {
                        Start = first + 1
                        End = first + 1 + span.End - span.Start
                    }
            else
                None

    /// A span through a change: where its lines are when the change left them all, in order and together.
    let mapThrough (before: string array) (after: string array) (span: Span) : Span option =
        carried (lineMap before after) span

    /// `followSpan` on lines already split (`lines`), so a file is split once for all its anchors.
    ///
    /// - With the lines before the change, when the span's digest is theirs: the line map decides. Lines
    ///   the change left together are unchanged (same lines) or moved; when a hunk touched them, they moved
    ///   only if the same lines appear among the lines the change added (a block cut and pasted), else they
    ///   are lost, even when an identical block exists elsewhere in the file.
    /// - Without them (a lazy check of the workspace now): unchanged when the digest still matches at the
    ///   span, else moved to the nearest span with the digest, else lost. It cannot tell an edited span from
    ///   an identical block elsewhere, nor two copies of a block apart.
    let followLines (span: Span) (digest: string) (before: string array option) (now: string array) : Followed =
        let length = span.End - span.Start + 1

        match before with
        | Some before when digestAt before span = Some digest ->
            let map = lineMap before now

            match carried map span with
            | Some mapped when mapped = span -> Followed.Unchanged
            | Some mapped -> Followed.Moved mapped
            | None ->
                let added = Array.create now.Length true

                for target in map do
                    if target >= 0 then
                        added[target] <- false

                let allAdded (start: int) =
                    Seq.forall (fun line -> added[line - 1]) (seq { start .. start + length - 1 })

                let expected = Array.sub before (span.Start - 1) length

                match find now length digest span.Start allAdded (Some expected) with
                | Some moved when moved = span -> Followed.Unchanged
                | Some moved -> Followed.Moved moved
                | None -> Followed.Lost
        | _ ->
            if digestAt now span = Some digest then
                Followed.Unchanged
            else
                match find now length digest span.Start (fun _ -> true) None with
                | Some moved -> Followed.Moved moved
                | None -> Followed.Lost

    /// Where a span with `digest` is after a file changed from `before` (`None`: unknown, e.g. a lazy check
    /// of the workspace now) to `after` (`None`: deleted): `followLines`.
    let followSpan (span: Span) (digest: string) (before: string option) (after: string option) : Followed =
        match after with
        | None -> Followed.Lost
        | Some after -> followLines span digest (before |> Option.map lines) (lines after)

    /// Where an anchor is after its file changed (`followSpan`); anchors other than code spans do not
    /// move.
    let follow (anchor: Anchor) (before: string option) (after: string option) : Followed =
        match anchor with
        | Anchor.CodeSpan(_, span, digest) -> followSpan span digest before after
        | _ -> Followed.Unchanged

    /// A code span anchored to lines of a file, with their digest (`spanDigest` of their text).
    let codeSpan (path: string) (span: Span) (text: string) : Anchor =
        Anchor.CodeSpan(path, span, spanDigest text)

    /// A code span at another span (the same path and digest).
    let moveTo (span: Span) (anchor: Anchor) : Anchor =
        match anchor with
        | Anchor.CodeSpan(path, _, digest) -> Anchor.CodeSpan(path, span, digest)
        | other -> other

    /// The path of a code span.
    let pathOf (anchor: Anchor) : string option =
        match anchor with
        | Anchor.CodeSpan(path, _, _) -> Some path
        | _ -> None
