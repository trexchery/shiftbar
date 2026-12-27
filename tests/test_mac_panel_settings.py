"""What can be done with an account and the settings, inside the panel: what stands where, what a click does and what it asks of the
engine. Made-up accounts only; no AppKit."""
import queue
import threading
import time
import types
from itertools import combinations, pairwise
from unittest.mock import MagicMock, patch

import pytest

from shiftbar import app as shiftbar_mac
from shiftbar import launch_agent, panel
from shiftbar.engine import ShiftbarError

NOW = 1_000_000.0
CLAUDE, CODEX = ("claude", 1), ("codex", 1)
LONG = "a-rather-long-name.of-one-person.with-more"
BROWSER = {"browser": "chrome", "installed": [{"id": "chrome", "name": "Google Chrome"}, {"id": "edge", "name": "Microsoft Edge"}],
           "profiles": [{"dir": "Default", "name": "Work", "userName": ""}, {"dir": "Profile 1", "name": "Side", "userName": "s@example.com"}], "resolved": {"Work@example.com": "Default"}}
CONFIG = {"autoSwitch": True, "autoSwitchPolicyAccepted": True, "autoSwitchAnyCliAccepted": True, "providerOrder": "claude, codex, grok", "takeTurns": True, "browserFollowsAccount": True}
VIEW = {"windows": [{"cli": "claude", "pid": 7, "session": "s", "tag": "do", "name": "Docs", "folder": "/x/Docs", "status": "idle", "since": NOW - 300, "tty": "", "account": None, "stopped": None, "runs": []}],
        "machines": [{"id": "here", "name": "This Mac", "up": True, "note": None, "cores": 12, "cpu": 50, "ramUsed": 2**33, "ramTotal": 2**34, "diskFree": 2**36, "diskTotal": 2**37}], "last": None, "ended": 0}


def measure(text, size, bold=False):
    return len(text) * size * (0.6 if bold else 0.55)


def one(name="work", number=1, active=True, **more):
    return {"number": number, "active": active, "disabled": False, "stale": False, "name": name, "from": "@example.com", "email": name + "@example.com", "alias": None, "more": [], "hotUntil": "",
            "folders": ["/home/sam/api"], "under": ["week, resets in 2d · 5h 10%", "week, resets in 2d"],
            "meters": [{"kind": "5h", "pct": 34, "left": "1h", "until": "14:05"}, {"kind": "wk", "pct": 71, "left": "2d", "until": "Mon 14:50"}], **more}


def state(*claude, **more):
    return {"accounts": [{"cli": "claude", "accounts": list(claude) or [one()]}, {"cli": "codex", "accounts": [one("me")]}, {"cli": "agy", "accounts": [one("me")]}], "view": VIEW,
            "config": dict(CONFIG), "browser": BROWSER, "switchDelay": 0, "computers": {"machines": [{"host": "mini", "name": "Mac mini", "cores": 12}], "found": [f"box{i}" for i in range(7)]}, **more}


def shown(*clicks):
    s = panel.Shown()
    for what, about in clicks:
        assert s.click(what, about) is None
    return s


def lay(*clicks, at=None, **more):
    return panel.body(at or state(**more), measure, panel.DARK, NOW, shown=shown(*clicks))


def spots(scene, what):
    return [h for h in scene.hits if h[4] == what]


def texts(scene):
    return {op[3]: op for op in scene.ops if op[0] == "text"}


def top(scene, key):
    return next(y for k, _, y, _, _ in scene.parts if k == key)


SETTINGS = ("settings", None)
EVERY = {
    "tiles": [("unfold", CLAUDE)], "codex": [("unfold", CODEX)], "folders": [("unfold", CLAUDE), ("do", "folders")], "browser": [("unfold", CLAUDE), ("do", "browser")],
    "rename": [("unfold", CLAUDE), ("do", "rename")], "signin": [("unfold", CLAUDE), ("do", "signin")], "remove": [("unfold", CLAUDE), ("do", "remove")],
    "settings": [SETTINGS], "all settings": [SETTINGS, *(("more", k) for k in panel.UNFOLDS)], "ssh": [SETTINGS, ("more", "computers"), ("ssh", None)],
    "asks": [SETTINGS, ("ask", "takeTurns")]}


@pytest.mark.parametrize("agents", [True, False])
@pytest.mark.parametrize("name", ["work", LONG])
@pytest.mark.parametrize("clicks", EVERY.values(), ids=EVERY)
def test_nothing_lies_over_another_thing_or_past_the_edge(clicks, name, agents):
    at = state(one(name, more=["Sonnet 12% resets Sat 10:00", "extra usage 12.00 of 50.00 USD", "login expires Fri 10:00"]), view=VIEW if agents else None, config={**CONFIG, "takeTurns": False})
    s = lay(*clicks, at=at)
    edge = panel.WIDE - panel.EDGE + 0.5
    for op in s.ops:
        assert op[0] != "text" or panel.EDGE <= op[1] and op[1] + measure(*op[3:6]) <= edge, op
        assert op[0] not in ("bar", "rect") or panel.EDGE <= op[1] and op[1] + op[3] <= edge, op
    pieces = [(y, y + s.pieces[key][0]) for key, _, y, _, _ in s.parts]
    assert all(a[1] <= b[0] + 0.01 for a, b in pairwise(pieces)) and pieces[-1][1] <= s.height + 0.01
    for a, b in combinations([op for op in s.ops if op[0] == "text"], 2):
        assert abs(a[2] - b[2]) > 8 or a[1] + measure(*a[3:6]) <= b[1] + 0.5 or b[1] + measure(*b[3:6]) <= a[1] + 0.5, (a, b)


