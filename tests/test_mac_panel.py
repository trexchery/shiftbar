"""The macOS panel's layout, without AppKit: what stands where, and what a click does."""
from itertools import pairwise

import pytest

from shiftbar import panel

NOW = 1_000_000.0


def measure(text, size, bold=False):
    return len(text) * size * (0.6 if bold else 0.55)


def window(name, cli="claude", **more):
    return {"cli": cli, "pid": abs(hash(name)) % 9999, "session": name, "tag": name[:2].lower(), "name": name, "folder": "/x/" + name, "status": "idle", "since": NOW - 300, "tty": "ttys001",
            "account": None, "stopped": None, "runs": [], **more}


def run(label, machine="here", ago=60, **more):
    return {"id": label, "label": label, "machine": machine, "started": NOW - ago, "estimate": None, "workers": 2, "cores": 1.2, "phase": None, "waiting": False, **more}


def machine(id_="here", name="This Mac", **more):
    return {"id": id_, "name": name, "up": True, "note": None, "cores": 12, "cpu": 50, "ramUsed": 8 * 2**30, "ramTotal": 16 * 2**30, "diskFree": 90 * 2**30, "diskTotal": 200 * 2**30, **more}


def account(number, name, active=False, five=10, week=20, **more):
    return {"number": number, "active": active, "disabled": False, "stale": False, "name": name, "from": "@example.com",
            "meters": [{"kind": "5h", "pct": five, "left": "1h"}, {"kind": "wk", "pct": week, "left": "2d"}], "under": ["week, resets in 2d · 5h 10%", "week, resets in 2d"] if active else ["resets in 2d", "2d"], **more}


GROUPS = [{"cli": "claude", "accounts": [account(1, "work", True, 34, 71), account(2, "a-rather-long-name-of-a-person.with-more", five=100)]},
          {"cli": "codex", "accounts": [account(1, "dev", True)]}]


def view(*windows, machines=None):
    return {"windows": list(windows), "machines": machines or [machine()], "last": None, "ended": 0}


def texts(scene):
    return {op[3]: op for op in scene.ops if op[0] == "text"}


def body(v, opened=frozenset(), **more):
    return panel.body({"accounts": GROUPS, "view": v}, measure, panel.DARK, NOW, opened=opened, **more)


def head(v, **more):
    return panel.header({"accounts": GROUPS, "view": v}, measure, panel.DARK, NOW, **more)


ACCOUNTS = lambda: panel.body({"accounts": GROUPS, "view": None}, measure, panel.DARK, NOW)


def test_every_name_of_the_agents_starts_in_one_column_right_of_how_long():
    s = body(view(window("Docs", runs=[run("Tests"), run("Lint", ago=30)]), window("Site", "codex", runs=[run("Build", ago=600)]), window("Quiet"), window("Asks", status="waiting"),
                  window("Stop", stopped={"resets": None})))
    t = texts(s)
    assert {t[k][1] for k in ("Docs", "Site", "Quiet", "Asks", "Stop")} == {panel.EDGE + panel.SLAB + 14 + panel.TAG}
    assert {t[k][1] for k in ("do", "si", "qu", "as", "st")} == {panel.EDGE + panel.SLAB + 14}  # its short name before it
    assert all(panel.EDGE < t[k][1] < panel.EDGE + panel.SLAB for k in ("1:00", "10:00", "stopped"))


def test_nothing_runs_past_the_panel_edge():
    long = "A name that goes on and on and on and on and on and on and on and on and on"
    s = body(view(window(long, runs=[run(long * 2, estimate=5, phase=long), run("b")]), window(long + "2", status="busy"), window(long + "3", stopped={"resets": NOW + 3600}, account=2),
                  window(long + "4", status="waiting")))
    edge = panel.WIDE - panel.EDGE
    for op in s.ops:
        if op[0] == "text":
            assert op[1] + measure(*op[3:6]) <= edge + 0.5, op


