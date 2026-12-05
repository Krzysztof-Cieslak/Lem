---
id: 01M93B3QYX434ERFGYH9AQB8KT
anchor: rotate
created: 2026-12-05T14:53:12Z
norm: '1'
---

Retention keeps the current generation (refs/<product>/snapshots) and the previous one (snapshots-previous); gc --prune=now drops older objects, so anything holding a SnapshotRef (journals, undo) must tolerate GitFailed for pruned snapshots.
