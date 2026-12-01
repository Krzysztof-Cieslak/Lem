---
id: 01M8S3XNDQD0ASAVA9JDPPR7AY
anchor: let rec resolve
created: 2026-12-01T15:35:08Z
norm: '1'
---

Named agent outputs are parsed as (name, Json.Null) and resolved to their schema from the workflow's types after all nodes (bodies too) are read; unknown names are problems. Inline schemas are named by their title. Parse problems stop validation, so path checks against types only run on workflows that parse.