def test_windows_that_run_nothing_go_on_under_the_others_each_as_tall_as_the_next():
    v = view(window("Docs", runs=[run("Tests")]), window("Quiet"), window("Quiet"), window("Busy", status="busy"), window("Asks", status="waiting"))
    s = body(v)
    t = texts(s)
    assert {"Docs", "Asks", "Quiet", "Busy"} <= t.keys() and not any("more window" in k for k in t)
    assert t["Docs"][2] < t["Quiet"][2] < t["Busy"][2]
    assert {h[3] for h in s.hits if h[4] == "window"} == {panel.BAR}
    assert sum(op[0] == "text" and op[3] == "Quiet" for op in s.ops) == 1  # told of twice, there once


def test_an_address_is_always_whole():
    assert "work@example.com" in texts(body(view(window("a"))))
    t = texts(ACCOUNTS())
    assert "work@example.com" in t
    long, rest = t["a-rather-long-name-of-a-person.with-more"], [op for op in ACCOUNTS().ops if op[3] == "@example.com"]
    assert long[1] == rest[0][1] and long[2] < rest[0][2]  # on two lines
    assert all(op[1] + measure(*op[3:6]) <= panel.WIDE - panel.EDGE - 11.5 for op in ACCOUNTS().ops if op[0] == "text")


@pytest.mark.parametrize("name", ["me", "firstname.lastname", "someone.with.a.very.long.name.indeed"])
def test_what_is_wrong_with_an_account_is_always_told(name):
    off = {"cli": "codex", "accounts": [account(1, name, disabled=True, odd=True, under=["excluded · 3h ago", "excluded"])]}
    t = texts(panel.body({"accounts": [off]}, measure, panel.DARK, NOW))
    said = next(t[k] for k in ("excluded · 3h ago", "excluded") if k in t)
    assert said[1] + measure(*said[3:6]) <= panel.WIDE - panel.EDGE - 11.5


def test_a_tight_bar_still_says_what_runs_and_its_phase():
    many = [window(f"w{i}", runs=[run(f"r{i}")]) for i in range(12)]
    t = texts(body(view(window("Docs", runs=[run("Tests", phase="Suite 3")]), *many)))
    assert any(x.startswith("suite 3 ·") for x in t) and "2 workers" in t


def test_an_account_fills_as_its_tightest_limit_is_used_and_the_one_in_use_is_the_tall_one():
    bars = [op for op in ACCOUNTS().ops if op[0] == "bar"]
    assert [(op[4], round(op[8][0][2] / panel.LIST, 2)) for op in bars] == [(62, 0.71), (48, 1), (62, 0.2)]
    assert {"71%", "100%", "20%"} <= texts(ACCOUNTS()).keys()


def test_what_needs_its_person_is_first_in_the_list():
    ask, stop = window("Ask", status="waiting"), window("Stop", stopped={"resets": NOW + 7300}, account=1)
    t = texts(body(view(window("Docs", runs=[run("Tests")]), ask, stop)))
    assert "back in 2h" in t and "stopped" in t and t["Ask"][2] < t["work@example.com"][2] < t["Docs"][2]


def test_an_account_is_told_in_full_where_its_tile_was():
    at = panel.places(GROUPS, measure)
    assert at["claude", 1][0] == 0 and at["claude", 1][1] > 300 > at["claude", 2][1] and at["codex", 1] == (0, panel.LIST, panel.LIST)
    s = body(view(window("a")))
    t = texts(s)
    assert {"34%", "71%", "5h", "week", "work@example.com", "resets in 1h", "resets in 2d"} <= t.keys() and "Switch" not in t
    tile = panel.EDGE + at["claude", 2][0] + 3
    assert s.at(tile, 10) == ("tile", ("claude", 2)) and "100%" not in t

    at = panel.places(GROUPS, measure, {"claude": 2})
    assert at["claude", 1][0] == 0 and at["claude", 1][1] <= panel.TILE and at["claude", 2][1] > 300
    s = body(view(window("a")), at=at)
    t = texts(s)
    assert "100%" in t and s.at(t["Switch"][1], t["Switch"][2])[0] == "account" and s.at(t["100%"][1], t["100%"][2])[0] == "unfold"
    assert any(x.startswith("a-rather-long-name") and x.endswith("@example.com") for x in t)  # the whole address, whatever it takes


