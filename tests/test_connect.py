"""What the Mac's panel shows while two computers are connected."""

from __future__ import annotations

import sys
import threading

from claude_swap import connect


def test_each_thing_said_is_one_question():
    looking = connect.step({"looking": {"name": "Mac mini", "at": []}})
    assert looking.lines[0].text == "There: press +, Another computer" and connect.step({"found": []}) == looking
    pick = connect.step({"found": [{"id": "ab", "name": "Desk PC", "system": "Windows"}]}, looking).lines
    assert [(x.slab, x.text, x.tell) for x in pick] == [("PC", "Desk PC", {"pick": "ab"})]
    same = connect.step({"number": "123 456", "name": "Desk PC"}, looking)
    assert (same.title, same.lines[0].slab, same.lines[0].text) == ("Desk PC", "123 456", "Same on Desk PC?")
    assert [b[2] for b in same.lines[0].buttons] == [{"yes": False, "number": "123 456"}, {"yes": True, "number": "123 456"}]  # to this number, not to a later one
    waiting = connect.step({"waiting": "Desk PC"}, same)
    assert (waiting.lines[0].slab, waiting.lines[0].text) == ("123 456", "Now press Yes on Desk PC")
    done = connect.step({"done": {"id": "ab", "name": "Desk PC", "cores": 16, "git": False}}, waiting)
    assert done.over and done.marks == 16 and "Git" in done.lines[0].note
    failed = connect.step({"failed": "Not connected."}, same)
    assert failed.over and failed.title == "Desk PC" and connect.step({"news": 1}) is None


def run(code, wait=10):
    heard, over = [], threading.Event()
    link = connect.Connecting([sys.executable, "-c", code], None, lambda s: (heard.append(s), over.set() if s.over else None))
    return link, heard, over, wait


def test_the_engine_is_heard_and_told():
    link, heard, over, wait = run("import json,sys\nprint(json.dumps({'number':'1','name':'A'}),flush=True)\nsaid=json.loads(input())\nprint(json.dumps({'done':{'id':'a','name':said['number']}}),flush=True)")
    link.tell({"yes": True, "number": "1"})
    assert over.wait(wait) and [s.lines[0].text for s in heard] == ["Same on A?", "Connected"]


def test_an_engine_that_just_ends_is_told_of():
    _, heard, over, wait = run("print('not json')")
    assert over.wait(wait) and heard[-1].lines[0].text == "It stopped. Try again"
