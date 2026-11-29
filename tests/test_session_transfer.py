"""transfer.py: export/import archives and usage import (synthetic data, in-memory switcher)."""

from __future__ import annotations

import io
import json
import stat
import sys

import pytest

from ._session_rig import ALICE, BOB, FakeSwitcher, config, creds  # isort: skip
from claude_swap import transfer
from claude_swap.exceptions import TransferError
from claude_swap.models import Platform


@pytest.fixture
def src(tmp_path):
    switcher = FakeSwitcher(tmp_path / "src", Platform.WINDOWS)
    switcher.add(1, ALICE, "a", alias="work")
    switcher.add(3, BOB, "b")
    switcher.active = 1
    return switcher


@pytest.fixture
def dst(tmp_path):
    return FakeSwitcher(tmp_path / "dst", Platform.MACOS)


def export_doc(switcher, tmp_path, **kwargs):
    path = tmp_path / "out.json"
    transfer.export_accounts(switcher, str(path), **kwargs)
    return json.loads(path.read_text()), path


def test_slim_export_shape(src, tmp_path, capsys):
    doc, path = export_doc(src, tmp_path)
    assert doc["version"] == 1 and doc["encrypted"] is False and doc["exportedFrom"] == "windows"
    assert doc["activeAccountNumber"] == 1 and [a["number"] for a in doc["accounts"]] == [1, 3]
    first = doc["accounts"][0]
    assert first["alias"] == "work" and "alias" not in doc["accounts"][1]
    assert set(first["credentials"]) == {"claudeAiOauth"} and set(first["config"]) == {"oauthAccount"}
    assert path.read_text().endswith("\n")
    err = capsys.readouterr().err
    assert "plain-text tokens" in err and "Exported 2 account(s)" in err
    if sys.platform != "win32":
        assert stat.S_IMODE(path.stat().st_mode) == 0o600


def test_slim_drops_siblings_and_full_keeps_them(src, tmp_path):
    src.backups[("3", BOB[0])] = creds("b", mcpOAuth={"s": 1})
    src.configs[("3", BOB[0])] = config(*BOB, projects={"/x": {}})
    slim, _ = export_doc(src, tmp_path)
    full, _ = export_doc(src, tmp_path, full=True)
    assert "mcpOAuth" not in slim["accounts"][1]["credentials"] and "projects" not in slim["accounts"][1]["config"]
    assert full["accounts"][1]["credentials"]["mcpOAuth"] == {"s": 1} and "projects" in full["accounts"][1]["config"]


def test_stdout_export_is_pure_json(src, capsys):
    transfer.export_accounts(src, "-")
    out, err = capsys.readouterr()
    assert json.loads(out)["accounts"] and "plain-text tokens" in err


def test_active_account_is_exported_from_the_live_login(src, tmp_path):
    src.current = ALICE
    src.live_credentials = creds("a-live")
    src.live_config_path.write_text(config(*ALICE))
    doc, _ = export_doc(src, tmp_path)
    assert doc["accounts"][0]["credentials"]["claudeAiOauth"]["refreshToken"] == "rt-a-live"
    assert doc["accounts"][1]["credentials"]["claudeAiOauth"]["refreshToken"] == "rt-b"
    src.live_credentials = ""
    with pytest.raises(TransferError, match="live login or config is missing"):
        transfer.export_accounts(src, str(tmp_path / "x.json"))


def test_broken_slots_are_skipped_unless_named(src, tmp_path, capsys):
    del src.backups[("3", BOB[0])]
    doc, _ = export_doc(src, tmp_path)
    assert [a["number"] for a in doc["accounts"]] == [1] and "Skipping Account-3 (bob@example.com)" in capsys.readouterr().err
    with pytest.raises(TransferError, match="Account-3"):
        transfer.export_accounts(src, str(tmp_path / "y.json"), account="3")
    del src.backups[("1", ALICE[0])]
    with pytest.raises(TransferError, match="no accounts"):
        transfer.export_accounts(src, str(tmp_path / "z.json"))
    src.configs[("1", ALICE[0])] = json.dumps({"theme": "dark"})
    src.backups[("1", ALICE[0])] = creds("a")
    with pytest.raises(TransferError, match="no oauthAccount"):
        transfer.export_accounts(src, str(tmp_path / "w.json"), account="alice@example.com")


