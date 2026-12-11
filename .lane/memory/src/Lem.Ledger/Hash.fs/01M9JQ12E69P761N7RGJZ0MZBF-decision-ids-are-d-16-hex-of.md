---
id: 01M9JQ12E69P761N7RGJZ0MZBF
anchor: let decisionId
created: 2026-12-11T14:10:03Z
norm: '1'
---

Decision ids are d- + 16 hex of sha256(canonical {scope, key}) of the scope it opened in; promotion keeps the id, and Decision.decide refuses an Open whose id is not this, which is what makes opening idempotent per (scope, key).
