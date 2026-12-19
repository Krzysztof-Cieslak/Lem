---
id: 01MA7MM65G059BWDBQPAYXF88C
anchor: module LedgerRepoFile
created: 2026-12-19T17:12:07Z
norm: '1'
---

Once .lem/repo.json exists it wins (never re-derived, also in shallow clones whose oldest commit is not the root); the workspace-path alias of old decisions lives only in the ledger's in-memory projection (LedgerService.alias), so the host must set it again after each start (Host.start reads Known) and whenever it writes the id.
