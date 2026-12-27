"""Two computers with Shiftbar, connected without SSH: no password, no administrator, nothing to set up.

Pairing (`cswap machines connect` on both, or the button in both apps): they find each other on the local network and agree on a
key (Diffie-Hellman, with the first side's part committed to before the other's is known). Both then show the same six digits,
made from everything that was said. Someone in between would have to guess them, with one try. Only when the person says
on both that the numbers are the same is the key kept.

Afterwards every connection is TLS 1.2 with that key (ECDHE-PSK: both sides prove they have it, and it opens no recorded traffic
later). One side listens, on the local network only, the other dials; a Windows PC dials a Mac, so that neither has to open its
firewall. The dialling side keeps spare connections open, over which the listening one can ask it to run something too. What is
asked for runs as the person, like over SSH: a computer is connected only with another of one's own.
"""

from __future__ import annotations

import asyncio
import collections
import contextlib
import hashlib
import hmac
import ipaddress
import json
import os
import platform
import re
import secrets
import shutil
import socket
import ssl
import struct
import subprocess
import sys
import threading
import time
from pathlib import Path

from claude_swap.exceptions import ClaudeSwitchError, LockError
from claude_swap.fsutil import atomic_write_text
from claude_swap.locking import FileLock

PORTS = (48731, 48733, 48735)  # the line between connected computers; the next where another person of this computer has the first
FIND = 48732  # where computers being connected look for each other
SPARE = 2
MOST = 64  # connections at a time
PEER = re.compile(r"link-([0-9a-f]{16})")
CIPHER = "ECDHE-PSK-CHACHA20-POLY1305"
OPEN, IN, OUT, ERR, END, EXIT, PING, WHY = range(1, 9)
BIG = 1 << 20

# RFC 3526, group 15 (3072 bits), with 2.
PRIME = int(
    "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD"
    "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED"
    "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F"
    "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B"
    "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510"
    "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7"
    "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C"
    "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF", 16)


class Refused(ClaudeSwitchError):
    pass


def host_of(peer: str) -> str:
    return "link-" + peer


def peer_of(host: str) -> str | None:
    m = PEER.fullmatch(host)
    return m[1] if m else None


def near(address: str) -> bool:
    """On this computer or its own network (a private VPN counts), not from the internet."""
    try:
        ip = ipaddress.ip_address(address)
    except ValueError:
        return False
    return ip.version == 4 and (ip.is_private or ip.is_loopback or ip.is_link_local or ip in ipaddress.ip_network("100.64.0.0/10"))


def system() -> str:
    return {"win32": "Windows", "darwin": "macOS"}.get(sys.platform, "Linux")


def computer_name() -> str:
    name = ""
    if sys.platform == "darwin":
        with contextlib.suppress(OSError, subprocess.SubprocessError):
            name = subprocess.run(["scutil", "--get", "ComputerName"], stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=5).stdout
    return tidy(name) or tidy(platform.node().split(".")[0]) or system()


def tidy(name) -> str:
    """A name from elsewhere, fit to be shown."""
    return " ".join("".join(c if c.isprintable() else " " for c in str(name)).split())[:40]


_named: list[str] = []
_naming: threading.Thread | None = None


def _by_name() -> list[str]:
    """What the system says this computer's name stands for. Where nobody on the network answers that, it takes many seconds: then
    what it said before."""
    global _naming

    def ask():
        with contextlib.suppress(OSError):
            _named[:] = [a[4][0] for a in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET, socket.SOCK_DGRAM)]

    if not _naming or not _naming.is_alive():
        _naming = threading.Thread(target=ask, daemon=True)
        _naming.start()
    _naming.join(0.3)
    return list(_named)


def addresses() -> list[str]:
    """This computer's own, on its networks; the one its traffic takes first."""
    found: list[str] = []
    with contextlib.suppress(OSError), socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.connect(("192.0.2.1", 9))  # sends nothing: it only asks which way it would go
        found.append(s.getsockname()[0])
    found += _by_name()
    return [a for a in dict.fromkeys(found) if near(a) and not ipaddress.ip_address(a).is_loopback]


# ---------------------------------------------------------------- who is connected

class Links:
    """links.json: this computer's own name on the line, and each other one's key. Only the person's account can read it."""

    def __init__(self, base: Path):
        self.file = base / "links.json"

    def read(self) -> dict:
        for wait in (0.05, 0.2, None):
            try:
                data = json.loads(self.file.read_text(encoding="utf-8"))
                return data if isinstance(data, dict) else {}
            except FileNotFoundError:
                return {}
            except (OSError, ValueError):
                if wait is None:
                    raise ClaudeSwitchError("the list of connected computers cannot be read") from None
                time.sleep(wait)
        return {}

    def change(self, how) -> dict:
        self.file.parent.mkdir(parents=True, exist_ok=True)
        with FileLock(self.file.with_suffix(".lock")):
            data = self.read()
            before = json.dumps(data)
            data.setdefault("id", secrets.token_hex(8))
            data.setdefault("local", secrets.token_hex(32))
            data.setdefault("links", {})
            how(data)
            if json.dumps(data) != before:
                atomic_write_text(self.file, json.dumps(data, indent=1, ensure_ascii=False))
        return data

    def get(self, peer: str) -> dict | None:
        return living(self.read()).get(peer)

    def forget(self, peer: str) -> None:
        self.change(lambda d: d["links"].pop(peer, None))

    def end(self, peer: str) -> bool:
        """From here on its key opens nothing here; it is kept only until the other computer was told."""
        found = self.get(peer) is not None
        if found:
            self.change(lambda d: d["links"][peer].update(gone=int(time.time())) if peer in d["links"] else None)
        return found

    def ended(self, peer: str | None = None) -> None:
        """Forgets one that was told, or whatever a stop in between left behind."""
        def over(p: str, link: dict) -> bool:
            return "gone" in link and (p == peer or not 0 <= time.time() - link["gone"] < 60)

        if any(over(p, l) for p, l in self.read().get("links", {}).items()):
            self.change(lambda d: d.update(links={p: l for p, l in d["links"].items() if not over(p, l)}))


