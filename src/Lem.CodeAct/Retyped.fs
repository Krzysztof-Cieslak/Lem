namespace Lem.CodeAct

open System
open System.Collections.Generic
open System.Text
open System.Text.RegularExpressions
open Lem.Models
open Lem.Prompt

/// Text a receipt of the visible history showed, as the retyped-text hint compares a cell's input with
/// (T146b): what the model read (a file's lines without their numbers, line endings as `\n`), and the
/// name the kernel holds it by now, if any.
type ShownText =
    {
        Text: string
        /// `Out["t1-s2-1"]`: the text is (part of) that cell's value, and the kernel still holds it.
        Name: string option
        /// The receipt's place among the visible receipts, from 1 (newer is larger).
        Receipt: int
    }

    override this.ToString() =
        let name = this.Name |> Option.defaultValue "-"
        $"shown #{this.Receipt} {name} ({this.Text.Length} chars)"

/// What a cell's input retyped of what earlier receipts showed.
type Retyping =
    {
        /// How many characters, in runs at least as long as the shortest that counts.
        Chars: int
        /// The values they came from, by name: the most retyped first.
        Names: string list
        /// Whether some came from text no name reaches: what a cell printed, a direct tool's result, a
        /// value of a kernel that has since restarted.
        Elsewhere: bool
    }

    override this.ToString() =
        let names = String.concat ", " this.Names
        $"retyped {this.Chars} chars ({names}; elsewhere {this.Elsewhere})"

/// What a cell's code names as the text its `fs.edit` changes replace (T154): where its literals are,
/// and the names given instead.
type EditOld =
    {
        /// The literals' places in the code, quotes included: (start, end), in order, apart.
        Spans: (int * int) list
        /// Names given as the text (`old: name`, `{ old }`), in order of first use.
        Names: string list
    }

    override this.ToString() =
        let names = String.concat ", " this.Names
        $"{this.Spans.Length} literals, names [{names}]"

/// A token of a cell's code, as `Retyped.editOld` reads it.
[<RequireQualifiedAccess>]
type private CodeToken =
    /// A string literal, quotes included: (start, end).
    | Literal of start: int * finish: int
    | Word of text: string
    | Mark of char

    override this.ToString() =
        match this with
        | Literal(start, finish) -> $"literal {start}..{finish}"
        | Word text -> "word " + text
        | Mark c -> $"mark {c}"

