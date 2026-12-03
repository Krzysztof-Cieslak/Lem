module Lem.Effects.Live.Tests.LocalShellTests

open Expecto
open Lem.Effects.Live
open Lem.Effects.Live.Tests.Conformance

[<Tests>]
let tests =
    ShellConformance.tests "LocalShell" (fun cwd -> LocalShell.create (LocalShell.defaultShell ()) cwd) ignore