def test_the_tiles_fill_their_row_wherever_they_are_on_their_way():
    a, b = panel.places(GROUPS, measure), panel.places(GROUPS, measure, {"claude": 2})
    assert panel.between(a, b, 0)["claude", 2][:2] == pytest.approx(a["claude", 2][:2]) and panel.between(a, b, 1) == b
    for part in (0, 0.2, 0.5, 0.8, 1):
        now = panel.between(a, b, part)
        assert round(sum(now["claude", n][1] for n in (1, 2)) + 4, 6) == panel.LIST and round(now["claude", 2][0] - now["claude", 1][1], 6) == 4
        assert all(op[1] + measure(*op[3:6]) <= panel.WIDE for op in body(view(window("a")), at=now).ops if op[0] == "text")


def test_an_account_that_cannot_be_used_says_so_on_its_tile():
    gone = [{"cli": "claude", "accounts": [account(1, "work", True), account(2, "me", wrong=True, odd=True, meta="login expired")]}]
    draw = lambda told: texts(panel.body({"accounts": gone, "view": view(window("a"))}, measure, panel.DARK, NOW, at=panel.places(gone, measure, told)))
    assert "!" in draw({}) and "login expired" in draw({"claude": 2})


def test_a_line_along_the_foot_says_how_far_the_work_is():
    bar = lambda ago, est: [p[2] for p in [op for op in body(view(window("a", runs=[run("x", ago=ago, estimate=est)]))).ops if op[0] == "bar"][-1][8]]
    assert bar(30, 60) == [panel.SLAB, panel.LIST - panel.SLAB, (panel.LIST - panel.SLAB) / 2] and bar(30, None) == [panel.SLAB]


def test_what_needs_its_person_comes_first_then_the_other_computers_then_this_one():
    v = view(window("Q", runs=[run("next", panel.UNPLACED, waiting=True)]), window("Stop", stopped={"resets": None}), window("Ask", status="waiting"), window("Rest"),
             machines=[machine(), machine("mini", "Mac mini")])
    assert [(b["kind"], (b.get("machine") or {}).get("id")) for b in panel.plan(v, NOW)] == \
        [("need", None), ("need", None), ("machine", "mini"), ("machine", "here"), ("next", None)]


def test_a_window_with_several_commands_is_one_line_led_by_what_is_late():
    w = window("Docs", runs=[run("old", ago=500), run("late", ago=100, estimate=20), run("queued", waiting=True)])
    (line,) = next(b for b in panel.plan(view(w), NOW) if b["kind"] == "machine")["lines"]
    assert (line["run"]["label"], len(line["more"]), line["workers"]) == ("late", 2, 4)


def test_folding_a_window_open_lists_the_rest_and_a_click_on_more_folds_it():
    v = view(window("Docs", runs=[run("one", ago=90), run("two")]))
    s = body(v)
    more = texts(s)["+1"]
    what, key = s.at(more[1] + 2, more[2] - 2)
    assert what == "fold" and "two" not in texts(s)
    assert "two" in texts(body(v, opened=frozenset({key})))


def test_clicks_say_what_they_are_on():
    s = body(view(window("Docs", runs=[run("Tests")])))
    name = texts(s)["Docs"]
    what, about = s.at(name[1] + 1, name[2])
    assert (what, about["session"]) == ("window", "Docs")
    dev = texts(ACCOUNTS())["dev@example.com"]
    assert ACCOUNTS().at(dev[1], dev[2]) == ("unfold", ("codex", 1))
    assert s.at(2, s.height + 50) is None


