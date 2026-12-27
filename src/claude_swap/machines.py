"""The person's other computers, as places for checks to run (`cswap machines`, and `cswap check` when this one is busy).

A computer is used only after the person added it: one with Shiftbar by connecting the two (link.py), any other by its name in
the SSH settings. That one needs SSH access without a password prompt, a POSIX shell and Git; nothing is installed there. The project travels as a commit without history (snapshot.py), into one folder of ours in the
home folder there, and only what the check changed comes back.
"""

from __future__ import annotations

import argparse
import contextlib
import json
import os
import re
import secrets
import shlex
import shutil
import subprocess
import sys
import threading
import time
from pathlib import Path

from claude_swap import link
from claude_swap.exceptions import ClaudeSwitchError, LockError
from claude_swap.fsutil import atomic_write_text
from claude_swap.snapshot import Project, Stays, looks_secret
from claude_swap.turns import masked, program_path

HOST = re.compile(r"[A-Za-z0-9_][\w.@-]*")
MARK = "\x1e"
SETUPS = (("package-lock.json", "node_modules", "npm ci --no-audit --no-fund"), ("pnpm-lock.yaml", "node_modules", "pnpm install --frozen-lockfile"),
          ("yarn.lock", "node_modules", "yarn install --frozen-lockfile"), ("bun.lock", "node_modules", "bun install --frozen-lockfile"),
          ("uv.lock", ".venv", "uv sync --locked"))
DISTRUST = 7 * 86400  # a command that failed there and passed here is not sent there again for this long
LOST = 75


def _ssh() -> str | None:
    if sys.platform == "win32":  # the one the person's key agent talks to
        own = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32" / "OpenSSH" / "ssh.exe"
        if own.is_file():
            return own.as_posix()
    return shutil.which("ssh")


SSH_OPTIONS = ["-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=3",
               "-o", "ForwardAgent=no", "-o", "ForwardX11=no", "-o", "ClearAllForwardings=yes", "-o", "LogLevel=ERROR"]


def _reach() -> list[str]:
    """As ssh is, for a computer connected without it: takes the computer and the command."""
    me = [program_path()] if getattr(sys, "frozen", False) else [Path(sys.executable).as_posix(), "-m", "claude_swap"]
    return [*me, "machines", "reach"]


def ssh_command(host: str, awake: bool = False) -> list[str]:
    if not HOST.fullmatch(host):
        raise ValueError("not a computer's name")
    if link.peer_of(host):
        return [*_reach(), *(["--awake"] if awake else []), host, "sh -s"]
    return [_ssh() or "ssh", *SSH_OPTIONS, "-T", host, "sh -s"]


def quote(value) -> str:
    return "'" + str(value).replace("'", "'\"'\"'") + "'"


# ---------------------------------------------------------------- which computers