def living(data: dict) -> dict[str, dict]:
    """The connected computers, without any that is being removed."""
    return {p: l for p, l in data.get("links", {}).items() if "gone" not in l}


# ---------------------------------------------------------------- the line

def _context(server: bool) -> ssl.SSLContext:
    if not getattr(ssl, "HAS_PSK", False):
        raise ClaudeSwitchError("connecting computers needs Python 3.13 or later")
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER if server else ssl.PROTOCOL_TLS_CLIENT)
    ctx.check_hostname, ctx.verify_mode = False, ssl.CERT_NONE  # the key says who it is, on both sides: this suite has no certificate
    ctx.minimum_version = ctx.maximum_version = ssl.TLSVersion.TLSv1_2
    ctx.set_ciphers(CIPHER)
    return ctx


class Line:
    """One connection: frames of a kind, a length and that many bytes."""

    def __init__(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        self.reader, self.writer = reader, writer
        self.lock = asyncio.Lock()
        self.key: str | None = None  # the one it was opened with

    async def send(self, kind: int, data: bytes = b"") -> None:
        self.writer.write(struct.pack(">BI", kind, len(data)) + data)
        await self.writer.drain()

    async def tell(self, **what) -> None:
        await self.send(OPEN, json.dumps(what).encode())

    async def next(self) -> tuple[int, bytes]:
        """(0, b"") once the other side is gone."""
        try:
            kind, size = struct.unpack(">BI", await self.reader.readexactly(5))
            if size > BIG:
                return 0, b""
            return kind, await self.reader.readexactly(size)
        except (asyncio.IncompleteReadError, OSError):
            return 0, b""

    async def ask(self) -> dict:
        kind, data = await self.next()
        try:
            asked = json.loads(data) if kind == OPEN else {}
            return asked if isinstance(asked, dict) else {}
        except ValueError:
            return {}

    def close(self) -> None:
        self.writer.close()


def _awake(sock: socket.socket) -> None:
    """A computer that fell asleep or left is noticed within about a minute."""
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    for name, value in (("TCP_KEEPIDLE", 20), ("TCP_KEEPALIVE", 20), ("TCP_KEEPINTVL", 10), ("TCP_KEEPCNT", 4)):
        if hasattr(socket, name):
            with contextlib.suppress(OSError):
                sock.setsockopt(socket.IPPROTO_TCP, getattr(socket, name), value)


async def dial(address: str, port: int, identity: str, key: bytes) -> Line:
    ctx = _context(server=False)
    ctx.set_psk_client_callback(lambda hint: (identity, key))
    if not near(address):
        raise OSError("not on this network")
    reader, writer = await asyncio.wait_for(asyncio.open_connection(address, port, ssl=ctx, ssl_handshake_timeout=8, limit=BIG), 10)
    _awake(writer.get_extra_info("socket"))
    return Line(reader, writer)


async def welcome(sock: socket.socket, keys) -> tuple[Line, str] | None:
    """The TLS side of an accepted connection, and who it is; None for whoever does not have a key."""
    said: list[str] = []

    def key_for(identity: str | None) -> bytes:
        found = keys(identity or "")
        said[:] = [identity or ""] if found else []
        return found or b""

    ctx = _context(server=True)
    ctx.set_psk_server_callback(key_for)
    loop = asyncio.get_running_loop()
    reader = asyncio.StreamReader(limit=BIG)
    protocol = asyncio.StreamReaderProtocol(reader)
    try:
        transport, _ = await loop.connect_accepted_socket(lambda: protocol, sock, ssl=ctx, ssl_handshake_timeout=8)
    except (OSError, asyncio.TimeoutError):
        sock.close()
        return None
    line = Line(reader, asyncio.StreamWriter(transport, protocol, reader, loop))
    if not said:
        line.close()
        return None
    _awake(transport.get_extra_info("socket"))
    return line, said[0]


# ---------------------------------------------------------------- running what is asked for

def shell() -> str | None:
    """A POSIX shell: on Windows the one that comes with Git."""
    if sys.platform != "win32":
        return "/bin/sh"
    git = shutil.which("git")
    if not git:
        return None
    # Its input is never ours: a program that starts while another thread waits for ours would wait as well.
    with contextlib.suppress(OSError, subprocess.SubprocessError):
        core = Path(subprocess.run([git, "--exec-path"], stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=10, creationflags=subprocess.CREATE_NO_WINDOW).stdout.strip())
        for up in core.parents:
            if (up / "bin" / "sh.exe").is_file() and (up / "usr" / "bin").is_dir():
                return str(up / "bin" / "sh.exe")
    return None


def _environment() -> dict:
    """The person's own, without what this program or an agent added for itself."""
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("SHIFTBAR_", "CLAUDE", "CODEX_", "ANTIGRAVITY_", "GROK_", "_PYI", "PYTHON", "RESOURCEPATH"))}
    if sys.platform != "win32":
        env["PATH"] = os.pathsep.join(dict.fromkeys([*env.get("PATH", "/usr/bin:/bin:/usr/sbin:/sbin").split(os.pathsep), "/usr/local/bin", "/opt/homebrew/bin"]))
    return env


class _Awake:
    """While a check of another computer runs here, this one does not fall asleep (macOS: caffeinate, in the script itself)."""

    running = 0

    def __enter__(self):
        _Awake.running += 1
        self._tell()

    def __exit__(self, *_):
        _Awake.running -= 1
        self._tell()

    @staticmethod
    def _tell():
        if sys.platform == "win32":
            import ctypes

            ctypes.windll.kernel32.SetThreadExecutionState(ctypes.c_uint(0x80000000 | (1 if _Awake.running else 0)))