def test_an_account_unfolds_right_under_its_row_and_the_rest_makes_room():
    closed, s = lay(), lay(("unfold", CLAUDE))
    row, switch, tiles = spots(s, "unfold")[0], spots(s, "include")[0], spots(s, "do")
    assert switch[1] == row[1] + row[3] + 3 and switch[3] == 32
    assert {h[1] for h in tiles} == {switch[1] + 35} and {h[3] for h in tiles} == {48}
    assert [h[5] for h in tiles] == [t[0] for t in panel.TILES]
    assert {round(b[0] - a[0] - a[2], 6) for a, b in pairwise(tiles)} == {3} and tiles[-1][0] + tiles[-1][2] == pytest.approx(panel.WIDE - panel.EDGE)
    assert spots(s, "unfold")[1][1] == tiles[0][1] + 48 + 10
    t = texts(s)
    assert {"resets 14:05", "resets Mon 14:50"} <= t.keys() and "resets 14:05" not in texts(closed)
    assert t["Remove"][6] == t["Terminal"][6]
    assert {op[6] for op in s.ops if op[0] == "bar" and op[2] in (tiles[0][1], switch[1])} == {panel.DARK["lift"]}


def test_what_the_row_does_not_say_stands_over_the_switch():
    s = lay(("unfold", CLAUDE), at=state(one(more=["Sonnet 12% resets Sat 10:00", "Plus"])))
    said = texts(s)["Sonnet 12% resets Sat 10:00 · Plus"]
    assert said[1] == panel.EDGE + 12 and spots(s, "unfold")[0][1] < said[2] < spots(s, "include")[0][1]


@pytest.mark.parametrize("cli, more, offers", [
    ("codex", {}, ["terminal", "signin", "remove"]), ("agy", {}, ["terminal", "signin", "remove"]),
    ("claude", {"config": {**CONFIG, "browserFollowsAccount": False}}, ["terminal", "folders", "rename", "signin", "remove"]),
    ("claude", {"browser": {}}, ["terminal", "folders", "rename", "signin", "remove"])])
def test_each_cli_offers_what_it_has(cli, more, offers):
    assert [h[5] for h in spots(lay(("unfold", (cli, 1)), **more), "do")] == offers


@pytest.mark.parametrize("name", ["work", LONG])
def test_keep_stands_where_the_remove_tile_was(name):
    tile = spots(lay(("unfold", CLAUDE), at=state(one(name))), "do")[-1]
    s = lay(("unfold", CLAUDE), ("do", "remove"), at=state(one(name)))
    assert all(s.at(x, y) == ("keep", None) for x in (tile[0] + 1, tile[0] + tile[2] - 1) for y in (tile[1] + 1, tile[1] + 47))
    yes = spots(s, "yes")[0]
    assert yes[0] + yes[2] <= tile[0] and yes[5] == "remove"
    words = "".join(op[3] for op in s.ops if op[0] == "text" and tile[1] < op[2] < tile[1] + 40)
    assert f"Remove {name}@example.com?" in words  # the whole address


def test_the_second_click_of_a_double_click_answers_no_question():
    for ask, yes in ((("do", "remove"), ("yes", "remove")), (("do", "signin"), ("yes", "signin")), (("ask", "takeTurns"), ("sure", "takeTurns"))):
        s = panel.Shown(0.7)
        s.click("unfold", CLAUDE, now=5.0)
        s.click(*ask, now=10.0)
        assert s.click(*yes, now=10.65) is None and (s.tile or s.asking) == ask[1]
        assert s.click(*yes, now=10.75) is not None


def test_a_question_says_what_will_happen():
    under = lambda what, a, cli="claude": " ".join(texts(lay(("unfold", (cli, 1)), ("do", what), at=state(a))))
    assert "Deletes its saved login. You stay signed in." in under("remove", one())
    assert "Deletes its saved login. Conversations stay." in under("remove", one(active=False))
    assert "Open its link in a private browser window." in under("signin", one())
    assert "Use a private window. Then type /exit." in under("signin", one(), "agy")


def test_a_removal_under_way_says_so_and_cannot_be_asked_again():
    s = lay(("unfold", CLAUDE), ("do", "remove"), leaving={CLAUDE})
    assert "removing…" in texts(s) and not spots(s, "yes")


