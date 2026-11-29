"""Shared fakes for the session/transfer/oauth tests: a switcher stand-in and a `claude auth status` emulation."""

from __future__ import annotations

import importlib
import json
import subprocess
import sys
import types
from pathlib import Path

try:  # the printer belongs to the CLI area; only stand in until it exists
    importlib.import_module("claude_swap.printer")
except ImportError:
    stub = types.ModuleType("claude_swap.printer")
    for name in ("accent", "muted", "dimmed", "bolded", "yellowed"):
        setattr(stub, name, lambda text: text)
    stub.warning = lambda message, file=None: print(message, file=file)
    stub.error = lambda message: print(message, file=sys.stderr)
    sys.modules["claude_swap.printer"] = stub
    import claude_swap

    claude_swap.printer = stub

from claude_swap.exceptions import AccountNotFoundError  # noqa: E402
from claude_swap.models import Platform  # noqa: E402

ALICE = ("alice@example.com", "org-a")
BOB = ("bob@example.com", "org-b")


def creds(tag: str, **extra) -> str:
    return json.dumps({"claudeAiOauth": {"accessToken": f"at-{tag}", "refreshToken": f"rt-{tag}", "expiresAt": 4102444800000,
                                         "scopes": ["user:inference"]}, **extra})


def config(email: str, org: str, **extra) -> str:
    return json.dumps({"oauthAccount": {"emailAddress": email, "accountUuid": f"uuid-{email}", "organizationUuid": org,
                                        "organizationName": ""}, **extra})


class FakeStore:
    def __init__(self, switcher):
        self.switcher = switcher

    def _write_account_credentials(self, num, email, text):
        self.switcher.backups[(str(num), email)] = text


class FakeUsageStore:
    def __init__(self):
        self.cleared, self.adopted_with = [], None

    def clear_dead_token(self, nums, identities):
        self.cleared.append((list(nums), dict(identities)))

    def adopt(self, readings, identities, hold_s=None):
        self.adopted_with = (readings, identities, hold_s)
        return set(readings)


class FakeSwitcher:
    """Just the surface session.py and transfer.py use; state lives in plain dicts."""

    def __init__(self, tmp: Path, platform=Platform.OTHER):
        import logging

        self.backup_dir = tmp / "backup"
        self.backup_dir.mkdir(parents=True, exist_ok=True)
        self.lock_file = self.backup_dir / ".lock"
        self.sequence_file = self.backup_dir / "sequence.json"
        self.platform = platform
        self._logger = logging.getLogger("claude-swap-test")
        self.accounts: dict[str, dict] = {}
        self.active = None
        self.backups: dict[tuple[str, str], str] = {}
        self.configs: dict[tuple[str, str], str] = {}
        self.live_credentials, self.live_config_path = "", tmp / "live-config.json"
        self.current = None
        self.mapping = (None, None)
        self.live_pids: list[int] = []
        self.dead_slots: set[str] = set()
        self.consume_calls: list[tuple] = []
        self.consume_result = None
        self.adopt_result = False
        self._store = FakeStore(self)
        self._usage_store = FakeUsageStore()

    def add(self, num: int, identity: tuple[str, str], tag: str, **record) -> None:
        email, org = identity
        self.accounts[str(num)] = {"email": email, "uuid": f"uuid-{email}", "organizationUuid": org,
                                   "organizationName": "", "added": "2026-01-01T00:00:00Z", **record}
        self.backups[(str(num), email)] = creds(tag)
        self.configs[(str(num), email)] = config(email, org)

    # roster
    def _get_sequence_data(self):
        return {"activeAccountNumber": self.active, "lastUpdated": "x", "sequence": sorted(int(n) for n in self.accounts),
                "accounts": json.loads(json.dumps(self.accounts))}

    _get_sequence_data_migrated = _get_sequence_data

    def _write_json(self, path, data):
        self.active = data.get("activeAccountNumber")
        self.accounts = data["accounts"]

    def _setup_directories(self):
        pass

    def _init_sequence_file(self):
        pass

    def resolve_account(self, identifier):
        for num, record in self.accounts.items():
            if identifier in (num, record["email"]):
                return num, record["email"], record["organizationUuid"]
        raise AccountNotFoundError(f"Account not found: {identifier}")

    def _account_kind(self, num):
        return self.accounts[str(num)].get("kind", "oauth")

    def _get_current_account(self):
        return self.current

    def slot_for_directory(self, directory):
        return self.mapping

    # credentials
    def _read_account_credentials_ex(self, num, email):
        return self.backups.get((str(num), email), ""), False

    def _read_account_credentials(self, num, email):
        return self.backups.get((str(num), email), "")

    def read_account_config(self, num, email):
        return self.configs.get((str(num), email), "")

    _read_account_config = read_account_config

    def _write_account_credentials(self, num, email, text):
        self.backups[(str(num), email)] = text

    def _write_account_config(self, num, email, text):
        self.configs[(str(num), email)] = text

    def _read_credentials(self):
        return self.live_credentials

    def _get_claude_config_path(self):
        return self.live_config_path

    def _live_session_pids(self, num, email):
        return self.live_pids

    def _slot_token_dead(self, num):
        return str(num) in self.dead_slots

    # the gates
    def consume_backup_grant(self, num, email, creds_text):
        from claude_swap.oauth import RefreshOutcome

        self.consume_calls.append((num, email))
        return self.consume_result or RefreshOutcome(creds_text, None)

    def _adopt_session_credential(self, num, email, org, live=False):
        return self.adopt_result


def fake_claude_status(profile_logged_in=True):
    """A `subprocess.run` stand-in answering `claude auth status --json` from the profile's files."""

    def run(cmd, env=None, **kwargs):
        root = Path(env["CLAUDE_CONFIG_DIR"])
        status = {"loggedIn": False, "authMethod": "none"}
        try:
            account = json.loads((root / ".claude.json").read_text())["oauthAccount"]
            if (root / ".credentials.json").exists():
                status = {"loggedIn": True, "authMethod": "claude.ai", "email": account["emailAddress"],
                          "orgId": account.get("organizationUuid")}
        except (OSError, ValueError, KeyError):
            pass
        return subprocess.CompletedProcess(cmd, 0, stdout=json.dumps(status), stderr="")

    return run
