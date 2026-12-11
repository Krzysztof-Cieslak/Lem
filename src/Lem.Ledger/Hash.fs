namespace Lem.Ledger

open Lem.Contracts

/// SHA-256 (FIPS 180-4) in plain F#: Lem.Ledger is shared with Fable clients, which have no
/// System.Security.Cryptography, and clients must compute the same event hashes and decision ids as
/// the host. Text is hashed as its UTF-8 bytes (a lone surrogate as U+FFFD, as .NET encodes it).
[<RequireQualifiedAccess>]
module Sha256 =
    let private k: uint32 array =
        Array.ofList
            [
                0x428a2f98u
                0x71374491u
                0xb5c0fbcfu
                0xe9b5dba5u
                0x3956c25bu
                0x59f111f1u
                0x923f82a4u
                0xab1c5ed5u
                0xd807aa98u
                0x12835b01u
                0x243185beu
                0x550c7dc3u
                0x72be5d74u
                0x80deb1feu
                0x9bdc06a7u
                0xc19bf174u
                0xe49b69c1u
                0xefbe4786u
                0x0fc19dc6u
                0x240ca1ccu
                0x2de92c6fu
                0x4a7484aau
                0x5cb0a9dcu
                0x76f988dau
                0x983e5152u
                0xa831c66du
                0xb00327c8u
                0xbf597fc7u
                0xc6e00bf3u
                0xd5a79147u
                0x06ca6351u
                0x14292967u
                0x27b70a85u
                0x2e1b2138u
                0x4d2c6dfcu
                0x53380d13u
                0x650a7354u
                0x766a0abbu
                0x81c2c92eu
                0x92722c85u
                0xa2bfe8a1u
                0xa81a664bu
                0xc24b8b70u
                0xc76c51a3u
                0xd192e819u
                0xd6990624u
                0xf40e3585u
                0x106aa070u
                0x19a4c116u
                0x1e376c08u
                0x2748774cu
                0x34b0bcb5u
                0x391c0cb3u
                0x4ed8aa4au
                0x5b9cca4fu
                0x682e6ff3u
                0x748f82eeu
                0x78a5636fu
                0x84c87814u
                0x8cc70208u
                0x90befffau
                0xa4506cebu
                0xbef9a3f7u
                0xc67178f2u
            ]

    let private rotr (x: uint32) (n: int) : uint32 = (x >>> n) ||| (x <<< (32 - n))

    /// The code point at `i` and how many chars it takes.
    let private codePoint (text: string) (i: int) : int * int =
        let c = int text[i]

        if c >= 0xD800 && c <= 0xDBFF && i + 1 < text.Length then
            let low = int text[i + 1]

            if low >= 0xDC00 && low <= 0xDFFF then
                0x10000 + ((c - 0xD800) <<< 10) + (low - 0xDC00), 2
            else
                0xFFFD, 1
        elif c >= 0xD800 && c <= 0xDFFF then
            0xFFFD, 1
        else
            c, 1

    let private width (point: int) : int =
        if point < 0x80 then 1
        elif point < 0x800 then 2
        elif point < 0x10000 then 3
        else 4

    /// The UTF-8 bytes of a text, each an int from 0 to 255.
    let utf8 (text: string) : int array =
        let mutable size = 0
        let mutable i = 0

        while i < text.Length do
            let point, chars = codePoint text i
            size <- size + width point
            i <- i + chars

        let bytes = Array.zeroCreate<int> size
        let mutable at = 0
        i <- 0

        while i < text.Length do
            let point, chars = codePoint text i

            match width point with
            | 1 -> bytes[at] <- point
            | 2 ->
                bytes[at] <- 0xC0 ||| (point >>> 6)
                bytes[at + 1] <- 0x80 ||| (point &&& 0x3F)
            | 3 ->
                bytes[at] <- 0xE0 ||| (point >>> 12)
                bytes[at + 1] <- 0x80 ||| ((point >>> 6) &&& 0x3F)
                bytes[at + 2] <- 0x80 ||| (point &&& 0x3F)
            | _ ->
                bytes[at] <- 0xF0 ||| (point >>> 18)
                bytes[at + 1] <- 0x80 ||| ((point >>> 12) &&& 0x3F)
                bytes[at + 2] <- 0x80 ||| ((point >>> 6) &&& 0x3F)
                bytes[at + 3] <- 0x80 ||| (point &&& 0x3F)

            at <- at + width point
            i <- i + chars

        bytes

    /// The SHA-256 of bytes (ints from 0 to 255), as 64 lowercase hex digits.
    let ofBytes (bytes: int array) : string =
        let length = bytes.Length
        let total = ((length + 9 + 63) / 64) * 64
        let padded = Array.zeroCreate<int> total
        Array.blit bytes 0 padded 0 length
        padded[length] <- 0x80
        let bits = int64 length * 8L

        for j in 0..7 do
            padded[total - 1 - j] <- int ((bits >>> (8 * j)) &&& 0xFFL)

        let h =
            Array.ofList
                [
                    0x6a09e667u
                    0xbb67ae85u
                    0x3c6ef372u
                    0xa54ff53au
                    0x510e527fu
                    0x9b05688cu
                    0x1f83d9abu
                    0x5be0cd19u
                ]

        let w = Array.zeroCreate<uint32> 64

        for block in 0 .. total / 64 - 1 do
            for t in 0..15 do
                let o = block * 64 + t * 4

                w[t] <-
                    (uint32 padded[o] <<< 24)
                    ||| (uint32 padded[o + 1] <<< 16)
                    ||| (uint32 padded[o + 2] <<< 8)
                    ||| uint32 padded[o + 3]

            for t in 16..63 do
                let s0 = rotr w[t - 15] 7 ^^^ rotr w[t - 15] 18 ^^^ (w[t - 15] >>> 3)
                let s1 = rotr w[t - 2] 17 ^^^ rotr w[t - 2] 19 ^^^ (w[t - 2] >>> 10)
                w[t] <- w[t - 16] + s0 + w[t - 7] + s1

            let mutable a = h[0]
            let mutable b = h[1]
            let mutable c = h[2]
            let mutable d = h[3]
            let mutable e = h[4]
            let mutable f = h[5]
            let mutable g = h[6]
            let mutable hh = h[7]

            for t in 0..63 do
                let sum1 = rotr e 6 ^^^ rotr e 11 ^^^ rotr e 25
                let choice = (e &&& f) ^^^ ((~~~e) &&& g)
                let temp1 = hh + sum1 + choice + k[t] + w[t]
                let sum0 = rotr a 2 ^^^ rotr a 13 ^^^ rotr a 22
                let majority = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
                let temp2 = sum0 + majority
                hh <- g
                g <- f
                f <- e
                e <- d + temp1
                d <- c
                c <- b
                b <- a
                a <- temp1 + temp2

            h[0] <- h[0] + a
            h[1] <- h[1] + b
            h[2] <- h[2] + c
            h[3] <- h[3] + d
            h[4] <- h[4] + e
            h[5] <- h[5] + f
            h[6] <- h[6] + g
            h[7] <- h[7] + hh

        let digits = "0123456789abcdef"

        h
        |> Array.map (fun word ->
            [ 28..-4..0 ]
            |> List.map (fun shift -> string digits[int ((word >>> shift) &&& 0xFu)])
            |> String.concat "")
        |> String.concat ""

    /// The SHA-256 of a text's UTF-8 bytes, as 64 lowercase hex digits.
    let ofText (text: string) : string = ofBytes (utf8 text)

