---
id: 01M8MVKGW2TBWBAF9Q3R0KSGDN
anchor: member _.Call
created: 2026-11-29T23:52:49Z
norm: '1'
---

Rewrite a call's paths (WorkingDir.rewrite) before the guard, never after: the grants and sandbox guards resolve paths against the workspace, so a call they see unrewritten is checked at the wrong path.
