@AGENTS.md

# Claude Code notes

- Never add `Co-Authored-By:` trailers or "Generated with Claude Code" lines to
  commits or PR descriptions in this repo. The human is the sole author.
- Work on a feature branch (`feat/…`, `fix/…`). Never commit to `main`.
- For multi-step tasks, make a plan first and show it before editing.
- Keep diffs focused on the task. Mention anything else you noticed instead of fixing it.
- When done, summarize: files changed, commands run and their results, and anything left unverified.
- Shared slash commands live in `.claude/commands/`. Use them instead of improvising
  team processes such as release or review.
