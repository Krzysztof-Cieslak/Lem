---
id: 01MA8KM0TTAGPEVBZ7D0C14T96
anchor: let refusal
created: 2026-12-20T02:13:47Z
norm: '1'
---

The git store keeps whatever chain it is given (it must pass LedgerStoreConformance, which appends session-scoped and open decisions): choosing what to export (Export.exportable) is the host exporter's job (T302e). The store itself refuses only path-shaped repository ids and ids that are not a layout file name (D15).
