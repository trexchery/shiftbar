"""Terminal dashboard (`cswap tui`, `cswap watch`, bare `cswap`). Textual is imported only when it runs."""


def run(switcher, start: str = "dashboard") -> int:
    from claude_swap.tui.app import CswapApp

    app = CswapApp(switcher, start=start)
    app.run()
    return app.return_code or 0