async def run_here(line: Line, asked: dict) -> None:
    """Runs a command for the other computer and passes its input and output along. When the other one goes, so does it."""
    sh = await asyncio.to_thread(shell)
    if not sh:
        await line.send(WHY, b"it has no Git; install it there first")
        return
    win = sys.platform == "win32"
    suspended = 0x4  # Windows: it starts only once it is in its job, so nothing it starts is ever outside
    proc = await asyncio.create_subprocess_exec(
        sh, "-c", str(asked.get("cmd") or ""), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, cwd=Path.home(), env=_environment(),
        **({"creationflags": subprocess.CREATE_NO_WINDOW | subprocess.BELOW_NORMAL_PRIORITY_CLASS | suspended} if win else {"start_new_session": True}))
    job = None
    if win:
        import ctypes

        from claude_swap.turns import job_of

        handle = int(proc._transport.get_extra_info("subprocess")._handle)
        job = job_of(handle)
        ctypes.windll.ntdll.NtResumeProcess(ctypes.c_void_p(handle))

    async def feed():
        try:
            while True:
                kind, data = await line.next()
                if kind == IN:
                    proc.stdin.write(data)
                    await proc.stdin.drain()
                elif kind == END:
                    proc.stdin.close()
                elif kind == 0:
                    return
        except (OSError, ValueError):  # it reads no more
            while (await line.next())[0]:
                pass

    sent = [0, 0]  # frames passed on; how many are on their way

    async def pass_on(stream, kind):
        while data := await stream.read(65536):
            sent[1] += 1
            try:
                await line.send(kind, data)
            finally:
                sent[0], sent[1] = sent[0] + 1, sent[1] - 1

    async def alive():
        """Ends when the other computer is gone, also while it is not read from (a command that takes no input)."""
        with contextlib.suppress(OSError):
            while not line.writer.is_closing():
                await asyncio.sleep(5)
                await line.send(PING)

    listening = asyncio.create_task(feed())
    telling = [asyncio.create_task(pass_on(proc.stdout, OUT)), asyncio.create_task(pass_on(proc.stderr, ERR))]
    ended, living = asyncio.create_task(proc.wait()), asyncio.create_task(alive())
    try:
        with _Awake() if asked.get("awake") else contextlib.nullcontext():
            await asyncio.wait([listening, living, ended], return_when=asyncio.FIRST_COMPLETED)
            if not ended.done():  # the other side is gone: the script's own end first, then the hard one
                with contextlib.suppress(OSError):
                    proc.stdin.close()
                await asyncio.wait([ended], timeout=8)
                return
            while True:  # all it said is passed on, however slow the line; something it left behind may still hold them, though
                before = sent[0]
                left = (await asyncio.wait(telling, timeout=3))[1]
                if not left or living.done() or sent[0] == before and not sent[1]:
                    break
            with contextlib.suppress(OSError):
                await line.send(EXIT, struct.pack(">i", proc.returncode if proc.returncode >= 0 else 128 - proc.returncode))
    finally:
        for task in (listening, living, *telling):
            task.cancel()
        await _end(proc, job)


async def _end(proc, job) -> None:
    if sys.platform == "win32":
        if job:
            import ctypes

            ctypes.windll.kernel32.CloseHandle(ctypes.c_void_p(job))  # with it goes whatever it started
        if proc.returncode is None:
            with contextlib.suppress(OSError):
                proc.kill()
    elif proc.returncode is None:
        import signal

        for sign, wait in ((signal.SIGTERM, 5), (signal.SIGKILL, 2)):
            with contextlib.suppress(OSError):
                os.killpg(proc.pid, sign)
            with contextlib.suppress(asyncio.TimeoutError):
                await asyncio.wait_for(proc.wait(), wait)
                break


# ---------------------------------------------------------------- the service: runs while Shiftbar does (`cswap machines watch`)