def test_folders_and_profiles_unfold_under_the_tiles():
    s = lay(("unfold", CLAUDE), ("do", "folders"))
    assert [(h[1] - spots(s, "do")[0][1], h[3], h[5]) for h in spots(s, "folder")] == [(51, 30, (1, "/home/sam/api"))]
    assert spots(s, "unmap")[0][5] == (1, "/home/sam/api") and spots(s, "addfolder")[0][5] == 1
    ticked = lambda s: [op[2] for op in s.ops if op[0] == "icon" and op[4] == "checkmark"]
    s = lay(("unfold", CLAUDE), ("do", "browser"))
    first = spots(s, "profile")[0]
    assert [h[5][2] for h in spots(s, "profile")] == [None, "Default", "Profile 1"] and ticked(s) == [first[1] + 15] and "Automatic" in texts(s)
    s = lay(("unfold", CLAUDE), ("do", "browser"), config={**CONFIG, "browserProfiles": {"WORK@example.com": "profile 1"}})
    assert ticked(s) == [spots(s, "profile")[2][1] + 15]
    assert "no profile yet" in texts(lay(("unfold", CLAUDE), ("do", "browser"), browser={**BROWSER, "resolved": {}}))


def test_a_name_is_typed_in_a_box_with_the_name_in_it():
    s = lay(("unfold", CLAUDE), ("do", "rename"), at=state(one(alias="desk")))
    key, x, _, w, h, _, text, _ = s.field
    box, save = next(op for op in s.ops if op[0] == "rect" and op[6] == panel.DARK["box"]), spots(s, "save")[0]
    assert (text, h, box[1], box[4]) == ("desk", 48, panel.EDGE + 84.5, 30) and box[1] + box[3] == pytest.approx(save[0] - 8)
    assert box[1] < x and x + w < box[1] + box[3] and key in s.pieces


def test_the_tools_stay_with_their_account_when_another_comes_into_use():
    now = lambda active: state(one(active=active == 1), one("home", 2, active == 2))
    before = lay(("unfold", CLAUDE), ("do", "rename"), at=now(1))
    told = panel.places(now(2)["accounts"], measure, {"claude": 1})
    after = panel.body(now(2), measure, panel.DARK, NOW, shown=shown(("unfold", CLAUDE), ("do", "rename")), at=told)
    assert after.field[0] == before.field[0] and spots(after, "include")[0][5][:2] == CLAUDE  # so what is typed stays as well


# ---- What a click does ----

def test_clicks_unfold_ask_and_only_then_do():
    s = shown(("unfold", CLAUDE))
    assert s.click("do", "terminal") == ("terminal", CLAUDE)
    assert s.click("do", "remove") is None and s.tile == "remove"
    assert s.click("keep", None) is None and s.tile is None
    s.click("do", "remove")
    assert s.click("yes", "remove") == ("remove", CLAUDE)
    s.click("do", "signin")
    assert s.click("yes", "signin") == ("signin", CLAUDE) and s.tile is None
    s.click("do", "rename")
    assert s.click("save", None, "  desk ") == ("rename", ("claude", 1, "desk")) and s.tile is None
    s.click("unfold", CODEX)
    assert s.account == CODEX
    s.click("unfold", CODEX)
    assert s.account is None


def test_esc_gives_up_what_is_typed_then_the_settings_then_the_panel():
    s = shown(SETTINGS, ("more", "computers"), ("ssh", None))
    assert s.leave() and not s.typing and s.settings
    assert s.leave() and not s.settings
    assert not s.leave()
    s = shown(("unfold", CLAUDE), ("do", "rename"))
    assert s.leave() and s.tile is None and s.account == CLAUDE and not s.leave()


def test_unfolding_settles_and_never_turns_back():
    ease, at = panel.Ease(10.0), shown()
    draw = lambda: panel.body(state(), measure, panel.DARK, NOW, shown=at, ease=ease)
    closed, whole, tall = draw().height, lay(("unfold", CLAUDE)).height, []
    at.click("unfold", CLAUDE)
    for ms in range(0, 260, 10):
        ease.now = 10 + ms / 1000
        s = draw()
        tall.append(s.height)
        assert set(s.pieces) == {p[0] for p in s.parts}
    assert tall == sorted(tall) and tall[0] == closed and tall[20:] == [pytest.approx(whole)] * 6 and not ease.moving()
    assert tall[10] - closed > 0.8 * (whole - closed)  # quick at first
    at.click("unfold", CLAUDE)
    draw()
    ease.now += 0.3
    assert draw().height == closed and not ease.moving()
    assert panel.body(state(), measure, panel.DARK, NOW, shown=shown(("unfold", CLAUDE)), ease=panel.Ease(5.0, still=True)).height == whole


# ---- The settings ----

def test_the_settings_stand_under_the_accounts_in_their_groups_and_words():
    s = lay(SETTINGS)
    assert [op[3] for op in s.ops if op[0] == "text" and op[1] == panel.EDGE + 92 and op[4] == 13.6] == [
        "Auto-switch near a limit", "Start each 5-hour limit right away", "Switch the browser too", "Give folders their own account",
        "Show what every agent runs", "Run heavy tests in turn", "Run tests on other computers", "Alert me about limits", "Start at login"]
    t = texts(s)
    assert {"Claude, then Codex, then Grok", "choose folders under each account", "Mac mini connected", "work@example.com"} <= t.keys()
    assert "Docs" not in t and "This Mac" not in t  # they take their place
    bars = [(y, s.pieces[key][0]) for key, _, y, _, _ in s.parts if key[0] == "s"]
    assert [round(b[0] - a[0]) for a, b in pairwise(bars)] == [41, 41, 41, 48, 41, 41, 48, 41] and {h for _, h in bars} == {38}


