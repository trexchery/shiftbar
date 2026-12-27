"""A project's files as one Git commit, for a check that runs on another of the person's computers; and its results back.

The commit is made in a side repository of ours, so the project's own .git is never written. It has no parent (no history
goes along), holds what `git add -A` would (nothing ignored), and is refused when a file's name or content looks private.
"""

from __future__ import annotations

import contextlib
import hashlib
import os
import re
import shutil
import stat
import subprocess
import time
from pathlib import Path

from claude_swap.locking import FileLock

RULES = 5  # part of the name of the list of files found clean: raise it when the rules below change
MOST_BYTES = 200 * 2**20
MOST_BACK, MOST_FILES_BACK = 100 * 2**20, 2000  # a check that changes more than this is not a check
MARKERS = (".shiftbar-local", ".any-check-local")  # a file by this name in a folder keeps everything under it on this computer
IDENTITY = {"GIT_AUTHOR_NAME": "shiftbar", "GIT_AUTHOR_EMAIL": "shiftbar@localhost", "GIT_COMMITTER_NAME": "shiftbar",
            "GIT_COMMITTER_EMAIL": "shiftbar@localhost", "GIT_AUTHOR_DATE": "@0 +0000", "GIT_COMMITTER_DATE": "@0 +0000"}

PRIVATE_NAME = re.compile(r"""(?ix)(?:^|/)(?:
    \.env(?:\.(?!example$|sample$|template$|dist$)[^/]*)? | [^/]+\.env | \.envrc | \.dev\.vars[^/]* | [^/]*cookies?\.(?:txt|sqlite3?|db) | [^/]+\.har | \.netrc | \.pypirc | \.git-credentials | \.htpasswd |
    id_(?:rsa|dsa|ecdsa|ed25519)[^/]* | [^/]*\.(?:pem|key|p12|pfx|ppk|jks|keystore|kdbx|ovpn|dcm|dicom) | [^/]*\.tfstate(?:\.backup)? |
    (?:.*/)?\.(?:aws|ssh|gnupg|kube)/.+ | (?:.*/)?\.docker/config\.json | credentials? |
    (?:[^/]*(?:passwords|passwd|logins)[^/]*|password)\.(?:txt|csv|tsv|xlsx?|md|docx?) |
    [^/]*(?:patients|patient[-_]?(?:records?|data|list|export|info)|medical[-_]?records?)[^/]*\.(?:csv|tsv|txt|json|ndjson|jsonl|xml|hl7|xlsx?|pdf|docx?|sql|db|sqlite3?|parquet|zip) |
    [^/]*(?:credentials?|secrets?|keypair|wallet|service[-_]?account)[^/]*\.(?:json|ya?ml|toml|txt|csv) |
    (?:patients?|medical[-_]?records?|private[-_]?data)/.+ )$""")
# A file Git does not track yet goes only when it is plainly part of the program; anything else (a scan, a photo, a dump) may be private.
SOURCE = re.compile(r"""(?ix)(?:^|/)[^/.]+$ | (?:^|/)\.[\w-]+(?:rc|ignore|attributes|config|keep|version|modules)$ | \.(?:
    py[iwx]? | pxd | ipy | toml | config | cfg | ini | json[c5]? | ya?ml | [cm]?[jt]sx? | vue | svelte | astro | html? | css | s[ac]ss | less | styl | graphqls? | gql | proto | prisma |
    c | h | cc | cpp | cxx | hh | hpp | hxx | inl | m | mm | cs | csx | csproj | fs | fsx | fsproj | vb | vbproj | sln | slnx | props | targets | resx | xaml | razor | cshtml |
    go | mod | sum | rs | lock | swift | kts? | java | scala | sbt | groovy | gradle | clj[sc]? | edn | ex | exs | eex | heex | erl | hrl | elm | hs | cabal | ml | mli | dart | lua |
    r | jl | nim | zig | v | vh | sv | svh | vhdl? | sol | vy | move | cairo | lean | coq | agda | idr | thy | f | f90 | f95 | for | pas | d | cr | php | phtml | twig | blade | rb | rake | gemspec | erb | haml | slim | pl | pm | t |
    sh | bash | zsh | fish | ps1 | psm1 | psd1 | bat | cmd | awk | sed | mk | make | cmake | bazel | bzl | nix | tf | hcl | dockerfile | md | mdx | rst | adoc | tex | txt | snap | golden | feature | tmpl | tpl | j2 | mustache | hbs | ejs | pug |
    wgsl | glsl | hlsl | metal | vert | frag | comp | cl | cu | cuh | s | asm | ll | wat | xml | xsd | xsl | plist | strings | example | sample | template)$""")