def test_cores_are_lit_as_busy_as_the_computer_is_and_one_at_least_for_each_window():
    line = lambda cli, workers: {"window": {"cli": cli}, "workers": workers}
    assert panel.cores(machine(cpu=50), [line("claude", 2), line("codex", 9)]) == ["claude"] * 2 + ["codex"] * 4 + [None] * 6
    assert panel.cores(machine(cpu=50), [line("claude", 2)]) == ["claude"] * 2 + ["other"] * 4 + [None] * 6
    assert panel.cores(machine(cpu=0), [line("claude", 4)]) == ["claude"] + [None] * 11
    assert len(panel.cores(machine(cores=96), [])) == 32
    assert panel.cores(machine(cores=None), []) == []


def test_a_computer_that_does_not_answer_says_so_and_shows_no_clock():
    s = body(view(window("Docs", runs=[run("Tests", "mini")]), machines=[machine("mini", "Mac mini", up=False, note="Asleep"), machine()]))
    t = texts(s)
    assert "not reachable · asleep" in t and "–" in t and "1:00" not in t


def test_each_computer_says_how_many_windows_work_on_it():
    v = view(window("a", status="busy"), window("b", status="waiting"), window("c", stopped={"resets": None}), window("d", runs=[run("x"), run("y", waiting=True)]),
             window("e", runs=[run("z", "mini"), run("z2", "mini")]), window("f"), machines=[machine(), machine("mini", "Mac mini")])
    assert [(b["machine"]["name"], b["working"]) for b in panel.plan(v, NOW) if b["kind"] == "machine"] == [("Mac mini", 1), ("This Mac", 2)]
    t = texts(body(v))
    assert "1 working" in t and "2 working" in t
    a, b = (sorted(op for op in body(v).ops if op[0] == "text" and what in op[3]) for what in ("RAM", "GB free"))
    assert len(a) == len(b) == 2 and len({op[1] for op in a}) == len({op[1] for op in b}) == 1  # under each other
    long = texts(body(view(machines=[machine(name="A very long name for one computer")])))
    assert "A very long name for one computer" in long and not any("GB free" in x for x in long)


def test_the_foot_has_the_actions_and_how_the_accounts_are():
    foot = lambda v, **more: panel.footer({"view": v, "headline": "3 accounts have room"}, measure, panel.DARK, NOW, **more)
    assert [h[4] for h in foot(view()).hits] == ["refresh", "settings", "pin", "close", "plus"] and foot(view()).hits == foot(None).hits
    assert "3 accounts have room" in texts(foot(view()))
    assert "3 accounts have room" in texts(panel.header({"view": None, "headline": "3 accounts have room"}, measure, panel.DARK, NOW))


def test_a_failure_is_told_for_ten_minutes_and_a_success_not_at_all():
    say = lambda ago, ok=False: [t for t in texts(panel.footer({"headline": "room", "view": {"last": {"text": "Tests · failed in 9s", "ok": ok, "cli": "codex", "window": "Docs", "at": NOW - ago}}}, measure,
                                                               panel.DARK, NOW))]
    assert say(120) == ["failed in 9s", "Docs", "Tests · 2m ago"] and say(5) == ["failed in 9s", "Docs", "Tests"]
    assert say(700) == ["room"] and say(5, True) == ["room"]


def test_both_looks_have_every_colour():
    assert panel.DARK.keys() == panel.LIGHT.keys()


def test_a_check_typed_in_a_plain_terminal_has_no_cli_and_still_shows():
    own = window("", "", folder=None, runs=[run("npm test")])
    v = view(own, window("", "", folder=None, status="waiting"))
    assert {"Your terminal", "npm test"} <= texts(body(v)).keys()


PC = machine("pc", "Studio PC", cpu=50)


def away(phase=None, **more):
    return view(window("Docs", runs=[run("Tests", "pc", workers=4, phase=phase, **more)]), machines=[PC, machine()])