def test_a_click_on_the_bar_flips_it_and_one_on_the_chevron_unfolds_it():
    s = lay(SETTINGS)
    y = top(s, "sbrowserFollowsAccount")
    assert s.at(panel.EDGE + 20, y + 5) == s.at(300, y + 30) == ("set", ("browserFollowsAccount", False))
    assert s.at(panel.WIDE - panel.EDGE - 39, y + 5) == ("more", "browserFollowsAccount")
    assert s.at(panel.EDGE + 20, top(s, "scomputers") + 5) == ("more", "computers")


def test_settings_opened_again_are_folded_at_once():
    ease, at = panel.Ease(1.0), shown(SETTINGS)
    draw = lambda: panel.body(state(), measure, panel.DARK, NOW, shown=at, ease=ease)
    folded = draw().height
    at.click("more", "autoSwitch")
    draw()
    ease.now = 2.0
    assert draw().height > folded
    at.click(*SETTINGS)
    draw()
    at.click(*SETTINGS)
    assert draw().height == folded


@pytest.mark.parametrize("key, more", [("takeTurns", {"takeTurns": False}), ("autoSwitch", {"autoSwitch": False, "autoSwitchPolicyAccepted": False}),
                                       ("autoSwitch", {"autoSwitch": False, "autoSwitchAnyCliAccepted": False})])  # it was allowed for Claude alone
def test_what_needs_a_yes_asks_in_its_place_and_stays_off(key, more):
    config = {**CONFIG, **more}
    s = lay(SETTINGS, config=config)
    assert s.at(200, top(s, "s" + key) + 5) == ("ask", key)
    asked = lay(SETTINGS, ("ask", key), config=config)
    assert " ".join(op[3] for op in asked.ops if op[0] == "text" and op[3] in panel.SURE[key]) == panel.SURE[key]  # to its last word
    assert spots(asked, "sure")[0][5] == key and shown(("ask", key)).click("sure", key) == ("set", (key, True))
    s = lay(SETTINGS, config={**config, "autoSwitchPolicyAccepted": True, "autoSwitchAnyCliAccepted": True})
    assert s.at(200, top(s, "s" + key) + 5) == (("ask", key) if key == "takeTurns" else ("set", (key, True)))


def test_the_order_is_changed_by_a_click_or_a_drag_and_never_emptied():
    clicks = SETTINGS, ("more", "autoSwitch")
    s = lay(*clicks)
    chips = {h[5][0]: h for h in spots(s, "order")}
    assert list(chips) == ["claude", "codex", "grok", "agy"]
    assert shown().click("order", chips["codex"][5]) == ("set", ("providerOrder", "claude, grok"))
    assert shown().click("order", chips["agy"][5]) == ("set", ("providerOrder", "claude, codex, grok, agy"))
    alone = lay(*clicks, config={**CONFIG, "providerOrder": "codex"})
    assert shown().click("order", spots(alone, "order")[0][5]) is None
    hold = panel.take(state(), s, "order", chips["claude"][5], (0, 0), (0, 0), {})
    assert hold.kind == "order" and hold.to(chips["claude"][2]) and hold.now == ["codex", "claude", "grok"]


def test_the_wait_shows_the_one_in_force_even_an_unusual_one():
    s = lay(SETTINGS, ("more", "autoSwitch"), switchDelay=45)
    assert [h[5][1] for h in spots(s, "set") if h[5][0] == "switchDelay"] == [0, 15, 30, 45, 60, 300]
    assert texts(s)["45 s"][5] and not texts(s)["none"][5]


def test_what_has_no_effect_steps_back_but_can_be_clicked():
    clicks = SETTINGS, ("more", "browserFollowsAccount"), ("more", "autoSwitch")
    on, off = lay(*clicks), lay(*clicks, config={**CONFIG, "browserFollowsAccount": False, "autoSwitch": False})
    for name, dim in ((panel.BELONGS["closeOldBrowserWindows"], True), ("Longest wait", True), *((panel.BELONGS[k], False) for k in ("codexLiveSwap", "preserveRemoteControl"))):
        full = texts(on)[name][6]
        assert texts(off)[name][6] == (panel.mix(full, panel.DARK["back"], 0.45) if dim else full)
    assert [h[5] for h in spots(off, "set") if h[5][0] == "browser"] == [("browser", "chrome"), ("browser", "edge")]


def test_other_computers_are_connected_here():
    clicks = SETTINGS, ("more", "computers")
    s = lay(*clicks)
    assert spots(s, "part")[0][5] == "mini" and "12 cores" in texts(s) and spots(s, "connect") and s.field is None
    typing = lay(*clicks, ("ssh", None))
    assert typing.field[0] in typing.pieces and typing.field[-1] == "name or user@address"
    assert [h[5] for h in spots(typing, "addhost")] == [f"box{i}" for i in range(5)] and "from your SSH settings" in texts(typing)
    assert shown(*clicks, ("ssh", None)).click("save", None, " sam@10.0.0.5 ") == ("addhost", "sam@10.0.0.5")
    assert shown(*clicks, ("ssh", None)).click("save", None, " ") is None
    assert "connecting…" in texts(lay(*clicks, adding="box1")) and "none connected" in texts(lay(*clicks, computers={}))