class Service:
    def __init__(self, links: Links, forgotten=lambda peer: None):
        self.links, self.forgotten = links, forgotten
        self.spare: dict[str, collections.deque[Line]] = collections.defaultdict(collections.deque)
        self.came: dict[str, asyncio.Event] = collections.defaultdict(asyncio.Event)
        self.tasks: set[asyncio.Task] = set()
        self.diallers: dict[str, list[asyncio.Task]] = {}
        self.listeners: list = []
        self.open = 0
        self.places: dict[str, str] = {}  # where each connected computer last came from
        self.met: collections.Counter = collections.Counter()  # connections of other computers that have not shown their key yet
        self.at_work: dict[str, set[asyncio.Task]] = collections.defaultdict(set)
        self.keys: dict[str, str] = {}

    def start(self) -> threading.Thread:
        """In a thread of its own, for as long as the process."""
        thread = threading.Thread(target=lambda: asyncio.run(self.run()), daemon=True, name="links")
        thread.start()
        return thread

    def _task(self, what) -> asyncio.Task:
        task = asyncio.create_task(what)
        self.tasks.add(task)

        def done(t):
            self.tasks.discard(t)
            if not t.cancelled() and (wrong := t.exception()) and not isinstance(wrong, (OSError, asyncio.TimeoutError)):
                print(f"links: {type(wrong).__name__}", file=sys.stderr, flush=True)
        task.add_done_callback(done)
        return task

    async def run(self) -> None:
        try:
            while True:
                try:
                    self.links.ended()
                    self.follow(self.links.read())
                except (ClaudeSwitchError, OSError):
                    pass
                await asyncio.sleep(2)
        finally:
            self.stop()

    def stop(self) -> None:
        for task in [*self.tasks, *(t for ts in self.diallers.values() for t in ts)]:
            task.cancel()
        for each in self.listeners:
            each.close()
        self.listeners = []

    def follow(self, data: dict) -> None:
        """Listens while someone dials here, and dials whom this computer dials."""
        links = living(data)
        for gone in set(self.diallers) - {p for p, l in links.items() if l.get("dials")}:
            for task in self.diallers.pop(gone):
                task.cancel()
        # Removed, or connected anew under another key: whatever still goes on with it ends.
        for gone in [p for p in {*self.spare, *self.at_work, *self.diallers} if p not in links or self.keys.get(p, links[p]["key"]) != links[p]["key"]]:
            if gone in links or gone not in data.get("links", {}):  # while it is being removed, one of these tells it so
                for line in self.spare.pop(gone, ()):
                    line.close()
            for task in [*self.at_work.pop(gone, ()), *self.diallers.pop(gone, ())]:
                task.cancel()
        self.keys = {p: l["key"] for p, l in links.items()}
        self.places = {p: a for p, a in self.places.items() if p in links}
        for peer, link in links.items():
            if link.get("dials") and peer not in self.diallers:
                self.diallers[peer] = [self._task(self.stand_by(peer)) for _ in range(SPARE)]
        listens = any(not l.get("dials") for l in links.values())
        if listens and not self.listeners:
            self.listen()
        elif not listens and self.listeners:
            for each in self.listeners:
                each.close()
            self.listeners = []

    # ---- listening ----

    def listen(self) -> None:
        for port in PORTS:
            sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                if sys.platform == "win32":
                    sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                else:
                    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                sock.bind(("0.0.0.0", port))
                sock.listen(32)
                sock.setblocking(False)
            except OSError:
                sock.close()
                continue
            found = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)  # answers "where are you now?", see `seek`
            try:
                found.bind(("0.0.0.0", port))
                found.setblocking(False)
            except OSError:
                found.close()
                found = None
            try:
                self.links.change(lambda d: d.update(port=port))
            except BaseException:  # tried again at the next look
                sock.close()
                if found:
                    found.close()
                raise
            self.listeners = [sock, *([found] if found else [])]
            self._task(self.accept(sock))
            if found:
                self._task(self.answer(found, port))
            return

    async def accept(self, listener: socket.socket) -> None:
        loop = asyncio.get_running_loop()
        while listener in self.listeners:
            try:
                sock, address = await loop.sock_accept(listener)
            except OSError:
                if listener not in self.listeners or listener.fileno() < 0:
                    return
                await asyncio.sleep(0.5)
                continue
            here = ipaddress.ip_address(address[0]).is_loopback
            crowd = self.met["here"] >= 32 if here else self.met[address[0]] >= 6 or self.met.total() - self.met["here"] >= 24 and address[0] not in self.places.values()
            if not near(address[0]) or crowd or self.open >= (2 * MOST if here else MOST):
                sock.close()
                continue
            self._task(self.greet(sock, address[0]))

    async def greet(self, sock: socket.socket, address: str) -> None:
        here = ipaddress.ip_address(address).is_loopback
        who = "here" if here else address
        self.met[who] += 1
        try:
            met = await self.known(sock, here)
        finally:
            self.met[who] -= 1
            self.met += collections.Counter()  # forgets those at none
        if not met:
            return
        line, who = met
        if not here:
            self.places[who] = address  # strangers cannot take its place
        self.open += 1
        try:
            asked = await asyncio.wait_for(line.ask(), 10)
            if who == "local":
                await self.between(line, asked)
            elif asked.get("spare"):
                await self.keep(who, line)
            else:
                await self.serve(who, line, asked)
        finally:
            self.open -= 1
            line.close()

    async def known(self, sock: socket.socket, here: bool) -> tuple[Line, str] | None:
        try:
            data = self.links.read()
        except ClaudeSwitchError:
            sock.close()
            return None

        links = living(data)

        def key(identity: str) -> bytes | None:
            if identity == "local":
                return bytes.fromhex(data["local"]) if here and data.get("local") else None
            link = links.get(identity)
            return bytes.fromhex(link["key"]) if link and not link.get("dials") else None

        met = await welcome(sock, key)
        if met and met[1] in links:
            met[0].key = links[met[1]]["key"]
        return met

    async def keep(self, peer: str, line: Line) -> None:
        """A connection the other computer holds ready, asked now and then whether it is still there."""
        line.taken = asyncio.Event()
        self.spare[peer].append(line)
        self.came[peer].set()
        try:
            while not line.taken.is_set():
                async with line.lock:
                    if line.taken.is_set():
                        break
                    await line.send(PING)
                    if (await asyncio.wait_for(line.next(), 10))[0] != PING:
                        return
                with contextlib.suppress(asyncio.TimeoutError):
                    await asyncio.wait_for(line.taken.wait(), 15)
            await line.over.wait()
        except (OSError, asyncio.TimeoutError):
            pass
        finally:
            with contextlib.suppress(ValueError):
                self.spare[peer].remove(line)

    async def take(self, peer: str, wait: float = 6) -> Line | None:
        until = time.monotonic() + wait
        while (left := until - time.monotonic()) > 0:
            while self.spare[peer]:
                line = self.spare[peer].popleft()
                async with line.lock:
                    line.over = asyncio.Event()
                    line.taken.set()
                if not line.reader.at_eof() and not line.writer.is_closing():
                    return line
                line.over.set()
            self.came[peer].clear()
            with contextlib.suppress(asyncio.TimeoutError):
                await asyncio.wait_for(self.came[peer].wait(), left)
        return None

    async def between(self, line: Line, asked: dict) -> None:
        """A program here wants a computer that dials: over one of the connections that one holds ready."""
        peer = str(asked.get("to"))
        other = await self.take(peer) if peer in self.links.read().get("links", {}) else None
        if not other:
            await line.send(WHY, b"it is not connected right now")
            return
        try:
            await other.tell(**{k: v for k, v in asked.items() if k != "to"})

            async def pour(a: Line, b: Line):
                with contextlib.suppress(OSError):
                    while (frame := await a.next())[0]:
                        await b.send(*frame)

            ways = [asyncio.create_task(pour(line, other)), asyncio.create_task(pour(other, line))]
            await asyncio.wait(ways, return_when=asyncio.FIRST_COMPLETED)
            for way in ways:
                way.cancel()
        finally:
            other.over.set()
            other.close()

    async def serve(self, peer: str, line: Line, asked: dict) -> None:
        now = self.links.get(peer)
        if not now or now["key"] != line.key:  # removed since this connection was opened
            return
        if asked.get("forget"):
            self.links.forget(peer)
            self.forgotten(peer)
            await line.send(EXIT, struct.pack(">i", 0))
        elif isinstance(asked.get("cmd"), str):
            task = asyncio.create_task(run_here(line, asked))
            self.at_work[peer].add(task)
            try:
                await asyncio.wait([task])
                if not task.cancelled() and (wrong := task.exception()):
                    raise wrong
            finally:
                task.cancel()
                self.at_work[peer].discard(task)

    async def answer(self, sock: socket.socket, port: int) -> None:
        """Tells a connected computer that looks for this one where it is. Whoever asks shows that it has the key, and so does the
        answer; to everyone else both are noise that is another each time."""
        loop = asyncio.get_running_loop()
        while sock in self.listeners:
            try:
                data, address = await loop.sock_recvfrom(sock, 512)
                asked, known = json.loads(data), self.links.read()
                once = asked.get("seek")
                if not near(address[0]) or not isinstance(once, str) or len(once) != 32:
                    continue
                for link in living(known).values():
                    if _same(asked.get("by"), _sign(link["key"], "seek", once)):
                        await loop.sock_sendto(sock, json.dumps({"here": once, "port": port, "by": _sign(link["key"], "here", once, port)}).encode(), address)
            except (ValueError, AttributeError, TypeError, ClaudeSwitchError):
                continue
            except OSError:
                if sock.fileno() < 0:
                    return
                await asyncio.sleep(0.5)

    # ---- dialling ----

    async def stand_by(self, peer: str) -> None:
        """Holds one connection ready for the other computer to use; the next one as soon as it does."""
        pause = 2
        while True:
            line = None
            try:
                line = await call(self.links, peer)
                await line.tell(spare=True)
                while True:
                    kind, data = await asyncio.wait_for(line.next(), 60)
                    if kind == PING:
                        pause = 2
                        await line.send(PING)
                    elif kind == OPEN:
                        self._task(self.do(peer, line, json.loads(data)))
                        line = None
                        break
                    else:
                        break
            except Exception:  # noqa: BLE001 - whatever came, the next one is held ready all the same
                pass
            finally:
                if line:
                    line.close()
            if line:
                await asyncio.sleep(pause)
                pause = min(30, pause * 2)

    async def do(self, peer: str, line: Line, asked: dict) -> None:
        try:
            await self.serve(peer, line, asked)
        finally:
            line.close()


