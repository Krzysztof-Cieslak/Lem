---
id: 01M9JQ12DT8TJFEXJ153F6C99C
anchor: let ofEvent
created: 2026-12-11T14:10:03Z
norm: '1'
---

Event hashes are the SHA-256 of Json.serializeCanonical of the stored event minus its hash, so any change to an event's JSON (Codecs.event, Codecs.hashed) changes committed hashes: change it only through a new schema version with an upcaster; tests/Lem.Ledger.Tests/golden/events-v1.jsonl is kept and never regenerated.
