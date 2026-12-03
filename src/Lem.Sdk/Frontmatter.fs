namespace Lem.Sdk

open System
open Lem.Contracts

/// Markdown files with frontmatter (agents, Claude Code's and OpenCode's agent files, Markdown workflows): the YAML between
/// the `---` lines and the body after them. The YAML is the subset these files use: `key: value` maps
/// nested by indentation, `- item` lists, flow lists and maps (`[a, b]`, `{ a: 1 }`), quoted and plain
/// scalars, `|` and `>` block scalars, comments. It reads into JSON: numbers, `true`/`false`, `null`/`~`,
/// everything else a string.
[<RequireQualifiedAccess>]
module Frontmatter =
    type private Line =
        {
            Indent: int
            Text: string
            Number: int
        }

    let private stripComment (text: string) =
        let mutable quote = None
        let mutable cut = -1
        let mutable i = 0

        while cut < 0 && i < text.Length do
            let c = text[i]

            match quote with
            | Some q when c = q -> quote <- None
            | Some _ -> ()
            | None when c = '"' || c = '\'' -> quote <- Some c
            | None when c = '#' && (i = 0 || Char.IsWhiteSpace text[i - 1]) -> cut <- i
            | None -> ()

            i <- i + 1

        (if cut >= 0 then text.Substring(0, cut) else text).TrimEnd()

    /// A plain or quoted scalar.
    let scalar (raw: string) : Json =
        let text = raw.Trim()

        if text.Length >= 2 && text.StartsWith "\"" && text.EndsWith "\"" then
            match Json.parse text with
            | Ok(Json.String s) -> Json.String s
            | _ -> Json.String(text.Substring(1, text.Length - 2))
        elif text.Length >= 2 && text.StartsWith "'" && text.EndsWith "'" then
            Json.String(text.Substring(1, text.Length - 2).Replace("''", "'"))
        else
            match text with
            | ""
            | "~"
            | "null" -> Json.Null
            | "true" -> Json.Bool true
            | "false" -> Json.Bool false
            | _ ->
                let numeric =
                    text.Length > 0
                    && (Char.IsDigit text[0]
                        || (text.Length > 1 && text[0] = '-' && Char.IsDigit text[1]))
                    && text
                       |> Seq.forall (fun c -> Char.IsDigit c || c = '.' || c = '-' || c = 'e' || c = 'E' || c = '+')

                if numeric then
                    match Json.tryNumber text with
                    | Some number -> number
                    | None -> Json.String text
                else
                    Json.String text

    /// A flow collection or scalar: `[a, "b", {c: 1}]`, `{ a: b }`.
    let rec private flow (text: string) (at: int) : Result<Json * int, string> =
        let skip (i: int) =
            let mutable i = i

            while i < text.Length && Char.IsWhiteSpace text[i] do
                i <- i + 1

            i

        let i = skip at

        if i >= text.Length then
            Error "unexpected end of a flow collection"
        elif text[i] = '[' then
            let items = ResizeArray<Json>()
            let mutable j = skip (i + 1)
            let mutable result = None

            if j < text.Length && text[j] = ']' then
                result <- Some(Ok(Json.Array [], j + 1))

            while result.IsNone do
                match flow text j with
                | Error e -> result <- Some(Error e)
                | Ok(item, next) ->
                    items.Add item
                    let k = skip next

                    if k < text.Length && text[k] = ',' then
                        j <- k + 1
                    elif k < text.Length && text[k] = ']' then
                        result <- Some(Ok(Json.Array(List.ofSeq items), k + 1))
                    else
                        result <- Some(Error "expected , or ] in a flow list")

            result.Value
        elif text[i] = '{' then
            let members = ResizeArray<string * Json>()
            let mutable j = skip (i + 1)
            let mutable result = None

            if j < text.Length && text[j] = '}' then
                result <- Some(Ok(Json.Object [], j + 1))

            while result.IsNone do
                let colon = text.IndexOf(':', j)

                if colon < 0 then
                    result <- Some(Error "expected key: value in a flow map")
                else
                    let key =
                        match scalar (text.Substring(j, colon - j)) with
                        | Json.String key -> key
                        | other -> Json.serialize other

                    match flow text (colon + 1) with
                    | Error e -> result <- Some(Error e)
                    | Ok(value, next) ->
                        members.Add(key, value)
                        let k = skip next

                        if k < text.Length && text[k] = ',' then
                            j <- skip (k + 1)
                        elif k < text.Length && text[k] = '}' then
                            result <- Some(Ok(Json.Object(List.ofSeq members), k + 1))
                        else
                            result <- Some(Error "expected , or } in a flow map")

            result.Value
        elif text[i] = '"' || text[i] = '\'' then
            let q = text[i]
            let mutable j = i + 1

            while j < text.Length && not (text[j] = q && (q = '\'' || text[j - 1] <> '\\')) do
                j <- j + 1

            if j >= text.Length then
                Error "an unterminated quoted string"
            else
                Ok(scalar (text.Substring(i, j - i + 1)), j + 1)
        else
            let mutable j = i

            while j < text.Length && text[j] <> ',' && text[j] <> ']' && text[j] <> '}' do
                j <- j + 1

            Ok(scalar (text.Substring(i, j - i)), j)

    /// A value written on one line: a flow collection, or a scalar.
    let inlineValue (text: string) : Result<Json, string> =
        let text = text.Trim()

        if text.StartsWith "[" || text.StartsWith "{" then
            match flow text 0 with
            | Ok(value, next) when text.Substring(next).Trim() = "" -> Ok value
            | Ok _ -> Error("unexpected text after " + text)
            | Error e -> Error e
        else
            Ok(scalar text)

    /// The key of a `key: value` line, if it is one (a colon followed by a space or the end).
    let private keyOf (text: string) : (string * string) option =
        let mutable quote = None
        let mutable found = -1
        let mutable i = 0

        while found < 0 && i < text.Length do
            let c = text[i]

            match quote with
            | Some q when c = q -> quote <- None
            | Some _ -> ()
            | None when (c = '"' || c = '\'') && i = 0 -> quote <- Some c
            | None when c = ':' && (i + 1 = text.Length || text[i + 1] = ' ') -> found <- i
            | None -> ()

            i <- i + 1

        if found <= 0 || text.StartsWith "[" || text.StartsWith "{" then
            None
        else
            let key =
                match scalar (text.Substring(0, found)) with
                | Json.String key -> key
                | other -> Json.serialize other

            Some(key, text.Substring(found + 1).Trim())

    /// Parses YAML lines from `at`, all indented at least `indent`: a map, a list, or a scalar.
    let rec private block (lines: Line array) (at: int) (indent: int) : Result<Json * int, string> =
        if at >= lines.Length || lines[at].Indent < indent then
            Ok(Json.Null, at)
        else
            let first = lines[at]
            let here = first.Indent

            if first.Text = "-" || first.Text.StartsWith "- " then
                let items = ResizeArray<Json>()
                let mutable i = at
                let mutable error = None

                while error.IsNone
                      && i < lines.Length
                      && lines[i].Indent = here
                      && (lines[i].Text = "-" || lines[i].Text.StartsWith "- ") do
                    let rest = lines[i].Text.Substring(1).Trim()

                    if rest = "" then
                        match block lines (i + 1) (here + 1) with
                        | Ok(value, next) ->
                            items.Add value
                            i <- next
                        | Error e -> error <- Some e
                    else
                        match keyOf rest with
                        | Some _ ->
                            // `- key: value` and the lines under it: a map whose first line is the rest.
                            let nested =
                                { lines[i] with
                                    Indent = here + 2
                                    Text = rest
                                }

                            let following = lines[i + 1 ..]
                            let all = Array.append [| nested |] following

                            match block all 0 (here + 2) with
                            | Ok(value, next) ->
                                items.Add value
                                i <- i + next
                            | Error e -> error <- Some e
                        | None ->
                            match inlineValue rest with
                            | Ok value ->
                                items.Add value
                                i <- i + 1
                            | Error e -> error <- Some($"line {lines[i].Number}: {e}")

                match error with
                | Some e -> Error e
                | None -> Ok(Json.Array(List.ofSeq items), i)
            else
                match keyOf first.Text with
                | None ->
                    inlineValue first.Text
                    |> Result.map (fun value -> value, at + 1)
                    |> Result.mapError (fun e -> $"line {first.Number}: {e}")
                | Some _ ->
                    let members = ResizeArray<string * Json>()
                    let mutable i = at
                    let mutable error = None

                    while error.IsNone && i < lines.Length && lines[i].Indent = here do
                        match keyOf lines[i].Text with
                        | None -> error <- Some $"line {lines[i].Number}: expected key: value"
                        | Some(key, "") ->
                            match block lines (i + 1) (here + 1) with
                            | Ok(value, next) ->
                                // A list may sit at the key's own indentation.
                                let value, next =
                                    if
                                        next = i + 1
                                        && next < lines.Length
                                        && lines[next].Indent = here
                                        && (lines[next].Text = "-" || lines[next].Text.StartsWith "- ")
                                    then
                                        match block lines next here with
                                        | Ok(list, after) -> list, after
                                        | Error _ -> value, next
                                    else
                                        value, next

                                members.Add(key, value)
                                i <- next
                            | Error e -> error <- Some e
                        | Some(key, ("|" | "|-" | ">" | ">-" as style)) ->
                            let mutable j = i + 1
                            let body = ResizeArray<string>()

                            while j < lines.Length && (lines[j].Indent > here || lines[j].Text = "") do
                                body.Add lines[j].Text
                                j <- j + 1

                            let text =
                                if style.StartsWith "|" then
                                    String.concat "\n" body
                                else
                                    String.concat " " (body |> Seq.filter (fun l -> l <> ""))

                            members.Add(key, Json.String(text.TrimEnd()))
                            i <- j
                        | Some(key, value) ->
                            match inlineValue value with
                            | Ok value ->
                                members.Add(key, value)
                                i <- i + 1
                            | Error e -> error <- Some $"line {lines[i].Number}: {e}"

                    match error with
                    | Some e -> Error e
                    | None when i < lines.Length && lines[i].Indent > here && lines[i].Indent >= indent ->
                        Error $"line {lines[i].Number}: unexpected indentation"
                    | None -> Ok(Json.Object(List.ofSeq members), i)

    /// Parses YAML (the subset above) into JSON: an empty text is an empty map.
    let parse (yaml: string) : Result<Json, string> =
        let lines =
            yaml.Replace("\r\n", "\n").Split('\n')
            |> Array.mapi (fun i raw ->
                let text = stripComment (raw.Replace("\t", "  "))
                let indent = text.Length - text.TrimStart().Length

                {
                    Indent = indent
                    Text = text.Trim()
                    Number = i + 1
                })
            |> Array.filter (fun line -> line.Text <> "")

        if lines.Length = 0 then
            Ok(Json.Object [])
        else
            match block lines 0 lines[0].Indent with
            | Ok(value, next) when next = lines.Length -> Ok value
            | Ok(_, next) -> Error $"line {lines[next].Number}: unexpected indentation"
            | Error e -> Error e

    /// Splits a Markdown file into its frontmatter (the text between the first two `---` lines, if the
    /// file starts with one) and its body.
    let split (text: string) : string option * string =
        let text = text.Replace("\r\n", "\n").TrimStart('\uFEFF')

        if text.StartsWith "---\n" || text = "---" then
            let close = text.IndexOf("\n---", 3)

            if close < 0 then
                None, text
            else
                let afterClose = text.IndexOf('\n', close + 4)

                let body =
                    if afterClose < 0 then
                        ""
                    else
                        text.Substring(afterClose + 1)

                Some(text.Substring(4, max 0 (close - 4))), body.Trim('\n')
        else
            None, text

    /// A Markdown file's frontmatter as JSON (an empty map without one) and its body.
    let read (text: string) : Result<Json * string, string> =
        let yaml, body = split text

        match yaml with
        | None -> Ok(Json.Object [], body)
        | Some yaml -> parse yaml |> Result.map (fun json -> json, body)
