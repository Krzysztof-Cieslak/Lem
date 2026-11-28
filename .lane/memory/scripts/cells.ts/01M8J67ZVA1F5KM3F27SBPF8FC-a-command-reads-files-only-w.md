---
id: 01M8J67ZVA1F5KM3F27SBPF8FC
anchor: function shellUse
created: 2026-11-28T23:01:02Z
norm: '1'
---

A command reads files only when a pipeline starts with sed -n/cat/head/tail/nl: `grep … | head` reads a pipe. Counting any `| head` overstated file reads threefold (63–72% against 17–30%).
