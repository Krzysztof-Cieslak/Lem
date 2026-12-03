---
id: 01M8QDV5QK2W8TH3NR1W82ZXNZ
anchor: let rec check
created: 2026-11-30T23:50:03Z
norm: '1'
---

Extension node kinds describe settings/outputs in plain JSON Schema (a subset) so F# and TypeScript extensions write the same thing; anything outside the subset is accepted as Any, never rejected. Template strings (${{ }}) are accepted for any type: they are checked when the node runs.