/// Hashes and ids of the ledger: stored events are named by the SHA-256 of their canonical JSON
/// (`Json.serializeCanonical`), and decisions by their scope and key.
[<RequireQualifiedAccess>]
module Hash =
    /// The hash of a stored event's members (every member but the hash itself): `sha256:<hex>` of
    /// the canonical JSON of `{schemaVersion, parents, decision, event, by, at}`.
    let ofEvent
        (version: int)
        (parents: EventHash list)
        (decision: DecisionId)
        (event: DecisionEvent)
        (by: string)
        (at: int64)
        : EventHash =
        let json = Codecs.hashed version parents decision event by at
        EventHash("sha256:" + Sha256.ofText (Json.serializeCanonical json))

    /// A stored event of schema version 1, with its hash.
    let store
        (parents: EventHash list)
        (decision: DecisionId)
        (event: DecisionEvent)
        (by: string)
        (at: int64)
        : StoredEvent =
        {
            SchemaVersion = Codecs.SchemaVersion
            Hash = ofEvent Codecs.SchemaVersion parents decision event by at
            Parents = parents
            Decision = decision
            Event = event
            By = by
            At = at
        }

    /// Stored events in a linear chain after `head` (the working store's parents: the previous head).
    let chain
        (head: EventHash option)
        (decision: DecisionId)
        (by: string)
        (at: int64)
        (events: DecisionEvent list)
        : StoredEvent list =
        events
        |> List.fold
            (fun (head, stored) event ->
                let parents = Option.toList head
                let next = store parents decision event by at
                Some next.Hash, next :: stored)
            (head, [])
        |> snd
        |> List.rev

    /// Whether a stored event's hash is the hash of its members.
    let verify (stored: StoredEvent) : bool =
        ofEvent stored.SchemaVersion stored.Parents stored.Decision stored.Event stored.By stored.At = stored.Hash

    /// A decision's id: `d-` and the first 16 hex digits of the SHA-256 of the canonical JSON of
    /// `{scope, key}`. Opening is idempotent per (scope, key); promotion keeps the id.
    let decisionId (scope: Scope) (key: Key) : DecisionId =
        let json =
            Json.Object [ "scope", Codecs.scope.Encode scope; "key", Codecs.key.Encode key ]

        DecisionId("d-" + (Sha256.ofText (Json.serializeCanonical json)).Substring(0, 16))