def test_work_on_another_computer_goes_there_works_and_comes_back():
    key = panel.plan(away(), NOW)[0]["lines"][0]["key"]
    assert [panel.trips(away(p), NOW) for p in ("Sending", "Setting up", None, "Suite 3 of 9", "Bringing results back")] == [
        {key: t} for t in (panel.GOING, panel.GOING, panel.THERE, panel.THERE, panel.RETURNING)]
    assert panel.trips(view(window("Docs", runs=[run("Tests")])), NOW) == {}
    assert "sending to Studio PC" in texts(body(away("Sending")))
    assert "bringing results back" in texts(body(away("Bringing results back")))


def test_where_its_work_is_says_it_in_the_longest_words_that_fit():
    says = lambda room: panel.journey({"phase": "Sending"}, "Studio PC", lambda s: len(s) <= room)
    assert [says(n) for n in (30, 14, 3)] == ["sending to Studio PC", "to Studio PC", "sending"]


def test_the_cores_of_work_on_its_way_are_kept_and_do_not_move_when_it_lands():
    line = lambda key, workers, trip=None: {"key": key, "window": {"cli": "claude"}, "workers": workers, "trip": trip}
    going = panel.owners(PC, [line("a", 2), line("b", 4, panel.GOING)])
    assert [k for _, k, held in going if held] == ["b"] * 4
    flying = panel.owners(PC, [line("a", 2), line("b", 4, panel.THERE)], fresh={"b"}, due={"b"})
    landed = panel.owners(PC, [line("a", 2), line("b", 4, panel.THERE)], fresh={"b"})
    assert [k for _, k, _ in flying] == [k for _, k, _ in landed]
    assert [held for _, k, held in flying if k == "b"] == [True] * 4 and not any(held for _, _, held in landed)
    assert [k for _, k, held in panel.owners(PC, [line("a", 2), line("b", 4, panel.RETURNING)]) if held] == ["b"] * 4  # not over yet
    assert all(k != "b" for _, k, _ in panel.owners(PC, [line("a", 2), line("b", 4, panel.HOME)]))


def test_work_that_is_over_keeps_its_line_until_its_workers_are_back():
    (key, line), = panel.out(away("Bringing results back"), NOW).items()
    for over in (view(window("Docs"), machines=[PC, machine()]), view(machines=[PC, machine()])):  # the window still open, or closed
        kept = panel.homing(over, [line])
        assert panel.out(kept, NOW) == {} and panel.trips(kept, NOW) == {key: panel.HOME}
        block = next(b for b in panel.plan(kept, NOW) if b.get("lines"))
        assert [x["key"] for x in block["lines"]] == [key] and block["working"] == 0
        scene = body(kept)
        assert "bar" in scene.trips[key] and "cores" not in scene.trips[key]
        assert "Tests" in texts(scene) and "home" not in " ".join(texts(scene))


def test_a_worker_goes_up_round_the_corner_and_along_and_never_back():
    path = panel.way((97, 200), (250, 60))
    assert path[0] == (97, 200) and path[-1] == (250, 60)
    assert all(b[0] >= a[0] and b[1] <= a[1] for a, b in pairwise(path))


def test_a_window_glides_from_where_it_stood_and_its_light_with_it():
    s = body(away("Sending"))
    _, win, y, *_ = next(p for p in s.parts if p[1] is not None)
    name = lambda scene: texts(scene)["Docs"][2]
    light = lambda scene: next(t["bar"][1] for t in scene.trips.values() if "bar" in t)
    start, end = panel.moved(s, {win: y + 100}, 0), panel.moved(s, {win: y + 100}, 1)
    assert (name(start) - name(s), light(start) - light(s)) == pytest.approx((100, 100))
    assert (name(end), light(end)) == (name(s), light(s))


def row(key, text, *buttons, icon="pc", **more):
    return {"key": key, "icon": icon, "text": text, "buttons": [{"text": t, "primary": p, "do": d} for t, p, d in buttons], **more}


def ask(*rows, title="Which are yours?", note="looking on your network", **more):
    return {"title": title, "note": note, "rows": list(rows), **more}


def setup_(now=None, clis=None, view_=None, groups=GROUPS):
    return {"accounts": groups, "view": view_, "setup": {"now": now, "clis": clis}}


