namespace Lem.Workflows

open System
open System.Text
open Lem.Contracts

/// A step of a path into a value: a field or an array index.
[<RequireQualifiedAccess>]
type Segment =
    | Field of string
    | Index of int

    override this.ToString() =
        match this with
        | Field name -> "." + name
        | Index i -> $"[{i}]"

/// An expression of a workflow (spec §8.3): paths into inputs and nodes' values, literals, comparisons
/// and logic. No functions and no side effects, so evaluating one is deterministic.
[<RequireQualifiedAccess; CustomEquality; NoComparison>]
type Expr =
    | Literal of Json
    | Path of root: string * Segment list
    | Not of Expr
    | Binary of op: string * Expr * Expr

    override this.Equals(other) =
        match other with
        | :? Expr as e -> string this = string e
        | _ -> false

    override this.GetHashCode() = (string this).GetHashCode()

    override this.ToString() =
        match this with
        | Literal json -> Json.serialize json
        | Path(root, segments) -> root + (segments |> List.map string |> String.concat "")
        | Not e -> $"!({e})"
        | Binary(op, a, b) -> $"({a} {op} {b})"

/// A piece of a string with `${{ }}` in it.
[<RequireQualifiedAccess>]
type Part =
    | Text of string
    | Hole of Expr

    override this.ToString() =
        match this with
        | Text text -> text
        | Hole e -> "${{ " + string e + " }}"

