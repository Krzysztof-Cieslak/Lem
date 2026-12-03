module Lem.Components.Live.Tests.LiveConformanceTests

open System.IO
open System.Threading
open Expecto
open Lem.Components.Fakes
open Lem.Components.Live.Tests.LiveEnv
open Lem.Components.Tests.Conformance
open Lem.Effects.Live

[<Tests>]
let tests =
    testSequenced
    <| InstallerConformance.tests "local disk" (fun () ->
        let outside = tempDirectory ()
        let fetch = FakeFetch(LocalFs.write)

        {
            Env = create fetch None
            Fetch = fetch
            Root = Path.Combine(outside, "runtimes")
            Outside = outside
            Advance = fun () -> Thread.Sleep 20
            Release = fun () -> removeDirectory outside
        })