/// The retyped-text hint (T146b, docs/research/kernel-first-prompting.md §4.3): a cell whose code or
/// `texts` retype text that an earlier receipt in the visible history showed gets one line at the end
/// of its receipt naming where that text is (`Out["…"]`), so the model uses the value by name next
/// time. Pure: it reads the transcript the step rendered and the cell's input, so replay gives the
/// same receipt; it never quotes what was retyped, and never blocks a cell.
///
/// Matching is language-neutral: the cell's code is probed with the escapes most languages share
/// decoded (a string literal compares with the text it stands for); identifiers and calls never make
/// runs this long. Only the `old` texts of the cell's `fs.edit` changes are left out (T154, `probed`):
/// an edit by text must retype the text it replaces. Finding them reads the code's literals and keys
/// lexically, as TypeScript writes them. Probes are windows of the input at a fixed stride, hashed
/// (Rabin-Karp) and looked up while the shown text is scanned once; overlapping matches merge into
/// runs, whose ends are extended to where the text stops agreeing. The work is linear in what is
/// probed (at most `MaxProbedChars` of the cell's input) and what is compared (at most `MaxShownChars`
/// of the newest receipts).
[<RequireQualifiedAccess>]
module Retyped =
    /// Runs shorter than this many characters do not count (or the threshold, if it is lower): ids, paths
    /// and command lines are short; retyped blocks of text are long.
    [<Literal>]
    let MinRun = 100

    /// The most characters of a cell's code and texts probed (its code first, then its texts in order).
    [<Literal>]
    let MaxProbedChars = 262144

    /// The most characters of receipts compared: the newest receipts' texts that fit.
    [<Literal>]
    let MaxShownChars = 4194304

    let private normalize (text: string) : string = text.Replace("\r\n", "\n")

    /// The numbers `Receipts.numbered` puts before a file piece's lines.
    let private lineNumbers =
        Regex(@"^ *[0-9]+\t", RegexOptions.Multiline ||| RegexOptions.CultureInvariant)

    let private cellId = @"t[0-9]+-s[0-9]+-[0-9]+(?:-[0-9]+)?"

    /// A cell's value as its receipt labels it (`Receipts.valueText`).
    let private valueLabel =
        Regex($"Value of (Out\\[\"({cellId})\"\\])", RegexOptions.CultureInvariant)

    /// A value a new kernel got back, as its note lists it.
    let private outName =
        Regex($"Out\\[\"({cellId})\"\\]", RegexOptions.CultureInvariant)

    let private handleName =
        Regex($"^Out\\[\"({cellId})\"\\]$", RegexOptions.CultureInvariant)

    /// A cell's code with the escapes most languages share decoded (`\n`, `\t`, `\r`, `\"`, `\'`, `` \` ``,
    /// `\\`, `\$`, `\/`): a string literal then reads as the text it stands for. Other escapes stay.
    let unescape (code: string) : string =
        let sb = StringBuilder(code.Length)
        let mutable i = 0

        while i < code.Length do
            let c = code[i]

            if c = '\\' && i + 1 < code.Length then
                match code[i + 1] with
                | 'n' -> sb.Append '\n' |> ignore
                | 't' -> sb.Append '\t' |> ignore
                | 'r' -> sb.Append '\r' |> ignore
                | '"'
                | '\''
                | '`'
                | '\\'
                | '$'
                | '/' as escaped -> sb.Append escaped |> ignore
                | other -> sb.Append(c).Append(other) |> ignore

                i <- i + 2
            else
                sb.Append c |> ignore
                i <- i + 1

        sb.ToString()

    /// Whether a receipt's cell ran in a new kernel: its note is the receipt's first piece (receipts
    /// recorded before `Restarted` was kept say so only in the note).
    let private isRestart (restarted: KernelRestart option) (pieces: Piece list) : bool =
        restarted.IsSome
        || (match pieces with
            | Piece.Text note :: _ -> note.StartsWith("[A new kernel started", StringComparison.Ordinal)
            | _ -> false)

    /// The values a new kernel got back, as its note (the receipt's first piece) names them.
    let private restoredIn (pieces: Piece list) : string list =
        match pieces with
        | Piece.Text note :: _ -> [ for m in outName.Matches note -> m.Value ]
        | _ -> []

    /// What a receipt shows as text, each part with the name of the cell's value it belongs to: in a
    /// cell's receipt, everything from its value's label on (`Value of Out["t1-s2-1"] …`, then the
    /// value's file or edit pieces, or the handle's preview); what the cell printed before it has no
    /// name. Only a label naming a cell of the receipt's own turn and step counts, so printed text that
    /// looks like one never names anything.
    let private parts (receipt: Receipt) (pieces: Piece list) : (string * string option) list =
        let isCell = receipt.Name = Tools.CellName
        let own = $"t{receipt.Turn}-s{receipt.Step}-"
        let result = ResizeArray<string * string option>()
        let mutable name = None

        let text (text: string) =
            match name with
            | None when isCell ->
                let label =
                    valueLabel.Matches text
                    |> Seq.tryFind (fun m -> m.Groups[2].Value.StartsWith(own, StringComparison.Ordinal))

                match label with
                | Some m ->
                    result.Add(text.Substring(0, m.Index), None)
                    name <- Some m.Groups[1].Value
                    result.Add(text.Substring m.Index, name)
                | None -> result.Add(text, None)
            | _ -> result.Add(text, name)

        for piece in pieces do
            match piece with
            | Piece.Text t -> text t
            | Piece.Quote quote -> text quote.Text
            | Piece.File view -> result.Add(lineNumbers.Replace(view.Text, ""), name)
            | Piece.Ref reference ->
                let m = handleName.Match reference.Id

                if
                    isCell
                    && reference.Kind = "handle"
                    && m.Success
                    && m.Groups[1].Value.StartsWith(own, StringComparison.Ordinal)
                then
                    name <- Some reference.Id

                result.Add(reference.Preview.Text, name)
            | Piece.Withheld _
            | Piece.Media _
            | Piece.Edit _ -> ()

        List.ofSeq result

    /// What the receipts of the visible history showed before step `step` of turn `turn` (content
    /// exclusions applied, as the render applies them): the receipts' texts, the newest that fit in
    /// `MaxShownChars`, each with the name of the value it is while the kernel still holds it (a new
    /// kernel holds only what its note says it got back).
    let shown (exclusions: Exclusions) (transcript: Transcript) (turn: int) (step: int) : ShownText list =
        let texts = ResizeArray<ShownText>()
        let held = HashSet<string>(StringComparer.Ordinal)
        let mutable order = 0

        for visible in Transcript.visible transcript do
            match visible with
            | Visible.Entry {
                                Content = EntryContent.Receipt(receipt, _)
                            } when not (receipt.Turn = turn && receipt.Step >= step) ->
                order <- order + 1
                let pieces, _ = Withhold.pieces exclusions receipt.Pieces

                if receipt.Name = Tools.CellName && isRestart receipt.Restarted receipt.Pieces then
                    held.Clear()

                    for name in restoredIn receipt.Pieces do
                        held.Add name |> ignore

                for text, name in parts receipt pieces do
                    name |> Option.iter (held.Add >> ignore)

                    if text <> "" then
                        texts.Add
                            {
                                Text = normalize text
                                Name = name
                                Receipt = order
                            }
            | _ -> ()

        let mutable room = MaxShownChars
        let kept = ResizeArray<ShownText>()

        for i in texts.Count - 1 .. -1 .. 0 do
            let text = texts[i]

            if text.Text.Length <= room then
                room <- room - text.Text.Length

                kept.Add
                    { text with
                        Name = text.Name |> Option.filter held.Contains
                    }

        kept.Reverse()
        List.ofSeq kept

    /// What was shown, after a cell ran in a new kernel (`restarted`, its receipt's `pieces`): only the
    /// values its note names are held by name.
    let afterRestart (restarted: KernelRestart option) (pieces: Piece list) (shown: ShownText list) : ShownText list =
        if isRestart restarted pieces then
            let back = restoredIn pieces

            shown
            |> List.map (fun text ->
                { text with
                    Name = text.Name |> Option.filter (fun name -> List.contains name back)
                })
        else
            shown

    [<Literal>]
    let private Base = 1099511628211UL

    /// The probes' width and stride for runs of at least `minRun` characters.
    let private probing (minRun: int) : int * int =
        let width = max 8 (min 64 (minRun / 2))
        width, max 1 (width / 4)

    let private blank (text: string) (at: int) (width: int) : bool =
        let mutable all = true
        let mutable i = at

        while all && i < at + width do
            all <- Char.IsWhiteSpace text[i]
            i <- i + 1

        all

    /// Calls `found` with each window of `text` of `width` characters and its hash, from the start.
    let private windows (text: string) (width: int) (found: int -> uint64 -> bool) : unit =
        if text.Length >= width then
            let mutable top = 1UL

            for _ in 1 .. width - 1 do
                top <- top * Base

            let mutable hash = 0UL

            for i in 0 .. width - 1 do
                hash <- hash * Base + uint64 text[i]

            let mutable at = 0
            let mutable go = found at hash

            while go && at + width < text.Length do
                hash <- (hash - uint64 text[at] * top) * Base + uint64 text[at + width]
                at <- at + 1
                go <- found at hash

    /// What `inputs` (the cell's code unescaped, then its texts) retyped of `shown`: runs of at least
    /// `minRun` characters that appear verbatim in a shown text. A probe matches the newest receipt
    /// whose value holds it by name, else the newest that showed it.
    let find (minRun: int) (shown: ShownText list) (inputs: string list) : Retyping =
        let minRun = max 1 minRun
        let width, stride = probing minRun

        // The inputs, cut to what is probed.
        let probed = ResizeArray<string>()
        let mutable room = MaxProbedChars

        for input in inputs do
            let text = normalize input
            let text = if text.Length > room then text.Substring(0, room) else text
            room <- room - text.Length

            if text.Length >= width then
                probed.Add text

        // Probes: (input, offset) at the stride, in order; blank ones are left out. Probes with the same
        // text share one entry in `byHash` (`twin`: the first of them), so a text repeated in the input
        // and in a receipt costs no more than once.
        let probeInput = ResizeArray<int>()
        let probeAt = ResizeArray<int>()
        let twin = ResizeArray<int>()
        let byHash = Dictionary<uint64, ResizeArray<int>>()

        let same (a: int) (b: int) =
            String.CompareOrdinal(probed[probeInput[a]], probeAt[a], probed[probeInput[b]], probeAt[b], width) = 0

        for index in 0 .. probed.Count - 1 do
            let input = probed[index]

            windows input width (fun at hash ->
                if at % stride = 0 && not (blank input at width) then
                    let probe = probeInput.Count
                    probeInput.Add index
                    probeAt.Add at

                    match byHash.TryGetValue hash with
                    | true, probes ->
                        match probes |> Seq.tryFind (same probe) with
                        | Some first -> twin.Add first
                        | None ->
                            twin.Add probe
                            probes.Add probe
                    | _ ->
                        twin.Add probe
                        byHash[hash] <- ResizeArray [ probe ]

                true)

        let count = probeInput.Count

        let sources =
            shown
            |> List.filter (fun s -> s.Text.Length >= width)
            |> List.sortBy (fun s -> (if s.Name.IsSome then 0 else 1), -s.Receipt)
            |> Array.ofList

        // Each probe's source (an index into `sources`, or -1) and where in its text it matched: the
        // receipts' texts scanned once, until every distinct probe matched.
        let source = Array.create count (-1)
        let position = Array.create count 0
        let left = ref (byHash.Values |> Seq.sumBy _.Count)
        let mutable index = 0

        while left.Value > 0 && index < sources.Length do
            let text = sources[index].Text
            let at = index

            windows text width (fun j hash ->
                match byHash.TryGetValue hash with
                | true, probes ->
                    for probe in probes do
                        if
                            source[probe] < 0
                            && String.CompareOrdinal(probed[probeInput[probe]], probeAt[probe], text, j, width) = 0
                        then
                            source[probe] <- at
                            position[probe] <- j
                            left.Value <- left.Value - 1
                | _ -> ()

                left.Value > 0)

            index <- index + 1

        for probe in 0 .. count - 1 do
            if twin[probe] <> probe then
                source[probe] <- source[twin[probe]]
                position[probe] <- position[twin[probe]]

        // Whether the input's character `i` is the shown character `j` of the probe's source.
        let agree (input: string) (i: int) (probe: int) (j: int) =
            let text = sources[source[probe]].Text
            i >= 0 && i < input.Length && j >= 0 && j < text.Length && input[i] = text[j]

        // Runs: matched probes of one input whose windows overlap or touch, their ends extended while
        // the text still agrees; a run never reaches back into the one before it.
        let weights = Dictionary<int, int>()
        let mutable chars = 0
        let mutable before = -1, 0
        let mutable first = 0

        while first < count do
            if source[first] < 0 then
                first <- first + 1
            else
                let which = probeInput[first]
                let input = probed[which]
                let mutable last = first
                let mutable next = first + 1

                while next < count
                      && probeInput[next] = which
                      && probeAt[next] <= probeAt[last] + width do
                    if source[next] >= 0 then
                        last <- next

                    next <- next + 1

                let floor =
                    match before with
                    | earlier, finish when earlier = which -> finish
                    | _ -> 0

                let mutable start = max probeAt[first] floor

                while start > floor
                      && probeAt[first] - start < width
                      && agree input (start - 1) first (position[first] - (probeAt[first] - start) - 1) do
                    start <- start - 1

                let mutable finish = probeAt[last] + width

                while finish - (probeAt[last] + width) < width
                      && agree input finish last (position[last] + (finish - probeAt[last])) do
                    finish <- finish + 1

                before <- which, finish

                if finish - start >= minRun then
                    chars <- chars + finish - start

                    for probe in first..last do
                        if source[probe] >= 0 then
                            match weights.TryGetValue source[probe] with
                            | true, weight -> weights[source[probe]] <- weight + 1
                            | _ -> weights[source[probe]] <- 1

                first <- next

        let named =
            [
                for KeyValue(index, weight) in weights do
                    match sources[index].Name with
                    | Some name -> name, weight, sources[index].Receipt
                    | None -> ()
            ]
            |> List.groupBy (fun (name, _, _) -> name)
            |> List.map (fun (name, hits) ->
                name,
                hits |> List.sumBy (fun (_, weight, _) -> weight),
                hits |> List.map (fun (_, _, r) -> r) |> List.max)
            |> List.sortBy (fun (name, weight, receipt) -> -weight, -receipt, name)
            |> List.map (fun (name, _, _) -> name)

        {
            Chars = chars
            Names = named
            Elsewhere = weights.Keys |> Seq.exists (fun index -> sources[index].Name.IsNone)
        }

    /// The most values the hint names.
    [<Literal>]
    let MaxNames = 3

    /// The hint's line: how much was retyped (rounded to tens), and the values that hold it by name
    /// (at most `MaxNames`), or that an earlier result showed it. It never quotes the text.
    let line (retyping: Retyping) : string =
        let about = max 10 ((retyping.Chars + 5) / 10 * 10)
        let start = $"[Hint: this cell retyped about {about} characters that"
        let names = retyping.Names |> List.truncate MaxNames
        let more = retyping.Names.Length - names.Length

        let listed =
            let items =
                names
                @ (if more > 0 then [ $"{more} more" ] else [])
                @ (if retyping.Elsewhere then [ "an earlier result" ] else [])

            match items with
            | [ one ] -> one
            | _ ->
                String.concat ", " (List.truncate (items.Length - 1) items)
                + " and "
                + List.last items

        match retyping.Names, retyping.Elsewhere with
        | [], _ ->
            $"{start} an earlier result showed; get such text in a cell and keep it in a variable, then use it by name instead of copying it.]"
        | [ name ], false ->
            $"{start} {name} already holds; use that value by name (or the variable that held it) instead of copying its text.]"
        | _, false ->
            $"{start} {listed} already hold; use those values by name (or the variables that held them) instead of copying their text.]"
        | _, true ->
            $"{start} {listed} showed; use values by name (or the variables that held them) instead of copying their text.]"

    let private isWordStart (c: char) = Char.IsLetter c || c = '_' || c = '$'

    let private isWordPart (c: char) =
        Char.IsLetterOrDigit c || c = '_' || c = '$'

    /// The tokens of a cell's code, read lexically in the syntax most kernel languages share (TypeScript's
    /// in bun-ts cells): whitespace and `//` and `/* */` comments left out; string literals in double or
    /// single quotes (an unclosed one ends with its line) or in back quotes (what their `${…}` hold is read
    /// as code, but not returned); regular expression literals left out where a value cannot be before
    /// them; words; any other character as a mark. One pass, without recursion, whatever the code.
    let private tokens (code: string) : CodeToken array =
        let result = ResizeArray<CodeToken>()
        let n = code.Length
        // The back-quoted literals whose `${…}` is being read, outermost first: where each starts, and
        // how deep in braces its `${…}` is.
        let starts = ResizeArray<int>()
        let depths = ResizeArray<int>()

        let add (token: CodeToken) =
            if starts.Count = 0 then
                result.Add token

        // Reads the innermost back-quoted literal on from `from`: to its closing quote, or into a `${`.
        let template (from: int) : int =
            let mutable j = from
            let mutable stop = false

            while not stop && j < n do
                match code[j] with
                | '\\' -> j <- j + 2
                | '`' ->
                    let start = starts[starts.Count - 1]
                    starts.RemoveAt(starts.Count - 1)
                    depths.RemoveAt(depths.Count - 1)
                    add (CodeToken.Literal(start, j + 1))
                    j <- j + 1
                    stop <- true
                | '$' when j + 1 < n && code[j + 1] = '{' ->
                    j <- j + 2
                    stop <- true
                | _ -> j <- j + 1

            if not stop then
                // Unclosed: every open literal runs to the end.
                while starts.Count > 0 do
                    let start = starts[starts.Count - 1]
                    starts.RemoveAt(starts.Count - 1)
                    depths.RemoveAt(depths.Count - 1)
                    add (CodeToken.Literal(start, n))

            min j n

        let mutable i = 0
        // Whether a value ends just before: a `/` then divides, else it starts a regular expression.
        let mutable valueBefore = false

        while i < n do
            let c = code[i]
            let next = if i + 1 < n then code[i + 1] else '\000'

            if Char.IsWhiteSpace c then
                i <- i + 1
            elif c = '/' && next = '/' then
                let e = code.IndexOf('\n', i)
                i <- if e < 0 then n else e
            elif c = '/' && next = '*' then
                let e = code.IndexOf("*/", i + 2, StringComparison.Ordinal)
                i <- if e < 0 then n else e + 2
            elif c = '/' && not valueBefore then
                let mutable j = i + 1
                let mutable inClass = false
                let mutable stop = false

                while not stop && j < n && code[j] <> '\n' do
                    match code[j] with
                    | '\\' -> j <- j + 2
                    | '[' ->
                        inClass <- true
                        j <- j + 1
                    | ']' ->
                        inClass <- false
                        j <- j + 1
                    | '/' when not inClass ->
                        stop <- true
                        j <- j + 1
                    | _ -> j <- j + 1

                i <- min j n
                valueBefore <- true
            elif c = '"' || c = '\'' then
                let mutable j = i + 1
                let mutable stop = false

                while not stop && j < n do
                    let d = code[j]

                    if d = '\\' then
                        j <- j + 2
                    elif d = c then
                        stop <- true
                        j <- j + 1
                    elif d = '\n' then
                        stop <- true
                    else
                        j <- j + 1

                let j = min j n
                add (CodeToken.Literal(i, j))
                i <- j
                valueBefore <- true
            elif c = '`' then
                starts.Add i
                depths.Add 0
                i <- template (i + 1)
                valueBefore <- true
            elif c = '}' && depths.Count > 0 && depths[depths.Count - 1] = 0 then
                // The end of a `${…}`: back in its literal.
                i <- template (i + 1)
                valueBefore <- true
            elif isWordStart c then
                let mutable j = i + 1

                while j < n && isWordPart code[j] do
                    j <- j + 1

                add (CodeToken.Word(code.Substring(i, j - i)))
                i <- j
                valueBefore <- true
            elif Char.IsDigit c then
                let mutable j = i + 1

                while j < n && (isWordPart code[j] || code[j] = '.') do
                    j <- j + 1

                i <- j
                valueBefore <- true
            else
                if depths.Count > 0 then
                    if c = '{' then
                        depths[depths.Count - 1] <- depths[depths.Count - 1] + 1
                    elif c = '}' then
                        depths[depths.Count - 1] <- depths[depths.Count - 1] - 1

                add (CodeToken.Mark c)
                i <- i + 1
                valueBefore <- c = ')' || c = ']' || c = '}'

        result.ToArray()

    /// Where a cell's code gives the text its `fs.edit` changes replace (T154), when it calls `fs.edit`
    /// (the changes may be built before the call): the string literals that are the value of an `old`
    /// key (`old: "…"`, `'…'` or `` `…` ``, `"old": …`; literals joined with `+` all count), the names
    /// given instead (`old: name`, `{ old }`), and the literals those names are assigned (`const name =
    /// "…"`). Read from the tokens alone, as TypeScript and code of the same shape write them; a text an
    /// edit is given some other way still counts as retyped.
    let editOld (code: string) : EditOld =
        let tokens =
            if code.Contains("edit", StringComparison.Ordinal) then
                tokens code
            else
                [||]

        let at (k: int) =
            if k >= 0 && k < tokens.Length then Some tokens[k] else None

        let isMark (c: char) (k: int) =
            match at k with
            | Some(CodeToken.Mark m) -> m = c
            | _ -> false

        let isWord (w: string) (k: int) =
            match at k with
            | Some(CodeToken.Word x) -> x = w
            | _ -> false

        let edits =
            seq { 0 .. tokens.Length - 3 }
            |> Seq.exists (fun k -> isWord "fs" k && isMark '.' (k + 1) && isWord "edit" (k + 2))

        if not edits then
            { Spans = []; Names = [] }
        else
            let spans = ResizeArray<int * int>()
            let names = ResizeArray<string>()

            // The literals from token `from` on, joined with `+`.
            let literals (from: int) =
                let mutable k = from
                let mutable go = true

                while go do
                    match at k with
                    | Some(CodeToken.Literal(start, finish)) ->
                        spans.Add((start, finish))

                        if isMark '+' (k + 1) then k <- k + 2 else go <- false
                    | _ -> go <- false

            // Where a value given as a name ends.
            let ends (k: int) =
                match at k with
                | None -> true
                | Some(CodeToken.Mark m) -> m = ',' || m = '}' || m = ')' || m = ']' || m = ';'
                | _ -> false

            let name (w: string) =
                if not (names.Contains w) then
                    names.Add w

            for k in 0 .. tokens.Length - 1 do
                let key =
                    match tokens[k] with
                    | CodeToken.Word "old" -> not (isMark '.' (k - 1))
                    | CodeToken.Literal(start, finish) ->
                        finish - start = 5
                        && code[finish - 1] = code[start]
                        && String.CompareOrdinal(code, start + 1, "old", 0, 3) = 0
                    | _ -> false

                if key && isMark ':' (k + 1) then
                    match at (k + 2) with
                    | Some(CodeToken.Literal _) -> literals (k + 2)
                    | Some(CodeToken.Word w) when ends (k + 3) -> name w
                    | _ -> ()
                elif
                    key
                    && isWord "old" k
                    && (isMark '{' (k - 1) || isMark ',' (k - 1))
                    && (isMark ',' (k + 1) || isMark '}' (k + 1))
                then
                    name "old"

            for k in 0 .. tokens.Length - 1 do
                match tokens[k] with
                | CodeToken.Word w when
                    names.Contains w
                    && isMark '=' (k + 1)
                    && not (isMark '=' (k + 2))
                    && not (isMark '>' (k + 2))
                    ->
                    literals (k + 2)
                | _ -> ()

            {
                Spans = spans |> Seq.distinct |> Seq.sort |> List.ofSeq
                Names = List.ofSeq names
            }

    /// What the hint probes of a cell's input: its code without the literals that give its `fs.edit`
    /// changes' `old` texts (an edit by text must retype the text it replaces, so using a value by name
    /// cannot be asked for there; T154), each piece between them unescaped, then its texts but those
    /// given as such a text.
    let probed (input: CellInput) : string list =
        let edits = editOld input.Code
        let pieces = ResizeArray<string>()
        let mutable from = 0

        for start, finish in edits.Spans do
            pieces.Add(input.Code.Substring(from, start - from))
            from <- finish

        pieces.Add(input.Code.Substring from)

        (pieces
         |> Seq.filter (fun piece -> piece <> "")
         |> Seq.map unescape
         |> List.ofSeq)
        @ (input.Texts
           |> List.filter (fun (name, _) -> not (List.contains name edits.Names))
           |> List.map snd)

    /// The hint for a cell's receipt (its last piece), when what it probes of the cell's code and texts
    /// (`probed`) retyped at least `threshold` characters of what earlier receipts showed
    /// (`codeact.hints.retypedChars`; 0: never).
    let hint (threshold: int) (input: CellInput) (shown: ShownText list) : Piece list =
        if threshold <= 0 then
            []
        else
            let retyping = find (min MinRun threshold) shown (probed input)

            if retyping.Chars >= threshold then
                [ Piece.Text(line retyping) ]
            else
                []
