---
id: 01MA8KM0VA24PMD5YSDZGZQY93
anchor: let write
created: 2026-12-20T02:13:48Z
norm: '1'
---

Never overwrite an event file: write .<name>.tmp beside it, then Fs.move (fails if the target exists); an existing target must parse to the same event, else the append is Refused and the file stays. Read ignores names starting with '.' so temporary files are never read or reported.
