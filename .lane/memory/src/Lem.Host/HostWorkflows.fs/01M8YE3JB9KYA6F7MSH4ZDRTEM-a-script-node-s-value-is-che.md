---
id: 01M8YE3JB9KYA6F7MSH4ZDRTEM
anchor: and private runGraph
created: 2026-12-03T17:09:19Z
norm: '1'
---

A script node's value is checked against its output type before its step ends, so a bad value fails the node and never reaches the log; replay reads script values from the log only (its Script service refuses), so a script node's step id must stay the node id and its code must never run on replay.