# ---------------------------------------------------------------- reaching a connected computer

async def call(links: Links, peer: str) -> Line:
    """A connection to a computer this one dials; where its address is another by now, it is looked for."""
    data = links.read()
    link = data.get("links", {}).get(peer)
    if not link:
        raise Refused("it is no longer connected")
    key = bytes.fromhex(link["key"])

    async def there(address: str, port: int) -> Line:
        line = await dial(address, port, data["id"], key)
        line.key = link["key"]
        return line

    try:
        return await there(link["address"], link["port"])
    except (OSError, asyncio.TimeoutError) as wrong:
        places = await seek(link["key"])
        for address, port in places:
            if (address, port) == (link["address"], link["port"]):
                continue
            with contextlib.suppress(OSError, asyncio.TimeoutError):
                line = await there(address, port)
                links.change(lambda d: d["links"].get(peer, {}).update(address=address, port=port) if peer in d["links"] else None)
                return line
        raise OSError("it did not answer") from wrong


def _callers() -> list[socket.socket]:
    """One socket for each network this computer is on: a broadcast leaves by one of them only."""
    out = []
    for address in ["", *addresses()]:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
            sock.bind((address, 0))
            sock.setblocking(False)
            out.append(sock)
        except OSError:
            sock.close()
    return out


def _sign(key: str, *what) -> str:
    return hmac.new(bytes.fromhex(key), "|".join(["shiftbar", *map(str, what)]).encode(), "sha256").hexdigest()


async def seek(key: str, wait: float = 1.5) -> list[tuple[str, int]]:
    """Where the computer that has this key says it is."""
    loop, found, once = asyncio.get_running_loop(), [], secrets.token_hex(16)
    socks = await asyncio.to_thread(_callers)

    async def hear(sock):
        while True:
            try:
                data, address = await loop.sock_recvfrom(sock, 512)
                said = json.loads(data)
                port = said.get("port")
                if isinstance(port, int) and 0 < port < 65536 and near(address[0]) and len(found) < 4 and _same(said.get("by"), _sign(key, "here", once, port)):
                    found.append((address[0], said["port"]))
            except (ValueError, AttributeError):
                continue
            except OSError:
                await asyncio.sleep(0.2)

    hearing = [asyncio.create_task(hear(s)) for s in socks]
    try:
        for _ in range(3):
            for sock in socks:
                for port in PORTS:
                    with contextlib.suppress(OSError):
                        await loop.sock_sendto(sock, json.dumps({"seek": once, "by": _sign(key, "seek", once)}).encode(), ("255.255.255.255", port))
            await asyncio.sleep(wait / 3)
            if found:
                break
    finally:
        for task in hearing:
            task.cancel()
        await asyncio.gather(*hearing, return_exceptions=True)
        for sock in socks:
            sock.close()
    return list(dict.fromkeys(found))


