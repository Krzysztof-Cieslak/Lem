namespace Lem.Workflows

open System
open System.Text
open Lem.Contracts

/// Plain-code workflows in TypeScript files (T403): `.lem/workflows/<name>.ts`.
///
/// ```ts
/// export const workflow = { name: "fix-ci", inputs: { runId: "string" } }
/// export default async (lem, inputs) => { ... }
/// ```
///
/// The metadata is an object literal (no expressions: the catalog reads it without running the file),
/// with the IR's top-level members but `nodes`; the file is the workflow's `script`.
[<RequireQualifiedAccess>]
module TypeScriptFile =
    /// Reads a JavaScript literal: objects (identifier or string keys), arrays, strings (`"`, `'`, `` ` ``
    /// without `${`), numbers, `true`, `false`, `null`; comments and trailing commas allowed. From `at`;
    /// the value and where it ends.
    let literal (text: string) (start: int) : Result<Json * int, string> =
        let mutable i = start

        let fail (what: string) =
            let line = text.Substring(0, min i text.Length).Split('\n').Length
            Error $"line {line}: {what}"

        let rec skip () =
            while i < text.Length && Char.IsWhiteSpace text[i] do
                i <- i + 1

            if i + 1 < text.Length && text[i] = '/' && text[i + 1] = '/' then
                while i < text.Length && text[i] <> '\n' do
                    i <- i + 1

                skip ()
            elif i + 1 < text.Length && text[i] = '/' && text[i + 1] = '*' then
                let close = text.IndexOf("*/", i + 2, StringComparison.Ordinal)
                i <- (if close < 0 then text.Length else close + 2)
                skip ()

        let isIdent (c: char) =
            Char.IsLetterOrDigit c || c = '_' || c = '$'

        let str () : Result<string, string> =
            let quote = text[i]
            i <- i + 1
            let b = StringBuilder()
            let mutable result = None

            while result.IsNone do
                if i >= text.Length then
                    result <- Some(fail "a string does not end")
                else
                    let c = text[i]

                    if c = quote then
                        i <- i + 1
                        result <- Some(Ok(b.ToString()))
                    elif quote = '`' && c = '$' && i + 1 < text.Length && text[i + 1] = '{' then
                        result <- Some(fail "a template string with ${...} is an expression: write the text")
                    elif c = '\\' && i + 1 < text.Length then
                        let e = text[i + 1]
                        i <- i + 2

                        match e with
                        | 'n' -> b.Append '\n' |> ignore
                        | 't' -> b.Append '\t' |> ignore
                        | 'r' -> b.Append '\r' |> ignore
                        | 'u' when i + 4 <= text.Length ->
                            b.Append(char (Convert.ToInt32(text.Substring(i, 4), 16))) |> ignore
                            i <- i + 4
                        | other -> b.Append other |> ignore
                    else
                        b.Append c |> ignore
                        i <- i + 1

            result.Value

        let rec value () : Result<Json, string> =
            skip ()

            if i >= text.Length then
                fail "a value is missing"
            else
                match text[i] with
                | '{' ->
                    i <- i + 1
                    let fields = ResizeArray<string * Json>()
                    let mutable result = None

                    while result.IsNone do
                        skip ()

                        if i >= text.Length then
                            result <- Some(fail "an object does not end")
                        elif text[i] = '}' then
                            i <- i + 1
                            result <- Some(Ok(Json.Object(List.ofSeq fields)))
                        else
                            let key =
                                if text[i] = '"' || text[i] = ''' then
                                    str ()
                                elif isIdent text[i] then
                                    let s = i

                                    while i < text.Length && isIdent text[i] do
                                        i <- i + 1

                                    Ok(text.Substring(s, i - s))
                                else
                                    fail $"a key, not {text[i]}"

                            match key with
                            | Error e -> result <- Some(Error e)
                            | Ok key ->
                                skip ()

                                if i >= text.Length || text[i] <> ':' then
                                    result <- Some(fail $"`:` after {key}")
                                else
                                    i <- i + 1

                                    match value () with
                                    | Error e -> result <- Some(Error e)
                                    | Ok v ->
                                        fields.Add(key, v)
                                        skip ()

                                        if i < text.Length && text[i] = ',' then i <- i + 1
                                        elif i < text.Length && text[i] = '}' then ()
                                        else result <- Some(fail "`,` or `}` in an object")

                    result.Value
                | '[' ->
                    i <- i + 1
                    let items = ResizeArray<Json>()
                    let mutable result = None

                    while result.IsNone do
                        skip ()

                        if i >= text.Length then
                            result <- Some(fail "an array does not end")
                        elif text[i] = ']' then
                            i <- i + 1
                            result <- Some(Ok(Json.Array(List.ofSeq items)))
                        else
                            match value () with
                            | Error e -> result <- Some(Error e)
                            | Ok v ->
                                items.Add v
                                skip ()

                                if i < text.Length && text[i] = ',' then i <- i + 1
                                elif i < text.Length && text[i] = ']' then ()
                                else result <- Some(fail "`,` or `]` in an array")

                    result.Value
                | '"'
                | '''
                | '`' -> str () |> Result.map Json.String
                | c when Char.IsDigit c || c = '-' || c = '.' ->
                    let s = i
                    i <- i + 1

                    while i < text.Length && (Char.IsDigit text[i] || ".eE+-_".Contains text[i]) do
                        i <- i + 1

                    match Json.parse (text.Substring(s, i - s).Replace("_", "")) with
                    | Ok(Json.Number _ as n) -> Ok n
                    | _ -> fail $"a number: {text.Substring(s, i - s)}"
                | c when isIdent c ->
                    let s = i

                    while i < text.Length && isIdent text[i] do
                        i <- i + 1

                    match text.Substring(s, i - s) with
                    | "true" -> Ok(Json.Bool true)
                    | "false" -> Ok(Json.Bool false)
                    | "null" -> Ok Json.Null
                    | word -> fail $"{word} is an expression: the workflow's metadata is a literal"
                | c -> fail $"a value, not {c}"

        match value () with
        | Ok v -> Ok(v, i)
        | Error e -> Error e

    /// Whether a file is a builder workflow (T403b): `export function graph(w)` (or `export const graph`)
    /// describes its nodes, which the host's worker builds; else plain code (`export default`).
    let isBuilder (text: string) : bool =
        Text.RegularExpressions.Regex.IsMatch(
            text,
            @"^export\s+(async\s+)?(function\s+graph\b|const\s+graph\b)",
            Text.RegularExpressions.RegexOptions.Multiline
        )

    /// The IR of a TypeScript workflow file: its metadata (`export const workflow = {...}`), and the file
    /// as its script. It needs `export default` (the function the worker runs).
    let readAt (path: string option) (text: string) : Result<Json, string list> =
        let marker = "export const workflow"
        let at = text.IndexOf(marker, StringComparison.Ordinal)

        if isBuilder text then
            Error
                [
                    "a builder workflow (export function graph): the host's workflow worker builds it"
                ]
        elif at < 0 then
            Error
                [
                    "no `export const workflow = { name: ... }`: a TypeScript workflow declares its name and inputs"
                ]
        elif text.IndexOf("export default", StringComparison.Ordinal) < 0 then
            Error [ "no `export default async (lem, inputs) => { ... }`: the workflow's code" ]
        else
            let eq = text.IndexOf('=', at + marker.Length)

            match
                (if eq < 0 then
                     Error "`=` after export const workflow"
                 else
                     literal text (eq + 1))
            with
            | Error e -> Error [ "workflow: " + e ]
            | Ok(Json.Object fields, _) ->
                let refused = [ "nodes"; "script" ]

                match fields |> List.filter (fun (k, _) -> List.contains k refused) with
                | (k, _) :: _ -> Error [ $"workflow.{k}: a TypeScript workflow's steps are its code" ]
                | [] ->
                    let script =
                        Json.Object(
                            [ "language", Json.String "typescript"; "code", Json.String text ]
                            @ (path
                               |> Option.map (fun p -> [ "path", Json.String p ])
                               |> Option.defaultValue [])
                        )

                    Ok(Json.Object(fields @ [ "script", script ]))
            | Ok _ -> Error [ "workflow: an object literal, e.g. { name: \"fix-ci\" }" ]

    let read (text: string) : Result<Json, string list> = readAt None text
