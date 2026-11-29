---
id: 01M8M6D5K6HFFV0H9PRFXYWJBF
anchor: '@file'
created: 2026-11-29T17:42:21Z
norm: '1'
sig: ebc02cda5c447821
body_hash: 61d5c58dfcaa2baa
raw_hash: adf471ed62c3600e
lines: 1-252
---

Product-facing names (the binary, its home variable, Harbor's agent name) come from FxProductName in Directory.Build.props; Harbor has a built-in agent of the same name (Vercel's), so this one is loaded by import path and told apart by its version 0.0.0+<commit>