def test_the_setup_asks_in_the_list_itself():
    now = ask(row("ab", "Mac mini", ("Connect", True, "connect:ab"), icon="mac"), row("studio", "STUDIO", ("Set up", False, "open:studio")),
              foot={"text": "Skip", "primary": False, "do": "end"}, holds=True)
    for v in (None, view(window("Docs", runs=[run("Tests")]))):
        state = setup_(now, view_=v)
        s = panel.body(state, measure, panel.DARK, NOW)
        t = texts(s)
        assert {"Which are yours?", "looking on your network", "Mac mini", "STUDIO"} <= set(t)
        assert s.at(t["Connect"][1], t["Connect"][2]) == ("setup", "connect:ab") and s.at(t["Set up"][1], t["Set up"][2]) == ("setup", "open:studio")
        assert t["Mac mini"][1] == t["STUDIO"][1] and t["Mac mini"][2] < t["STUDIO"][2]
        assert s.height > panel.body(setup_(view_=v), measure, panel.DARK, NOW).height + 100
        foot = panel.footer(state, measure, panel.DARK, NOW)
        assert foot.at(texts(foot)["Skip"][1], panel.FOOT / 2) == ("setup", "end")
    keys = [p[0] for p in s.parts]
    assert keys.index("ask") < keys.index("ask:studio") < next(i for i, k in enumerate(keys) if k.startswith("m"))


def test_the_steps_for_the_other_computer_the_number_and_what_went_wrong():
    s = panel.body(setup_(ask(row("this", "Same on Mac mini?", ("No", False, "other"), ("Yes", True, "same"), icon="", lead="482 913"),
                              row("studio", "On STUDIO, open", ("Cancel", False, "shut"), big="github.com/trexchery/shiftbar", under="Download it, open it, press Yes. Already there? Press its +."))),
                   measure, panel.DARK, NOW)
    t = texts(s)
    assert s.at(t["Yes"][1], t["Yes"][2]) == ("setup", "same") and t["Yes"][1] > t["No"][1] > t["Same on Mac mini?"][1] > t["482 913"][1]
    assert t["On STUDIO, open"][2] < t["github.com/trexchery/shiftbar"][2] < t["Download it, open it, press Yes. Already there? Press its +."][2]
    s = panel.body(setup_(ask(row("this", "Something on this network keeps breaking in. Try again on a network you trust", ("Try again", True, "again"), icon="", lead="!"))), measure, panel.DARK, NOW)
    t = texts(s)
    said = next(k for k in t if k.startswith("Something"))
    assert not said.endswith("…") and t[said][1] + measure(said, 12) < t["Try again"][1]


def test_without_an_account_the_clis_stand_first_and_a_last_question_under_this_computer():
    clis = ask(row("claude", "Claude Code", ("Sign in", True, "signin:claude"), icon="app", note="not signed in"), title="", note="")
    s = panel.body(setup_(None, clis, groups=[]), measure, panel.DARK, NOW)
    assert "Claude Code" in texts(s) and not any(k.startswith("No accounts") for k in texts(s))
    turns = ask(row("turns", "Big tests wait until there is room", ("No", False, "turns:no"), ("Yes", True, "turns:yes"), short="Big tests wait for room"), title="Let tests take turns?", last=True)
    s = panel.body(setup_(turns, view_=view()), measure, panel.DARK, NOW)
    keys = [p[0] for p in s.parts]
    assert keys[-1] == "last" and keys[-2].startswith("m")
    done = panel.footer(setup_(ask(title="", note="", says="Starts with this Mac", foot={"text": "Turn off", "primary": False, "do": "stay"}), view_=view()), measure, panel.DARK, NOW)
    assert {"Starts with this Mac", "Turn off"} <= set(texts(done))


# ---- The end of the list ----

def many(n=14):
    return body(view(*[window(f"Piece {i}", pid=100 + i, session=f"p{i}", runs=[run(f"Suite {i}")] if i % 3 else []) for i in range(n)]))


