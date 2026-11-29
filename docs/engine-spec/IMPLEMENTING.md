# Implementing the clean-room engine

You write new code for `src/claude_swap` in this worktree:
`C:\Users\Nicolas\autodock-restore\.claude\worktrees\cleanroom` (branch `engine/cleanroom`).

## Clean-room rules (strict)
- Your sources: the specs in `docs/engine-spec/`, the modules still present in `src/claude_swap` (ours: providers/,
  handoff, transplant, shiftbar_mac, stats_merge, enroll, dpapi, goblins), the tests still present in `tests/`, the C#
  callers in `dock/` (Engine.cs and Models.cs are the JSON contract), and the CLIs' own public behaviour.
- Never read the old implementation: not `git log -p`/`git show`/`git diff` of anything before commit fa4fa2f, not the main
  checkout `C:\Users\Nicolas\autodock-restore\src` or its `.venv`, not any installed `claude_swap`/`claude-swap` package,
  not `dist/`, not `C:\Users\Nicolas\AppData\Local\Programs\shiftbar\engine`, not anything under a `scratchpad\cleanroom\ref`
  folder. If the spec leaves something open, decide it yourself from the callers and tests, and note it in your report.
- Write fresh code in your own words. Lean: no speculative options, no Linux paths, short docstrings.

## Contract
- Module names, public names and signatures listed in the specs are fixed (callers and tests import them). Everything
  else is yours.
- `--json` output must match the specs field for field.
- Python >= 3.12, stdlib only, plus `truststore` and (TUI) `textual`; `rumps` on macOS only.

## Safety
- Never touch real stores (~/.claude*, ~/.claude-swap-backup, ~/.codex, ~/.grok, ~/.gemini, Keychain,
  %LOCALAPPDATA%\Shiftbar) or running CLI sessions. Tests use tmp dirs, synthetic credentials and no network.
- Never print or commit a real token.

## Tests
- Add your own tests as `tests/test_<area>_*.py`: short, behaviour-focused, synthetic data only.
- Run with `uv run --no-sync pytest -q -x <files>` (or `any-check 'uv run pytest -q <files>'` for a big run). Keep runs
  small; other agents share this PC and this worktree.
- Do not edit files another agent owns (listed in your brief). Do not commit; the lead commits.
