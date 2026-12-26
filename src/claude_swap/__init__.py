"""cswap: the account engine behind Shiftbar."""

__version__ = "0.10.0"


def __getattr__(name):  # lazy: importing the package must stay cheap
    if name == "ClaudeAccountSwitcher":
        from claude_swap.switcher import ClaudeAccountSwitcher

        return ClaudeAccountSwitcher
    raise AttributeError(name)