def test_nothing_in_the_list_is_ever_cut_or_covered():
    s, deck, seen = many(), panel.Deck(), 300
    deck.place(s, 0, seen, 0)
    end = deck.end(s.height, seen)
    assert end > 100
    for at in range(0, int(end) + 1):
        deck.place(s, at, seen, at)
        foot = -7
        for (_, y, tall, heads), (how, slot) in zip(deck.items, deck.spots):
            if how == "gone" or how == "held" and slot < -panel.OVER:
                continue
            top = y - at if how == "open" else slot
            assert top >= foot - (6.7 if heads else 1.3)
            foot = top + (panel.EDGE_TALL if how == "edge" else tall)
            assert foot <= seen + 1
        assert sum(how == "edge" for how, _ in deck.spots) <= panel.MOST


def test_the_list_comes_to_rest_on_a_whole_piece_and_reaches_the_last():
    s, deck, seen = many(), panel.Deck(), 300
    deck.place(s, 0, seen, 0)
    end = deck.end(s.height, seen)
    assert deck.settle(8, end) == 0
    deck.place(s, end, seen, 9)
    assert deck.spots[-1][0] == "open" and deck.says(s) == ("", "")
    assert any(how == "held" for how, _ in deck.spots)  # its computer is still told


def test_the_edges_say_how_many_they_are_and_bring_the_first_of_them_up():
    s, deck, seen = many(), panel.Deck(), 300
    deck.place(s, 0, seen, 0)
    below = [k for (k, *_), (how, _) in zip(deck.items, deck.spots) if how in ("edge", "gone")]
    assert deck.says(s)[0].startswith(f"{len(below)} more")
    to = deck.press(seen - 4)
    deck.place(s, to, seen, 9)
    assert deck.spots[[k for k, *_ in deck.items].index(below[0])][0] == "open"
    assert deck.press(seen / 2) is None


def test_a_folded_window_is_an_edge_in_its_own_colour_and_its_words_come_last():
    s, deck, seen = many(), panel.Deck(), 300
    deck.place(s, 0, seen, 0)
    rest, over = deck.split(s, 1, panel.LIST)
    edges = [op for op in over.ops if op[0] == "clip"]
    assert edges and all(op[3:5] == (panel.SLAB, panel.EDGE_TALL) and not any(i[0] == "text" for i in op[-1]) for op in edges)
    assert len(texts(rest)) < len(texts(s))
    whole = body(view(window("Docs", runs=[run("Tests")])))
    deck.place(whole, 0, 600, 2)
    assert deck.split(whole, 3, panel.LIST)[0].ops == whole.ops and not deck.split(whole, 3, panel.LIST)[1].ops


# ---- Dragged to another place ----

THREE = [{"cli": "claude", "accounts": [account(1, "work", True), account(2, "two"), account(3, "three")]}, {"cli": "codex", "accounts": [account(1, "dev", True)]}, {"cli": "agy", "accounts": [account(1, "me", True)]}]


def in_order(order):
    return [(g["cli"], [a["number"] for a in g["accounts"]]) for g in panel.accounts_in(THREE, order)]


def drag(state, what, about, by, start=(100, 100)):
    scene = panel.body(state, measure, panel.DARK, NOW)
    hold = panel.take(state, scene, what, about, start, (start[0] + by[0], start[1] + by[1]), panel.places(state["accounts"], measure))
    if hold:
        hold.to(by[0] if hold.kind == "tile" else by[1])
    return hold


def test_what_was_dragged_stays_and_what_is_new_follows_its_neighbour():
    show = lambda items, saved: "".join(panel.arranged(items, str, saved))
    assert [show("abc", s) for s in ("", "cab", "ca", "cb")] == ["abc", "cab", "cab", "acb"]
    assert show("ab", "cba") == "ba"  # c is off just now
    assert panel.weave("ba", "acb") == ["b", "a", "c"]  # and keeps its place
    assert [panel.steps(by, [400, 400], [42, 42]) for by in (20, 22, 500, -64, -190)] == [0, 1, 2, -1, -2]


