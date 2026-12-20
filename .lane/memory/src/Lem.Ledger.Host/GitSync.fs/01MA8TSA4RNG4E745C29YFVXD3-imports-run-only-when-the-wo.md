---
id: 01MA8TSA4RNG4E745C29YFVXD3
anchor: importFrom
created: 2026-12-20T04:19:01Z
norm: '1'
---

Imports run only when the workspace fingerprint (HEAD + .lem/ledger listing) changed; the fingerprint is kept only after an import ran to its end, so a cancelled or throwing import is retried. Import records InGit for every git event the working store holds, else the exporter would write them back.