SECRET = re.compile(rb"""(?x)
    -----BEGIN[ A-Z]*PRIVATE[ ]KEY(?:[ ]BLOCK)?-----\s*[\r\n\\]+[A-Za-z0-9+/=:\s\\,-]{40} |
    \b(?:AKIA|ASIA)[A-Z0-9]{16}\b | \bgh[pousr]_[A-Za-z0-9]{30,} | \bgithub_pat_[A-Za-z0-9_]{30,} | \bglpat-[A-Za-z0-9_-]{20,} |
    \bxox[abprs]-[A-Za-z0-9-]{20,} | \bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{32,} | \b[sr]k_live_[A-Za-z0-9]{20,} | \bAIza[A-Za-z0-9_-]{35} |
    \bnpm_[A-Za-z0-9]{36} | _(?:authToken|auth|password)\s*=\s*["']?[^\s$"']{8} | \beyJ[A-Za-z0-9_-]{15,}\.eyJ[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{20,} |
    \b[a-z][a-z0-9+.-]{1,15}://[^\s/:@"'<>{}$%]+:(?!password@|pass@|secret@|postgres@|root@|test@)[^\s/@"'<>{}$%*]{8,}@(?!localhost|127\.0\.0\.1)[a-z0-9-]+(?:\.[a-z]|\.[a-z0-9.-]+|:\d|/)""")
ASSIGNED = re.compile(rb"""(?i)(?:password|passwd|secret(?:[_-]?(?:access[_-]?)?key)?|api[_-]?key|access[_-]?key|private[_-]?key|token|mnemonic|seed[_-]?phrase)"""
                      rb"""(?:["']\s*,|["']?\s*(?::\s*[\w.\[\]| ]{1,40}=|=>|=|:))\s*["']([^"'\s$<>{}]{20,})["']""")
# "Server=db;User Id=sa;Password=…;"
CONNECTS = re.compile(rb"""(?i)\b(?:server|data[ ]source|host|user[ ]?id|uid|username|database)\s*=[^"'\r\n]{0,200}?\b(?:password|pwd)\s*=\s*([^;"'\s$<>{}()]{8,})""")
# In settings, where a value needs no quotes and may be short.
SETTING = re.compile(rb"""(?im)^[ \t]*(?:export[ \t]+|-[ \t]+)?["']?[\w.-]*(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?key|private[_-]?key|token|passphrase)["']?[ \t]*[:=][ \t]*"""
                     rb"""["']?([^\s"'$<>{}()\[\],;]{10,})["']?[ \t]*(?:\#.*)?\r?$""")
# {"token": "…"} in a data file, all on one line perhaps.
FIELD = re.compile(rb"""(?i)["'][\w.-]*(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?key|private[_-]?key|token|passphrase|secret[_-]?key)["']\s*:\s*["']([^"'\s$<>{}]{8,})["']""")
FIELDS = re.compile(r"(?i)\.(?:json[c5l]?|ndjson|webmanifest)$")
# What must never be written by a check that ran elsewhere: files an agent, an editor, Git or the system acts on by itself.
ACTS = re.compile(r"""(?ix)(?:^|/)(?:\.(?:claude|codex|gemini|grok|agents?|cursor|windsurf|vscode|idea|husky|githooks|github|gitlab|circleci|devcontainer|direnv|aws|ssh)(?:/|$) |
    (?:\.mcp\.json|\.envrc|\.npmrc|\.yarnrc(?:\.yml)?|\.pnp\.c?js|\.gitattributes|\.gitmodules|\.gitconfig|\.gitlab-ci\.yml|\.pre-commit-config\.yaml|\.?lefthook\.ya?ml|\.?mise\.toml|
       \.shiftbar-local|CLAUDE(?:\.local)?\.md|AGENTS(?:\.override)?\.md|GEMINI\.md|\.cursorrules|\.windsurfrules|autorun\.inf|desktop\.ini|sitecustomize\.py|usercustomize\.py)$) |
    \.(?:exe|com|scr|pif|dll|sys|cpl|msi|msix|bat|cmd|ps1|psm1|psd1|vbs|vbe|wsf|wsh|hta|lnk|url|reg|jar|app|command|workspace|code-workspace|pth|so|dylib|node)$ """)
