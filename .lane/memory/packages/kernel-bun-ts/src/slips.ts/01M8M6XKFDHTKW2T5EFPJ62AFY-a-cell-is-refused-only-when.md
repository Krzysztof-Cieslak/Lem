---
id: 01M8M6XKFDHTKW2T5EFPJ62AFY
anchor: function continuationSlips
created: 2026-11-29T17:51:20Z
norm: '1'
sig: afe9f02d38637767
body_hash: 60e8efdc56278d05
raw_hash: 3b43ce199bc71f82
lines: 267-297
---

A cell is refused only when Bun's own parse joins the lines: an empty comment before the line must leave the transpiled program unchanged (code, not text) and a `;` must change it. Never refuse on the lexer's guess alone; when in doubt the cell runs.
