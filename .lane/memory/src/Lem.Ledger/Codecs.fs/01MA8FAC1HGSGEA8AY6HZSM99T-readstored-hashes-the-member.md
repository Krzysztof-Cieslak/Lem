---
id: 01MA8FAC1HGSGEA8AY6HZSM99T
anchor: let readStored
created: 2026-12-20T00:58:37Z
norm: '1'
---

readStored hashes the members exactly as written (unknown ones too) and, for the current schema version, also requires the decoded event to hash the same: otherwise a file with an extra member hashed in would read with that member silently dropped. An upcast event keeps its original hash, so Hash.verify is not expected to hold after upcasting.