SETTINGS = re.compile(r"(?i)(?:^|/)(?:[^/.]+|\.[^/.]+|[^/]*\.(?:env[^/]*|ini|cfg|cnf|conf|config|properties|ya?ml|toml|txt|sh|bash|zsh|fish|tfvars|service|sample|local))$")
PRETEND = re.compile(rb"(?i)example|sample|placeholder|change.?me|dummy|fake|mock|test|your[-_]|xxxx|0123456|abcdef|redacted|\*\*\*")


class Stays(Exception):
    """This project's check stays on this computer; the text says why, `name` which file is the reason."""

    def __init__(self, why: str, name: str | None = None):
        super().__init__(why)
        self.name = name


def _writable(remove, path, _):
    """Git keeps its files read-only, which Windows does not delete."""
    os.chmod(path, stat.S_IWRITE)
    remove(path)


def _plain() -> dict[str, str]:
    """The environment without Git's own variables: a check may be started by a Git hook, whose GIT_DIR points elsewhere."""
    return {k: v for k, v in os.environ.items() if not k.startswith("GIT_") or k in ("GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM", "GIT_CONFIG_NOSYSTEM")}


def _git(args: list[str], *, cwd: Path, env: dict | None = None, data: bytes | None = None, timeout: float = 120, fine: tuple[int, ...] = (0,)) -> bytes:
    try:
        done = subprocess.run(["git", "--no-replace-objects", *args], cwd=cwd, env=_plain() if env is None else env, input=data, capture_output=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired):
        raise Stays("Git did not answer") from None
    if done.returncode not in fine:
        raise Stays(f"git {args[0]} did not work here")
    return done.stdout


def _names(raw: bytes) -> list[str]:
    return [os.fsdecode(n) if os.name != "nt" else n.decode("utf-8", "surrogateescape") for n in raw.split(b"\0") if n]


def looks_secret(data: bytes, name: str = "") -> bool:
    if data[:2] in (b"\xff\xfe", b"\xfe\xff") or b"\0" in data[:200]:  # UTF-16, as PowerShell's `>` writes it
        data += b"\n" + data.lstrip(b"\xff\xfe").replace(b"\0", b"")
    if SECRET.search(data):
        return True
    rules = [(ASSIGNED, 12), (CONNECTS, 7)] + ([(SETTING, 8)] if SETTINGS.search(name) else []) + ([(FIELD, 7)] if FIELDS.search(name) else [])
    return any(re.search(rb"[0-9]", value) and re.search(rb"[A-Za-z]", value) and not PRETEND.search(value) and len(set(value)) >= varied
               for rule, varied in rules for value in rule.findall(data))


def _oid(key: str) -> str:
    return re.match(r"(?:[0-9a-f]{64}|[0-9a-f]{40})", key)[0]


