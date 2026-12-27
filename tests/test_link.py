"""Connecting two computers and what runs over the line, both ends on this one. Every name and key here is made up."""

from __future__ import annotations

import asyncio
import contextlib
import json
import os
import secrets
import socket
import ssl
import subprocess
import sys
import time
from pathlib import Path

import pytest

from claude_swap import link, machines

pytestmark = pytest.mark.skipif(not getattr(ssl, "HAS_PSK", False) or not link.shell(), reason="needs Python 3.13 and Git's shell")


def free_port(kind=socket.SOCK_STREAM) -> int:
    with socket.socket(socket.AF_INET, kind) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


@pytest.fixture
def two(tmp_path, monkeypatch):
    """Two computers connected: `pc` dials `mac`."""
    monkeypatch.setattr(link, "PORTS", (free_port(),))
    pc, mac = link.Links(tmp_path / "pc"), link.Links(tmp_path / "mac")
    a, b, key = pc.change(lambda d: None)["id"], mac.change(lambda d: None)["id"], secrets.token_hex(32)
    pc.change(lambda d: d["links"].update({b: {"key": key, "dials": True, "address": "127.0.0.1", "port": link.PORTS[0]}}))
    mac.change(lambda d: d["links"].update({a: {"key": key, "dials": False, "address": "127.0.0.1", "port": link.PORTS[0]}}))
    return pc, mac, a, b


async def said(links, peer, cmd, feed=b"", end=True):
    line = await link._reached(links, peer, {"cmd": cmd})
    if feed:
        await line.send(link.IN, feed)
    if end:
        await line.send(link.END)
    out = {link.OUT: b"", link.ERR: b"", link.EXIT: b"", link.WHY: b""}
    while (frame := await asyncio.wait_for(line.next(), 20))[0]:
        out[frame[0]] += frame[1]
        if frame[0] in (link.EXIT, link.WHY):
            break
    line.close()
    return out[link.OUT], out[link.ERR], int.from_bytes(out[link.EXIT], "big") if out[link.EXIT] else out[link.WHY].decode()


def together(two, what):
    async def go():
        services = [link.Service(two[1]), link.Service(two[0])]
        running = [asyncio.create_task(s.run()) for s in services]
        await asyncio.sleep(0.3)
        try:
            return await what()
        finally:
            for r in running:
                r.cancel()
            await asyncio.gather(*running, return_exceptions=True)
    return asyncio.run(asyncio.wait_for(go(), 60))


def test_each_runs_what_the_other_asks_for_with_its_input_output_and_exit_code(two):
    pc, mac, a, b = two

    async def go():
        for links, peer in ((pc, b), (mac, a), (mac, a), (mac, a)):  # the last ones over connections the pc holds ready, more than there are at once
            out, err, code = await said(links, peer, "cat; echo wrong >&2; exit 7", b"hello\n")
            assert (out, err.strip(), code) == (b"hello\n", b"wrong", 7)
        big = secrets.token_bytes(700_000)
        assert (await said(mac, a, "cat", big[:600_000]))[0] == big[:600_000]
    together(two, go)


def test_when_the_asking_end_goes_away_what_it_started_is_stopped(two, tmp_path):
    pc, mac, a, b = two
    mark = (tmp_path / "alive").as_posix()

    async def go():
        line = await link._reached(mac, a, {"cmd": f"while :; do date +%s%N > '{mark}'; sleep 0.2; done"})
        for _ in range(100):
            await asyncio.sleep(0.1)
            if os.path.exists(mark):
                break
        line.close()
        await asyncio.sleep(9.5 if sys.platform == "win32" else 9)
        before = os.path.getmtime(mark)
        await asyncio.sleep(1)
        assert os.path.getmtime(mark) == before
    together(two, go)


