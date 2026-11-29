"""Shiftbar engine: multi-account manager for Claude Code (built on claude-swap, MIT)."""

__version__ = "0.27.2"


def __getattr__(name):  # lazy: importing the package must stay cheap
    if name == "ClaudeAccountSwitcher":
        from claude_swap.switcher import ClaudeAccountSwitcher

        return ClaudeAccountSwitcher
    raise AttributeError(name)
