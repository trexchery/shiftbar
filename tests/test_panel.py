"""The macOS panel's layout, without AppKit: what stands where, and what a click does."""
import pytest

from claude_swap import panel

NOW = 1_000_000.0


def measure(text, size, bold=False):
    return len(text) * size * (0.6 if bold else 0.55)


def window(name, cli="claude", **more):
    return {"cli": cli, "pid": abs(hash(name)) % 9999, "session": name, "name": name, "folder": "/x/" + name, "status": "idle", "since": NOW - 300, "tty": "ttys001",
            "account": None, "stopped": None, "runs": [], **more}


def run(label, machine="here", ago=60, **more):
    return {"id": label, "label": label, "machine": machine, "started": NOW - ago, "estimate": None, "workers": 2, "cores": 1.2, "phase": None, "waiting": False, **more}


def machine(id_="here", name="This Mac", **more):
    return {"id": id_, "name": name, "up": True, "note": None, "cores": 12, "cpu": 50, "ramUsed": 8 * 2**30, "ramTotal": 16 * 2**30, "diskFree": 90 * 2**30, "diskTotal": 200 * 2**30, **more}


def account(number, name, active=False, five=10, week=20, **more):
    return {"number": number, "active": active, "disabled": False, "stale": False, "name": name, "from": "@example.com",
            "meters": [{"kind": "5h", "pct": five, "left": "1h"}, {"kind": "wk", "pct": week, "left": "2d"}], "under": ["5h resets in 1h · week in 2d", "week resets in 2d"], **more}


GROUPS = [{"cli": "claude", "columns": [{"kind": "5h", "word": "5h used"}, {"kind": "wk", "word": "week used"}],
           "accounts": [account(1, "work", True, 34, 71), account(2, "a-rather-long-name-of-a-person.with-more", five=100)]},
          {"cli": "codex", "columns": [{"kind": "wk", "word": "week used"}], "accounts": [account(1, "dev", True)]}]


def view(*windows, machines=None):
    return {"windows": list(windows), "machines": machines or [machine()], "last": None, "ended": 0}


def texts(scene):
    return {op[3]: op for op in scene.ops if op[0] == "text"}


def body(v, slim=False, opened=frozenset()):
    return panel.body({"accounts": GROUPS, "view": v}, measure, panel.DARK, NOW, slim=slim, opened=opened)


def test_every_figure_of_the_agents_stands_in_one_column_and_every_name_in_the_next():
    s = body(view(window("Docs", runs=[run("Tests"), run("Lint", ago=30)]), window("Site", "codex", runs=[run("Build", ago=600)]), window("Quiet"), window("Asks", status="waiting")))
    t = texts(s)
    assert {t[k][1] for k in ("1:00", "10:00", "idle 5m", "5m", "2")} == {348 + 14}
    assert {t[k][1] for k in ("Docs", "Site", "Quiet", "Asks", "Tests", "Build")} == {348 + 96}


@pytest.mark.parametrize("slim", [False, True])
def test_nothing_runs_past_the_panel_edge(slim):
    long = "A name that goes on and on and on and on and on and on and on and on and on"
    s = body(view(window(long, runs=[run(long * 2, estimate=5, phase=long), run("b")]), window(long + "2", status="busy"), window(long + "3", stopped={"resets": NOW + 3600}, account=2)), slim,
             frozenset({"mhere"}))
    edge = (panel.SLIM if slim else panel.WIDE) - 12
    for op in s.ops:
        if op[0] == "text":
            assert op[1] + measure(*op[3:6]) <= edge + 0.5, op


def test_an_address_is_always_whole():
    for slim in (False, True):
        said = " ".join(op[3] for op in body(view(window("a")), slim).ops if op[0] == "text")
        assert "@example.com" in said
    assert "a-rather-long-name-of-a-person.with-more" in texts(body(view(window("a"))))


def test_what_needs_its_person_comes_first_then_the_other_computers_then_this_one():
    v = view(window("Q", runs=[run("next", panel.UNPLACED, waiting=True)]), window("Stop", stopped={"resets": None}), window("Ask", status="waiting"), window("Rest"),
             machines=[machine(), machine("mini", "Mac mini")])
    assert [(b["kind"], (b.get("machine") or {}).get("id")) for b in panel.plan(v, NOW)] == \
        [("need", None), ("need", None), ("machine", "mini"), ("machine", "here"), ("next", None), ("rest", None)]


