---
id: 01MA8VYT1TDQSJ8YXR8ZZ9F17W
anchor: importFrom
created: 2026-12-20T04:39:30Z
norm: '1'
supersedes: 01MA8VM2A39JB8A0Y5R9ZHCH03
---

Only a refused import (the ledger stopping) sets GitImport.Retry, which keeps the importer from keeping the fingerprint; Conflict and Invalid depend on the files and fail until the fingerprint changes, else a bad file would re-import the store at every sync.
