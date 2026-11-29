"""A real ClaudeAccountSwitcher over a throwaway home, with synthetic accounts. No network, no real stores."""

from __future__ import annotations

import json
import time
from pathlib import Path

from claude_swap.models import Platform
from claude_swap.switcher import ClaudeAccountSwitcher

FAR = 4102444800000  # year 2100, in ms


def creds(tag: str, expires: int = FAR, **extra) -> str:
    return json.dumps({"claudeAiOauth": {"accessToken": f"at-{tag}", "refreshToken": f"rt-{tag}", "expiresAt": expires,
                                         "scopes": ["user:inference"]}, **extra})


def account_config(email: str, org: str = "", uuid: str | None = None, **extra) -> str:
    return json.dumps({"oauthAccount": {"emailAddress": email, "accountUuid": uuid if uuid is not None else f"uuid-{email}",
                                        "organizationUuid": org, "organizationName": ""}, **extra})


class Rig:
    def __init__(self, home: Path):
        self.home = home
        self.sw = ClaudeAccountSwitcher()
        self.sw.platform = Platform.OTHER  # file backend everywhere
        self.sw._setup_directories()
        self.sw._init_sequence_file()
        self.claude_json = home / ".claude.json"
        self.live_file = home / ".claude" / ".credentials.json"

    def seed(self, num: int, email: str, org: str = "", tag: str | None = None, uuid: str | None = None, **record) -> str:
        """A managed slot: backup credential, config copy and roster record. Returns the credential text."""
        tag = tag or f"{num}"
        text = creds(tag)
        data = self.sw._get_sequence_data()
        data["accounts"][str(num)] = {"email": email, "uuid": f"uuid-{email}" if uuid is None else uuid,
                                      "organizationUuid": org, "organizationName": "", "added": "2026-01-01T00:00:00Z",
                                      **record}
        self.sw._write_roster(data)
        self.sw._store._write_account_credentials(str(num), email, text)
        self.sw._write_account_config(str(num), email, account_config(email, org, uuid))
        return text

    def make_live(self, email: str, org: str = "", text: str | None = None, **config_extra) -> str:
        text = text if text is not None else creds("live-" + email)
        self.live_file.parent.mkdir(parents=True, exist_ok=True)
        self.live_file.write_text(text, encoding="utf-8")
        self.claude_json.write_text(account_config(email, org, **config_extra), encoding="utf-8")
        return text

    def set_active(self, num: int | None) -> None:
        data = self.sw._get_sequence_data()
        data["activeAccountNumber"] = num
        self.sw._write_json(self.sw.sequence_file, data)

    def roster(self) -> dict:
        return json.loads(self.sw.sequence_file.read_text(encoding="utf-8"))

    def live_text(self) -> str:
        return self.live_file.read_text(encoding="utf-8")

    def live_email(self) -> str:
        return json.loads(self.claude_json.read_text(encoding="utf-8"))["oauthAccount"]["emailAddress"]

    def backup(self, num: int, email: str) -> str:
        return self.sw._store._read_account_credentials(str(num), email)

    def stash_reasons(self) -> list[str]:
        return sorted(meta.get("reason") for meta in self.sw.list_unclaimed_credentials().values())


def wait_mtime_tick() -> None:
    time.sleep(0.02)