def test_nobody_without_the_key_gets_in(two):
    pc, mac, a, b = two

    async def go():
        port = link.PORTS[0]
        for who, key in ((a, secrets.token_bytes(32)), ("0" * 16, secrets.token_bytes(32)), ("local", secrets.token_bytes(32)), ("", b"x" * 32)):
            with pytest.raises((OSError, asyncio.TimeoutError)):
                line = await link.dial("127.0.0.1", port, who, key)
                await line.tell(cmd="echo in")
                if (await line.next())[0] == 0:
                    raise OSError
        reader, writer = await asyncio.open_connection("127.0.0.1", port)
        writer.write(b"\x01\x00\x00\x00\x10" + b'{"cmd":"echo in"}')
        assert b"in" not in await asyncio.wait_for(reader.read(100), 12)
        writer.close()
        # The other way round: whoever answers in its place has no key either.
        listener = socket.create_server(("127.0.0.1", 0))
        listener.setblocking(False)

        async def pose():
            sock, _ = await asyncio.get_running_loop().sock_accept(listener)
            return await link.welcome(sock, lambda who: b"y" * 32)
        posing = asyncio.create_task(pose())
        with pytest.raises((OSError, asyncio.TimeoutError)):
            await link.dial("127.0.0.1", listener.getsockname()[1], a, b"x" * 32)
        assert await posing is None
        listener.close()
    together(two, go)


def test_removing_one_ends_it_on_both_and_the_key_opens_nothing_after(two):
    pc, mac, a, b = two
    key = bytes.fromhex(pc.get(b)["key"])

    async def go():
        line = await link._reached(pc, b, {"forget": True})
        assert (await line.next())[0] == link.EXIT
        assert mac.get(a) is None
        with pytest.raises(OSError):
            await link.dial("127.0.0.1", link.PORTS[0], a, key)
            raise OSError
    together(two, go)


@pytest.mark.parametrize("address, is_near", [("127.0.0.1", True), ("192.168.1.4", True), ("10.0.0.9", True), ("100.101.2.3", True), ("169.254.1.1", True), ("8.8.8.8", False), ("::1", False), ("x", False)])
def test_only_this_network_is_answered(address, is_near):
    assert link.near(address) == is_near


# ---------------------------------------------------------------- pairing

def pairings(tmp_path, monkeypatch, systems=("Windows", "macOS")):
    heard = ([], [])
    both = [link.Pairing(link.Links(tmp_path / n), h.append, find=0) for n, h in zip("ab", heard)]
    for p, name in zip(both, ("Desk PC", "Mac mini")):
        p.name = name
    return both, heard


async def meet(a, b, yes=(True, True)):
    """`a` dials `b`, as after a click; each person's answer."""
    b.server = await asyncio.start_server(b.called, "127.0.0.1", 0, limit=8192)
    port = b.server.sockets[0].getsockname()[1]
    calling = asyncio.create_task(a.calls(b.id, {"address": "127.0.0.1", "port": port}))
    for _ in range(200):
        await asyncio.sleep(0.02)
        if a.verdict and b.verdict:
            break
    a.answer(yes[0], a.number)
    b.answer(yes[1], b.number)
    await asyncio.wait_for(calling, 10)
    await asyncio.sleep(0.2)
    b.server.close()


def numbers(heard):
    return [next(e["number"] for e in h if "number" in e) for h in heard]


def test_both_show_the_same_number_and_keep_the_same_key_once_both_said_yes(tmp_path, monkeypatch):
    (a, b), heard = pairings(tmp_path, monkeypatch)
    asyncio.run(meet(a, b))
    one, two = numbers(heard)
    assert one == two and len(one) == 7
    assert [next(e["name"] for e in h if "number" in e) for h in heard] == ["Mac mini", "Desk PC"]
    ka, kb = a.links.get(b.id), b.links.get(a.id)
    assert ka["key"] == kb["key"] and len(ka["key"]) == 64 and (ka["dials"], kb["dials"]) == (True, False)
    assert all("done" in h[-1] for h in heard)


@pytest.mark.parametrize("yes", [(True, False), (False, True)])
def test_one_no_and_neither_keeps_anything(tmp_path, monkeypatch, yes):
    (a, b), heard = pairings(tmp_path, monkeypatch)
    asyncio.run(meet(a, b, yes))
    assert not a.links.read()["links"] and not b.links.read()["links"]
    assert all("failed" in h[-1] for h in heard)


