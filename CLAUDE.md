# Bearing — Engineering Standards

@AGENTS.md

## Claude Code only

- The files in `.claude/rules/` load by themselves when you open a file that matches their `paths:`. Only `security.md` and
  `git-workflow.md` load in every session.
- `.claude/references/` is never loaded by itself. Open what you need.
- A hook in `.claude/settings.json` fixes the whitespace of each `.cs` file after you edit it.

### Skill Routing

| What you need | Skill | When |
|---|---|---|
| Build a feature | `/mtk <feature description>` | New panels, providers, multi-file work (routes to implement) |
| Quick fix | `/mtk fix <description>` | Bug fixes, small tweaks, 1–3 file changes |
| Pre-commit check | `/mtk review before commit` | Before every commit — fast security-focused review |

**Decision rule:** If unsure, start with `fix`. If the change grows beyond 3 files, switch to `implement`.
