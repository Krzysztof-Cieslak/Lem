---
id: 01M8YSY2WAZ837J8EBHHD1MSRF
anchor: fetch
created: 2026-12-03T20:36:03Z
norm: '1'
---

A release index is read at fetch time and never cached or locked: the install key covers the index URL and selector, not the vendor's digest, so FetchedArchive.Resolved carries the archive actually fetched and build must use it (not spec.Method). System installs write nothing under the root and ask no grant; their failure (NotOnSystem) is what Components.ensure turns into the lockfile's fallback.
