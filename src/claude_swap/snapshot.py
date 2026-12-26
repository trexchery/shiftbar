"""A project's files as one Git commit, for a check that runs on another of the person's computers; and its results back.

The commit is made in a side repository of ours, so the project's own .git is never written. It has no parent (no history
goes along), holds what `git add -A` would (nothing ignored), and is refused when a file's name or content looks private.
"""

from __future__ import annotations

import hashlib
import os
import re
import subprocess
from pathlib import Path

from claude_swap.locking import FileLock

RULES = 1  # part of the name of the list of files found clean: raise it when the rules below change
MOST_BYTES = 200 * 2**20
MARKERS = (".shiftbar-local", ".any-check-local")  # a file by this name in a folder keeps everything under it on this computer
IDENTITY = {"GIT_AUTHOR_NAME": "shiftbar", "GIT_AUTHOR_EMAIL": "shiftbar@localhost", "GIT_COMMITTER_NAME": "shiftbar",
            "GIT_COMMITTER_EMAIL": "shiftbar@localhost", "GIT_AUTHOR_DATE": "@0 +0000", "GIT_COMMITTER_DATE": "@0 +0000"}

PRIVATE_NAME = re.compile(r"""(?ix)(?:^|/)(?:
    \.env(?:\.(?!example$|sample$|template$|dist$)[^/]*)? | [^/]+\.env | \.npmrc | \.netrc | \.pypirc | \.git-credentials | \.htpasswd |
    id_(?:rsa|dsa|ecdsa|ed25519)[^/]* | [^/]*\.(?:pem|key|p12|pfx|jks|keystore|kdbx|ovpn|dcm|dicom) |
    [^/]*(?:credentials?|secrets?|keypair|wallet|service[-_]?account)[^/]*\.(?:json|ya?ml|toml|txt|csv) |
    (?:patients?|medical[-_]?records?|private[-_]?data)/.+ )$""")
STRAY = re.compile(r"(?i)\.(?:pdf|docx?|xls[xm]?|csv|tsv|parquet|sqlite3?|db|sql|dump|bak|zip|t?gz|tar|7z|rar)$")  # fine when tracked
SECRET = re.compile(rb"""(?x)
    -----BEGIN[ A-Z]*PRIVATE[ ]KEY(?:[ ]BLOCK)?-----\s*[\r\n\\]+[A-Za-z0-9+/=:\s\\,-]{40} |
    \b(?:AKIA|ASIA)[A-Z0-9]{16}\b | \bgh[pousr]_[A-Za-z0-9]{30,} | \bgithub_pat_[A-Za-z0-9_]{30,} | \bglpat-[A-Za-z0-9_-]{20,} |
    \bxox[abprs]-[A-Za-z0-9-]{20,} | \bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{32,} | \b[sr]k_live_[A-Za-z0-9]{20,} | \bAIza[A-Za-z0-9_-]{35} |
    \bnpm_[A-Za-z0-9]{36} | \beyJ[A-Za-z0-9_-]{15,}\.eyJ[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{20,} |
    \b[a-z][a-z0-9+.-]{1,15}://[^\s/:@"'<>{}$%]+:(?!password@|pass@|secret@|postgres@|root@|test@)[^\s/@"'<>{}$%*]{8,}@(?!localhost|127\.0\.0\.1)[a-z0-9.-]+\.[a-z]""")
ASSIGNED = re.compile(rb"""(?i)(?:password|passwd|secret|api[_-]?key|access[_-]?key|private[_-]?key|auth[_-]?token|access[_-]?token|mnemonic|seed[_-]?phrase)"""
                      rb"""["']?\s*(?:=|:|=>)\s*["']([^"'\s$<>{}]{20,})["']""")
PRETEND = re.compile(rb"(?i)example|sample|placeholder|change.?me|dummy|fake|mock|test|your[-_]|xxxx|0123456|abcdef|redacted|\*\*\*")


class Stays(Exception):
    """This project's check stays on this computer; the text says why."""