def test_a_window_with_several_commands_is_one_line_led_by_what_is_late():
    w = window("Docs", runs=[run("old", ago=500), run("late", ago=100, estimate=20), run("queued", waiting=True)])
    (line,) = next(b for b in panel.plan(view(w), NOW) if b["kind"] == "machine")["lines"]
    assert (line["run"]["label"], len(line["more"]), line["workers"]) == ("late", 2, 4)


def test_folding_a_window_open_lists_the_rest_and_a_click_on_more_folds_it():
    v = view(window("Docs", runs=[run("one", ago=90), run("two")]))
    s = body(v)
    more = texts(s)["+1 more"]
    what, key = s.at(more[1] + 2, more[2] - 2)
    assert what == "fold" and "two" not in texts(s)
    assert "two" in texts(body(v, opened=frozenset({key})))


def test_clicks_say_what_they_are_on():
    s = body(view(window("Docs", runs=[run("Tests")])))
    name = texts(s)["Docs"]
    what, about = s.at(name[1] + 1, name[2])
    assert (what, about["session"]) == ("window", "Docs")
    dev = texts(s)["dev"]
    assert s.at(dev[1], dev[2]) == ("account", ("codex", 1))
    assert s.at(2, s.height + 50) is None


def test_cores_are_lit_as_busy_as_the_computer_is_and_one_at_least_for_each_window():
    line = lambda cli, workers: {"window": {"cli": cli}, "workers": workers}
    assert panel.cores(machine(cpu=50), [line("claude", 2), line("codex", 9)]) == ["claude"] * 2 + ["codex"] * 4 + [None] * 6
    assert panel.cores(machine(cpu=0), [line("claude", 4)]) == ["claude"] + [None] * 11
    assert len(panel.cores(machine(cores=96), [])) == 32
    assert panel.cores(machine(cores=None), []) == []


def test_a_computer_that_does_not_answer_says_so_and_shows_no_clock():
    s = body(view(window("Docs", runs=[run("Tests", "mini")]), machines=[machine("mini", "Mac mini", up=False, note="Asleep"), machine()]))
    t = texts(s)
    assert "not reachable · asleep" in t and "–" in t and "1:00" not in t


def test_pills():
    v = view(window("a", status="busy"), window("b", status="waiting"), window("c", stopped={"resets": None}), window("d", runs=[run("x", ago=900, estimate=60)]))
    assert panel.pills(v, NOW) == [("2 working", "ok"), ("2 need you", "lamp"), ("1 late", "lamp")]
    assert panel.pills(view(), NOW) == [("Nothing working", "muted")]


def test_the_header_offers_both_views_and_nothing_without_agents():
    s = panel.header({"view": view(), "headline": "x"}, measure, panel.DARK, NOW, slim=True)
    assert {h[4] for h in s.hits} == {"close", "pin", "menu", "refresh", "view"}
    s = panel.header({"view": None, "headline": "3 accounts have room"}, measure, panel.DARK, NOW)
    assert "view" not in {h[4] for h in s.hits} and all(x + w <= 340 for x, _, w, _, _, _ in s.hits)


def test_the_last_ending_is_told_for_an_hour():
    say = lambda ago: list(texts(panel.footer({"view": {"last": {"text": "Tests passed", "ok": True, "cli": "codex", "window": "Docs", "at": NOW - ago}}}, measure, panel.DARK, NOW)))
    assert say(120) == ["2m ago", "Docs", "Tests passed"] and say(5)[0] == "just now" and say(4000) == []


def test_both_looks_have_every_colour():
    assert panel.DARK.keys() == panel.LIGHT.keys()


@pytest.mark.parametrize("slim", [False, True])
def test_a_check_typed_in_a_plain_terminal_has_no_cli_and_still_shows(slim):
    own = window("", "", folder=None, runs=[run("npm test")])
    t = texts(body(view(own, window("", "", folder=None, status="waiting")), slim))
    assert "npm test" in t and t["Your terminal"][6] == panel.DARK["soft"]
