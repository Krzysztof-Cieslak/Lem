/// lem.ledger.git is a bundled extension: it uses only the public SDK (the project and the assembly), and
/// reaches files and processes only through the capabilities its provider is given.
module Lem.Ext.LedgerGit.Tests.ArchitectureTests

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Xml.Linq
open Expecto

/// The public SDK (as tests/Lem.Extensions.Tests's `sdkSurface`).
let private sdkSurface =
    set
        [
            "Lem.Sdk"
            "Lem.Prelude"
            "Lem.Contracts"
            "Lem.Contracts.TypeScript"
            "Lem.Effects"
            "Lem.Variants"
            "Lem.Models"
            "Lem.Grants"
            "Lem.Ledger"
            "Lem.Identity"
            "FSharp.Core"
        ]

let private isFramework (name: string) =
    name = "netstandard"
    || name = "mscorlib"
    || name = "System"
    || name.StartsWith("System.", StringComparison.Ordinal)

/// The assemblies and types the extension's assembly references.
let private references () =
    let path = Path.Combine(AppContext.BaseDirectory, "Lem.Ext.LedgerGit.dll")
    use stream = File.OpenRead path
    use pe = new PEReader(stream)
    let reader = pe.GetMetadataReader()

    let assemblies =
        [
            for handle in reader.AssemblyReferences do
                reader.GetString(reader.GetAssemblyReference(handle).Name)
        ]

    let types =
        [
            for handle in reader.TypeReferences do
                let reference = reader.GetTypeReference handle
                reader.GetString reference.Namespace + "." + reader.GetString reference.Name
        ]

    assemblies, types

/// The repository root: the directory with Lem.slnx above the test binaries.
let private root =
    let rec up (dir: DirectoryInfo | null) =
        match dir with
        | null -> failwith ("no Lem.slnx above " + AppContext.BaseDirectory)
        | dir when File.Exists(Path.Combine(dir.FullName, "Lem.slnx")) -> dir.FullName
        | dir -> up dir.Parent

    up (DirectoryInfo AppContext.BaseDirectory)

[<Tests>]
let tests =
    testList
        "Architecture"
        [
            test "the project references only the public SDK" {
                let project =
                    XDocument.Load(Path.Combine(root, "extensions", "Lem.Ext.LedgerGit", "Lem.Ext.LedgerGit.fsproj"))

                let includes (element: string) =
                    [
                        for node in project.Descendants(XName.Get element) do
                            match node.Attribute(XName.Get "Include") with
                            | null -> ()
                            | attribute -> attribute.Value.Replace('\\', '/')
                    ]

                Expect.equal (includes "ProjectReference") [ "../../src/Lem.Sdk/Lem.Sdk.fsproj" ] "projects"
                Expect.equal (includes "PackageReference") [] "packages"
            }

            test "the assembly uses only the SDK surface and the base class library" {
                let assemblies, _ = references ()

                Expect.equal
                    (assemblies
                     |> List.filter (fun name -> not (sdkSurface.Contains name || isFramework name)))
                    []
                    "assemblies beyond the SDK"
            }

            test "files and processes only through the provider's capabilities" {
                let _, types = references ()

                let direct =
                    [
                        "System.IO.File"
                        "System.IO.Directory"
                        "System.IO.FileInfo"
                        "System.IO.DirectoryInfo"
                        "System.IO.FileStream"
                        "System.IO.FileSystemWatcher"
                        "System.Diagnostics.Process"
                        "System.Diagnostics.ProcessStartInfo"
                        "System.Threading.Timer"
                    ]

                Expect.equal
                    (types |> List.filter (fun t -> List.contains t direct) |> List.distinct)
                    []
                    "I/O around the capabilities"

                Expect.exists
                    types
                    (fun t -> t.StartsWith("Lem.Effects.Fs", StringComparison.Ordinal))
                    "the files capability is what it uses"
            }
        ]
