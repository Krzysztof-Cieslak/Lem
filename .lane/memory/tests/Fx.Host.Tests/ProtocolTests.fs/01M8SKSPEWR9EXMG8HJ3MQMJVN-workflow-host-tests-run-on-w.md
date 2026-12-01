---
id: 01M8SKSPEWR9EXMG8HJ3MQMJVN
anchor: let private portable
created: 2026-12-01T20:12:35Z
norm: '1'
---

Workflow host tests run on Windows too, where run commands go to PowerShell 7: quote multi-word echo (pwsh prints each argument on its own line), and give POSIX-only commands (if [ ], touch, test, $VAR) a PowerShell form through portable/command. Place.Read normalizes CRLF; read other files the same way.