async def _reached(links: Links, peer: str, asked: dict) -> Line:
    data = links.read()
    link = data.get("links", {}).get(peer)
    if not link:
        raise Refused("it is no longer connected")
    if link.get("dials"):
        line = await call(links, peer)
        await line.tell(**asked)
        return line
    try:
        line = await dial("127.0.0.1", data.get("port") or PORTS[0], "local", bytes.fromhex(data["local"]))
    except (OSError, asyncio.TimeoutError) as wrong:
        raise Refused("Shiftbar is not running on this computer") from wrong
    await line.tell(to=peer, **asked)
    return line


async def _reach(links: Links, peer: str, cmd: str, awake: bool) -> int:
    if not links.get(peer):
        raise Refused("it is no longer connected")
    line = await _reached(links, peer, {"cmd": cmd, "awake": awake})
    loop = asyncio.get_running_loop()

    async def send(kind, data=b""):
        with contextlib.suppress(OSError):
            await line.send(kind, data)

    def read():
        while True:
            try:
                data = os.read(0, 65536)
            except OSError:
                data = b""
            try:
                asyncio.run_coroutine_threadsafe(send(IN, data) if data else send(END), loop).result()
            except RuntimeError:  # over
                return
            if not data:
                return

    if sys.platform == "win32":
        import msvcrt

        for n in (0, 1, 2):
            msvcrt.setmode(n, os.O_BINARY)
    threading.Thread(target=read, daemon=True).start()

    def write(fd: int, data: bytes) -> None:
        while data:
            data = data[os.write(fd, data):]

    while True:
        kind, data = await line.next()
        if kind in (OUT, ERR):
            await asyncio.to_thread(write, 1 if kind == OUT else 2, data)
        elif kind == EXIT:
            return struct.unpack(">i", data)[0]
        elif kind == WHY:
            print(tidy_line(data), file=sys.stderr, flush=True)
            return 255
        elif kind == PING:
            continue
        elif kind == 0:
            print("the connection ended", file=sys.stderr, flush=True)
            return 255


def tidy_line(data: bytes) -> str:
    return "".join(c if c.isprintable() else " " for c in data.decode("utf-8", "replace"))[:200]


def reach(base: Path, host: str, cmd: str, awake: bool = False) -> int:
    """As `ssh host cmd`, for a connected computer."""
    try:
        return asyncio.run(_reach(Links(base), peer_of(host) or "", cmd, awake))
    except KeyboardInterrupt:
        return 130
    except (OSError, asyncio.TimeoutError, ClaudeSwitchError) as why:
        print(str(why) or "it did not answer", file=sys.stderr, flush=True)
        return 255


def forget(base: Path, host: str, last: str | None = None) -> bool:
    """Ends the connection on both computers, here first: nothing the other one does or leaves undone keeps it. `last` is run there
    before it is told. False when that did not work."""
    links, peer = Links(base), peer_of(host) or ""
    links.end(peer)

    async def tell(wait: float, **what) -> bool:
        async def go() -> bool:
            line = await _reached(links, peer, what)
            try:
                while (frame := await line.next())[0] not in (0, EXIT):
                    pass
                return frame == (EXIT, bytes(4))
            finally:
                line.close()
        try:
            return await asyncio.wait_for(go(), wait)
        except (OSError, asyncio.TimeoutError, ClaudeSwitchError):
            return False

    async def both() -> bool:
        done = last is None or await tell(20, cmd=last)
        return await tell(10, forget=True) and done

    try:
        return asyncio.run(both())
    finally:
        links.ended(peer)


# ---------------------------------------------------------------- pairing

def _dh() -> tuple[int, bytes]:
    secret = secrets.randbits(512) | 1 << 511
    return secret, pow(2, secret, PRIME).to_bytes(384, "big")


def _agree(secret: int, theirs: bytes, said: list[bytes]) -> tuple[str, bytes, bytes]:
    """(the six digits, the key, what proves a yes) from the shared secret and every byte exchanged."""
    y = int.from_bytes(theirs, "big")
    if len(theirs) != 384 or not 1 < y < PRIME - 1:
        raise Refused("that computer said something it should not")
    all_said = hashlib.sha256(b"shiftbar link 1" + b"".join(len(m).to_bytes(4, "big") + m for m in said)).digest()
    root = hmac.digest(all_said, pow(y, secret, PRIME).to_bytes(384, "big"), "sha256")
    of = lambda what: hmac.digest(root, what, "sha256")
    digits = f"{int.from_bytes(of(b'number'), 'big') % 10**6:06d}"
    return f"{digits[:3]} {digits[3:]}", of(b"key"), of(b"yes")


def _promise(third: bytes) -> str:
    """Of the very bytes sent later, which the number is made of: were it only of their meaning, spaces could be tried until two
    numbers match."""
    return hashlib.sha256(b"shiftbar promise" + third).hexdigest()


def _same(a, b: str) -> bool:
    return isinstance(a, str) and hmac.compare_digest(a.encode(), b.encode())


async def _hear(reader: asyncio.StreamReader, wait: float = 10) -> tuple[dict, bytes]:
    raw = await asyncio.wait_for(reader.readuntil(b"\n"), wait)
    try:
        said = json.loads(raw)
    except ValueError:
        said = None
    if not isinstance(said, dict):
        raise Refused("that computer said something it should not")
    return said, raw


