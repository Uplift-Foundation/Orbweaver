---
schema: agentcompanies/v1
name: Orbweaver Features
slug: orbweaver-features
description: Takes CB Feature tickets that Warren has labelled org-ready from Refinement to a merged PR on develop - asks the scope questions once, builds with tests, has QA prove it on real machines, merges when both CI legs are green, and moves the ticket. Feature tickets only.
version: 0.1.0
---

# Orbweaver Features

A five-agent org that builds `Feature` tickets in Jira project **CB** once a person has added the label `org-ready`. A product manager leads it and owns the ticket, an architect plans the changes that need a plan and reviews them, two engineers build in their own git worktrees, and QA reviews one sha at a time and asks for the real-machine proof. The PR goes against `develop` and is merged when QA says so and both required checks are green.

It is separate from the bug-fix org (`paperclip/bugfix-org`) and the triage org (`paperclip/triage-org`) on purpose: its own pause switch, its own limits, its own tokens minted from the shared App, and personas neither of them uses, so no agent draws two orbs in Orbweaver. A stalled feature must not stop bug fixing.

It never takes a ticket of Kawika Miller's or another team's, never cuts a release and never touches a secret or a purchase. `skills/cb-feature/SKILL.md` is the rulebook; `docs/plans/paperclip-feature-org-plan.md` is the plan and the reasons.

Import with `paperclipai company import paperclip/feature-org --target new` (add `--dry-run` first). See `README.md` beside this file for the host setup.