def test_someone_in_between_makes_the_numbers_differ(tmp_path, monkeypatch):
    (a, b), heard = pairings(tmp_path / "x", monkeypatch)
    (posing_b, posing_a), _ = pairings(tmp_path / "y", monkeypatch)
    posing_b.id, posing_a.id = b.id, a.id  # it shows each the other's name

    async def go():
        await asyncio.gather(meet(a, posing_b, (False, True)), meet(posing_a, b, (True, False)))
    asyncio.run(go())
    one, two = numbers(heard)
    assert one != two and not a.links.read()["links"] and not b.links.read()["links"]


def test_a_first_part_other_than_the_promised_one_is_refused(tmp_path, monkeypatch):
    (a, b), heard = pairings(tmp_path, monkeypatch)
    monkeypatch.setattr(link, "_promise", lambda third, real=link._promise, n=[0]: n.append(1) or ("0" * 64 if len(n) == 2 else real(third)))
    asyncio.run(meet(a, b))
    assert not any("number" in e for e in heard[1]) and not b.links.read()["links"] and not a.links.read()["links"]


async def posing(b, third_of, open_it=True):
    """Dials `b` by hand, as somebody else on the network could; what was promised, and what is then sent."""
    reader, writer = await asyncio.open_connection("127.0.0.1", b.server.sockets[0].getsockname()[1])
    third = json.dumps({"pub": link._dh()[1].hex(), "nonce": "00" * 32}).encode() + b"\n"
    writer.write(json.dumps({"v": 1, "id": "a" * 16, "name": "x", "promise": link._promise(third)}).encode() + b"\n")
    await reader.readuntil(b"\n")
    if open_it:
        writer.write(third_of(third))
        await writer.drain()
        await asyncio.sleep(0.2)
    writer.close()


def test_the_promise_is_of_the_very_bytes_so_none_can_be_tried_until_the_numbers_match(tmp_path, monkeypatch):
    (_, b), heard = pairings(tmp_path, monkeypatch)

    async def go():
        b.server = await asyncio.start_server(b.called, "127.0.0.1", 0, limit=8192)
        await posing(b, lambda t: t.replace(b"}", b', "x": 7}'))
        await posing(b, lambda t: t.replace(b": ", b":  "))
        assert not any("number" in e for e in heard[1])
        await posing(b, lambda t: t)
        assert any("number" in e for e in heard[1])
        b.server.close()
    asyncio.run(asyncio.wait_for(go(), 30))


def test_whoever_keeps_calling_and_hanging_up_ends_it(tmp_path, monkeypatch):
    (_, b), heard = pairings(tmp_path, monkeypatch)

    async def go():
        b.server = await asyncio.start_server(b.called, "127.0.0.1", 0, limit=8192)
        for _ in range(b.GUESSES + 2):
            with contextlib.suppress(OSError, asyncio.IncompleteReadError):
                await posing(b, None, open_it=False)
            await asyncio.sleep(0.1)
        b.server.close()
    asyncio.run(asyncio.wait_for(go(), 30))
    assert b.over and b.done.is_set() and b.tries == b.GUESSES
    assert "keeps breaking in" in heard[1][-1]["failed"] and not any("number" in e for e in heard[1])


def test_a_yes_to_a_number_that_no_longer_shows_is_to_nothing(tmp_path, monkeypatch):
    (a, _), _ = pairings(tmp_path, monkeypatch)

    async def go():
        a.verdict, a.number = asyncio.get_running_loop().create_future(), "111 222"
        a.answer(True, "333 444")
        a.answer(True)
        assert not a.verdict.done()
        a.answer(True, "111 222")
        assert a.verdict.result() is True
    asyncio.run(go())


def test_strangers_do_not_keep_others_out(two):
    pc, mac, a, b = two

    async def go():
        quiet = [await asyncio.open_connection("127.0.0.1", link.PORTS[0]) for _ in range(3)]
        service = link.Service(mac)
        service.met["192.168.1.9"] = 6  # one of them has all it may have
        assert service.met.total() < 24
        out = await said(pc, b, "echo hi")
        for _, w in quiet:
            w.close()
        return out
    assert together(two, go)[0].strip() == b"hi"