def test_export_refuses_a_directory_destination(src, tmp_path):
    with pytest.raises(TransferError, match="directory"):
        transfer.export_accounts(src, str(tmp_path))


def test_round_trip_keeps_slots_alias_and_seeds_active(src, dst, tmp_path):
    _, path = export_doc(src, tmp_path)
    counts = transfer.import_accounts(dst, str(path))
    assert counts == {"imported": 2, "overwritten": 0, "skipped": 0, "replaced": 0}
    assert sorted(dst.accounts) == ["1", "3"] and dst.accounts["1"]["alias"] == "work" and dst.active == 1
    assert json.loads(dst.backups[("1", ALICE[0])])["claudeAiOauth"]["refreshToken"] == "rt-a"
    assert json.loads(dst.configs[("3", BOB[0])])["oauthAccount"]["emailAddress"] == BOB[0]
    assert dst.accounts["3"]["organizationUuid"] == "org-b" and dst._usage_store.cleared


def test_a_taken_slot_is_reallocated_and_active_follows_it(src, dst, tmp_path):
    dst.add(1, ("other@example.com", ""), "o")
    dst.add(2, ("third@example.com", ""), "t")
    _, path = export_doc(src, tmp_path)
    transfer.import_accounts(dst, str(path))
    slots = {r["email"]: n for n, r in dst.accounts.items()}
    assert slots[ALICE[0]] == "3" and slots[BOB[0]] == "4" and dst.active == 3  # not the envelope's slot 1


def test_an_alias_held_by_another_local_account_is_dropped_with_a_warning(src, dst, tmp_path, capsys):
    dst.add(5, ("local@example.com", ""), "l", alias="work")
    _, path = export_doc(src, tmp_path)
    transfer.import_accounts(dst, str(path))
    assert "alias" not in dst.accounts["1"] and dst.accounts["5"]["alias"] == "work"
    assert "alias 'work'" in capsys.readouterr().err


def test_existing_accounts_are_skipped_without_force_and_overwritten_in_place_with_it(src, dst, tmp_path, capsys):
    _, path = export_doc(src, tmp_path)
    transfer.import_accounts(dst, str(path))
    dst.active = 3
    src.backups[("1", ALICE[0])] = creds("a-newer")
    _, path = export_doc(src, tmp_path)
    counts = transfer.import_accounts(dst, str(path))
    assert counts["skipped"] == 2 and "Skipped alice@example.com (already exists, use --force)" in capsys.readouterr().err
    assert "a-newer" not in dst.backups[("1", ALICE[0])]
    dst.live_pids = [4242]
    counts = transfer.import_accounts(dst, str(path), force=True)
    err = capsys.readouterr().err
    assert counts["overwritten"] == 2 and "rt-a-newer" in dst.backups[("1", ALICE[0])] and dst.active == 3  # kept
    assert "PID 4242" in err and "Done: 0 imported, 2 overwritten, 0 skipped" in err


def test_a_dead_token_slot_is_replaced_without_force(src, dst, tmp_path, capsys):
    _, path = export_doc(src, tmp_path)
    transfer.import_accounts(dst, str(path))
    dst.dead_slots = {"1"}
    src.backups[("1", ALICE[0])] = creds("a-relogin")
    _, path = export_doc(src, tmp_path)
    counts = transfer.import_accounts(dst, str(path))
    assert counts["replaced"] == 1 and counts["skipped"] == 1 and "rt-a-relogin" in dst.backups[("1", ALICE[0])]
    err = capsys.readouterr().err
    assert "replaced (dead token)" in err and "Cleared the dead-token strike" in err
    assert dst._usage_store.cleared[-1] == (["1"], {"1": ALICE})


