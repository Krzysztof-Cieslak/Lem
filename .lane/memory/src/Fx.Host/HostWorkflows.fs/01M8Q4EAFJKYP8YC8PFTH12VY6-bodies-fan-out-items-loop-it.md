---
id: 01M8Q4EAFJKYP8YC8PFTH12VY6
anchor: and private runGraph
created: 2026-11-30T21:05:45Z
norm: '1'
---

Bodies (fan-out items, loop iterations) run inside their node's step work: nested steps are prefixed <node>/<index|iteration>/ and parented by that step, so a done fan-out answers from the log and a re-driven one reruns only unfinished items. Keep body step ids and child ids derived from the prefix only (never from timing), or replay diverges.