/// Parsing and evaluating expressions, and the `${{ }}` templates in strings and JSON.
[<RequireQualifiedAccess>]
module Expr =
    type private Token =
        | Ident of string
        | Str of string
        | Num of JsonNumber
        | Op of string

    let private isIdentStart (c: char) = Char.IsAsciiLetter c || c = '_'

    let private isIdent (c: char) =
        Char.IsAsciiLetterOrDigit c || c = '_' || c = '-'

    let private tokenize (text: string) : Result<Token list, string> =
        let tokens = ResizeArray<Token>()
        let mutable i = 0
        let mutable error = None

        while error.IsNone && i < text.Length do
            let c = text[i]

            if Char.IsWhiteSpace c then
                i <- i + 1
            elif isIdentStart c then
                let start = i

                while i < text.Length && isIdent text[i] do
                    i <- i + 1

                tokens.Add(Ident(text.Substring(start, i - start)))
            elif
                Char.IsAsciiDigit c
                || (c = '-' && i + 1 < text.Length && Char.IsAsciiDigit text[i + 1])
            then
                let start = i
                i <- i + 1

                while i < text.Length && (Char.IsAsciiDigit text[i] || text[i] = '.') do
                    i <- i + 1

                match JsonNumber.tryParse (text.Substring(start, i - start)) with
                | Some n -> tokens.Add(Num n)
                | None -> error <- Some $"not a number: {text.Substring(start, i - start)}"
            elif c = '\'' || c = '"' then
                let quote = c
                let sb = StringBuilder()
                i <- i + 1
                let mutable closed = false

                while not closed && error.IsNone && i < text.Length do
                    match text[i] with
                    | '\\' when i + 1 < text.Length ->
                        match text[i + 1] with
                        | 'n' -> sb.Append '\n' |> ignore
                        | 't' -> sb.Append '\t' |> ignore
                        | other -> sb.Append other |> ignore

                        i <- i + 2
                    | ch when ch = quote ->
                        closed <- true
                        i <- i + 1
                    | ch ->
                        sb.Append ch |> ignore
                        i <- i + 1

                if closed then
                    tokens.Add(Str(sb.ToString()))
                elif error.IsNone then
                    error <- Some "a string is not closed"
            else
                let two = if i + 1 < text.Length then text.Substring(i, 2) else ""

                match two with
                | "=="
                | "!="
                | "<="
                | ">="
                | "&&"
                | "||" ->
                    tokens.Add(Op two)
                    i <- i + 2
                | _ ->
                    match c with
                    | '<'
                    | '>'
                    | '!'
                    | '('
                    | ')'
                    | '.'
                    | '['
                    | ']' ->
                        tokens.Add(Op(string c))
                        i <- i + 1
                    | other -> error <- Some $"unexpected {other}"

        match error with
        | Some e -> Error e
        | None -> Ok(List.ofSeq tokens)

    /// Parses an expression: `a.b[0] == 'x' && !c`.
    let parse (text: string) : Result<Expr, string> =
        match tokenize text with
        | Error e -> Error e
        | Ok tokens ->
            let tokens = Array.ofList tokens
            let mutable at = 0

            let peek () =
                if at < tokens.Length then Some tokens[at] else None

            let fail (message: string) = raise (FormatException message)

            let expect (op: string) =
                match peek () with
                | Some(Op o) when o = op -> at <- at + 1
                | _ -> fail $"expected {op}"

            let rec orExpr () =
                let mutable left = andExpr ()

                while peek () = Some(Op "||") do
                    at <- at + 1
                    left <- Expr.Binary("||", left, andExpr ())

                left

            and andExpr () =
                let mutable left = comparison ()

                while peek () = Some(Op "&&") do
                    at <- at + 1
                    left <- Expr.Binary("&&", left, comparison ())

                left

            and comparison () =
                let left = unary ()

                match peek () with
                | Some(Op("==" | "!=" | "<" | "<=" | ">" | ">=" as op)) ->
                    at <- at + 1
                    Expr.Binary(op, left, unary ())
                | _ -> left

            and unary () =
                match peek () with
                | Some(Op "!") ->
                    at <- at + 1
                    Expr.Not(unary ())
                | _ -> primary ()

            and primary () =
                match peek () with
                | Some(Op "(") ->
                    at <- at + 1
                    let inner = orExpr ()
                    expect ")"
                    inner
                | Some(Str s) ->
                    at <- at + 1
                    Expr.Literal(Json.String s)
                | Some(Num n) ->
                    at <- at + 1
                    Expr.Literal(Json.Number n)
                | Some(Ident "true") ->
                    at <- at + 1
                    Expr.Literal(Json.Bool true)
                | Some(Ident "false") ->
                    at <- at + 1
                    Expr.Literal(Json.Bool false)
                | Some(Ident "null") ->
                    at <- at + 1
                    Expr.Literal Json.Null
                | Some(Ident root) ->
                    at <- at + 1
                    let segments = ResizeArray<Segment>()
                    let mutable more = true

                    while more do
                        match peek () with
                        | Some(Op ".") ->
                            at <- at + 1

                            match peek () with
                            | Some(Ident name) ->
                                at <- at + 1
                                segments.Add(Segment.Field name)
                            | _ -> fail "expected a name after ."
                        | Some(Op "[") ->
                            at <- at + 1

                            match peek () with
                            | Some(Num n) when (JsonNumber.tryToInt n).IsSome ->
                                at <- at + 1
                                segments.Add(Segment.Index((JsonNumber.tryToInt n).Value))
                            | Some(Str s) ->
                                at <- at + 1
                                segments.Add(Segment.Field s)
                            | _ -> fail "expected an index or a quoted name in []"

                            expect "]"
                        | _ -> more <- false

                    Expr.Path(root, List.ofSeq segments)
                | Some _ -> fail "expected a value"
                | None -> fail "the expression ended early"

            try
                let e = orExpr ()

                if at < tokens.Length then
                    Error "unexpected text after the expression"
                else
                    Ok e
            with :? FormatException as e ->
                Error e.Message

    /// The paths an expression reads.
    let rec paths (expr: Expr) : (string * Segment list) list =
        match expr with
        | Expr.Literal _ -> []
        | Expr.Path(root, segments) -> [ root, segments ]
        | Expr.Not e -> paths e
        | Expr.Binary(_, a, b) -> paths a @ paths b

    /// The value at a path, `null` where it leads nowhere.
    let rec private walk (value: Json) (segments: Segment list) : Json =
        match segments, value with
        | [], v -> v
        | Segment.Field name :: rest, Json.Object _ ->
            walk (Json.tryField name value |> Option.defaultValue Json.Null) rest
        | Segment.Index i :: rest, Json.Array items when i >= 0 && i < items.Length -> walk items[i] rest
        | _ -> Json.Null

    /// Whether a value counts as true: everything but `false`, `null`, `0` and `""`.
    let truthy (value: Json) : bool =
        match value with
        | Json.Null
        | Json.Bool false -> false
        | Json.String "" -> false
        | Json.Number n -> JsonNumber.toFloat n <> 0.0
        | _ -> true

    let rec private same (a: Json) (b: Json) : bool =
        match a, b with
        | Json.Number x, Json.Number y -> JsonNumber.normalize x = JsonNumber.normalize y
        | Json.Array xs, Json.Array ys -> xs.Length = ys.Length && List.forall2 same xs ys
        | Json.Object _, Json.Object _ -> Json.canonicalize a = Json.canonicalize b
        | _ -> a = b

    let private order (a: Json) (b: Json) : int option =
        match a, b with
        | Json.Number x, Json.Number y -> Some(compare (JsonNumber.toFloat x) (JsonNumber.toFloat y))
        | Json.String x, Json.String y -> Some(String.CompareOrdinal(x, y))
        | _ -> None

    /// Evaluates an expression with the values in scope (`inputs` and nodes' values, by name).
    let rec eval (scope: Map<string, Json>) (expr: Expr) : Json =
        match expr with
        | Expr.Literal json -> json
        | Expr.Path(root, segments) ->
            match scope.TryFind root with
            | Some value -> walk value segments
            | None -> Json.Null
        | Expr.Not e -> Json.Bool(not (truthy (eval scope e)))
        | Expr.Binary("&&", a, b) -> Json.Bool(truthy (eval scope a) && truthy (eval scope b))
        | Expr.Binary("||", a, b) -> Json.Bool(truthy (eval scope a) || truthy (eval scope b))
        | Expr.Binary("==", a, b) -> Json.Bool(same (eval scope a) (eval scope b))
        | Expr.Binary("!=", a, b) -> Json.Bool(not (same (eval scope a) (eval scope b)))
        | Expr.Binary(op, a, b) ->
            match order (eval scope a) (eval scope b) with
            | None -> Json.Bool false
            | Some c ->
                Json.Bool(
                    match op with
                    | "<" -> c < 0
                    | "<=" -> c <= 0
                    | ">" -> c > 0
                    | _ -> c >= 0
                )

    /// A string's parts: text and `${{ … }}` holes.
    let template (text: string) : Result<Part list, string> =
        let parts = ResizeArray<Part>()
        let mutable i = 0
        let mutable error = None

        while error.IsNone && i < text.Length do
            let start = text.IndexOf("${{", i, StringComparison.Ordinal)

            if start < 0 then
                parts.Add(Part.Text(text.Substring i))
                i <- text.Length
            else
                if start > i then
                    parts.Add(Part.Text(text.Substring(i, start - i)))

                let close = text.IndexOf("}}", start + 3, StringComparison.Ordinal)

                if close < 0 then
                    error <- Some "a ${{ is not closed with }}"
                else
                    match parse (text.Substring(start + 3, close - start - 3)) with
                    | Ok e -> parts.Add(Part.Hole e)
                    | Error e ->
                        error <- Some $"in ${{{{ {text.Substring(start + 3, close - start - 3).Trim()} }}}}: {e}"

                    i <- close + 2

        match error with
        | Some e -> Error e
        | None -> Ok(List.ofSeq parts)

    /// What a template's parts give: the value of a lone hole as it is; otherwise text, with values
    /// that are not strings written as JSON (`null` as nothing).
    let render (scope: Map<string, Json>) (parts: Part list) : Json =
        match parts with
        | [ Part.Hole e ] -> eval scope e
        | parts ->
            parts
            |> List.map (fun part ->
                match part with
                | Part.Text text -> text
                | Part.Hole e ->
                    match eval scope e with
                    | Json.String s -> s
                    | Json.Null -> ""
                    | other -> Json.serialize other)
            |> String.concat ""
            |> Json.String

    /// Every template in the strings of a JSON value (keys are not templates).
    let rec templates (json: Json) : Result<Part list, string> list =
        match json with
        | Json.String s -> [ template s ]
        | Json.Array items -> items |> List.collect templates
        | Json.Object fields -> fields |> List.collect (snd >> templates)
        | _ -> []

    /// A JSON value with its strings' templates filled in.
    let rec interpolate (scope: Map<string, Json>) (json: Json) : Json =
        match json with
        | Json.String s ->
            match template s with
            | Ok parts -> render scope parts
            | Error _ -> json
        | Json.Array items -> Json.Array(items |> List.map (interpolate scope))
        | Json.Object fields -> Json.Object(fields |> List.map (fun (k, v) -> k, interpolate scope v))
        | other -> other

    /// A `when` condition: an expression, written bare or as one `${{ }}`.
    let condition (text: string) : Result<Expr, string> =
        let t = text.Trim()

        if
            t.StartsWith("${{", StringComparison.Ordinal)
            && t.EndsWith("}}", StringComparison.Ordinal)
        then
            parse (t.Substring(3, t.Length - 5))
        else
            parse t