def test_a_computer_is_only_disconnected_after_a_yes():
    clicks = SETTINGS, ("more", "computers")
    cross = spots(lay(*clicks), "part")[0]
    s = lay(*clicks, ("part", "mini"))
    assert {"Disconnect Mac mini?", "Tests no longer run on it."} <= texts(s).keys()
    keep, gone = spots(s, "keep")[0], spots(s, "gone")[0]
    assert s.at(cross[0] + cross[2] / 2, cross[1] + cross[3] / 2) == ("keep", "computer") and gone[0] + gone[2] <= keep[0]
    assert next(op[6] for op in s.ops if op[0] == "bar" and op[2] == keep[1]) == panel.DARK["bad0"]
    at = shown(*clicks)
    at.click("part", "mini", now=10.0)
    assert at.click("gone", "mini", now=10.5) is None and at.click("gone", "mini", now=10.7) == ("unhost", "mini") and at.asking is None
    at.click("part", "mini")
    assert at.click("keep", "computer") is None and at.asking is None and at.settings
    at.click("part", "mini")
    assert at.leave() and at.settings and at.asking is None


@pytest.mark.parametrize("agents", [True, False])
def test_the_accounts_stay_and_the_settings_have_a_list_of_their_own(agents):
    at = {"view": VIEW if agents else None}
    whole = lay(("unfold", CLAUDE), ("do", "rename"), SETTINGS, **at)
    above, under = panel.parted(whole)
    assert {k[0] for k, *_ in above.parts} >= {"a"} and all(k[0] == "s" for k, *_ in under.parts) and under.parts[0][2] == 0
    assert above.height + under.height == whole.height and len(above.parts) + len(under.parts) == len(whole.parts)
    assert above.ops == whole.ops[:len(above.ops)] and [h[4] for h in above.hits + under.hits] == [h[4] for h in whole.hits]
    assert above.field == whole.field and under.field is None
    bar = spots(under, "set")[0]
    assert whole.at(200, above.height + bar[1] + 5) == under.at(200, bar[1] + 5)
    key, _, _, first, last = under.parts[-1]
    assert key == "slaunchAtLogin" and "Start at login" in [op[3] for op in under.ops[first:last] if op[0] == "text"]
    if agents:  # they are dragged there as ever
        hold = panel.take(state(**at), above, "unfold", CODEX, (50, 0), (50, 9), {})
        assert hold.kind == "row" and hold.to(60) and hold.now == ["claude", "agy", "codex"]
    typing = panel.parted(lay(SETTINGS, ("more", "computers"), ("ssh", None), **at))
    assert typing[0].field is None and typing[1].field[2] == typing[1].hits[[h[4] for h in typing[1].hits].index("save")][1] - 5


def test_why_something_was_refused_stands_under_it():
    at = shown(SETTINGS)
    at.trouble["takeTurns"] = "That file cannot be written.", 0
    s = panel.body(state(), measure, panel.DARK, NOW, shown=at)
    said = texts(s)["That file cannot be written."]
    assert top(s, "stakeTurns") + 38 < said[2] < top(s, "scomputers") and said[6] == panel.DARK["warn"]


def test_why_something_failed_stays_with_its_account_until_that_is_asked_again():
    at = shown(("unfold", CLAUDE))
    at.trouble["account", "claude", 1] = "That name is taken.", 0
    has = lambda: "That name is taken." in texts(panel.body(state(), measure, panel.DARK, NOW, shown=at))
    assert has() and at.shows(("account", "claude", 1)) and not at.shows(("account", "codex", 1))
    at.click("do", "folders")
    assert has()
    at.click("unfold", CODEX)
    assert not has()
    at.click("unfold", CLAUDE)
    assert has()
    at.click("do", "rename")
    at.click("save", None, "desk")
    assert not has() and at.trouble == {}
    assert not at.shows("switchDelay")
    at.click(*SETTINGS)
    assert at.shows("takeTurns") and not at.shows("switchDelay")
    at.click("more", "autoSwitch")
    assert at.shows("switchDelay")


@pytest.mark.parametrize("missing", [("autoSwitchAnyCliAccepted",), ("autoSwitchAnyCliAccepted", "autoSwitchPolicyAccepted")])
def test_auto_switch_that_was_on_before_asks_for_the_other_clis(missing):
    s = lay(SETTINGS, config={**CONFIG, **{key: False for key in missing}})
    assert spots(s, "sure")[0][5] == "autoSwitch"
    assert s.at(200, top(s, "sautoSwitch") + 5) == ("set", ("autoSwitch", False))
    assert not spots(lay(SETTINGS), "sure")


# ---- What it asks of the engine and the backend ----

