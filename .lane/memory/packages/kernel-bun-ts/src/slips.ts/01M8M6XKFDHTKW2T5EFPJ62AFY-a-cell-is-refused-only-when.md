---
id: 01M8M6XKFDHTKW2T5EFPJ62AFY
anchor: function continuationSlips
created: 2026-11-29T17:51:20Z
norm: '1'
---

A cell is refused only when Bun's own parse joins the lines: an empty comment before the line must leave the transpiled program unchanged (code, not text) and a `;` must change it. Never refuse on the lexer's guess alone; when in doubt the cell runs.
