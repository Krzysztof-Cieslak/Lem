/// The product name and every name derived from it (spec §20 "Naming").
///
/// The name itself is the build-time constant `LemProductName` in Directory.Build.props.
/// Never hardcode the name, or anything derived from it, outside this module.
[<RequireQualifiedAccess>]
module Lem.Product

/// The product name. Also the binary name, the kernel global and the protocol namespace.
[<Literal>]
let Name = ProductConstants.Name

[<Literal>]
let Version = ProductConstants.Version

/// Whether this binary is the fully static Linux build (`-p:LemStaticLinux=true`, T010b): it runs on
/// every Linux machine of its architecture, so the host can upload itself as envd.
[<Literal>]
let StaticLinux = ProductConstants.StaticLinux

/// The name with a leading capital, for .NET-facing names such as NuGet package ids.
let pascalName = string (System.Char.ToUpperInvariant Name[0]) + Name.Substring 1

/// File name of the executable, without the platform's executable suffix.
let binaryName = Name

/// Name of the global object exposed to kernels and the TypeScript SDK.
let kernelGlobal = Name

/// Namespace for protocol extension methods and `_meta` keys.
let protocolNamespace = Name

/// Project-local directory at the repository root (`.lem/`).
let projectDirName = "." + Name

/// Per-user directory under the home directory on Unix (`~/.lem`).
let homeDirName = "." + Name

/// Per-user directory under `%LOCALAPPDATA%` on Windows.
let windowsDataDirName = Name

/// Prefix of every environment variable the product reads (`LEM_`).
let envPrefix = Name.ToUpperInvariant() + "_"

/// An environment variable name, e.g. `envVar "HOME"` is `LEM_HOME`.
let envVar (suffix: string) = envPrefix + suffix

/// The npm scope of the TypeScript packages (`@lem`).
let npmScope = "@" + Name

/// An npm package in the product scope, e.g. `npmPackage "sdk"` is `@lem/sdk`.
let npmPackage (name: string) = npmScope + "/" + name

/// A NuGet package id, e.g. `nugetPackage "Sdk"` is `Lem.Sdk`.
let nugetPackage (name: string) = pascalName + "." + name

/// A bundled extension id, e.g. `extensionId "env.local"` is `lem.env.local`.
let extensionId (localId: string) = Name + "." + localId

/// File name of the component lockfile (`lem.components.lock`).
let componentsLockFileName = Name + ".components.lock"