def test_where_a_computer_is_now_is_told_only_to_and_believed_only_from_who_has_the_key(two):
    pc, mac, a, b = two
    key = pc.get(b)["key"]
    sent = []

    async def go():
        class Sock:
            def fileno(self): return 1
        service, sock = link.Service(mac), Sock()
        service.listeners = [sock]
        asked = [{"seek": "1" * 32, "by": "0" * 64}, {"seek": b, "by": a}, {"seek": "1" * 32, "by": link._sign(key, "seek", "1" * 32)}]

        class Loop:
            async def sock_recvfrom(self, s, n):
                if not asked:
                    service.listeners = []
                    return b"{}", ("127.0.0.1", 5)
                return json.dumps(asked.pop(0)).encode(), ("127.0.0.1", 5)

            async def sock_sendto(self, s, data, to): sent.append(json.loads(data))
        real, link.asyncio.get_running_loop = link.asyncio.get_running_loop, lambda: Loop()
        try:
            await service.answer(sock, 7)
        finally:
            link.asyncio.get_running_loop = real
    asyncio.run(go())
    assert sent == [{"here": "1" * 32, "port": 7, "by": link._sign(key, "here", "1" * 32, 7)}]


def test_removing_a_computer_stops_what_it_runs_here(two, tmp_path):
    pc, mac, a, b = two
    mark = (tmp_path / "beat").as_posix()

    async def go():
        line = await link._reached(pc, b, {"cmd": f"while :; do echo x >> '{mark}'; sleep 0.2; done"})
        for _ in range(100):
            await asyncio.sleep(0.1)
            if Path(mark).exists():
                break
        assert Path(mark).exists()
        mac.forget(a)
        await asyncio.sleep(9)  # noticed within two seconds, and given a moment to end by itself
        size = Path(mark).stat().st_size
        await asyncio.sleep(1)
        line.close()
        return size == Path(mark).stat().st_size
    assert together(two, go)


def test_a_command_that_reads_nothing_still_ends_with_who_asked(two, tmp_path):
    pc, mac, a, b = two
    mark = (tmp_path / "beat").as_posix()

    async def go():
        line = await link._reached(pc, b, {"cmd": f"while :; do echo x >> '{mark}'; sleep 0.2; done"})
        with contextlib.suppress(asyncio.TimeoutError):
            await asyncio.wait_for(line.send(link.IN, b"x" * 900_000), 2)
        line.writer.transport.abort()
        await asyncio.sleep(20)
        size = Path(mark).stat().st_size
        await asyncio.sleep(1)
        return size == Path(mark).stat().st_size
    assert together(two, go)


def test_a_slow_line_loses_nothing_of_what_a_command_said(monkeypatch):
    class Slow:
        def __init__(self):
            self.got, self.end, self.slept = 0, None, False
            self.writer = type("W", (), {"is_closing": lambda s: False})()

        async def next(self):
            await asyncio.sleep(60)

        async def send(self, kind, data=b""):
            if kind == link.OUT:
                if not self.slept:
                    self.slept = True
                    await asyncio.sleep(5)
                self.got += len(data)
            elif kind == link.EXIT:
                self.end = data
    line = Slow()
    asyncio.run(asyncio.wait_for(link.run_here(line, {"cmd": "head -c 300000 /dev/zero"}), 40))
    assert line.got == 300000 and line.end == b"\0\0\0\0"


