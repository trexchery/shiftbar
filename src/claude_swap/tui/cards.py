"""Account cards: pure functions from a snapshot row to a rich Text (no Textual needed)."""

from __future__ import annotations

from datetime import datetime

from rich.text import Text

from claude_swap.menubar import SENTINEL_NOTES, usage_windows
from claude_swap.poll_policy import parse_reset_ts

FILLED, HALF, EMPTY, TICK = "━", "╸", "─", "┃"
BAR_WIDTH = 24
STALE_S = 600
PALETTES = {
    "dark": dict(accent="#d7875f", fg="#e8e4de", muted="#8a8a8a", background="#141414", surface="#1e1e1e",
                 panel="#262626", ok="#87af87", warn="#d7af5f", crit="#d75f5f", track="#3a3a3a"),
    "light": dict(accent="#954c2a", fg="#2b2723", muted="#635d55", background="#faf7f2", surface="#efeae1",
                  panel="#e2dbcf", ok="#3d6b3d", warn="#795911", crit="#ad3128", track="#cec7ba"),
}


def severity(pct: float) -> str:
    return "crit" if pct >= 90 else "warn" if pct >= 70 else "ok"


def bar(pct: float, threshold: float | None, colors: dict) -> Text:
    """Filled/half/empty cells in the severity colour; the auto-switch threshold is a tick on the track."""
    halves = max(0, min(BAR_WIDTH * 2, round(pct / 100 * BAR_WIDTH * 2)))
    full, half = divmod(halves, 2)
    cells = [(FILLED, colors[severity(pct)])] * full + [(HALF, colors[severity(pct)])] * half
    cells += [(EMPTY, colors["track"])] * (BAR_WIDTH - len(cells))
    if threshold is not None and 0 < threshold < 100:
        cells[min(BAR_WIDTH - 1, int(threshold / 100 * BAR_WIDTH))] = (TICK, colors["fg"])
    text = Text()
    for glyph, color in cells:
        text.append(glyph, style=color)
    return text


def reset_text(window, now: float) -> str:
    reset = parse_reset_ts(window.get("resets_at")) if isinstance(window, dict) else None
    if reset is None or reset <= now:
        return ""
    minutes = int((reset - now) // 60)
    days, rest = divmod(minutes, 1440)
    hours, mins = divmod(rest, 60)
    left = f"{days}d {hours}h" if days else f"{hours}h {mins}m" if hours else f"{mins}m"
    when = datetime.fromtimestamp(reset)
    clock = when.strftime("%H:%M") if days == 0 and when.date() == datetime.fromtimestamp(now).date() \
        else when.strftime("%a %H:%M")
    return f"resets in {left} ({clock})"


def card(acc, now: float, threshold: float | None, colors: dict) -> Text:
    """One account: header line, then a bar line per window (5h, 7d, each model limit, spend)."""
    entry = acc.usage
    sentinel = getattr(entry, "sentinel", None)
    usage = getattr(entry, "last_good", None)
    fetched = getattr(entry, "fetched_at", None)
    stale = fetched is not None and now - fetched > STALE_S
    dim = colors["muted"] if stale else None
    text = Text()
    text.append("● " if acc.is_active else "  ", style=colors["accent"])
    text.append(f"{acc.number}  ", style="bold")
    text.append(acc.alias or acc.email, style="bold")
    if acc.alias:
        text.append(f"  {acc.email}", style=colors["muted"])
    if acc.disabled:
        text.append("  disabled", style=colors["warn"])
    if sentinel:
        text.append(f"  {SENTINEL_NOTES.get(sentinel, sentinel)}", style=colors["crit"])
    windows = usage_windows(usage, fetched, now) if isinstance(usage, dict) else []
    for label, window, ahead in windows:
        text.append(f"\n    {label[:10]:<10} ", style=dim)
        text.append_text(bar(window["pct"], threshold, colors))
        text.append(f" {round(window['pct']):>3}%", style=dim or colors[severity(window["pct"])])
        note = reset_text(window, now)
        text.append(f"  {note}" if note else "", style=colors["muted"])
        if ahead:
            text.append("  ahead of pace", style=colors["warn"])
    spend = usage.get("spend") if isinstance(usage, dict) else None
    if isinstance(spend, dict) and isinstance(spend.get("pct"), (int, float)):
        text.append(f"\n    {'spend':<10} ", style=dim)
        text.append_text(bar(spend["pct"], None, colors))
        text.append(f" {round(spend['pct']):>3}%", style=dim or colors[severity(spend["pct"])])
    if not windows and not sentinel:
        text.append("\n    usage unavailable", style=colors["muted"])
    return text