def test_the_live_login_note(src, dst, tmp_path, capsys):
    _, path = export_doc(src, tmp_path)
    dst.current = ALICE
    transfer.import_accounts(dst, str(path))
    assert "cswap --switch-to 1 --force" in capsys.readouterr().err


def test_stdin_and_in_memory_text(src, dst, tmp_path, monkeypatch):
    _, path = export_doc(src, tmp_path)
    monkeypatch.setattr(sys, "stdin", io.StringIO(path.read_text()))
    assert transfer.import_accounts(dst, "-")["imported"] == 2
    other = FakeSwitcher(tmp_path / "other")
    assert transfer.import_accounts(other, "<enroll>", force=True, text=path.read_text())["imported"] == 2


def test_api_key_accounts_round_trip(src, dst, tmp_path):
    src.backups[("3", BOB[0])] = "sk-ant-api03-SYNTHETIC\n"
    src.accounts["3"]["kind"] = "api_key"
    doc, path = export_doc(src, tmp_path)
    assert doc["accounts"][1]["credentials"] == "sk-ant-api03-SYNTHETIC" and doc["accounts"][1]["kind"] == "api_key"
    transfer.import_accounts(dst, str(path))
    assert dst.backups[("3", BOB[0])] == "sk-ant-api03-SYNTHETIC" and dst.accounts["3"]["kind"] == "api_key"


def envelope(*accounts, **top):
    return json.dumps({"version": 1, "encrypted": False, "accounts": list(accounts), **top})


def entry(number=1, email="a@example.com", **kw):
    return {"number": number, "email": email, "credentials": json.loads(creds("x")),
            "config": json.loads(config(email, "")), **kw}


@pytest.mark.parametrize("document, message", [
    ("{not json", "not valid JSON"),
    ("[]", "not a JSON object"),
    (json.dumps({"version": 2, "accounts": [entry()]}), "unsupported export version"),
    (envelope(entry(), encrypted=True), "encrypted"),
    (envelope(), "no accounts"),
    (envelope(entry(email="../../evil@example.com")), "invalid email"),
    (envelope(entry(email="a@b")), "invalid email"),
    (envelope(entry(number=0)), "positive integer"),
    (envelope(entry(number=True)), "positive integer"),
    (envelope(entry(number="1")), "positive integer"),
    (envelope(entry(uuid=5)), "uuid"),
    (envelope(entry(alias="123")), "alias"),
    (envelope(entry(alias="-x")), "alias"),
    (envelope(entry(config=[])), "config"),
    (envelope(entry(credentials="not-a-key")), "credentials"),
    (envelope(entry(credentials="sk-ant-oat01-SYNTHETIC")), "credentials"),
    (envelope(entry(credentials=5)), "credentials"),
    (envelope(entry(), entry(number=2)), "duplicate account"),
    (envelope(entry(alias="x"), entry(number=2, email="b@example.com", alias="x")), "duplicate alias"),
])
def test_invalid_archives_are_rejected_before_any_write(dst, document, message):
    with pytest.raises(TransferError, match=message):
        transfer.import_accounts(dst, "<x>", text=document)
    assert dst.accounts == {} and dst.backups == {}


def test_a_malformed_later_account_writes_nothing(dst):
    with pytest.raises(TransferError):
        transfer.import_accounts(dst, "<x>", text=envelope(entry(), entry(number=2, email="bad")))
    assert dst.accounts == {} and dst.backups == {}


def test_missing_file_and_legacy_platform_tags(dst, tmp_path):
    with pytest.raises(TransferError, match="not found"):
        transfer.import_accounts(dst, str(tmp_path / "nope.json"))
    legacy = envelope(entry(), exportedFrom="linux", swapVersion="0.1")
    assert transfer.import_accounts(dst, "<x>", text=legacy)["imported"] == 1  # archives from other platforms import fine


