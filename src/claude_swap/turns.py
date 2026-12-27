"""`cswap check`: heavy commands take turns, so several agents on one computer do not slow each other down.

Each check is given a share of the processor (CHECK_JOBS), waits when the shares are out or memory is short, runs at low
priority in the caller's folder, and passes its output and exit code through. The queue is a folder of small records, one
per check, that Shiftbar's agents column reads; a record whose process is gone counts as finished. Nothing runs in the
background: with no checks there is no process.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import re
import shlex
import shutil
import signal
import subprocess
import sys
import threading
import time
import uuid
from pathlib import Path

from claude_swap.exceptions import ClaudeSwitchError, LockError
from claude_swap.fsutil import atomic_write_text, replace_with_retry
from claude_swap.locking import FileLock

NESTED = "SHIFTBAR_CHECK"  # set inside a check: one it starts itself runs at once, on its share
SESSION_VARS = (("claude", "CLAUDE_CODE_SESSION_ID"), ("codex", "CODEX_THREAD_ID"), ("agy", "ANTIGRAVITY_ROOT_CONVERSATION_ID"),
                ("agy", "ANTIGRAVITY_CONVERSATION_ID"), ("grok", "GROK_SESSION_ID"))
# What common tools read for their worker count, so a command that never heard of CHECK_JOBS keeps to its share too.
JOB_VARS = ("CHECK_JOBS", "ANY_CHECK_JOBS", "CARGO_BUILD_JOBS", "CMAKE_BUILD_PARALLEL_LEVEL", "GOMAXPROCS", "OMP_NUM_THREADS",
            "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS", "PYTEST_XDIST_AUTO_NUM_WORKERS", "VITEST_MAX_THREADS",
            "VITEST_MAX_FORKS", "UV_CONCURRENT_BUILDS")
MAX_WAIT = 10 * 60  # a check never waits longer than this for room: it then starts with one worker
POLL = 0.5
KEEP_TIMES, KEEP_COMMANDS = 7, 600


def root() -> Path:
    override = os.environ.get("SHIFTBAR_CHECKS")
    return Path(override) if override else Path.home() / ".shiftbar" / "checks"


# ---------------------------------------------------------------- the computer

def budget(cores: int | None = None) -> int:
    """The cores checks may use between them: some always stay free for the person."""
    cores = cores or os.cpu_count() or 2
    return max(1, cores - max(1, math.ceil(cores / 6)))


def memory() -> tuple[int, int] | None:
    """(free, total) bytes; None when unknown."""
    try:
        if sys.platform == "win32":
            import ctypes

            class Status(ctypes.Structure):
                _fields_ = [("size", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
                    (name, ctypes.c_ulonglong) for name in ("total", "free", "page_total", "page_free", "virt_total", "virt_free", "ext")]

            status = Status(size=ctypes.sizeof(Status))
            return (status.free, status.total) if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)) else None
        if sys.platform == "darwin":
            total = int(subprocess.run(["sysctl", "-n", "hw.memsize"], capture_output=True, text=True, timeout=5).stdout)
            level = int(subprocess.run(["sysctl", "-n", "kern.memorystatus_level"], capture_output=True, text=True, timeout=5).stdout)
            return total * level // 100, total
        found = dict(line.split(":", 1) for line in Path("/proc/meminfo").read_text().splitlines())
        return int(found["MemAvailable"].split()[0]) * 1024, int(found["MemTotal"].split()[0]) * 1024
    except (OSError, ValueError, KeyError, subprocess.SubprocessError):
        return None


def memory_short(reading: tuple[int, int] | None) -> bool:
    return reading is not None and reading[0] < max(1.5 * 2**30, reading[1] * 0.08)


def alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if sys.platform == "win32":
        import ctypes

        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.OpenProcess.restype = ctypes.c_void_p
        handle = kernel.OpenProcess(0x100000, False, pid)
        if not handle:
            return ctypes.get_last_error() == 5  # there, but another user's
        try:
            return kernel.WaitForSingleObject(ctypes.c_void_p(handle), 0) == 258
        finally:
            kernel.CloseHandle(ctypes.c_void_p(handle))
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except OSError:
        return True


# ---------------------------------------------------------------- the queue

class Queue:
    def __init__(self, base: Path | None = None, cores: int | None = None):
        self.base = base or root()
        self.live = self.base / "live"
        self.budget = budget(cores)
        self.lock = FileLock(self.base / "queue.lock", timeout=20)
        self._mine: dict[str, FileLock] = {}

    def records(self) -> list[dict]:
        """Every live check, oldest first. Records of ended processes are cleared away."""
        found = []
        for file in self.live.glob("*.json") if self.live.is_dir() else ():
            try:
                record = json.loads(file.read_text(encoding="utf-8"))
                if alive(int(record["pid"])) and self._held(file):
                    found.append(record)
                else:
                    file.unlink(missing_ok=True)
                    file.with_suffix(".lock").unlink(missing_ok=True)
            except (OSError, ValueError, KeyError, TypeError):
                continue  # being written this instant; read next time
        return sorted(found, key=lambda r: (r.get("queued", 0), r.get("id", "")))

    def _held(self, file: Path) -> bool:
        """Whether the check that wrote this record still runs: it holds a lock beside it, which no other process that later got
        its number does."""
        if file.stem in self._mine:
            return True
        lock = FileLock(file.with_suffix(".lock"), timeout=0)
        if not lock.acquire():
            return True
        lock.release()
        return False

    def hold(self, record: dict) -> None:
        self.live.mkdir(parents=True, exist_ok=True)
        lock = FileLock(self.live / f"{record['id']}.lock", timeout=1)
        if lock.acquire():
            self._mine[record["id"]] = lock

    def write(self, record: dict) -> None:
        self.live.mkdir(parents=True, exist_ok=True)
        atomic_write_text(self.live / f"{record['id']}.json", json.dumps(record, ensure_ascii=False))

    def drop(self, record: dict) -> None:
        lock = self._mine.pop(record["id"], None)
        if lock:
            lock.release()
        try:
            (self.live / f"{record['id']}.json").unlink(missing_ok=True)
            (self.live / f"{record['id']}.lock").unlink(missing_ok=True)
        except OSError:
            pass  # read this instant by the panel; its process is gone, so the next look clears it

    def grant_there(self, record: dict, machine: dict, most: int | None = None) -> int:
        """Workers for `record` on another computer now, or 0. Only the checks sent from here are known, so its load counts too."""
        whole = budget(int(machine.get("cores", 2)))
        free = whole - sum(int(r.get("workers", 1)) for r in self.records() if r["id"] != record["id"] and r.get("machine") == machine["host"])
        share = math.ceil(whole * 0.6)
        return max(1, min(free, share, most or share)) if free >= min(2, whole) else 0

    def grant(self, record: dict, most: int | None = None, reading=memory) -> int:
        """Workers for `record` now, or 0: it waits. First come, first served; the free share is split with those behind it."""
        records = self.records()
        others = [r for r in records if r["id"] != record["id"] and r.get("machine", "here") == "here"]
        waiting = [r for r in others if r.get("waiting")]
        running = [r for r in others if not r.get("waiting")]
        if any((r["queued"], r["id"]) < (record["queued"], record["id"]) for r in waiting):
            return 0
        free = self.budget - sum(int(r.get("workers", 1)) for r in running)
        if running and (free < min(2, self.budget) or memory_short(reading())):
            return 0
        share = math.ceil(self.budget * 0.6) if not waiting else math.ceil(max(1, free) / (len(waiting) + 1))
        return max(1, min(free, share, most or share))


def history_key(folder: str, command: str) -> str:
    return hashlib.sha256(f"{os.path.normcase(folder)}\n{' '.join(command.split())}".encode()).hexdigest()[:24]


class History:
    """How long each command took. Kept under a hash: the command itself is never written down."""

    def __init__(self, base: Path):
        self.file = base / "times.json"

    def _read(self) -> dict:
        try:
            data = json.loads(self.file.read_text(encoding="utf-8"))
            return data if isinstance(data, dict) else {}
        except (OSError, ValueError):
            return {}

    def estimate(self, key: str) -> float | None:
        times = sorted(self._read().get(key, {}).get("seconds", []))
        return times[len(times) // 2] if times else None

    def record(self, key: str, seconds: float) -> None:
        data = self._read()
        entry = data.setdefault(key, {"seconds": []})
        entry["seconds"] = (entry["seconds"] + [round(seconds, 1)])[-KEEP_TIMES:]
        entry["at"] = int(time.time())
        for old in sorted(data, key=lambda k: data[k].get("at", 0), reverse=True)[KEEP_COMMANDS:]:
            del data[old]
        atomic_write_text(self.file, json.dumps(data))


# ---------------------------------------------------------------- the command

TEXT = "SHIFTBAR_COMMAND"
FROM_TEXT = f'{TEXT}_=${TEXT}; unset {TEXT}; eval "${TEXT}_"'


def shell_command(command: str) -> tuple[list[str] | str, dict]:
    """(what to start, variables it needs). Bash where there is one (Git's on Windows, never WSL's): agents write commands for it.
    Else the system's own shell. Git's bash gets the text in a variable: as an argument, its double backslashes would be halved."""
    if sys.platform != "win32":
        return [shutil.which("bash") or "/bin/sh", "-c", command], {}
    candidates = [Path(os.environ.get(var, "")) / tail for var, tail in (
        ("ProgramFiles", "Git/bin/bash.exe"), ("LOCALAPPDATA", "Programs/Git/bin/bash.exe"), ("ProgramFiles(x86)", "Git/bin/bash.exe")) if os.environ.get(var)]
    if git := shutil.which("git"):
        candidates += [folder / "bin" / "bash.exe" for folder in list(Path(git).resolve().parents)[:4]]
    for bash in candidates:
        if bash.is_file():
            return [str(bash), "-c", FROM_TEXT], {TEXT: command}
    if "\n" in command.strip():
        raise ClaudeSwitchError("this command has several lines and needs Git for Windows' bash, which is not installed")
    return f'{os.environ.get("COMSPEC", "cmd.exe")} /d /s /c "{command}"', {}


def _own_environment_out(env: dict) -> dict:
    """What the packaged app set for itself must not reach the command: another Python would not start with it."""
    if not getattr(sys, "frozen", False):
        return env
    if sys.platform == "win32":
        import ctypes

        ctypes.windll.kernel32.SetDllDirectoryW(None)  # else children look for DLLs in the app's folder first
    for name in ("PYTHONHOME", "PYTHONPATH", "RESOURCEPATH", "EXECUTABLEPATH", "ARGVZERO", "PYTHONUNBUFFERED", "PYTHONOPTIMIZE") if sys.platform == "darwin" else ():
        env.pop(name, None)
    for name in ("LD_LIBRARY_PATH", "DYLD_LIBRARY_PATH"):  # the bootloader keeps the person's own value beside its own
        before = env.pop(name + "_ORIG", None)
        if before is not None:
            env[name] = before
        elif sys.platform == "linux":
            env.pop(name, None)
    return env


_bound = False


def _bind_to_me() -> None:
    """Everything this check starts runs at low priority and ends with it, however it ends."""
    global _bound
    if _bound:
        return
    _bound = True
    if sys.platform != "win32":
        try:
            os.nice(5)
        except OSError:
            pass
        return
    import ctypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetCurrentProcess.restype = ctypes.c_void_p
    kernel.SetPriorityClass.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
    me = kernel.GetCurrentProcess()
    kernel.SetPriorityClass(me, 0x4000)  # below normal
    job_of(me)  # never closed but by this process ending


def job_of(process: int) -> int | None:
    """Windows: the process and all it starts end when the handle given back is closed."""
    import ctypes
    from ctypes import wintypes

    class Basic(ctypes.Structure):
        _fields_ = [("a", ctypes.c_int64), ("b", ctypes.c_int64), ("flags", wintypes.DWORD), ("c", ctypes.c_size_t), ("d", ctypes.c_size_t),
                    ("e", wintypes.DWORD), ("f", ctypes.c_size_t), ("g", wintypes.DWORD), ("h", wintypes.DWORD)]

    class Extended(ctypes.Structure):
        _fields_ = [("basic", Basic), ("io", ctypes.c_uint64 * 6), ("m", ctypes.c_size_t * 4)]

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateJobObjectW.restype = wintypes.HANDLE
    kernel.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    kernel.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    job = kernel.CreateJobObjectW(None, None)
    limits = Extended()
    limits.basic.flags = 0x2000  # kill on close
    if job and kernel.SetInformationJobObject(job, 9, ctypes.byref(limits), ctypes.sizeof(limits)) and kernel.AssignProcessToJobObject(job, process):
        return job
    return None


def _identity(env) -> tuple[str | None, str | None]:
    for cli, name in SESSION_VARS:
        if env.get(name):
            return cli, env[name]
    return None, None


def _environment(env, jobs: int, check_id: str) -> dict:
    out = dict(env)
    out[NESTED] = check_id
    if out.get("MSYS2_ARG_CONV_EXCL") == "*":
        del out["MSYS2_ARG_CONV_EXCL"]  # set for our own command line, see instructions()
    for name in JOB_VARS:
        try:
            asked = int(out.get(name, jobs))  # a smaller number someone set stays
        except ValueError:
            asked = jobs
        out[name] = str(jobs if name in ("CHECK_JOBS", "ANY_CHECK_JOBS") else min(jobs, max(1, asked)))
    return out


def _guard(group: int) -> tuple[subprocess.Popen, int] | None:
    """Ends the command's process group when this process goes without a word (kill -9, a closed terminal). It waits on a pipe that
    only this process holds; told "done", it leaves at once."""
    if sys.platform == "win32":
        return None  # the job object does it
    reader, writer = os.pipe()
    try:
        watcher = subprocess.Popen(["/bin/sh", "-c", f'read -r said; [ "$said" = done ] && exit 0; kill -TERM -{group} 2>/dev/null; sleep 5; kill -KILL -{group} 2>/dev/null'],
                                   stdin=reader, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
    except OSError:
        os.close(writer)
        return None
    finally:
        os.close(reader)
    return watcher, writer


def _end(child: subprocess.Popen) -> None:
    """Ends the command and what it started: asked first, then, five seconds on, made to."""
    if sys.platform == "win32":
        # The whole tree, now: what a job object would do at our own end, a check inside a check never gets.
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(child.pid)], capture_output=True)
        if child.poll() is None:
            child.kill()
        return
    try:
        os.killpg(child.pid, signal.SIGTERM)
        until = time.monotonic() + 5
        while time.monotonic() < until:
            child.poll()
            os.killpg(child.pid, 0)  # raises once nobody is left
            time.sleep(0.1)
        os.killpg(child.pid, signal.SIGKILL)
    except OSError:
        pass


def _spawn(command: str, cwd: str, env: dict, timeout: float) -> int:
    start, more = shell_command(command)
    child = subprocess.Popen(start, cwd=cwd, env=_own_environment_out({**env, **more}), start_new_session=sys.platform != "win32")
    guard = _guard(child.pid)

    class Told(Exception):
        pass

    def told(number, _frame):
        raise Told(number)

    signals = [signal.SIGTERM, *([signal.SIGHUP] if hasattr(signal, "SIGHUP") else [])]
    previous = {s: signal.signal(s, told) for s in signals} if threading.current_thread() is threading.main_thread() else {}
    try:
        code = child.wait(timeout or None)
        return 128 - code if code < 0 and sys.platform != "win32" else code  # ended by a signal: as a shell says it
    except subprocess.TimeoutExpired:
        _end(child)
        print(f"shiftbar: stopped after {timeout / 60:.0f} minutes (--timeout)", file=sys.stderr)
        return 124
    except KeyboardInterrupt:
        _end(child)
        return 130
    except Told as signalled:
        _end(child)
        return 128 + int(signalled.args[0])
    finally:
        for s, handler in previous.items():
            signal.signal(s, handler)
        if guard:
            try:
                os.write(guard[1], b"done\n")
            except OSError:
                pass
            os.close(guard[1])
            guard[0].wait()


class Elsewhere:
    """The other computers one check could go to. It goes when this one is busy, or when that one is known to be quicker."""

    def __init__(self, queue: Queue, history: History, machines, project, command: str):
        self.queue, self.history, self.machines, self.project, self.command = queue, history, machines, project, command
        self.key = history_key(f"{project.key}/{project.rel}", command)
        self.left = [m for m in machines.all() if machines.trust(self.key, m["host"]) != "bad" and not machines.down(m["host"])]
        self.unsure = False

    def _times(self, host: str) -> float | None:
        return self.history.estimate(f"{self.key}@{host}")

    def _worth(self, record: dict, machine: dict, workers: int | None, reading) -> bool:
        here, there = record.get("estimate"), self._times(machine["host"])
        if not self.queue.grant(record, workers, reading):
            return True  # it would only wait here
        if here is not None and here < 15:
            return False
        if here is not None and there is not None:
            return there < here * 0.8
        return any(r["id"] != record["id"] and not r.get("waiting") and r.get("machine", "here") == "here" for r in self.queue.records())

    def attempt(self, record: dict, workers: int | None, reading, timeout: float) -> int | None:
        """The check's exit code when it ran elsewhere and that settles it; None: it is to run here."""
        from claude_swap import machines as others

        for machine in list(self.left):
            host = machine["host"]
            try:
                with self.queue.lock:
                    jobs = self.queue.grant_there(record, machine, workers) if self._worth(record, machine, workers, reading) else 0
                    if not jobs:
                        continue
                    before = dict(record)
                    record.update(machine=host, waiting=False, workers=jobs, start=time.time(), estimate=self._times(host), phase="Sending")
                    self.queue.write(record)
            except LockError:
                return None
            _bind_to_me()

            def phase(text: str | None) -> None:
                record["phase"] = text
                if text is None:
                    record["start"] = time.time()
                self.queue.write(record)

            tell = {name: jobs for name in JOB_VARS} | {NESTED: record["id"]}
            done = others.run_there(machine, self.project, self.command, tell, record["id"], self.machines.client(), timeout, phase, proved=self.machines.trust(self.key, host) == "ok")
            took = time.time() - record["start"]
            if done.code is not None:
                if done.code == others.LOST and done.why:
                    print(f"shiftbar: {done.why}", file=sys.stderr)
                    self.machines.down(host, True)
                    return done.code
                if done.code == 0:
                    try:
                        self.machines.learn(self.key, host, "ok")
                        self.history.record(f"{self.key}@{host}", took)
                    except (LockError, OSError):
                        pass  # only what is remembered: the check passed
                    return 0
                if done.code in (124, 130) or self.machines.trust(self.key, host) == "ok":
                    return done.code
                # The first time it runs there, a failure may only mean that something is missing there.
                print(f"shiftbar: that was on {machine['name']}, where this command never passed before; running it here to be sure", file=sys.stderr, flush=True)
                self.failed_on = host
                self.left.clear()  # here, not on a third one
                record.clear()
                record.update(before)
                return None
            elif done.why.startswith("unreachable"):
                self.machines.down(host, True)
            else:
                print(f"shiftbar: runs here, not on {machine['name']}: {done.why}", file=sys.stderr, flush=True)
            self.left.remove(machine)
            record.clear()
            record.update(before)
        return None

    failed_on: str | None = None

    def settle(self, code: int) -> None:
        """It failed there and passes here: that computer lacks something. When it fails here too, nothing is learned: something
        may be missing there all the same."""
        if self.failed_on and code == 0:
            try:
                self.machines.learn(self.key, self.failed_on, "bad")
            except OSError:
                pass