def _git(args: list[str], *, cwd: Path, env: dict | None = None, data: bytes | None = None, timeout: float = 120) -> bytes:
    try:
        done = subprocess.run(["git", "--no-replace-objects", *args], cwd=cwd, env=env, input=data, capture_output=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired):
        raise Stays("Git did not answer") from None
    if done.returncode:
        raise Stays(f"git {args[0]} did not work here")
    return done.stdout


def _names(raw: bytes) -> list[str]:
    return [os.fsdecode(n) if os.name != "nt" else n.decode("utf-8", "surrogateescape") for n in raw.split(b"\0") if n]


def looks_secret(data: bytes) -> bool:
    if SECRET.search(data):
        return True
    for found in ASSIGNED.finditer(data):
        value = found[1]
        if re.search(rb"[0-9]", value) and re.search(rb"[A-Za-z]", value) and not PRETEND.search(value) and len(set(value)) >= 12:
            return True
    return False


class Project:
    """The Git project around `folder`."""

    def __init__(self, folder: str | Path, base: Path):
        folder = Path(folder).resolve()
        for parent in (folder, *folder.parents):
            if any((parent / name).exists() for name in MARKERS):
                raise Stays("the project is marked to stay on this computer")
        self.root = Path(_git(["rev-parse", "--show-toplevel"], cwd=folder).decode().strip()).resolve()
        common = Path(_git(["rev-parse", "--path-format=absolute", "--git-common-dir"], cwd=folder).decode().strip())
        self.objects = common / "objects"
        self.exclude = common / "info" / "exclude"
        self.rel = folder.relative_to(self.root).as_posix()
        self.key = hashlib.sha256(os.path.normcase(str(common)).encode()).hexdigest()[:16]  # shared by the project's worktrees
        self.side = base / "projects" / f"{self.key}.git"
        self.base = base
        self.lock = FileLock(self.side.with_suffix(".lock"), timeout=120)
        self.index = self.side / f"index-{hashlib.sha256(os.path.normcase(str(self.root)).encode()).hexdigest()[:12]}"
        self.options: list[str] = []
        for name in ("core.autocrlf", "core.eol", "core.excludesFile"):
            done = subprocess.run(["git", "config", "--get", name], cwd=self.root, capture_output=True, text=True, timeout=20)
            if done.returncode == 0 and done.stdout.strip():
                self.options += ["-c", f"{name}={done.stdout.strip()}"]
        self.options += ["-c", "core.safecrlf=false", "-c", "core.hooksPath=/dev/null", "-c", "gc.auto=0"]

    def git(self, *args: str, data: bytes | None = None, env: dict | None = None, timeout: float = 120) -> bytes:
        clean = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        return _git([*self.options, *args], cwd=self.root, data=data, timeout=timeout,
                    env={**clean, "GIT_DIR": str(self.side), "GIT_WORK_TREE": str(self.root), "GIT_INDEX_FILE": str(self.index), **IDENTITY, **(env or {})})

    def _open(self) -> None:
        if not (self.side / "HEAD").exists():
            self.side.parent.mkdir(parents=True, exist_ok=True)
            _git(["init", "-q", "--bare", str(self.side)], cwd=self.root)
            _git(["--git-dir", str(self.side), "config", "core.bare", "false"], cwd=self.root)
        (self.side / "objects" / "info" / "alternates").write_text(self.objects.as_posix() + "\n", encoding="utf-8", newline="\n")
        (self.side / "info").mkdir(exist_ok=True)
        (self.side / "info" / "exclude").write_bytes(self.exclude.read_bytes() if self.exclude.is_file() else b"")

    def _allowed(self) -> set[str]:
        try:
            return set((self.base / "allowed.txt").read_text(encoding="utf-8").split())
        except OSError:
            return set()

    def take(self) -> tuple[str, str]:
        """(commit, tree) of the files as they are now; raises Stays for any doubt."""
        with self.lock:
            self._open()
            if _git(["ls-files", "-ci", "--exclude-standard", "-z"], cwd=self.root):
                raise Stays("the project tracks files that it also ignores")
            tracked = set(_names(_git(["ls-files", "-z"], cwd=self.root)))
            if any("filter=" in line for line in self._attributes(tracked)):
                raise Stays("the project keeps files outside Git (LFS or another filter)")
            self.git("add", "-A", "--", str(self.root))
            tree = self.git("write-tree").decode().strip()
            self._inspect(tree, tracked)
            commit = self.git("commit-tree", tree, "-m", "check").decode().strip()
            self.git("update-ref", "refs/shiftbar/last", commit)
            return commit, tree

    def _attributes(self, tracked: set[str]) -> list[str]:
        lines = []
        for name in tracked:
            if name.rsplit("/", 1)[-1] == ".gitattributes":
                try:
                    lines += (self.root / name).read_text(encoding="utf-8", errors="replace").splitlines()
                except OSError:
                    continue
        return [line for line in lines if not line.lstrip().startswith("#")]

    def _inspect(self, tree: str, tracked: set[str]) -> None:
        allowed = self._allowed()
        clean_file = self.side / f"clean-{RULES}"
        clean = set(clean_file.read_text().split()) if clean_file.exists() else set()
        look, total = {}, 0
        for row in self.git("ls-tree", "-r", "-l", "-z", tree).split(b"\0")[:-1]:
            info, raw = row.split(b"\t", 1)
            mode, _, oid, size = info.decode().split()
            name = _names(raw)[0]
            if mode == "160000":
                raise Stays(f"{name} is a repository of its own")
            total += int(size)
            if oid in allowed:
                continue
            if PRIVATE_NAME.search(name):
                raise Stays(f"{name} looks private")
            if name not in tracked and STRAY.search(name):
                raise Stays(f"{name} is a data file Git does not track")
            if oid not in clean:
                look[oid] = (name, int(size))
        if total > MOST_BYTES:
            raise Stays("the project is too large to send")
        if not look:
            return
        data = self.git("cat-file", "--batch", data="".join(f"{oid}\n" for oid in look).encode())
        at = 0
        for oid, (name, size) in look.items():
            end = data.index(b"\n", at)
            if data[at:end].split() != [oid.encode(), b"blob", str(size).encode()]:
                raise Stays("the project changed while it was read")
            if looks_secret(data[end + 1:end + 1 + size]):
                raise Stays(f"{name} looks like it holds a password or key")
            at = end + 1 + size + 1
        with clean_file.open("a", encoding="ascii") as out:
            out.write("".join(oid + "\n" for oid in look))

    # ---------------------------------------------------------------- results

    def bring_back(self, sent: str, result: str) -> tuple[int, list[str]]:
        """Writes what the check changed there into the project. A file edited here meanwhile is kept, and the other copy put
        beside it as `<name>.result`. Returns (files written, files kept with a copy beside them)."""
        rows = self.git("diff-tree", "-r", "-z", "--no-renames", sent, result).split(b"\0")[:-1]
        written, kept = 0, []
        for info, raw in zip(rows[::2], rows[1::2]):
            _, mode, before, after, _ = info.decode().lstrip(":").split()
            name = _names(raw)[0]
            target = self._inside(name)
            if target is None or mode not in ("100644", "100755", "000000"):
                continue
            here = self.git("hash-object", "--path", name, "--", str(target)).decode().strip() if target.is_file() else "0" * len(before)
            if here == after:
                continue
            same = here == before
            if mode == "000000":
                if same and target.is_file():
                    target.unlink()
                    written += 1
                continue
            content = self.git("cat-file", "--filters", f"{result}:{name}")
            if not same:
                target = target.with_name(target.name + ".result")
                kept.append(name)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content)
            if mode == "100755" and os.name != "nt":
                target.chmod(0o755)
            written += 1
        return written, kept

    def _inside(self, name: str) -> Path | None:
        """Where `name` belongs, or None for a path that could land outside the project or in Git's own files."""
        parts = name.split("/")
        if any(p.lower().rstrip(". ") in ("", ".", "..", ".git") or "\\" in p or (os.name == "nt" and re.search(r'[:*?"<>|\x00-\x1f]', p)) for p in parts):
            return None
        target = self.root.joinpath(*parts)
        real = Path(os.path.realpath(target.parent))
        if target.is_symlink() or not (real == self.root or self.root in real.parents):
            return None
        return target