def test_rows_and_tiles_go_where_they_are_dragged_and_the_account_in_use_stays_first():
    state = {"accounts": THREE, "view": view(window("Docs"))}
    assert in_order({}) == [("claude", [1, 2, 3]), ("codex", [1]), ("agy", [1])]
    row = drag(state, "tile", ("agy", 1), (2, -50))
    assert (row.kind, row.moved) == ("row", True)
    assert in_order(panel.in_hand({}, row)) == [("claude", [1, 2, 3]), ("agy", [1]), ("codex", [1])]
    tile = drag(state, "tile", ("claude", 3), (-60, 3))
    assert tile.kind == "tile"
    order = panel.in_hand({"accounts": ["claude:9", "codex:1"]}, tile)
    assert in_order(order)[0] == ("claude", [1, 3, 2]) and "claude:9" in order["accounts"]
    assert drag(state, "tile", ("claude", 1), (90, 3)).kind == "row"  # the one in use has its place
    assert drag({**state, "view": None}, "account", ("claude", 2), (0, 90)) is None
    assert not drag(state, "tile", ("codex", 1), (0, 12)).moved


def test_a_computer_goes_where_its_heading_is_dragged():
    v = view(window("Docs", runs=[run("Tests", "mini")]), window("Site"), machines=[machine(), machine("mini", "Mac mini")])
    state = {"accounts": THREE, "view": v}
    names = lambda order: [m["name"] for m in panel.machines_in({**v, "order": order})]
    assert names(None) == ["Mac mini", "This Mac"]
    scene = panel.body(state, measure, panel.DARK, NOW)
    y = next(y for key, _, y, _, _ in scene.parts if key == "mmini")
    assert scene.at(100, y + 10) == ("machine", "mini")
    hold = drag(state, "machine", "mini", (0, 70))
    assert names(panel.in_hand({}, hold)["machines"]) == ["This Mac", "Mac mini"]
    alone = panel.body({"accounts": THREE, "view": view(window("Docs"))}, measure, panel.DARK, NOW)
    assert not any(what == "machine" for *_, what, _ in alone.hits)


def test_in_the_hand_it_leaves_a_gap_and_what_runs_on_it_turns_faint():
    v = view(window("Docs", runs=[run("Tests", "mini")]), window("Site"), machines=[machine(), machine("mini", "Mac mini")])
    state = {"accounts": THREE, "view": v}
    scene, hold = panel.body(state, measure, panel.DARK, NOW), drag(state, "machine", "mini", (0, 40))
    gap, whole = panel.lifted(scene, hold, panel.DARK), texts(scene)
    assert len(gap.ops) == len(scene.ops)
    left = texts(gap)
    assert "Mac mini" not in left and left["This Mac"] == whole["This Mac"] and left["Site"] == whole["Site"]
    assert left["Docs"][:-1] == whole["Docs"][:-1] and left["Docs"][-1] != whole["Docs"][-1]
    hand = panel.ghost(scene, hold, 300, panel.DARK)
    assert hand[0][:3] == ("rect", panel.EDGE - 9, 298) and any(op[0] == "text" and op[3] == "Mac mini" for op in hand)
    row = drag(state, "tile", ("codex", 1), (0, 40))
    assert "Codex" not in texts(panel.lifted(scene, row, panel.DARK)) and panel.lifted(scene, None, panel.DARK) is scene


def test_a_heading_that_is_held_at_the_top_can_be_taken_and_a_computer_out_of_sight_is_brought_back():
    v = view(*(window(f"w{i}") for i in range(20)), machines=[machine(), machine("mini", "Mac mini")])
    scene, deck = panel.body({"accounts": THREE, "view": v}, measure, panel.DARK, NOW), panel.Deck()
    deck.place(scene, 0, 580, 0.0, True)
    assert deck.head(5) is None and deck.reach("mmini") is None
    deck.place(scene, deck.end(scene.height, 580), 580, 0.0, True)
    assert deck.head(5) == "mhere" and deck.reach("mmini") < deck.at