def elsewhere(queue: Queue, history: History, command: str, cwd: str) -> Elsewhere | None:
    from claude_swap import machines as others
    from claude_swap.snapshot import Project, Stays

    machines = others.Machines(queue.base)
    if not machines.all() or not others.portable(command) or not shutil.which("git"):
        return None
    try:
        found = Elsewhere(queue, history, machines, Project(cwd, queue.base), command)
        return found if found.left else None
    except (Stays, OSError, ValueError):
        return None


_NAMED = (r"(?:[\w-]*(?:password|passwd|passphrase)[\w-]*|[\w-]*(?:access|auth|api|secret|private|refresh|client|bearer)[_-]?(?:key|token|secret)"
          r"|(?:[\w-]*[_-])?(?:pass|pwd|auth|secret|token|credentials?|key)(?:[_-][\w-]+)?)")
_VALUE = r"""("[^"]*"|'[^']*'|[^\s'"]+)"""
_ASSIGNS = re.compile(rf"(?i)((?:^|[\s;&|(\"'])-{{0,2}}({_NAMED})=){_VALUE}")
_OPTION = re.compile(rf"(?i)((?:^|\s)--?({_NAMED})\s+)(?!-){_VALUE}")


def masked(command: str) -> str:
    """The command as it may be written down: what looks like a password or token in it is blotted out."""
    def blot(m: re.Match) -> str:
        value = m[3].strip("\"'")
        plain = re.fullmatch(r"(?i)[\d.]*|true|false|yes|no|on|off|none|null", value) or re.fullmatch(r"\$\{?\w+\}?", value)
        # Many a `key` is no secret (`--sort-key name`): that one has to look like one.
        dull = re.search(r"(?i)(?:^|[_-])key$", m[2]) and not re.search(r"(?i)(?:access|auth|api|secret|private|encrypt\w*|sign\w*)[_-]?key$", m[2])
        return m[0] if plain or dull and not (len(value) >= 12 and re.search(r"\d", value) and re.search(r"[A-Za-z]", value)) else m[1] + "***"
    return re.sub(r"(\b[a-z][a-z0-9+.-]*://[^\s/:@]+:)[^\s/@]+(@)", r"\1***\2", _OPTION.sub(blot, _ASSIGNS.sub(blot, command)))