class Pairing:
    """Looks for computers being connected at this moment and agrees on a key with one. `tell` hears what happens."""


    GUESSES = 4
    LISTEN_AFTER = 8  # a PC listens only when nobody was found: Windows then asks whether it may

    def __init__(self, links: Links, tell, find: int = FIND):
        self.links, self.tell, self.find = links, tell, find
        data = links.change(lambda d: None)
        self.id, self.name = data["id"], computer_name()
        self.seen: dict[str, dict] = {}
        self.want: str | None = None
        self.port = 0
        self.typed: str | None = None
        self.busy = asyncio.Lock()
        self.callers: collections.Counter = collections.Counter()  # that have not said anything yet
        self.verdict: asyncio.Future | None = None
        self.done = asyncio.Event()
        self.tries, self.over = 0, False
        self.number: str | None = None  # the one that shows now
        self.shown: list = []
        self.sockets: list[socket.socket] = []
        self.server = None
        self.tasks: list[asyncio.Task] = []

    # ---- finding each other ----

    def _here(self, say: bool) -> bytes:
        return json.dumps({"shiftbar": 1, "id": self.id, "name": self.name, "system": system(), "port": self.port, "want": self.want, **({"say": 1} if say else {})}).encode()

    async def run(self, limit: float = 600) -> bool:
        """True once connected."""
        known = [x for k, v in living(self.links.read()).items() for x in (k, v.get("address")) if x]
        self.tell({"looking": {"name": self.name, "at": addresses()[:2], "known": known}})
        self.sockets = await asyncio.to_thread(_callers)
        self.tasks = [asyncio.create_task(self.hear(s)) for s in self.sockets]
        if sys.platform != "win32":
            await self.listen()
        self.tasks.append(asyncio.create_task(self.look()))
        try:
            await asyncio.wait_for(self.done.wait(), limit)
            return not self.over
        except asyncio.TimeoutError:
            self.tell({"failed": "No computer was connected in ten minutes."})
            return False
        finally:
            for task in self.tasks:
                task.cancel()
            await asyncio.gather(*self.tasks, return_exceptions=True)
            for sock in self.sockets:
                sock.close()
            if self.server:
                self.server.close()

    async def listen(self) -> None:
        if self.port:
            return
        try:
            self.server = await asyncio.start_server(self.called, "0.0.0.0", 0, limit=8192)
            self.port = self.server.sockets[0].getsockname()[1]
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
            sock.setblocking(False)
            try:
                sock.bind(("0.0.0.0", self.find))
            except OSError:
                sock.close()
                return
            self.sockets.append(sock)
            self.tasks.append(asyncio.create_task(self.hear(sock)))
        except OSError:
            pass

    async def look(self) -> None:
        loop, began = asyncio.get_running_loop(), time.monotonic()
        while True:
            for sock in self.sockets:
                for to in ["255.255.255.255", *([self.typed] if self.typed else [])]:
                    with contextlib.suppress(OSError):
                        await loop.sock_sendto(sock, self._here(True), (to, self.find))
            now = time.monotonic()
            self.seen = {k: v for k, v in self.seen.items() if now - v["at"] < 6}
            self.show()
            if not self.port and not self.seen and now - began > self.LISTEN_AFTER:
                await self.listen()
            for peer, v in list(self.seen.items()):
                if peer == self.want or v["want"] == self.id:
                    if self._mine_to_dial(peer, v) and not self.busy.locked():
                        self.tasks.append(asyncio.create_task(self.calls(peer, v)))
                        break
            await asyncio.sleep(1)

    def _mine_to_dial(self, peer: str, v: dict) -> bool:
        if not v["port"]:
            return False
        return not self.port or (system() != "Windows", self.id) < (v["system"] != "Windows", peer)

    def show(self) -> None:
        if self.number:  # the person is comparing it: nobody new takes its place
            return
        found = [{"id": k, "name": v["name"], "system": v["system"], "at": v.get("address")} for k, v in sorted(self.seen.items(), key=lambda x: (x[1]["name"], x[0]))]
        if found != self.shown:
            self.shown = found
            self.tell({"found": found})

    async def hear(self, sock: socket.socket) -> None:
        loop = asyncio.get_running_loop()
        while True:
            try:
                data, address = await loop.sock_recvfrom(sock, 1024)
                said = json.loads(data)
                peer, port, want = said.get("id"), said.get("port"), said.get("want")
            except (ValueError, AttributeError):
                continue
            except OSError:  # Windows tells of an unreachable port here
                await asyncio.sleep(0.1)
                continue
            if said.get("shiftbar") != 1 or not isinstance(peer, str) or not re.fullmatch("[0-9a-f]{16}", peer) or peer == self.id or not near(address[0]):
                continue
            if peer not in self.seen and len(self.seen) >= 20:
                continue
            new = peer not in self.seen
            self.seen[peer] = {"name": tidy(said.get("name")) or "A computer", "system": said.get("system") if said.get("system") in ("Windows", "macOS", "Linux") else "",
                               "address": address[0], "port": port if isinstance(port, int) and 0 < port < 65536 else 0, "want": want, "at": time.monotonic()}
            if new:  # anything else shows at the next look, however often it is said
                self.show()
            if said.get("say"):
                with contextlib.suppress(OSError):
                    await loop.sock_sendto(sock, self._here(False), address)

    # ---- agreeing ----

    def pick(self, peer: str) -> None:
        self.want = peer

    def answer(self, yes: bool, number: str | None = None) -> None:
        """A yes is to the number the person saw: should another connection have taken its place since, it is to nothing."""
        if self.verdict and not self.verdict.done() and (not yes or number == self.number):
            self.verdict.set_result(yes)

    def _me(self) -> dict:
        return {"v": 1, "id": self.id, "name": self.name, "system": system(), "cores": os.cpu_count() or 1, "git": bool(shell() if sys.platform == "win32" else shutil.which("git"))}

    async def calls(self, peer: str, v: dict) -> None:
        if self.busy.locked():
            return
        async with self.busy:
            tried = False
            try:
                reader, writer = await asyncio.wait_for(asyncio.open_connection(v["address"], v["port"], limit=8192), 5)
            except (OSError, asyncio.TimeoutError):
                return  # tried again while it is wanted
            try:
                secret, pub = _dh()
                third = json.dumps({"pub": pub.hex(), "nonce": secrets.token_hex(32)}).encode() + b"\n"
                me = await asyncio.to_thread(self._me)
                first = json.dumps({**me, "promise": _promise(third)}).encode() + b"\n"
                writer.write(first)
                await writer.drain()
                other, second = await _hear(reader)
                tried = True
                writer.write(third)
                await writer.drain()
                if other.get("id") != peer:
                    raise Refused("that computer said something it should not")
                await self.settle(reader, writer, other, _agree(secret, bytes.fromhex(str(other.get("pub"))), [first, second, third]), True, v["address"], other.get("link"))
            except Exception as why:  # noqa: BLE001 - whatever it sent, the person is told that it ended
                self.fail(why, tried)
            finally:
                writer.close()

    async def called(self, reader, writer) -> None:
        address = writer.get_extra_info("peername")[0]
        if self.busy.locked() or not near(address) or self.done.is_set() or self.callers[address] >= 3 or self.callers.total() >= 24:
            writer.close()
            return
        self.callers[address] += 1
        try:
            other, first = await _hear(reader)
        except (OSError, ValueError, asyncio.TimeoutError, asyncio.IncompleteReadError, asyncio.LimitOverrunError, Refused):
            writer.close()
            return
        finally:
            self.callers[address] -= 1
        if self.busy.locked() or self.done.is_set():
            writer.close()
            return
        async with self.busy:
            met = tried = False
            try:
                if not re.fullmatch("[0-9a-f]{16}", str(other.get("id"))) or other["id"] == self.id:
                    return
                secret, pub = _dh()
                me = await asyncio.to_thread(self._me)
                second = json.dumps({**me, "link": PORTS[0], "pub": pub.hex(), "nonce": secrets.token_hex(32)}).encode() + b"\n"
                writer.write(second)
                await writer.drain()
                tried = True
                opened, third = await _hear(reader)
                if not _same(other.get("promise"), _promise(third)):
                    raise Refused("that computer said something it should not")
                theirs = bytes.fromhex(str(opened.get("pub")))
                met = True
                await self.settle(reader, writer, other, _agree(secret, theirs, [first, second, third]), False, address, None)
            except Exception as why:  # noqa: BLE001
                self.fail(why, tried, quiet=not met)
            finally:
                writer.close()

    def fail(self, why: Exception, tried: bool, quiet: bool = False) -> None:
        """`tried`: it had what it needs to know the number, so this was one guess in a million. A few are bad luck; more are
        somebody guessing, and it ends."""
        self.tries += tried
        if self.tries >= self.GUESSES:
            self.over = True
            self.done.set()
            self.tell({"failed": "Something on this network keeps breaking in. Try again on a network you trust."})
            return
        if quiet:
            return
        self.want = None
        self.tell({"failed": str(why) if isinstance(why, Refused) else "The other computer stopped. Try again."})

    async def settle(self, reader, writer, other: dict, agreed, dials: bool, address: str, port) -> None:
        """Shows the number, and keeps the key once the person said on both computers that it is the same."""
        number, key, proof = agreed
        name = tidy(other.get("name")) or "A computer"
        self.verdict, self.number = asyncio.get_running_loop().create_future(), number
        self.tell({"number": number, "name": name})
        heard = asyncio.create_task(_hear(reader, 180))
        try:
            await asyncio.wait([heard, self.verdict], timeout=180, return_when=asyncio.FIRST_COMPLETED)
            if heard.done() and heard.exception():
                raise Refused(f"{name} did not agree.")
            if not self.verdict.done():
                await asyncio.wait([self.verdict], timeout=180)
            if not self.verdict.done() or not self.verdict.result():
                raise Refused("Not connected.")
            mine, theirs = (b"dials", b"listens") if dials else (b"listens", b"dials")
            writer.write(json.dumps({"yes": hmac.new(proof, mine, "sha256").hexdigest()}).encode() + b"\n")
            await writer.drain()
            if not heard.done():
                self.tell({"waiting": name})
            try:
                said, _ = await heard
            except (OSError, asyncio.TimeoutError, asyncio.IncompleteReadError):
                raise Refused(f"{name} did not agree.") from None
            if not _same(said.get("yes"), hmac.new(proof, theirs, "sha256").hexdigest()):
                raise Refused("The numbers did not match.")
        finally:
            heard.cancel()
            self.verdict = self.number = None
        cores = other.get("cores")
        about = {"name": name, "system": other.get("system") if other.get("system") in ("Windows", "macOS", "Linux") else "", "cores": cores if isinstance(cores, int) and 0 < cores < 4096 else 1}
        link = {"key": key.hex(), "dials": dials, "address": address, "port": port if isinstance(port, int) and 0 < port < 65536 else PORTS[0], "about": about}
        self.links.change(lambda d: d["links"].update({other["id"]: link}))
        self.tell({"done": {"id": other["id"], **about, "git": other.get("git") is not False}})
        self.done.set()


def pair(base: Path, tell, commands) -> bool:
    """`commands`: lines of JSON as they come, None at the end (then it stops)."""
    async def go() -> bool:
        pairing, loop = Pairing(Links(base), tell), asyncio.get_running_loop()
        running = asyncio.create_task(pairing.run())

        def obey(said):
            if said is None:
                running.cancel()
            elif isinstance(said.get("pick"), str):
                pairing.pick(said["pick"])
            elif isinstance(said.get("yes"), bool):
                pairing.answer(said["yes"], said.get("number"))
            elif isinstance(said.get("at"), str) and near(said["at"].strip()):
                pairing.typed = said["at"].strip()

        def read():
            for said in commands:
                with contextlib.suppress(RuntimeError):
                    loop.call_soon_threadsafe(obey, said)
            with contextlib.suppress(RuntimeError):
                loop.call_soon_threadsafe(obey, None)

        threading.Thread(target=read, daemon=True).start()
        try:
            return await running
        except asyncio.CancelledError:
            return pairing.done.is_set()

    try:
        return asyncio.run(go())
    except (KeyboardInterrupt, LockError):
        return False