def _gits_own(part: str) -> bool:
    """Whether a file system may take this for `.git`: Windows for its short name, macOS for one with invisible characters in it."""
    plain = re.sub("[\u200b-\u200f\u202a-\u202e\u2060-\u206f\ufeff]", "", part).lower().rstrip(". ")
    return plain == ".git" or re.fullmatch(r"\.?git~\d+", plain) is not None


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
            done = subprocess.run(["git", "config", "--get", name], cwd=self.root, env=_plain(), capture_output=True, encoding="utf-8", errors="surrogateescape", timeout=20)
            if done.returncode == 0 and done.stdout.strip():
                self.options += ["-c", f"{name}={done.stdout.strip()}"]
        self.options += ["-c", "core.safecrlf=false", "-c", "core.hooksPath=/dev/null", "-c", "gc.auto=0"]

    def git(self, *args: str, data: bytes | None = None, env: dict | None = None, timeout: float = 120, fine: tuple[int, ...] = (0,)) -> bytes:
        return _git([*self.options, *args], cwd=self.root, data=data, timeout=timeout, fine=fine,
                    env={**_plain(), "GIT_DIR": str(self.side), "GIT_WORK_TREE": str(self.root), "GIT_INDEX_FILE": str(self.index), **IDENTITY, **(env or {})})

    def _open(self) -> None:
        if not (self.side / "HEAD").exists():
            self.side.parent.mkdir(parents=True, exist_ok=True)
            _git(["init", "-q", "--bare", str(self.side)], cwd=self.root)
            _git(["--git-dir", str(self.side), "config", "core.bare", "false"], cwd=self.root)
        (self.side / "objects" / "info" / "alternates").write_text(self.objects.as_posix() + "\n", encoding="utf-8", newline="\n")
        (self.side / "info").mkdir(exist_ok=True)
        (self.side / "info" / "exclude").write_bytes(self.exclude.read_bytes() if self.exclude.is_file() else b"")

    def _tidy(self) -> None:
        """Once a week: what no check needs any more goes, and so do the copies of projects unused for a month."""
        mark = self.side / "tidied"
        if mark.exists() and time.time() - mark.stat().st_mtime < 7 * 86400:
            return
        mark.touch()
        for index in self.side.glob("index-*"):  # they name files by what is about to go; the next check writes them anew
            index.unlink(missing_ok=True)
        with contextlib.suppress(OSError, ValueError, subprocess.SubprocessError):
            self.git("gc", "-q", "--prune=1.day.ago", timeout=300)
        for other in self.side.parent.glob("*.git"):
            used = other / "tidied"
            if other == self.side or used.exists() and time.time() - used.stat().st_mtime < 30 * 86400:
                continue
            lock = FileLock(other.with_suffix(".lock"), timeout=0)
            if lock.acquire():
                try:
                    shutil.rmtree(other, onexc=_writable)
                except OSError:
                    pass
                finally:
                    lock.release()

    def _allowed(self) -> set[str]:
        try:
            return set((self.base / "allowed.txt").read_text(encoding="utf-8").split())
        except OSError:
            return set()

    def take(self) -> tuple[str, str]:
        """(commit, tree) of the files as they are now; raises Stays for any doubt."""
        with self.lock:
            self._open()
            self._tidy()
            for left in (f"{self.index}.lock", self.side / "refs" / "shiftbar" / "last.lock"):  # of a check that was killed: ours is held now
                Path(left).unlink(missing_ok=True)
            if _git(["ls-files", "-ci", "--exclude-standard", "-z"], cwd=self.root):
                raise Stays("the project tracks files that it also ignores")
            tracked = set(_names(_git(["ls-files", "-z"], cwd=self.root)))
            # A sparse checkout marks what it leaves out the same way; only a file that is here can hide a change.
            if any((row[:1] == b"S" or row[:1].islower()) and os.path.lexists(self.root / _names(row[2:])[0]) for row in _git(["ls-files", "-v", "-z"], cwd=self.root).split(b"\0") if row):
                raise Stays("the project hides changed files from Git (skip-worktree or assume-unchanged)")
            # Git itself says which files pass a filter, wherever that is set: in the project, in .git/info or in the person's settings.
            every = _git(["ls-files", "-co", "--exclude-standard", "-z"], cwd=self.root)
            said = _git(["check-attr", "-z", "--stdin", "filter"], cwd=self.root, data=every).split(b"\0")[2::3] if every else []
            if any(value not in (b"unspecified", b"unset") for value in said):
                raise Stays("the project keeps files outside Git (LFS or another filter)")
            self.git("add", "-A", "--", str(self.root))
            # This index lives on from check to check, and Git keeps what an index has: a file ignored since is taken out of it.
            if ignored := self.git("ls-files", "-ci", "--exclude-standard", "-z"):
                self.git("update-index", "--force-remove", "-z", "--stdin", data=ignored)
            tree = self.git("write-tree").decode().strip()
            try:
                self._inspect(tree, tracked)
            except Stays as why:
                if why.name:  # what looks private does not lie about in our copy: the next tidying takes it
                    self.git("update-index", "--force-remove", "--", why.name, fine=(0, 128))
                raise
            commit = self.git("commit-tree", tree, "-m", "check").decode().strip()
            self.git("update-ref", "refs/shiftbar/last", commit)
            return commit, tree

    def _inspect(self, tree: str, tracked: set[str]) -> None:
        allowed = self._allowed()
        clean_file = self.side / f"clean-{RULES}"
        clean = set(clean_file.read_text().split()) if clean_file.exists() else set()
        look, total = {}, 0
        folders: set[str] = set()
        for row in self.git("ls-tree", "-r", "-l", "-z", tree).split(b"\0")[:-1]:
            info, raw = row.split(b"\t", 1)
            mode, _, oid, size = info.decode().split()
            name = _names(raw)[0]
            if mode == "160000":
                raise Stays(f"{name} is a repository of its own")
            total += int(size)
            folder = name.rpartition("/")[0]
            while folder and folder not in folders:
                folders.add(folder)
                folder = folder.rpartition("/")[0]
            if oid in allowed:
                continue
            if PRIVATE_NAME.search(name):
                raise Stays(f"{name} looks private", name)
            if name not in tracked and (not SOURCE.search(name) or re.search(r"(?i)cookies?\.json$", name)):
                raise Stays(f"{name} is not tracked by Git, and may be private", name)
            key = oid + ("s" if SETTINGS.search(name) else "") + ("f" if FIELDS.search(name) else "")  # as settings it is read more strictly
            if key not in clean:
                look[key] = (name, int(size))
        for folder in folders:  # on disk, not in the tree: the mark itself may be ignored
            if any(os.path.lexists(self.root / folder / mark) for mark in MARKERS):
                raise Stays(f"{folder} is marked to stay on this computer")
        if total > MOST_BYTES:
            raise Stays("the project is too large to send")
        if not look:
            return
        data = self.git("cat-file", "--batch", data="".join(_oid(key) + "\n" for key in look).encode())
        at = 0
        for key, (name, size) in look.items():
            end = data.index(b"\n", at)
            if data[at:end].split() != [_oid(key).encode(), b"blob", str(size).encode()]:
                raise Stays("the project changed while it was read")
            if looks_secret(data[end + 1:end + 1 + size], name):
                raise Stays(f"{name} looks like it holds a password or key", name)
            at = end + 1 + size + 1
        with clean_file.open("a", encoding="ascii") as out:
            out.write("".join(key + "\n" for key in look))

    # ---------------------------------------------------------------- results

    def bring_back(self, sent: str, result: str) -> tuple[list[str], list[tuple[str, str]], list[str]]:
        """Writes what the check changed there into the project. A file edited here meanwhile is kept, and the other copy put
        beside it as `<name>.result`. Returns (files written, files kept, each with the name of the copy beside it, files refused:
        what an agent, an editor or the system would act on by itself is never written from another computer)."""
        rows = self.git("diff-tree", "-r", "-z", "--no-renames", sent, result).split(b"\0")[:-1]
        written, kept, refused = [], [], []
        names = rows[1::2]
        if len(names) > MOST_FILES_BACK:
            raise Stays("it changed too many files")
        sizes = self.git("cat-file", "--batch-check=%(objectsize)", data=b"".join(i.split()[3] + b"\n" for i in rows[::2] if set(i.split()[3]) != {48})).split()
        if sum(int(s) for s in sizes if s.isdigit()) > MOST_BACK:
            raise Stays("it changed too much")
        # A new file this computer ignores (in the person's own settings, which the other does not have) is not wanted here.
        unwanted = set(self.git("check-ignore", "-z", "--stdin", data=b"\0".join(names), fine=(0, 1)).split(b"\0")) if names else set()
        for info, raw in zip(rows[::2], rows[1::2]):
            _, mode, before, after, _ = info.decode().lstrip(":").split()
            name = _names(raw)[0]
            target = self._inside(name)
            if raw in unwanted or target is None or mode not in ("100644", "100755", "000000"):
                continue
            if ACTS.search(name) or ACTS.search(self._where(target)):
                refused.append(name)
                continue
            here = self.git("hash-object", "--path", name, "--", str(target)).decode().strip() if target.is_file() else "0" * len(before)
            if here == after:
                continue
            same = here == before
            if mode == "000000":
                if same and target.is_file():
                    target.unlink()
                    written.append(name)
                continue
            content = self.git("cat-file", "--filters", f"{result}:{name}")
            if not same:
                beside = [target.with_name(f"{target.name}.result{n or ''}") for n in (0, *range(2, 100))]
                target = next((f for f in beside if not os.path.lexists(f) or not f.is_symlink() and f.is_file() and f.read_bytes() == content), None)
                if target is None:
                    continue
                kept.append((name, target.name))
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content)
            if mode == "100755" and os.name != "nt":
                target.chmod(0o755)
            if same:
                written.append(name)
        return written, kept, refused

    def _where(self, target: Path) -> str:
        """The name the file system really gives a file: links followed, and Windows' other spellings undone."""
        return Path(os.path.realpath(target)).relative_to(self.root).as_posix()

    def _inside(self, name: str) -> Path | None:
        """Where `name` belongs, or None for a path that could land outside the project or in Git's own files."""
        parts = name.split("/")
        if any(_gits_own(p) or p.rstrip(". ") == "" or "\\" in p or (os.name == "nt" and re.search(r'[:*?"<>|\x00-\x1f]', p)) for p in parts):
            return None
        if os.name == "nt" and any(p[-1] in ". " or re.search(r"~\d", p) for p in parts):  # Windows writes these under another name
            return None
        target = self.root.joinpath(*parts)
        real = Path(os.path.realpath(target.parent))
        if target.is_symlink() or not (real == self.root or self.root in real.parents) or any(_gits_own(p) for p in real.relative_to(self.root).parts):
            return None
        return target