def test_enroll_helpers_slim_and_parse():
    assert transfer._slim_credentials({"claudeAiOauth": {"a": 1}, "mcpOAuth": {}}) == {"claudeAiOauth": {"a": 1}}
    assert transfer._slim_credentials({"legacy": 1}) == {"legacy": 1}
    assert transfer._slim_config({"oauthAccount": {"e": 1}, "projects": {}}, "cfg") == {"oauthAccount": {"e": 1}}
    with pytest.raises(TransferError, match="x has no oauthAccount"):
        transfer._slim_config({}, "x")
    with pytest.raises(TransferError, match="y is not valid JSON"):
        transfer._parse_payload("{", "y")


# ---------------------------------------------------------------- usage import

@pytest.fixture
def usage_ready(monkeypatch):
    import types

    fake = types.ModuleType("claude_swap.json_output")
    fake.SCHEMA_VERSION = 1

    def usage_from_json(obj):
        if not isinstance(obj, dict) or "fiveHour" not in obj:
            raise ValueError("no windows")
        return {"five_hour": {"pct": obj["fiveHour"]["pct"]}}

    fake.usage_from_json = usage_from_json
    monkeypatch.setitem(sys.modules, "claude_swap.json_output", fake)
    import claude_swap

    monkeypatch.setattr(claude_swap, "json_output", fake, raising=False)


def row(email, org="", **kw):
    return {"email": email, "organizationUuid": org, "usageStatus": "ok", "usageAgeSeconds": 12,
            "usage": {"fiveHour": {"pct": 100}}, **kw}


def usage_doc(*rows, **top):
    return json.dumps({"schemaVersion": 1, "accounts": list(rows), **top})


def import_usage(dst, text, tmp_path, **kw):
    path = tmp_path / "usage.json"
    path.write_text(text)
    return transfer.import_usage(dst, str(path), **kw)


def test_usage_rows_are_matched_by_identity(src, usage_ready, tmp_path, capsys):
    result = import_usage(src, usage_doc(row(*ALICE), row("nobody@example.com"), row(BOB[0], BOB[1], usageStatus="stale")),
                          tmp_path, hold_s=300)
    readings, identities, hold = src._usage_store.adopted_with
    assert list(readings) == ["1"] and readings["1"] == ({"five_hour": {"pct": 100}}, 12) and identities["1"] == ALICE
    assert hold == 300 and result == {"adopted": 1, "kept": 0, "skipped": 2}
    err = capsys.readouterr().err
    assert "Adopted usage for alice@example.com -> slot 1" in err and "Done: 1 adopted, 0 kept, 2 skipped; fetching held for up to 300s" in err
    import_usage(src, usage_doc(row(*ALICE)), tmp_path, hold_s=0)
    assert "holds lifted" in capsys.readouterr().err


def test_a_newer_own_reading_is_reported_as_kept(src, usage_ready, tmp_path, capsys):
    src._usage_store.adopt = lambda readings, identities, hold_s=None: set()
    import_usage(src, usage_doc(row(*ALICE)), tmp_path)
    assert "Kept slot 1's own reading" in capsys.readouterr().err


@pytest.mark.parametrize("document, message", [
    (json.dumps({"schemaVersion": 9, "accounts": []}), "schemaVersion"),
    (json.dumps({"schemaVersion": 1}), "no accounts list"),
    (usage_doc("nope"), "not an object"),
    (usage_doc({"organizationUuid": ""}), "no email"),
    (usage_doc(row(*ALICE, usageAgeSeconds=True)), "usageAgeSeconds"),
    (usage_doc(row(*ALICE, usageAgeSeconds=-1)), "usageAgeSeconds"),
    (usage_doc(row(*ALICE, usageAgeSeconds=float("inf"))), "usageAgeSeconds"),
    (usage_doc(row(*ALICE, usage={})), "no windows"),
    (usage_doc(row(*ALICE), row(*ALICE)), "two usage rows"),
])
def test_a_bad_usage_document_writes_nothing(src, usage_ready, tmp_path, document, message):
    with pytest.raises(TransferError, match=message):
        import_usage(src, document, tmp_path)
    assert src._usage_store.adopted_with is None