def run(command: str, *, why: str | None = None, workers: int | None = None, timeout: float = 3600, cwd: str | None = None,
        queue: Queue | None = None, reading=memory, max_wait: float = MAX_WAIT, here: bool = False) -> int:
    cwd = cwd or os.getcwd()
    env = os.environ
    if env.get(NESTED):
        return _spawn(command, cwd, dict(env), timeout)
    queue = queue or Queue()
    history = History(queue.base)
    key = history_key(cwd, command)
    cli, session = _identity(env)
    now = time.time()
    record = {"id": f"{time.time_ns()}-{uuid.uuid4().hex[:6]}", "pid": os.getpid(), "machine": "here", "queued": now, "start": now, "waiting": True,
              "label": why or env.get("CHECK_WHY") or env.get("ANY_CHECK_WHY"), "command": masked(command)[:2000], "folder": cwd,
              "cli": cli, "session": session, "estimate": history.estimate(key), "workers": 0}
    told = shown = False
    try:
        queue.hold(record)
    except OSError as error:  # a sandboxed agent may write only in its own project
        print(f"shiftbar: running without a turn ({type(error).__name__}: the queue folder cannot be written)", file=sys.stderr, flush=True)
        _bind_to_me()
        return _spawn(command, cwd, _environment(env, max(1, min(workers or queue.budget, queue.budget // 4)), record["id"]), timeout)
    away = None if here or env.get("SHIFTBAR_HERE") else elsewhere(queue, history, command, cwd)
    if away:
        record["unplaced"] = True  # while it waits: another computer may still take it
    try:
        while True:
            if away and (code := away.attempt(record, workers, reading, timeout)) is not None:
                return code
            if away and not away.left:
                record.pop("unplaced", None)
            try:
                with queue.lock:
                    jobs = queue.grant(record, workers, reading)
                    if not jobs and time.time() - now > max_wait:
                        jobs = 1
                    if jobs:
                        record.update(waiting=False, workers=jobs, start=time.time())
                    if jobs or not shown or away:
                        queue.write(record)
                        shown = True
            except (LockError, OSError):
                jobs = 1 if time.time() - now > max_wait else 0  # a stuck queue must not keep a check from ever running
            if jobs:
                break
            if not told:
                told = True
                print("shiftbar: waiting for a turn; other checks are using this computer", file=sys.stderr, flush=True)
            time.sleep(POLL)
        _bind_to_me()
        code = _spawn(command, cwd, _environment(env, jobs, record["id"]), timeout)
        if away:
            away.settle(code)
        if code == 0:
            try:
                with queue.lock:
                    history.record(key, time.time() - record["start"])
            except (LockError, OSError):
                pass  # only the estimate: the command's own result stands
        return code
    finally:
        queue.drop(record)


# ---------------------------------------------------------------- telling the agents

BEGIN, END = "<!-- shiftbar: turns, begin (Shiftbar writes this part; turn it off in its settings) -->", "<!-- shiftbar: turns, end -->"


def instruction_files(home: Path | None = None) -> dict[str, Path]:
    """Each installed CLI's own file of standing instructions."""
    home = home or Path.home()
    places = {"claude": (".claude", "CLAUDE.md"), "codex": (".codex", "AGENTS.md"), "agy": (".gemini", "GEMINI.md"), "grok": (".grok", "AGENTS.md")}
    return {cli: home / folder / name for cli, (folder, name) in places.items() if (home / folder).is_dir()}


def instructions(program: str) -> str:
    bash, shell = program.replace("'", "'\\''"), program.replace("'", "''")
    return f"""{BEGIN}
## Heavy commands take turns

Several agents share this computer. Run tests, builds, type checks, benchmarks and anything else that keeps the processor
busy through Shiftbar, as one quoted command:

- Bash: `CHECK_WHY='Unit tests for the import' {"MSYS2_ARG_CONV_EXCL='*' " if sys.platform == "win32" else ""}'{bash}' check 'npm test'`
- PowerShell: `$env:CHECK_WHY='Unit tests for the import'; & '{shell}' check 'npm test'`

It runs in bash in the current folder and gives back the command's output and exit code. `CHECK_WHY` is what the person sees
while it runs: a few plain words. Inside the command, use `$CHECK_JOBS` as the number of workers. It may first wait its turn,
so allow it a long timeout or run it in the background, and never start the same check twice. Quick commands (git, listing,
searching, reading) do not need it. Put variables the command needs inside the quotes. When the person added other computers,
a test may run on one of them; `check --here` keeps it on this one, for a command that needs something only this one has. If that program is not there, run the command directly.
{END}"""


def program_path() -> str:
    if getattr(sys, "frozen", False):
        exe = Path(sys.executable)
        return (exe.with_name("cswap") if sys.platform == "darwin" and exe.name != "cswap" else exe).resolve().as_posix()
    return Path(shutil.which("cswap") or sys.argv[0]).resolve().as_posix()


_PART = re.compile(rb"(?:\r?\n){0,2}" + re.escape(BEGIN.encode()) + rb"(?:(?!" + re.escape(BEGIN.encode()) + rb"|" + re.escape(END.encode()) + rb").)*"
                   + re.escape(END.encode()) + rb"(?:\r?\n)?", re.S)


def _without(raw: bytes) -> bytes:
    """`raw` with our part taken out. The lines above and below it never become one."""
    rest = b""
    at = 0
    for m in _PART.finditer(raw):
        rest, at = _joined(rest, raw[at:m.start()], m[0]), m.end()
    return _joined(rest, raw[at:], raw)


def _joined(above: bytes, below: bytes, was: bytes) -> bytes:
    together = above and below and not above.endswith(b"\n") and not below.startswith((b"\n", b"\r"))
    return above + ((b"\r\n" if b"\r\n" in was else b"\n") if together else b"") + below


def _edit(raw: bytes, part: str | None) -> bytes | None:
    """`raw` with our part added at the end (or, with None, taken out) and every other byte as it was. None: one of our two marks
    stands alone, so what is ours and what is the person's cannot be told apart, and the file is not to be touched."""
    rest = _without(raw)
    if BEGIN.encode() in rest or END.encode() in rest:
        return None
    if part is None:
        return rest
    line = b"\r\n" if b"\r\n" in rest else b"\n"
    return rest + (line * 2 if rest.strip(b"\xef\xbb\xbf \t\r\n") else b"") + part.encode().replace(b"\n", line) + line


def _replace(file: Path, content: bytes) -> None:
    """In place of the file a link points to, keeping who may read it."""
    target = file.resolve()
    mode = target.stat().st_mode & 0o777 if target.exists() else 0o644
    draft = target.with_name(f"{target.name}.{uuid.uuid4().hex[:8]}.tmp")
    try:
        draft.write_bytes(content)
        if sys.platform != "win32":
            draft.chmod(mode)
        replace_with_retry(draft, target)
    finally:
        draft.unlink(missing_ok=True)


def set_up(on: bool, home: Path | None = None, program: str | None = None) -> tuple[list[Path], list[str]]:
    """Adds our part to each CLI's instructions, or takes it out again leaving the rest as it was. (files changed, files that could
    not be, with why)."""
    changed, left = [], []
    for file in instruction_files(home).values():
        try:
            raw = file.read_bytes() if file.exists() else b""
            raw.decode("utf-8")
            new = _edit(raw, instructions(program or program_path()) if on else None)
            if new is None:
                left.append(f"{file}: one of Shiftbar's two marker lines is missing; delete its part by hand")
            elif new != raw:
                if new or file.is_symlink():
                    file.parent.mkdir(parents=True, exist_ok=True)
                    _replace(file, new)
                else:
                    file.unlink()  # it held nothing but our part
                changed.append(file)
        except UnicodeDecodeError:
            left.append(f"{file}: it is not plain text")
        except OSError as error:
            left.append(f"{file}: {error.strerror or type(error).__name__}")
    return changed, left


def is_set_up(home: Path | None = None) -> bool:
    for file in instruction_files(home).values():
        try:
            if BEGIN in file.read_text(encoding="utf-8", errors="replace"):
                return True
        except OSError:
            continue
    return False


# ---------------------------------------------------------------- command line

def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="cswap check", description="Run a heavy command in turn with the other agents on this computer. "
                                     "Its output and exit code pass through; it finds its worker count in CHECK_JOBS.")
    parser.add_argument("--why", help="what it is for, in a few words (default: $CHECK_WHY)")
    parser.add_argument("--workers", type=int, metavar="N", help="at most this many workers")
    parser.add_argument("--timeout", type=float, default=60, metavar="MINUTES", help="stop it after this long (default 60; 0: never)")
    parser.add_argument("--here", action="store_true", help="never on another computer (also: SHIFTBAR_HERE=1)")
    parser.add_argument("--status", action="store_true", help="list the checks running and waiting (--json)")
    parser.add_argument("--json", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--setup", choices=("on", "off", "status"), help="tell the installed CLIs to run heavy commands this way, or stop telling them")
    parser.add_argument("command", nargs=argparse.REMAINDER, help="the command, quoted as one")
    args = parser.parse_args(argv)
    if args.setup == "status":
        print("on" if is_set_up() else "off")
        return 0
    if args.setup:
        changed, left = set_up(args.setup == "on")
        for file in changed:
            print(file)
        for why in left:
            print(f"shiftbar: left alone: {why}", file=sys.stderr)
        return 0
    if args.status:
        queue = Queue()
        records = queue.records()
        if args.json:
            print(json.dumps({"budget": queue.budget, "runs": records}, ensure_ascii=False))
            return 0
        if not records:
            print("No check is running.")
        for r in records:
            state = "waiting" if r.get("waiting") else f"{r.get('workers')} worker{'s' if r.get('workers') != 1 else ''}, {int(time.time() - r['start'])}s"
            print(f"{r.get('label') or r.get('command')}  ({state})")
        return 0
    words = args.command[1:] if args.command[:1] == ["--"] else args.command
    if not words:
        parser.error("no command given")
    return run(words[0] if len(words) == 1 else shlex.join(words), why=args.why, workers=args.workers, timeout=max(0, args.timeout) * 60,
               here=args.here)
