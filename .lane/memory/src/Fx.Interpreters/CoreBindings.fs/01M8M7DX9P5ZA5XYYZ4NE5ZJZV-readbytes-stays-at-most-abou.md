---
id: 01M8M7DX9P5ZA5XYYZ4NE5ZJZV
anchor: defaults
created: 2026-11-29T18:00:14Z
norm: '1'
---

ReadBytes stays at most about 2.6 MiB: a file's text JSON-escaped (6 bytes a character at worst) plus the rest of the result must fit a host call's 16 MiB answer; 2 MiB leaves the same margin as KeepChars.