class Machines:
    def __init__(self, base: Path):
        self.base = base
        self.file = base / "machines.json"

    def _read(self, file: Path) -> dict:
        try:
            data = json.loads(file.read_text(encoding="utf-8"))
            return data if isinstance(data, dict) else {}
        except (OSError, ValueError):
            return {}

    def _mine(self) -> dict:
        """As `_read`, for changing it: a file that is there but cannot be read just now is an error, not an empty list."""
        for wait in (0.05, 0.2, 0.5, None):
            try:
                data = json.loads(self.file.read_text(encoding="utf-8"))
                return data if isinstance(data, dict) else {}
            except FileNotFoundError:
                return {}
            except ValueError:
                return {}
            except OSError:
                if wait is None:
                    raise
                time.sleep(wait)
        return {}

    def client(self) -> str:
        """This computer's folder name on the others: random, so it says nothing about the person."""
        data = self._mine()
        if not data.get("client"):
            data["client"] = secrets.token_hex(8)
            self._write(data)
        return data["client"]

    def _write(self, data: dict) -> None:
        self.base.mkdir(parents=True, exist_ok=True)
        atomic_write_text(self.file, json.dumps(data, indent=1, ensure_ascii=False))

    def all(self) -> list[dict]:
        listed = [m for m in self._read(self.file).get("machines", []) if isinstance(m, dict) and HOST.fullmatch(str(m.get("host", "")))]
        try:
            links = link.living(link.Links(self.base).read())
        except ClaudeSwitchError:
            links = {}
        # Whatever has a key is on the list, even if that was written and the list was not.
        there = {m["host"] for m in listed}
        return listed + [{"host": link.host_of(p), "name": "A computer", "cores": 1, "system": "", **l.get("about", {})} for p, l in links.items() if link.host_of(p) not in there]

    def add(self, host: str, name: str | None) -> dict:
        found = probe(host, first=True)
        self.client()
        machine = {"host": host, "name": name or found.get("name") or host, "cores": found["cores"], "system": found["system"]}
        data = self._mine()
        data["machines"] = [m for m in data.get("machines", []) if m.get("host") != host] + [machine]
        self._write(data)
        return machine

    def remove(self, host: str) -> str | None:
        """What to tell the person, or None when it was not added."""
        machine = next((m for m in self.all() if m["host"] == host), None)
        if not machine:
            return None
        client = self.client()
        name = machine.get("name") or host
        said = f"Removed {name}."
        # Our folder there goes too; a computer that cannot be reached is just forgotten.
        clean = (f'rm -rf "$HOME/.shiftbar/remote/{client}"; '
                          'ls "$HOME/.shiftbar/remote" | grep -Eqv "^(path|bin)$" || rm -rf "$HOME/.shiftbar/remote/path" "$HOME/.shiftbar/remote/bin"; rmdir "$HOME/.shiftbar/remote" "$HOME/.shiftbar" 2>/dev/null; true')
        if link.peer_of(host):
            link.Links(self.base).end(link.peer_of(host))
            self.drop(host)
            cleaned = link.forget(self.base, host, clean)
        else:
            try:
                _script(host, clean, timeout=60)
                cleaned = True
            except Unreachable:
                cleaned = False
            self.drop(host)
        if not cleaned:
            said += f"\n{name} did not answer, so Shiftbar's folder is still there: ~/.shiftbar/remote/{client}"
        return said

    def drop(self, host: str) -> None:
        data = self._mine()
        data["machines"] = [m for m in data.get("machines", []) if m.get("host") != host]
        self._write(data)

    def connected(self, about: dict) -> dict:
        """Puts a computer that was just connected (link.py) on the list."""
        self.client()
        machine = {"host": link.host_of(about["id"]), "name": about["name"], "cores": about["cores"], "system": about["system"]}
        data = self._mine()
        data["machines"] = [m for m in data.get("machines", []) if m.get("host") != machine["host"]] + [machine]
        self._write(data)
        return machine

    # What was learned about running each command elsewhere: kept by hash, like the times.

    def trust(self, key: str, host: str) -> str | None:
        entry = self._read(self.base / "places.json").get(key, {}).get(host)
        if not entry or entry.get("state") == "bad" and time.time() - entry.get("at", 0) > DISTRUST:
            return None
        return entry.get("state")

    def learn(self, key: str, host: str, state: str) -> None:
        file = self.base / "places.json"
        data = self._read(file)
        data.setdefault(key, {})[host] = {"state": state, "at": int(time.time())}
        for old in list(data)[:-600]:
            del data[old]
        atomic_write_text(file, json.dumps(data))

    def down(self, host: str, now: bool | None = None) -> bool:
        """Whether it could not be reached within the last minute: the next checks do not wait for it again."""
        file = self.base / f"down-{host}"
        if now is None:
            try:
                return time.time() - file.stat().st_mtime < 60
            except OSError:
                return False
        if now:
            file.touch()
        else:
            file.unlink(missing_ok=True)
        return now


class Unreachable(Exception):
    pass


