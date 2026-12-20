---
id: 01M8D2BW39P6AH9DZMVXGGHBA0
anchor: '@file'
created: 2026-11-26T23:17:03Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: 937381b851f2f3db
raw_hash: c1496a13dfaaf82c
vouched: 2026-12-20T03:39:31Z
lines: 1-36
---

System.Threading.ThreadPool.ThreadTimeoutMs stays short (1 s) here: the kernel-stays live test relies on idle pool threads ending within its idle gap to catch a process tied to the thread that started it.