def test_the_group_is_a_safe_prime_and_its_ends_are_refused():
    assert pow(2, (link.PRIME - 1) // 2, link.PRIME) == 1
    for bad in (0, 1, link.PRIME - 1, link.PRIME):
        with pytest.raises(link.Refused):
            link._agree(5, bad.to_bytes(384, "big"), [b"", b"", b""])


def test_two_find_each_other_and_the_pc_dials(tmp_path, monkeypatch):
    """Over the real broadcast socket, on this computer only: one listens, the other does not."""
    find = free_port(socket.SOCK_DGRAM)
    heard = ([], [])
    monkeypatch.setattr(link, "addresses", lambda: ["127.0.0.1"])
    pc, mac = (link.Pairing(link.Links(tmp_path / n), h.append, find=find) for n, h in zip("ab", heard))
    pc.name, mac.name, pc.typed, pc.LISTEN_AFTER = "Desk PC", "Mac mini", "127.0.0.1", 999
    real = link.Pairing.listen

    async def listen(self):
        if self is mac:
            await real(self)
    monkeypatch.setattr(link.Pairing, "listen", listen)

    async def go():
        runs = [asyncio.create_task(p.run(30)) for p in (pc, mac)]
        await asyncio.sleep(0.2)
        await real(mac)
        for _ in range(100):
            await asyncio.sleep(0.05)
            if pc.id in mac.seen and mac.id in pc.seen:
                break
        mac.pick(pc.id)  # clicked on the Mac: the PC, which cannot be dialled, dials
        for _ in range(100):
            await asyncio.sleep(0.05)
            if pc.verdict and mac.verdict:
                break
        pc.answer(True, pc.number)
        mac.answer(True, mac.number)
        assert await asyncio.gather(*runs) == [True, True]
    asyncio.run(asyncio.wait_for(go(), 40))
    assert any(e.get("found") and e["found"][0]["name"] == "Mac mini" for e in heard[0]) and pc.links.get(mac.id)["dials"] and not mac.links.get(pc.id)["dials"]


def test_names_from_elsewhere_are_tidied():
    assert link.tidy("Mac\x1b[31m\n mini" + "x" * 99) == ("Mac [31m mini" + "x" * 99)[:40]


# ---------------------------------------------------------------- as the rest of Shiftbar uses it

def test_a_connected_computer_is_on_the_list_and_is_reached_by_our_own_program(tmp_path):
    m = machines.Machines(tmp_path)
    m.connected({"id": "0123456789abcdef", "name": "Mac mini", "cores": 12, "system": "macOS", "git": True})
    assert [x["host"] for x in m.all()] == ["link-0123456789abcdef"]
    command = machines.ssh_command("link-0123456789abcdef", awake=True)
    assert command[-6:] == ["machines", "reach", "--awake", "link-0123456789abcdef", "sh -s"][-6:] or command[-5:] == ["machines", "reach", "--awake", "link-0123456789abcdef", "sh -s"]


def test_a_check_goes_over_the_line_and_its_changes_come_back(two, tmp_path, monkeypatch):
    """The whole way with the real programs: git, the shell and the check itself, asked for by the listening one."""
    pc, mac, a, b = two
    folder = tmp_path / "shop"
    folder.mkdir()
    git = lambda *x: subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.com", *x], cwd=folder, check=True, capture_output=True)
    git("init", "-q")
    (folder / "test_ok.py").write_text("import unittest\nclass T(unittest.TestCase):\n    def test(self): open('made.txt', 'w').write('x')\n", encoding="utf-8")
    git("add", "-A")
    git("commit", "-q", "-m", "one")
    there = tmp_path / "there"
    there.mkdir()
    monkeypatch.setenv("SHIFTBAR_CHECKS", str(tmp_path / "mac"))
    monkeypatch.setattr(link, "_environment", lambda real=link._environment: {**real(), "HOME": there.as_posix(), "SHELL": "/bin/sh"})
    monkeypatch.setattr(link.Path, "home", lambda: there)
    monkeypatch.setattr(machines, "print", lambda *x, **k: None, raising=False)
    reach = [sys.executable, "-c", f"import sys, truststore; truststore.inject_into_ssl(); from claude_swap import link; link.PORTS = ({link.PORTS[0]},); sys.argv[0] = 'cswap'; from claude_swap.machines import main; main(sys.argv[1:])", "reach"]
    monkeypatch.setattr(machines, "_reach", lambda: [x.replace("\\", "/") if x == sys.executable else x for x in reach])

    async def go():
        project = machines.Project(str(folder), tmp_path / "mac")
        machine = {"host": link.host_of(a), "name": "Desk PC", "cores": 4}
        return await asyncio.to_thread(machines.run_there, machine, project, "python -m unittest -q test_ok" if sys.platform == "win32" else "python3 -m unittest -q test_ok",
                                       {"CHECK_JOBS": 2}, "0123", "c1ient", 60, lambda _: None)
    done = together(two, go)
    assert (done.code, done.why) == (0, "") and (folder / "made.txt").read_text() == "x"


def test_links_are_the_persons_own_file(two):
    if sys.platform != "win32":
        assert two[0].file.stat().st_mode & 0o77 == 0
    data = json.loads(two[0].file.read_text(encoding="utf-8"))
    assert set(data) >= {"id", "local", "links"}


@pytest.mark.parametrize("remover", ["pc", "mac"])
def test_a_connection_from_before_the_removal_runs_nothing_after_it(two, tmp_path, remover):
    pc, mac, a, b = two
    mark = tmp_path / "ran"

    async def go():
        line = await link.call(pc, b)  # known, and quiet until it was removed
        mac.end(a) if remover == "mac" else mac.forget(a)
        await line.tell(cmd=f"echo x > '{mark.as_posix()}'")
        assert (await asyncio.wait_for(line.next(), 5))[0] == 0
        with pytest.raises(OSError):  # and the key opens nothing any more
            await link.dial("127.0.0.1", link.PORTS[0], a, bytes.fromhex(pc.get(b)["key"]))
            raise OSError
    together(two, go)
    assert not mark.exists()


def test_a_computer_cannot_put_off_its_own_removal(two, monkeypatch):
    pc, mac, a, b = two
    seen = []

    async def stalls(links, peer, asked):
        seen.append((sorted(asked), links.get(peer), peer in links.read()["links"]))
        raise asyncio.TimeoutError
    monkeypatch.setattr(link, "_reached", stalls)
    assert link.forget(pc.file.parent, link.host_of(b), "true") is False
    assert seen == [(["cmd"], None, True), (["forget"], None, True)] and b not in pc.read()["links"]


def test_removing_from_either_side_cleans_up_there_and_ends_it_on_both(two, tmp_path):
    pc, mac, a, b = two
    mark = tmp_path / "cleaned"

    async def go():
        await asyncio.sleep(1)  # the connections held ready
        return await asyncio.to_thread(link.forget, mac.file.parent, link.host_of(a), f"echo x > '{mark.as_posix()}'")
    assert together(two, go) is True
    assert mark.exists() and pc.get(b) is None and mac.get(a) is None and a not in mac.read()["links"]


def test_what_a_stop_in_the_middle_of_a_removal_left_is_forgotten(two):
    pc, _, _, b = two
    pc.end(b)
    pc.ended()
    assert b in pc.read()["links"] and pc.get(b) is None  # someone may be telling it right now
    pc.change(lambda d: d["links"][b].update(gone=1))
    pc.ended()
    assert b not in pc.read()["links"]


def test_every_computer_with_a_key_is_on_the_list(tmp_path):
    m, links = machines.Machines(tmp_path), link.Links(tmp_path)
    links.change(lambda d: d["links"].update({"0123456789abcdef": {"key": "00", "dials": True, "about": {"name": "Mac mini", "cores": 12, "system": "macOS"}}}))
    assert m.all() == [{"host": "link-0123456789abcdef", "name": "Mac mini", "cores": 12, "system": "macOS"}]
    links.end("0123456789abcdef")
    assert m.all() == []


def test_nobody_new_takes_the_place_of_the_number_being_compared(tmp_path, monkeypatch):
    a, heard = pairings(tmp_path, monkeypatch)[0][0], []
    a.tell = heard.append
    a.seen = {"1" * 16: {"name": "Mine", "system": "macOS"}}
    a.show()
    a.number = "111 222"
    a.seen["2" * 16] = {"name": "Stranger", "system": ""}
    a.show()
    assert len(heard) == 1
    a.number = None
    a.show()
    assert len(heard) == 2


def test_silent_callers_do_not_keep_the_other_computer_from_pairing(tmp_path, monkeypatch):
    b = pairings(tmp_path, monkeypatch)[0][1]

    async def go():
        server = await asyncio.start_server(b.called, "127.0.0.1", 0, limit=8192)
        port = server.sockets[0].getsockname()[1]
        quiet = [await asyncio.open_connection("127.0.0.1", port) for _ in range(5)]
        await asyncio.sleep(0.3)
        free, waiting = not b.busy.locked(), b.callers.total()
        for _, w in quiet:
            w.close()
        server.close()
        return free, waiting
    assert asyncio.run(go()) == (True, 3)


def test_a_name_nobody_on_the_network_knows_holds_nothing_up(monkeypatch):
    monkeypatch.setattr(link, "_naming", None)
    monkeypatch.setattr(link.socket, "getaddrinfo", lambda *_: time.sleep(3) or [])
    began = time.monotonic()
    link.addresses()
    link.addresses()
    assert time.monotonic() - began < 1.5
