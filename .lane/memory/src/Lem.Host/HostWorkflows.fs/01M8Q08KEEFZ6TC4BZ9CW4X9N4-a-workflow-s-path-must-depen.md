---
id: 01M8Q08KEEFZ6TC4BZ9CW4X9N4
anchor: let program
created: 2026-11-30T19:52:43Z
norm: '1'
---

A workflow's path must depend only on its steps' recorded outputs (replay drives it over the final state): when, skips and results come from values the steps recorded, step ids are the node id (retries <node>/retry/<k>, child runs <kind>-<run>-<node>[-k]), and outputs and evidence are canonicalized (the store keeps JSON canonical; RunReplay compares).
