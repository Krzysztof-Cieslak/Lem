---
id: 01MA8ZNFVWKQH7PY4EDBB6QK6N
anchor: locate
created: 2026-12-20T05:44:19Z
norm: '1'
---

git log --all does not read the reflog: a reset makes events missing at once, not only after reflog expiry. Keep it so (the reflog is local and expires); tests rely on it. It runs with --not HEAD: commits in HEAD's own history (a git rm or revert on this branch) never make a file Elsewhere; it is Missing and still binds.
