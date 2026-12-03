module Lem.Pty.Tests.LocalTerminalTests

open Expecto
open Lem.Pty
open Lem.Pty.Tests.Conformance

[<Tests>]
let tests =
    TerminalConformance.tests
        "LocalTerminal"
        (fun dir -> LocalTerminal.create (LocalTerminal.defaultShell ()) dir)
        ignore
