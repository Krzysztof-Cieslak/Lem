namespace Lem.Contracts

open System

/// The subset of JSON Schema that extension node kinds describe their settings and outputs with (T304c), and
/// workflows their agents' output types (T304e): `type`
/// (`string`, `number`, `integer`, `boolean`, `object`, `array`, `null`, or a list of them),
/// `properties`, `required`, `additionalProperties: false`, `items`, `enum`, `description`. Anything
/// else is accepted as it is. Both F# and TypeScript extensions write it as plain JSON.
[<RequireQualifiedAccess>]
module JsonSchemaLite =
    let private schema (kind: SchemaKind) (description: string option) : Schema =
        {
            Kind = kind
            Description = description
        }

    let private text (name: string) (json: Json) : string option =
        match Json.tryField name json with
        | Some(Json.String s) -> Some s
        | _ -> None

    let private types (json: Json) : string list =
        match Json.tryField "type" json with
        | Some(Json.String t) -> [ t ]
        | Some(Json.Array items) ->
            items
            |> List.choose (fun i ->
                match i with
                | Json.String t -> Some t
                | _ -> None)
        | _ -> []

    let private required (json: Json) : string list =
        match Json.tryField "required" json with
        | Some(Json.Array items) ->
            items
            |> List.choose (fun i ->
                match i with
                | Json.String t -> Some t
                | _ -> None)
        | _ -> []

    let private properties (json: Json) : (string * Json) list =
        match Json.tryField "properties" json with
        | Some(Json.Object fields) -> fields
        | _ -> []

    /// The schema a JSON Schema describes, for typed edges: what is not understood is `Any`.
    let rec read (json: Json) : Schema =
        let description = text "description" json

        match types json |> List.filter (fun t -> t <> "null") with
        | [ "string" ] -> schema (SchemaKind.String Schema.noStringFacets) description
        | [ "number" ] -> schema (SchemaKind.Number Schema.noNumberFacets) description
        | [ "integer" ] -> schema (SchemaKind.Integer Schema.noNumberFacets) description
        | [ "boolean" ] -> schema SchemaKind.Boolean description
        | [ "array" ] ->
            let items =
                match Json.tryField "items" json with
                | Some(Json.Object _ as items) -> read items
                | _ -> schema SchemaKind.Any None

            schema
                (SchemaKind.Array
                    {
                        Items = items
                        MinItems = None
                        MaxItems = None
                    })
                description
        | [ "object" ] when not (properties json).IsEmpty ->
            let needed = required json

            schema
                (SchemaKind.Object
                    {
                        Fields =
                            properties json
                            |> List.map (fun (name, p) ->
                                {
                                    Name = name
                                    Schema = read p
                                    Presence =
                                        if List.contains name needed then
                                            Presence.Required
                                        else
                                            Presence.Optional
                                })
                        UnknownFields = UnknownFields.Ignore
                    })
                description
        | [ "object" ] -> schema (SchemaKind.Map(schema SchemaKind.Any None)) description
        | _ -> schema SchemaKind.Any description

    let private isTemplate (value: Json) =
        match value with
        | Json.String s -> s.Contains("${{", StringComparison.Ordinal)
        | _ -> false

    let private kindOf (value: Json) : string =
        match value with
        | Json.Null -> "null"
        | Json.Bool _ -> "boolean"
        | Json.Number n when JsonNumber.isInteger n -> "integer"
        | Json.Number _ -> "number"
        | Json.String _ -> "string"
        | Json.Array _ -> "array"
        | Json.Object _ -> "object"

    /// The problems of a value against a JSON Schema, each with where it is (`at`). A string with a
    /// `${{ }}` template is accepted anywhere: its value is known when the node runs.
    let rec check (at: string) (json: Json) (value: Json) : string list =
        if isTemplate value then
            []
        else
            let wanted = types json
            let actual = kindOf value

            let typeOk =
                wanted.IsEmpty
                || List.contains actual wanted
                || (actual = "integer" && List.contains "number" wanted)

            if not typeOk then
                [ $"""{at}: {String.concat " or " wanted}, not {Json.describe value}""" ]
            else
                let enumProblems =
                    match Json.tryField "enum" json with
                    | Some(Json.Array choices) when not (List.contains value choices) ->
                        let listed = choices |> List.map Json.serialize |> String.concat ", "
                        [ $"{at}: one of {listed}" ]
                    | _ -> []

                let objectProblems =
                    match value with
                    | Json.Object fields ->
                        let props = properties json

                        let missing =
                            required json
                            |> List.filter (fun name -> not (fields |> List.exists (fun (k, _) -> k = name)))
                            |> List.map (fun name -> $"{at}.{name}: required")

                        let extra =
                            match Json.tryField "additionalProperties" json with
                            | Some(Json.Bool false) ->
                                fields
                                |> List.filter (fun (k, _) -> not (props |> List.exists (fun (p, _) -> p = k)))
                                |> List.map (fun (k, _) -> $"{at}.{k}: not a setting")
                            | _ -> []

                        let nested =
                            fields
                            |> List.collect (fun (k, v) ->
                                match props |> List.tryFind (fun (p, _) -> p = k) with
                                | Some(_, sub) -> check $"{at}.{k}" sub v
                                | None -> [])

                        missing @ extra @ nested
                    | Json.Array items ->
                        match Json.tryField "items" json with
                        | Some(Json.Object _ as itemSchema) ->
                            items
                            |> List.mapi (fun i item -> check $"{at}[{i}]" itemSchema item)
                            |> List.concat
                        | _ -> []
                    | _ -> []

                enumProblems @ objectProblems