class Backend:
    """What the real one does with a request, and a list of them. `gate`: False while an automatic switch has the engine's turn."""

    def __init__(self):
        self.config, self.wait, self.listed, self.asked, self.refuses, self.reason, self.accounts = dict(CONFIG), 0, 0.0, [], {}, None, state()["accounts"]
        self.events = MagicMock()

    def request(self, what, about=None, *, timeout=90):
        self.asked.append((what, about, timeout))
        if what in self.refuses:
            raise ShiftbarError(self.refuses[what])
        if what == "settings":
            values = dict(about["values"])
            if "autoSwitchPolicyAccepted" in values:
                values["autoSwitchAnyCliAccepted"] = values["autoSwitchPolicyAccepted"]
            if pick := values.pop("browserProfile", None):
                values["browserProfiles"] = {**self.config.get("browserProfiles", {}), pick["email"]: pick["dir"]}
            self.config = {**self.config, **values}
        elif what == "switchDelay":
            self.wait = about["seconds"]
        elif what in ("takeTurns", "codexLiveSwap"):
            self.config = {**self.config, what: about["on"] and not self.reason}
            return {"on": self.config[what], "reason": self.reason}
        elif what == "refresh":
            self.listed = time.time()
            return True
        elif what == "status":
            return {"panel": self.accounts, "config": self.config, "switchDelay": self.wait, "listed": self.listed}
        elif what == "browserProfiles":
            return {**BROWSER, "browser": self.config.get("browser", "chrome")}

    def heard(self, *names):
        return [(what, about) for what, about, _ in self.asked if what in names]


@pytest.fixture
def mac(monkeypatch, tmp_path):
    monkeypatch.setattr(launch_agent, "plist_path", lambda label: tmp_path / f"{label}.plist")
    monkeypatch.setattr(shiftbar_mac.time, "sleep", lambda _: None)
    with patch("shiftbar.app.BackendClient", return_value=Backend()):
        extension = shiftbar_mac.MenuExtension()
    extension._status()
    extension.client.asked.clear()
    extension.waiting, extension.asked = [], []
    extension._background = extension.waiting.append
    extension._refresh = MagicMock()
    monkeypatch.setattr(shiftbar_mac.engine, "call", lambda *args, **_: extension.asked.append(args) or "{}")
    return extension


def done(extension):
    while extension.waiting:
        extension.waiting.pop(0)()


def told(extension):
    return [c.args[0] for c in extension.client.events.put.call_args_list]


def included(extension):
    return extension.panel_state()["accounts"][0]["accounts"][0]["included"]


@pytest.mark.parametrize("what, about, args", [
    ("include", ("claude", 1, False), ("disable", "1")), ("include", ("claude", 1, True), ("enable", "1")), ("include", ("codex", 1, False), ("codex", "disable", "1", "--json")),
    ("rename", ("claude", 1, "desk"), ("alias", "1", "--", "desk")), ("rename", ("claude", 1, "-x"), ("alias", "1", "--", "-x")), ("rename", ("claude", 1, ""), ("alias", "1", "--unset")),
    ("unmap", (1, "/home/sam/api"), ("unmap", "/home/sam/api")), ("remove", ("claude", 1), ("remove", "1")), ("remove", ("grok", 1), ("grok", "remove", "1", "--json"))])
def test_what_is_done_with_an_account_is_asked_of_the_engine(mac, what, about, args):
    mac.panel_act(None, what, about)
    assert mac.asked == []  # never on the thread that draws
    done(mac)
    assert mac.asked == [args] and told(mac) == [] and mac.client.heard("refresh")


def test_a_folder_is_added_from_the_systems_picker_and_opens_with_its_account(mac, monkeypatch, tmp_path):
    ran = []
    monkeypatch.setattr(mac, "_choose_folder", lambda: str(tmp_path))
    monkeypatch.setattr(shiftbar_mac, "run_terminal", lambda argv, cwd=None: ran.append((argv[-3:], cwd)))
    monkeypatch.setattr(shiftbar_mac.engine, "engine_command", lambda: ["cswap"])
    mac.panel_act(None, "addfolder", 1)
    mac.panel_act(None, "folder", (1, str(tmp_path)))
    mac.panel_act(None, "folder", (1, str(tmp_path / "gone")))
    done(mac)
    assert mac.asked == [("map", "1", str(tmp_path))] and ran == [(["run", "1", "--restore-rc"], str(tmp_path))]
    assert [(e["about"], "not there any more" in e["message"]) for e in told(mac)] == [(("account", "claude", 1), True)]


def test_a_terminal_of_another_cli_is_that_of_the_account_as_it_is_once_the_folder_is_picked(mac, monkeypatch):
    ran = []
    monkeypatch.setattr(shiftbar_mac, "run_terminal", lambda argv, cwd=None: ran.append(argv))
    monkeypatch.setattr(shiftbar_mac.engine, "engine_command", lambda: ["cswap"])
    monkeypatch.setattr(shiftbar_mac, "provider_cli", lambda name, path: "/bin/" + name)

    def pick():  # meanwhile another account comes into use
        mac.client.accounts = [{"cli": "codex", "accounts": [one("me", active=False), one("you", 2)]}]
        return "/x"
    monkeypatch.setattr(mac, "_choose_folder", pick)
    mac.panel_act(None, "terminal", ("codex", 1))
    mac.panel_act(None, "terminal", ("codex", 2))
    done(mac)
    assert ran == [["cswap", "codex", "run", "1"], ["/usr/bin/env", "CODEX_API_KEY=", "/bin/codex", "--no-daemon"]]


