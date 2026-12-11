---
id: 01M9K21MWA0YZWS7TFDFVJBWAA
anchor: '@file'
created: 2026-12-11T17:22:37Z
norm: '1'
supersedes: 01M9JTV6ZGRP9DW0Q9BSABD4CP
---

People's commands are keyed by Person.Key when the client sends a key (the host makes it client/<client id>/<key>, so a retry on a new connection of the same client gets the first outcome and other clients cannot reuse it), or else by the decision's head and their content; agents' by the caller's key or a digest of decision, principal, actor and command. LedgerStore.Append (ledgerStore) imports through the decision's actor (LedgerInput.Import): never write a decision stream outside its actor.
