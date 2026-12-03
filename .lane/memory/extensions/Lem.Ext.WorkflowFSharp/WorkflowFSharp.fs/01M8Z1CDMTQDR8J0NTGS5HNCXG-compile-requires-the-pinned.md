---
id: 01M8Z1CDMTQDR8J0NTGS5HNCXG
anchor: let compile
created: 2026-12-03T22:46:12Z
norm: '1'
---

Compile requires the pinned SDK (FormatEnv.require) before running dotnet fsi and must not cache that failure: a refused first install becomes the catalog's issue (how to allow it), and the next read tries again. Run the SDK's own dotnet with its exported variables, never a dotnet from PATH.
