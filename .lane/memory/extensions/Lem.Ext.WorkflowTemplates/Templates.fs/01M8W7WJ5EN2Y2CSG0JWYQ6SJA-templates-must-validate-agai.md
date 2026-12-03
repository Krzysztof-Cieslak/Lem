---
id: 01M8W7WJ5EN2Y2CSG0JWYQ6SJA
anchor: let templates
created: 2026-12-02T20:42:09Z
norm: '1'
---

Templates must validate against the built-in agents' handoff types (TaskRequest, ReviewRequest {diff, intent}, QaRequest {change, intent}, PlanRequest {goal, constraints}, ExploreRequest {question, paths}); goal context is freshHandoff/continue; diffs use 'git status --short; git diff' so new files show. The host test validates every template without overrides (a host workflow of the same name hides one).