def _script(host: str, script: str, timeout: float = 20) -> str:
    try:
        done = subprocess.run(ssh_command(host), input=("main() {\n" + script + "\n}\nmain\n").encode(), capture_output=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise Unreachable("it did not answer") from error
    if done.returncode:
        said = done.stderr.decode("utf-8", "replace").strip().splitlines()
        raise Unreachable(said[-1][:200] if said else "it did not answer")
    return done.stdout.decode("utf-8", "replace")


LOAD = r"""
echo "system $(uname -s) $(uname -m)"
if [ "$(uname -s)" = Darwin ]; then
  c=$(sysctl -n hw.ncpu); t=$(sysctl -n hw.memsize); l=$(sysctl -n kern.memorystatus_level 2>/dev/null || echo 50)
  echo "name $(scutil --get ComputerName 2>/dev/null)"
  echo "ram $((t / 100 * (100 - l))) $t"
else
  c=$(getconf _NPROCESSORS_ONLN 2>/dev/null || nproc); echo "name $(uname -n)"
  awk '/^MemTotal/{t=$2} /^MemFree/{f=$2} /^MemAvailable/{a=$2} END{if (a == "") a=f; printf "ram %.0f %.0f\n", (t-a)*1024, t*1024}' /proc/meminfo
fi
echo "cores $c"
case $(uname -s) in
MINGW*|MSYS*) # Git's shell on Windows has no load average of its own: how busy the last second was, times the cores
  { head -1 /proc/stat; sleep 1; head -1 /proc/stat; } | awk -v c="$c" 'NR==1{u=$2+$3+$4; i=$5} NR==2{u=$2+$3+$4-u; i=$5-i; if (u+i > 0) printf "load %.2f\n", c*u/(u+i)}';;
*) echo "load $(uptime | sed 's/.*averages*: *//; s/,/ /g')";;
esac
df -Pk "$HOME" | awk 'NR==2{printf "disk %.0f %.0f\n", $4*1024, $2*1024}'
"""
# The PATH a terminal there has: an SSH command gets a bare one, without Homebrew, nvm and the like.
LEARN = r"""
learn_path() {
  d="$HOME/.shiftbar/remote"; mkdir -p "$d"
  ("${SHELL:-/bin/sh}" -lic 'printf "\nPATHIS%s\n" "$PATH"' </dev/null 2>/dev/null & p=$!; (sleep 8; kill $p) >/dev/null 2>&1 & wait $p) | sed -n 's/^PATHIS//p' | tail -1 > "$d/path.$$" && mv -f "$d/path.$$" "$d/path"
}
"""
FIRST = LEARN + r"""
git --version >/dev/null 2>&1 && echo "git yes"
learn_path
"""


def _facts(text: str) -> dict:
    out: dict = {}
    for line in text.splitlines():
        word, _, rest = line.partition(" ")
        rest = rest.strip()
        try:
            if word in ("system", "name", "git"):
                out[word] = rest
            elif word == "cores":
                out["cores"] = max(1, int(rest))
            elif word == "load":
                out["load"] = float(rest.split()[0].replace(",", "."))
            elif word == "ram":
                out["ramUsed"], out["ramTotal"] = (int(n) for n in rest.split())
            elif word == "disk":
                out["diskFree"], out["diskTotal"] = (int(n) for n in rest.split())
        except (ValueError, IndexError):
            continue
    return out


def probe(host: str, first: bool = False) -> dict:
    found = _facts(_script(host, LOAD + (FIRST if first else ""), timeout=30 if first else 15))
    if "cores" not in found or "system" not in found:
        raise Unreachable("it is not a computer this works with")
    if first and "git" not in found:
        raise Unreachable("it has no Git; install it there first")
    return found


def from_ssh_config(home: Path | None = None) -> list[str]:
    """Computers the person can already reach, by the names in their SSH settings. Only read: none is contacted."""
    home = home or Path.home()
    found: list[str] = []

    def read(file: Path, depth: int) -> None:
        try:
            lines = file.read_text(encoding="utf-8", errors="replace").splitlines()
        except OSError:
            return
        for line in lines:
            words = line.replace("=", " ", 1).split()
            if len(words) < 2:
                continue
            if words[0].lower() == "host":
                found.extend(w for w in words[1:] if HOST.fullmatch(w) and w not in found)
            elif words[0].lower() == "include" and depth < 3:
                for pattern in words[1:]:
                    path = Path(os.path.expanduser(pattern))
                    path = path if path.is_absolute() else home / ".ssh" / path
                    for each in sorted(path.parent.glob(path.name)):
                        read(each, depth + 1)

    read(home / ".ssh" / "config", 0)
    return [h for h in found if not re.search(r"(?i)^(github|gitlab|bitbucket|codeberg|ssh\.dev\.azure)", h)]


# ---------------------------------------------------------------- which commands

_RUNNER = r"(?:npm|pnpm|yarn|bun)"
_PART = r"units?|integration|ci|all|fast|quick|smoke|types?|lint|format|js|ts|css|py|node|browser|web|api|server|client|app|core|lib|coverage|run|once|strict"
CHECKS = [re.compile(p) for p in (
    rf"{_RUNNER} (?:(?:-C|--prefix|--filter|-w|--workspace)[ =]\S+ )*(?:run )?(?:test|tests|lint|typecheck|type-check|check|vitest|jest|eslint)(?::(?:{_PART}))*(?: .*)?",
    r"(?:npx |pnpm exec |pnpm |yarn |bunx )?(?:vitest|jest|mocha|ava|eslint|biome|stylelint|prettier --check)(?: .*)?",
    r"(?:npx |pnpm exec |pnpm |yarn |bunx )?(?:vue-)?tsc(?=.* --noEmit\b(?! false))(?: .*)?",  # without it, tsc is a build
    r"node (?:--[\w=.-]+ )*--test(?: .*)?",
    r"(?:uv run (?:--[\w=.-]+ )*)?(?:python3? -m )?(?:pytest|unittest|mypy|pyright|ruff check|ruff format --check)(?: .*)?",
    r"(?:tox|nox)(?: -[es] (?:py|lint|types?|tests?)[\w.,-]*)?",
    r"cargo (?:\+\S+ )?(?:test|check|clippy|nextest run|fmt --check)(?: .*)?",
    r"go (?:test|vet)(?: .*)?",
    r"(?:bundle exec|mix|swift|dotnet)(?: -\S+)* (?:test|rspec)(?: .*)?",
    r"ctest(?: .*)?",
    # What follows the name may be one more thing to do (`make test deploy`): only options, and which tests.
    r"(?:make|just|rake|\./gradlew|gradle|mvn)(?: -\S+)* (?:test|check|lint)(?: (?:--tests [\w.*]+|-\S+|[A-Z_]+=[\w.,-]+))*",
)]
HERE_ONLY = re.compile(r"""(?ix)[a-z]:[\\/] | \\\\ | (?:^|[\s"'=])(?:/|~) | (?:^|[\s"'=/])\.\.(?:/|\s|$) | \.(?:exe|ps1|cmd|bat)\b | powershell|pwsh|docker|podman|localhost|127\.0\.0\.1 |
    --(?:watch|ui|open|headed|update(?:-snapshots?)?|fix|write)\b | \s-u\b""")


def portable(command: str) -> bool:
    """Whether a command is a test, lint or type check, whose exit code and output are all that matter, naming nothing that only
    this computer has. A build stays: what it makes is usually ignored by Git, so it would not come back."""
    if masked(command) != command or looks_secret(command.encode("utf-8", "replace")):
        return False
    text = re.sub(r"\$\{?(?:ANY_)?CHECK_JOBS\}?", "4", command).replace("2>&1", " ").strip()
    if not text or HERE_ONLY.search(text) or re.search(r"[`$<>|;\n\r\\]|(?<!&)&(?!&)", text):
        return False
    steps = [s.strip() for s in text.split("&&")]
    checks = 0
    for step in steps:
        if re.fullmatch(r"cd [\w./-]+", step):
            continue
        step = re.sub(r"^(?:[A-Za-z_]\w*=[\w.,:-]* +)+", "", step)
        if not any(p.fullmatch(step) for p in CHECKS):
            return False
        checks += 1
    return checks > 0


# ---------------------------------------------------------------- a check there

def _setup(project: Project) -> tuple[str, str]:
    """(install command, what it depends on) when the project's packages are installed here: ignored files do not travel."""
    import hashlib

    folders = [project.rel] if project.rel == "." else [".", project.rel]
    steps, print_of = [], hashlib.sha256()
    for folder in folders:
        for lock, made, command in SETUPS:
            file = project.root / folder / lock
            if file.is_file() and (project.root / folder / made).exists():
                steps.append(f"(cd {quote(folder)} && {command})")
                print_of.update(folder.encode() + b"\0" + lock.encode() + b"\0" + file.read_bytes())
                break
    return " && ".join(steps), print_of.hexdigest()[:24] if steps else ""


RUN = r"""
exec 3<&0 </dev/null
# Only a fresh shell closes 3: the bash of macOS (3.2) now and then aborts when it closes a copy of what it reads its own script from.
apart='exec 3<&-; exec "$@"'
say() { printf '\036%s %s\n' "$N" "$*" >&2; }
base="$HOME/.shiftbar/remote/$CLIENT/$REPO"; git="$base/git"
if [ ! -s "$HOME/.shiftbar/remote/path" ]; then learn_path; fi
if [ -s "$HOME/.shiftbar/remote/path" ]; then PATH=$(cat "$HOME/.shiftbar/remote/path"); export PATH; fi
case $(uname -s) in MINGW*|MSYS*) win=1;; *) win=;; esac
as_git() { if [ -n "$win" ]; then cygpath -m "$1"; else printf '%s\n' "$1"; fi; }
if [ -z "$win" ] && ! command -v python >/dev/null 2>&1 && p3=$(command -v python3); then  # Macs and many Linuxes have it under this name only
  mkdir -p "$HOME/.shiftbar/remote/bin" && ln -sf "$p3" "$HOME/.shiftbar/remote/bin/python" && PATH="$PATH:$HOME/.shiftbar/remote/bin"; export PATH
fi
free=$(df -Pk "$HOME" | awk 'NR==2{print $4}')
[ "$free" -gt 5000000 ] || { say never "its disk is nearly full"; exit 0; }
find "$base" -maxdepth 1 -name 'w*' -mtime +14 2>/dev/null | while read -r old; do [ -d "$old/lock" ] || rm -rf "$old"; done
i=1
while :; do
  w="$base/w$i"; mkdir -p "$w"
  if mkdir "$w/lock" 2>/dev/null; then echo $$ > "$w/lock/pid"; break; fi
  p=$(cat "$w/lock/pid" 2>/dev/null)
  if [ -n "$p" ] && ! kill -0 "$p" 2>/dev/null; then rm -rf "$w/lock"; continue; fi
  i=$((i + 1)); [ $i -le 12 ] || { say never "all its places are taken"; exit 0; }
done
pid=
stop() { [ -n "$pid" ] && { kill -TERM -$pid 2>/dev/null; sleep 2; kill -KILL -$pid 2>/dev/null; }; }
trap 'rm -rf "$w/lock"' EXIT
trap 'stop; exit 1' HUP INT TERM
touch "$w"; t="$w/tree"
own() { git -c core.autocrlf=false -c core.longpaths=true -c core.hooksPath=/dev/null -c user.name=shiftbar -c user.email=shiftbar@localhost -c gc.auto=0 -C "$t" "$@"; }
if [ ! -d "$t/.git" ]; then git init -q "$t" && as_git "$git/objects" > "$t/.git/objects/info/alternates" || { say never "Git did not work there"; exit 0; }; fi
rm -f "$t/.git/index.lock"
own checkout -q -f --detach "$COMMIT" 2>/dev/null && own clean -ffdq || { say never "the files did not arrive"; exit 0; }
cd "$t" || exit 0
if [ -n "$SETUP" ] && [ "$(cat "$w/setup" 2>/dev/null)" != "$SETUPKEY" ]; then
  say setup; rm -f "$w/setup"
  if sh -c "$apart" sh sh -c "$SETUP" > "$w/setup.log" 2>&1; then echo "$SETUPKEY" > "$w/setup"; else say never "its packages did not install"; exit 0; fi
  own checkout -q -f --detach "$COMMIT"
fi
cd "$t/$REL" 2>/dev/null || { say never "the folder did not arrive"; exit 0; }
shell=$(command -v bash || echo sh)
awake=; command -v caffeinate >/dev/null 2>&1 && awake="caffeinate -i"
say started
if command -v setsid >/dev/null 2>&1; then setsid sh -c "$apart" sh $awake nice -n 5 env $GIVEN "$shell" -c "$CMD" &
else set -m; sh -c "$apart" sh $awake nice -n 5 env $GIVEN "$shell" -c "$CMD" & set +m 2>/dev/null; fi
pid=$!
sh -c 'cat <&3; kill -TERM -$1; sleep 3; kill -KILL -$1' sh $pid >/dev/null 2>&1 &
watch=$!
wait $pid; code=$?
kill $watch 2>/dev/null
kill -TERM -$pid 2>/dev/null
pid=
out=-
if own add -A 2>/dev/null && tree=$(own write-tree) && [ "$tree" != "$TREE" ]; then
  c=$(own commit-tree "$tree" -m result) && own push -q "$git" "$c:refs/shiftbar/out/$RUN" 2>/dev/null && out=$c
fi
git -C "$git" for-each-ref --sort=-refname --format='%(refname)' refs/shiftbar/in | sed 1,20d | while read -r r; do git -C "$git" update-ref -d "$r"; done
git -C "$git" for-each-ref --sort=-refname --format='%(refname)' refs/shiftbar/out | sed 1,20d | while read -r r; do git -C "$git" update-ref -d "$r"; done
say exit $code $out
[ -e "$base/tidied" ] || touch "$base/tidied"
if [ -n "$(find "$base/tidied" -mtime +7 2>/dev/null)" ]; then  # once a week: what no check needs any more
  touch "$base/tidied"; nohup sh -c "$apart" sh nice git -C "$git" gc -q --prune=3.weeks.ago </dev/null >/dev/null 2>&1 &
fi
exit 0
"""


class Outcome:
    def __init__(self, code: int | None, why: str = "", started: bool = False):
        self.code, self.why, self.started = code, why, started  # code None: it never ran there


def _filter(stream, sink, nonce: str, heard) -> None:
    """Passes the check's stderr on as it comes, taking our own marked lines out."""
    mark = (MARK + nonce + " ").encode()
    held = b""

    def write(data: bytes) -> None:
        nonlocal sink
        if sink is None or not data:
            return
        try:
            sink.write(data)
            sink.flush()
        except (OSError, ValueError):  # nobody reads it any more (`| head`): what follows still says how the check ended
            sink = None

    while chunk := stream.read1(65536):
        held += chunk
        while (at := held.find(mark)) >= 0:
            write(held[:at])
            end = held.find(b"\n", at)
            if end < 0:
                held = held[at:]
                break
            heard(held[at + len(mark):end].decode("utf-8", "replace"))
            held = held[end + 1:]
        else:
            keep = next((n for n in range(min(len(mark) - 1, len(held)), 0, -1) if mark.startswith(held[-n:])), 0)
            write(held[:len(held) - keep])
            held = held[len(held) - keep:]
    write(held)


def run_there(machine: dict, project: Project, command: str, jobs: dict, run_id: str, client: str, timeout: float, phase, proved: bool = True) -> Outcome:
    host = machine["host"]
    phase("Sending")
    try:
        commit, tree = project.take()
        setup, setup_key = _setup(project)
    except LockError:
        return Outcome(None, "another check is still preparing this project")
    except (Stays, OSError) as why:
        return Outcome(None, str(why))
    run_id = re.sub(r"[^0-9a-f-]", "", run_id)
    where = f".shiftbar/remote/{client}/{project.key}/git"
    remote = {"GIT_SSH_COMMAND": " ".join([shlex.quote(_ssh() or "ssh"), *SSH_OPTIONS]), "GIT_SSH_VARIANT": "ssh", "GIT_TERMINAL_PROMPT": "0"}
    if link.peer_of(host):
        remote |= {"GIT_SSH_COMMAND": shlex.join(_reach()), "GIT_SSH_VARIANT": "simple"}
    push = ("push", "-q", "--no-verify", "--no-signed", f"{host}:{where}", f"{commit}:refs/shiftbar/in/{run_id}")
    try:
        try:
            project.git(*push, env=remote, timeout=300)
        except Stays:
            _script(host, f'mkdir -p "$HOME/{where}" && git init -q --bare "$HOME/{where}"', timeout=30)
            project.git(*push, env=remote, timeout=300)
    except Unreachable as why:
        return Outcome(None, f"unreachable: {why}")
    except Stays:
        return Outcome(None, "the project could not be sent")
    nonce = secrets.token_hex(12)
    values = {"N": nonce, "CLIENT": client, "REPO": project.key, "COMMIT": commit, "TREE": tree, "RUN": run_id, "REL": project.rel, "CMD": command,
              "SETUP": setup, "SETUPKEY": setup_key,
              # To the command itself, not exported: macOS's own sh (bash 3.2) aborts once it has exported a dozen.
              "GIVEN": " ".join(f"{k}={v}" for k, v in jobs.items())}
    script = "main() {\n" + "".join(f"{k}={quote(v)}\n" for k, v in values.items()) + LEARN + RUN + "\n}\nmain\n"
    state: dict = {"started": False}

    def heard(line: str) -> None:
        word, _, rest = line.partition(" ")
        if word == "setup":
            phase("Setting up")
        elif word == "started":
            state["started"] = True
            phase(None)
        elif word == "never":
            state["never"] = rest
        elif word == "exit":
            code, _, out = rest.partition(" ")
            state["code"], state["out"] = int(code), out

    ssh = subprocess.Popen(ssh_command(host, awake=True), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    readers = [threading.Thread(target=_filter, args=(ssh.stdout, sys.stdout.buffer, nonce, lambda _: None), daemon=True),
               threading.Thread(target=_filter, args=(ssh.stderr, sys.stderr.buffer, nonce, heard), daemon=True)]
    for r in readers:
        r.start()
    stopped = None
    try:
        ssh.stdin.write(script.encode())
        ssh.stdin.flush()  # and left open: when this end goes away, what runs there is stopped
        begun = time.monotonic()
        while ssh.poll() is None:  # in short waits, so Ctrl+C is heard on Windows too
            if "code" in state:  # it is over; something it started may still hold the line
                over = state.setdefault("over", time.monotonic())
                if time.monotonic() - over > 4:
                    break
            elif state["started"] and "at" not in state:
                state["at"] = time.monotonic()
            if "code" not in state and ("at" in state and timeout and time.monotonic() - state["at"] > timeout or "at" not in state and time.monotonic() - begun > 1200):
                stopped = 124
                break
            try:
                ssh.wait(0.5)
            except subprocess.TimeoutExpired:
                continue
    except OSError:
        pass
    except KeyboardInterrupt:
        stopped = 130
    finally:
        if ssh.poll() is None:
            try:
                ssh.stdin.close()
                ssh.wait(1 if "code" in state else 8)
            except (OSError, subprocess.TimeoutExpired):
                ssh.kill()
        for r in readers:
            r.join(5)
    if stopped == 124:
        print(f"shiftbar: stopped after {timeout / 60:.0f} minutes (--timeout)" if state["started"] else "shiftbar: it could not be made ready there in 20 minutes", file=sys.stderr)
    if stopped:
        return Outcome(stopped, started=True) if state["started"] or stopped == 130 else Outcome(None, "it took too long to get ready")
    if "code" not in state:
        if state["started"]:
            return Outcome(LOST, f"the connection to {machine['name']} was lost while the check ran; its result is not known", True)
        return Outcome(None, state.get("never") or "unreachable: the connection ended")
    # A failure where this command never passed before settles nothing: it runs here next, on files as they are here.
    if (state["code"] == 0 or proved) and state["out"] != "-" and re.fullmatch(r"[0-9a-f]{40,64}", state["out"]):
        phase("Bringing results back")
        try:
            project.git("fetch", "-q", "--no-tags", "--no-write-fetch-head", f"{host}:{where}", f"refs/shiftbar/out/{run_id}", env=remote, timeout=300)
            written, kept, refused = project.bring_back(commit, state["out"])
            if written:
                more = f" and {len(written) - 8} more" if len(written) > 8 else ""
                print(f"shiftbar: the check on {machine['name']} changed {', '.join(written[:8])}{more}", file=sys.stderr)
            if refused:
                print(f"shiftbar: not taken over from {machine['name']}: {', '.join(refused[:8])}", file=sys.stderr)
            for name, copy in kept[:5]:
                print(f"shiftbar: {name} changed here meanwhile; the check's copy is beside it as {copy}", file=sys.stderr)
        except (Stays, OSError, ValueError):
            print("shiftbar: files the check changed there could not be brought back", file=sys.stderr)
    return Outcome(state["code"], started=True)


# ---------------------------------------------------------------- command line

class Watcher:
    """How busy the added computers are: one connection to each, kept open, on which it tells every ten seconds."""

    EVERY, STALE = 10, 35

    def __init__(self, machines: Machines):
        self.machines = machines
        self.told: dict[str, tuple[float, dict]] = {}
        self.open: dict[str, subprocess.Popen | None] = {}

    def _listen(self, host: str) -> None:
        script = f"main() {{\nwhile :; do\n{LOAD}\necho told || exit\nsleep {self.EVERY}\ndone\n}}\nmain\n"
        pause = 5
        while host in self.open:
            try:
                ssh = self.open[host] = subprocess.Popen(ssh_command(host), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
                ssh.stdin.write(script.encode())
                ssh.stdin.close()
                lines: list[str] = []
                for raw in ssh.stdout:
                    line = raw.decode("utf-8", "replace").strip()
                    if line != "told":
                        lines.append(line)
                        continue
                    facts, lines, pause = _facts("\n".join(lines)), [], 5
                    if "cores" in facts:
                        self.told[host] = (time.time(), facts)
                ssh.wait(10)
            except (OSError, ValueError, subprocess.TimeoutExpired):
                pass
            for _ in range(pause):
                if host in self.open:
                    time.sleep(1)
            pause = min(60, pause * 2)

    def close(self, *hosts: str) -> None:
        for host in hosts or list(self.open):
            ssh = self.open.pop(host, None)
            self.told.pop(host, None)
            if ssh and ssh.poll() is None:
                ssh.kill()

    def report(self) -> dict:
        """As the agents column reads it (docs/runs.md). A computer added or removed meanwhile is noticed here."""
        mine = self.machines.all()
        if gone := set(self.open) - {m["host"] for m in mine}:
            self.close(*gone)
        rows = []
        for m in mine:
            host = m["host"]
            if host not in self.open:
                self.open[host] = None
                threading.Thread(target=self._listen, args=(host,), daemon=True).start()
            at, facts = self.told.get(host, (0, {}))
            row = {"id": host, "name": m["name"], "up": time.time() - at < self.STALE, "cores": m.get("cores", 0)}
            if row["up"]:
                row |= {k: facts[k] for k in ("cores", "ramUsed", "ramTotal", "diskFree", "diskTotal") if k in facts}
                if "load" in facts:
                    row["cpu"] = min(100, round(100 * facts["load"] / facts["cores"]))
            rows.append(row)
        return {"machines": rows, "runs": []}


def _connect(machines: Machines, as_json: bool) -> int:
    """Both computers show the same number, and the person says so on both. Shiftbar's settings speak JSON with it."""
    found: list[dict] = []

    def words(event: dict) -> str | None:
        if "looking" in event:
            at = event["looking"]["at"]
            return ("Now do the same on the other computer: in Shiftbar click + and Another computer, or `cswap machines connect`.\n"
                    f"This one is {event['looking']['name']}" + (f" ({at[0]})" if at else "") + ".")
        if "found" in event:
            found[:] = event["found"]
            return "\n".join(f"  {i}  {c['name']}  {c['system']}" for i, c in enumerate(found, 1)) + "\nWhich one? Type its number." if found else None
        if "number" in event:
            return f"\n    {event['number']}\n\nIf {event['name']} shows the same number, type it here. If not, type no."
        if "waiting" in event:
            return f"Now say yes on {event['waiting']}."
        if "done" in event:
            return f"Connected with {event['done']['name']}." + ("" if event["done"]["git"] else " It has no Git: install it there, and checks can run on it.")
        return event.get("failed")

    done: list[dict] = []

    def tell(event: dict) -> None:
        if "done" in event:
            machines.connected(event["done"])
            done.append(event["done"])
        said = json.dumps(event, ensure_ascii=False) if as_json else words(event)
        if said:
            print(said, flush=True)

    def commands():
        for line in sys.stdin:
            line = line.strip()
            if as_json:
                try:
                    said = json.loads(line)
                except ValueError:
                    continue
                if isinstance(said, dict):
                    yield said
            elif line.lower() in ("no", "n"):
                yield {"yes": False}
            elif len(digits := line.replace(" ", "")) == 6 and digits.isdigit():
                yield {"yes": True, "number": f"{digits[:3]} {digits[3:]}"}
            elif line.isdigit() and 0 < int(line) <= len(found):
                yield {"pick": found[int(line) - 1]["id"]}
            elif line:
                yield {"at": line}

    try:
        link.pair(machines.base, tell, commands())
    except ClaudeSwitchError as why:
        tell({"failed": str(why)})
    sys.stdout.flush()
    os._exit(0 if done else 1)  # a thread may still wait for the person's words


def main(argv: list[str]) -> int:
    from claude_swap.turns import root

    parser = argparse.ArgumentParser(prog="cswap machines", description="Your other computers, for checks to run on when this one is busy.")
    subs = parser.add_subparsers(dest="verb", metavar="command", required=True)
    subs.add_parser("list", help="the computers added, and those in your SSH settings").add_argument("--json", action="store_true")
    sub = subs.add_parser("add", help="connect to a computer once and use it from now on")
    sub.add_argument("host", help="its name in your SSH settings, or user@address")
    sub.add_argument("--name", help="what to call it")
    subs.add_parser("remove", help="stop using a computer and delete Shiftbar's folder there").add_argument("host")
    subs.add_parser("why", help="whether this folder's project can be sent, and what keeps it here").add_argument("folder", nargs="?", default=".")
    subs.add_parser("allow", help="let one exact file be sent although it looks private (asks first)").add_argument("file")
    sub = subs.add_parser("connect", help="connect a computer that has Shiftbar too: start this on both")
    sub.add_argument("--json", action="store_true", help=argparse.SUPPRESS)
    subs.add_parser("watch")
    sub = subs.add_parser("reach")
    sub.add_argument("--awake", action="store_true")
    sub.add_argument("host")
    sub.add_argument("cmd")
    args = parser.parse_args(argv)
    with contextlib.suppress(ImportError):  # cli.py has the system check every certificate; the line between computers has none, and nothing here uses the web
        import truststore

        truststore.extract_from_ssl()
    machines = Machines(root())
    if args.verb == "list":
        mine = machines.all()
        others = [h for h in from_ssh_config() if h not in {m["host"] for m in mine}]
        if args.json:
            print(json.dumps({"machines": mine, "found": others}, ensure_ascii=False))
            return 0
        for m in mine:
            print(f"{m['name']}  ({m['host']}, {m['cores']} cores)")
        if others:
            print("In your SSH settings, not used: " + ", ".join(others))
        elif not mine:
            print("None. Add one with: cswap machines add NAME")
        return 0
    if args.verb == "add":
        if not HOST.fullmatch(args.host):
            parser.error("not a computer's name")
        try:
            machine = machines.add(args.host, args.name)
        except Unreachable as why:
            print(f"Could not add {args.host}: {why}. It must answer to `ssh {args.host}` without asking for anything.", file=sys.stderr)
            return 1
        print(f"Added {machine['name']} ({machine['cores']} cores).")
        return 0
    if args.verb == "remove":
        said = machines.remove(args.host)
        if not said:
            print(f"{args.host} was not added.", file=sys.stderr)
            return 1
        print(said)
        return 0
    if args.verb == "reach":
        code = link.reach(machines.base, args.host, args.cmd, args.awake)
        sys.stdout.flush()
        sys.stderr.flush()
        os._exit(code)  # a thread may still wait for input that never comes
    if args.verb == "connect":
        return _connect(machines, args.json)
    if args.verb == "why":
        try:
            Project(args.folder, machines.base).take()
        except Stays as why:
            print(f"Stays on this computer: {why}.")
            return 1
        print("Can be sent.")
        return 0
    if args.verb == "allow":
        if not (sys.stdin.isatty() and sys.stdout.isatty()):
            print("Only a person at a terminal can allow a file.", file=sys.stderr)
            return 1
        file = Path(args.file).resolve()
        oid = subprocess.run(["git", "hash-object", "--", str(file)], cwd=file.parent, capture_output=True, text=True).stdout.strip()
        if not oid or input(f"Send {file.name}, exactly as it is now, to your other computers? Type yes: ").strip().lower() != "yes":
            print("Nothing changed.")
            return 1
        machines.base.mkdir(parents=True, exist_ok=True)
        with (machines.base / "allowed.txt").open("a", encoding="utf-8") as out:
            out.write(oid + "\n")
        print("Allowed until the file changes.")
        return 0
    watcher = Watcher(machines)  # watch: Shiftbar reads one report per line
    if any(link.peer_of(m["host"]) for m in machines.all()):
        link.Service(link.Links(machines.base), lambda peer: machines.drop(link.host_of(peer))).start()
    try:
        watcher.report()
        for _ in range(16):  # the first answers, before anything is said of them
            if len(watcher.told) == len(watcher.open):
                break
            time.sleep(0.5)
        while True:
            print(json.dumps(watcher.report(), ensure_ascii=False), flush=True)
            time.sleep(5)
    except (OSError, KeyboardInterrupt):  # nobody reads it any more
        return 0
    finally:
        watcher.close()