def test_a_switch_moves_at_once_and_goes_back_when_it_is_refused(mac, monkeypatch):
    mac.panel_act(None, "include", ("claude", 1, False))
    mac.panel_act(None, "set", ("autoPrime", True))
    mac._status()  # read again in between
    assert not included(mac) and mac.panel_state()["config"]["autoPrime"] is True

    def refuse(*_, **__):
        raise ShiftbarError("No.")
    monkeypatch.setattr(shiftbar_mac.engine, "call", refuse)
    mac.client.refuses = {"settings": "No."}
    done(mac)
    assert included(mac) and not mac.panel_state()["config"].get("autoPrime")
    assert [(e["event"], e["about"]) for e in told(mac)] == [("refused", ("account", "claude", 1)), ("refused", "autoPrime")]


def test_a_change_holds_until_a_listing_that_began_after_it(mac):
    mac.client.refuses = {"refresh": "Backend request timed out (refresh)."}
    mac.panel_act(None, "include", ("claude", 1, False))
    mac.panel_act(None, "remove", ("codex", 1))
    done(mac)
    mac._status()
    assert told(mac) == [] and not included(mac) and mac.panel_state()["leaving"] == {CODEX}  # the listing failed, not the change
    mac.client.listed = time.time() + 1  # the backend's own next one
    mac._status()
    assert included(mac) and mac.panel_state()["leaving"] == set()  # what it says is so


def test_a_name_and_a_folder_show_before_the_accounts_are_listed_again(mac, monkeypatch):
    mac.client.refuses = {"refresh": "busy"}
    monkeypatch.setattr(mac, "_choose_folder", lambda: "/home/sam/new")
    now = lambda: (done(mac), mac._status(), mac.panel_state()["accounts"][0]["accounts"][0])[2]
    mac.panel_act(None, "rename", ("claude", 1, "desk"))
    mac.panel_act(None, "addfolder", 1)
    mac.panel_act(None, "unmap", (1, "/home/sam/api"))
    a = now()
    assert (a["alias"], a["name"], a["from"], a["folders"]) == ("desk", "desk", "  work@example.com", ["/home/sam/new"])
    mac.panel_act(None, "rename", ("claude", 1, ""))
    a = now()
    assert (a["alias"], a["name"], a["from"]) == (None, "work", "@example.com")


def test_a_change_refused_after_one_that_was_made_leaves_that(mac, monkeypatch):
    mac.client.refuses = {"refresh": "busy"}
    mac.panel_act(None, "include", ("claude", 1, False))
    done(mac)

    def refuse(*_, **__):
        raise ShiftbarError("No.")
    monkeypatch.setattr(shiftbar_mac.engine, "call", refuse)
    mac.panel_act(None, "include", ("claude", 1, True))
    assert included(mac)
    done(mac)
    assert not included(mac)


def test_changes_are_carried_out_in_the_order_they_were_asked_for(mac):
    mac.panel_act(None, "rename", ("claude", 1, "a"))
    mac.panel_act(None, "include", ("claude", 1, False))
    mac.panel_act(None, "rename", ("claude", 1, "b"))
    mac.waiting.reverse()  # whichever thread comes first
    done(mac)
    assert [a[0::3] for a in mac.asked] == [("alias", "a"), ("disable",), ("alias", "b")]


def test_nothing_slow_holds_up_a_setting(mac, monkeypatch):
    """An automatic switch may keep the engine for minutes; turning it off is what ends that."""
    slow, off = threading.Event(), threading.Event()
    mac._background = lambda fn: threading.Thread(target=fn, daemon=True).start()
    monkeypatch.setattr(shiftbar_mac.engine, "call", lambda *_, **__: slow.wait(10) and "{}")
    request = mac.client.request

    def gated(what, about=None, *, timeout=90):
        if what in ("refresh", "switchDelay"):
            assert timeout > 360
            slow.wait(10)
        answer = request(what, about, timeout=timeout)
        off.set() if what == "settings" else None
        return answer
    mac.client.request = gated
    mac.panel_act(None, "include", ("claude", 1, False))
    mac.panel_act(None, "set", ("switchDelay", 30))
    mac.panel_act(None, "set", ("autoSwitch", False))
    assert off.wait(5) and not slow.is_set() and mac.client.config["autoSwitch"] is False
    slow.set()


def test_an_answer_from_before_a_change_never_undoes_it(mac):
    request, late = mac.client.request, []

    def overtaken(what, about=None, *, timeout=90):
        answer = request(what, about, timeout=timeout)
        if what == "status" and not late:
            late.append(True)
            mac._change_setting("quotaNotifications", True)
            done(mac)
        return answer
    mac.client.request = overtaken
    mac._status()
    assert mac.panel_state()["config"]["quotaNotifications"] is True


def test_of_several_clicks_only_the_last_is_carried_out(mac):
    for on in (False, True, False):
        mac.panel_act(None, "set", ("quotaNotifications", on))
    done(mac)
    assert mac.client.heard("settings") == [("settings", {"values": {"quotaNotifications": False}})]
    assert mac.said == {} and mac.panel_state()["config"]["quotaNotifications"] is False


