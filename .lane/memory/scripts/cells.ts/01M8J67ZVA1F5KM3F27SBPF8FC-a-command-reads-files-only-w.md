---
id: 01M8J67ZVA1F5KM3F27SBPF8FC
anchor: function shellUse
created: 2026-11-28T23:01:02Z
norm: '1'
sig: 6a353b73bd72ad00
body_hash: aea74ba58e7dcd61
raw_hash: 11f65e10e2a294d2
lines: 268-276
---

A command reads files only when a pipeline starts with sed -n/cat/head/tail/nl: `grep … | head` reads a pipe. Counting any `| head` overstated file reads threefold (63–72% against 17–30%).