@pytest.mark.parametrize("key, value, request_", [
    ("autoSwitch", True, ("settings", {"values": {"autoSwitch": True, "autoSwitchPolicyAccepted": True}})), ("autoSwitch", False, ("settings", {"values": {"autoSwitch": False}})),
    ("providerOrder", "codex, claude", ("settings", {"values": {"providerOrder": "codex, claude"}})), ("switchDelay", 30, ("switchDelay", {"seconds": 30})),
    ("takeTurns", True, ("takeTurns", {"on": True})), ("codexLiveSwap", True, ("codexLiveSwap", {"on": True})), ("browser", "edge", ("settings", {"values": {"browser": "edge"}}))])
def test_each_setting_goes_where_it_is_kept(mac, key, value, request_):
    mac.panel_act(None, "set", (key, value))
    done(mac)
    now = mac.panel_state()
    assert mac.client.heard("settings", "switchDelay", "takeTurns", "codexLiveSwap") == [request_] and told(mac) == []
    assert (now["switchDelay"] if key == "switchDelay" else now["browser"]["browser"] if key == "browser" else now["config"][key]) == value


def test_codex_that_picks_its_own_provider_is_left_alone_and_says_so(mac):
    mac.client.reason = "own-provider:azure"
    mac.panel_act(None, "set", ("codexLiveSwap", True))
    done(mac)
    assert "azure" in told(mac)[0]["message"] and not mac.panel_state()["config"]["codexLiveSwap"]


def test_profiles_are_picked_for_two_addresses_at_once(mac):
    mac.panel_act(None, "profile", (1, "Work@example.com", "Default"))
    mac.panel_act(None, "profile", (2, "home@example.com", "Profile 1"))
    assert mac.panel_state()["config"]["browserProfiles"] == {"work@example.com": "Default", "home@example.com": "Profile 1"}
    done(mac)
    assert [about["values"]["browserProfile"] for _, about in mac.client.heard("settings")] == [{"email": "Work@example.com", "dir": "Default"}, {"email": "home@example.com", "dir": "Profile 1"}]
    mac.panel_act(None, "profile", (1, "Work@example.com", None))
    assert mac.panel_state()["config"]["browserProfiles"] == {"home@example.com": "Profile 1"}


def test_one_computer_at_a_time_is_added_or_taken_away(mac, monkeypatch):
    asked = []
    monkeypatch.setattr(mac, "_machines", lambda *args: asked.append(args))
    mac.panel_act(None, "addhost", "sam@10.0.0.5")
    mac.panel_act(None, "unhost", "mini")
    mac.panel_act(None, "addhost", "other")
    assert mac.panel_state()["adding"] == "sam@10.0.0.5"
    done(mac)
    assert asked == [("add", "--", "sam@10.0.0.5")] and mac.panel_state()["adding"] is None
    mac.panel_act(None, "unhost", "mini")
    done(mac)
    assert asked[1:] == [("remove", "--", "mini")]


@pytest.mark.parametrize("answer, values", [(1, {"autoSwitch": True, "autoSwitchPolicyAccepted": True}), (0, {"autoSwitch": True})])
def test_the_old_menu_asks_for_the_other_clis_too(mac, answer, values):
    mac.snapshot["config"]["autoSwitchAnyCliAccepted"] = False
    rumps = MagicMock()
    rumps.alert.return_value = answer
    with patch.dict("sys.modules", {"rumps": rumps}):
        mac.auto_switch_changed(True)
    done(mac)
    assert mac.client.heard("settings") == [("settings", {"values": values})]


def test_a_refusal_that_is_not_on_screen_is_a_notification(mac):
    rumps = MagicMock()
    mac.client.events.get_nowait.side_effect = [{"event": "refused", "about": ("account", "claude", 1), "message": "No."}, {"event": "refused", "about": "switchDelay", "message": "Not now."}, queue.Empty]
    mac.panel = MagicMock()
    mac.panel.refused.side_effect = [False, True]
    with patch.dict("sys.modules", {"rumps": rumps}):
        mac.tick(MagicMock())
    rumps.notification.assert_called_once_with("Shiftbar", "work@example.com", "No.")


# ---- The menu of the menu bar item ----

class Item:
    def __init__(self, title, callback=None):
        self.title, self.callback, self.children, self.state = title, callback, [], 0

    def add(self, item):
        self.children.append(item)


def titles(items):
    return [t for i in items if i is not None for t in (i.title, *titles(i.children))]


def test_the_menu_keeps_only_what_the_panel_has_not_and_all_of_it_without_a_panel(mac):
    rumps, app = types.SimpleNamespace(MenuItem=Item), MagicMock()
    mac.snapshot["providers"] = {}
    whole = titles(mac.menu(app, rumps))
    assert set(shiftbar_mac.SETTING_NAMES.values()) - {panel.BELONGS["codexLiveSwap"], "Auto-switch near a limit"} <= set(whole)
    mac.panel = MagicMock()
    short = mac.menu(app, rumps)
    assert titles(short) == ["Settings…", "Open account dashboard", "Prime fresh 5-hour windows", "Auto-Prime status", "No fresh 5-hour windows right now"]
    short[0].callback(None)
    mac.panel.settings.assert_called_once_with()
    mac._stopped = True
    assert titles(mac.menu(app, rumps))[0] == "Restart backend"
