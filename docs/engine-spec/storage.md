# Spec: storage layer (paths, fsutil, locking, cache, exceptions, logging, models, settings, mappings, credentials, Keychain, Claude's locks, process detection)

Audience: someone re-implementing `src/claude_swap` modules `paths fsutil locking cache exceptions logging_config models settings
mappings migrations credentials macos_keychain claude_locks process_detection` without seeing the old code. Everything here is the
contract: on-disk formats, names, signatures, and rules. All example values are synthetic.

Platforms in scope: Windows 11 and macOS (Apple Silicon). A third "anything else" value is still needed so tests run on a Linux
dev/CI host, but there is no Linux product behaviour (see section 8).

---------------------------------------------------------------------------------------------------------------------------------
## 1. On-disk layout

### 1.1 Locations (all resolved at CALL time, never cached at import)

Every path function reads environment variables and `Path.home()` each time it is called. Tests redirect HOME/USERPROFILE and
monkeypatch `pathlib.Path.home`; a path computed once at import would defeat them. The C# tray mirrors the same resolution
(USERPROFILE on Windows, HOME on macOS, then the OS user-profile folder), so the Python side must use `Path.home()`.

| Name | Location |
|---|---|
| Claude config home | `$CLAUDE_CONFIG_DIR` if set and non-empty, else `~/.claude` |
| Default config home | always `~/.claude` (ignores the env var) |
| Active credentials file | `<config home>/.credentials.json` |
| Global config file | see 1.2 |
| Backup root ("store") | `~/.claude-swap-backup` on Windows and macOS. No env override. (The tray's `StoreSecurity.BackupRoot` computes the same value.) |
| Claude session records | `<config home>/sessions/<pid>.json` and `<pid>.<hash>.key` |
| IDE lockfiles | `<config home>/ide/<port>.lock` |

### 1.2 Global config file choice (must match Claude Code 2.1.299)

Two candidates: legacy `<config home>/.config.json` and modern `<base>/.claude.json`, where `<base>` is `$CLAUDE_CONFIG_DIR` when set,
else the home directory (so by default the file is `~/.claude.json`, NOT inside `~/.claude`).

The legacy file wins only if, following symlinks, it is a regular file AND (its size is greater than zero, OR (it has any write
permission bit set AND the modern file does not exist)). Any stat error means the modern file wins. The same rule, applied to the
default home with no env var, gives the "default global config" (used when mirroring the user's real profile from inside a session).
`enroll.py` calls the rule directly with an arbitrary directory, so it must stay a public-by-use function taking
`(legacy_path, modern_path)` and returning the winner.

### 1.3 Backup root contents (owner: this spec unless marked)

```
~/.claude-swap-backup/                 dir, 0700 on macOS; on Windows the tray hardens the DACL (current user + SYSTEM)
  sequence.json                        roster (owner: switcher spec; shape in 1.4)
  settings.json                        tool settings (section 3)
  mappings.json                        folder -> account mappings (section 4.6)
  menubar_settings.json                macOS menu bar prefs (owner: menubar/shiftbar_mac)
  .lock                                store-wide cross-process lock file (section 4.2)
  .stats-sync.lock                     stats_merge's own lock file (stats_merge owns usage)
  .migrations.json                     state file of the old keyring migrations; no longer read or written
  claude-swap.log (+ .1 .2 .3)         rotating log (section 4.7)
  configs/                             0700; per-slot copy of the global config: .claude-config-<N>-<email>.json (switcher writes)
  credentials/                         0700; per-slot sealed credential backups (section 1.5)
  cache/                               usage/other caches (usage_store owns; generic helper in section 4.8)
  providers/{codex,grok,agy}/          provider stores (owned by providers/*; they only use get_backup_root)
  handoff/ sessions/                   owned by handoff / session code; they only use get_backup_root
```

Permissions: on POSIX every directory the tool owns is 0700 and every file it writes is 0600 (temp files are created 0600 and the
final chmod is repeated after the rename). On Windows modes are not set; the tray applies an ACL to the root. No code in this area
may create the backup root as a side effect of merely being constructed or of logging: it appears on the first real write
(see lazy log handler, 4.7).

### 1.4 `sequence.json` (read by the C# tray; written by the switcher, listed here because it is the roster every storage call keys off)

JSON object, 2-space indent: `activeAccountNumber` (int or null), `lastUpdated` (UTC ISO `YYYY-MM-DDTHH:MM:SSZ`), `sequence` (array of
ints, sorted), `accounts` (object keyed by the slot number as a STRING). Each account record carries `email`, `uuid`,
`organizationUuid`, `organizationName` (empty strings, never null, when personal), `added` (timestamp), and optionally `alias`
(lowercase string), `disabled` (true; key removed when enabled), `kind` ("api_key"; absent means "oauth"). The tray reads only
`activeAccountNumber` and the file's mtime (the mtime means "time of last switch"), so every switch must rewrite this file.

### 1.5 Credential backups in `credentials/`

Names (the email is used verbatim, including `@`):

| File | Meaning |
|---|---|
| `.creds-<N>-<email>.enc` | slot N's current backup |
| `.creds-<N>-<email>.enc.prev` | the one retained previous generation |
| `.unclaimed-<id>.enc` | safety copy of live bytes of unknown provenance |
| `.unclaimed-manifest.json` | manifest of those copies |
| `.unclaimed-manifest.lock` | lock file for read-modify-write of the manifest |
| `.unclaimed-manifest.json.corrupt-<epoch>` | a set-aside corrupt manifest |
| `.creds-None-<email>.enc` | legacy alias from before slots had numbers; only ever deleted, never written |

File content is one line of text produced by `dpapi.seal` (ours, keep as is):
- Windows: `dpapi1:` + base64 of a DPAPI blob (current-user scope, fixed entropy string `claude-swap/credential-backup/v1`).
- Elsewhere: plain base64 of the UTF-8 text.
- `dpapi.unseal` accepts both; a plain-base64 file found on Windows is a legacy file and is re-sealed (best effort, see 4.9).
Base64 is decoded with strict alphabet validation, so junk like `!!!!` raises instead of decoding to empty.

The decoded payload is the credential string exactly as Claude stores it (section 1.6) or, for an API-key slot, the bare key.

Unclaimed manifest: `{"schemaVersion": 1, "entries": {"<id>": {"createdAt": "<UTC ISO>", ...caller context...}}}`. Entry id =
`<UTC YYYYMMDDTHHMMSS>-<first 12 hex of sha256 of the credential>-<6 random hex>`. Entries are append-only; nothing consumes them
automatically (they are forensic/recovery material and an adoption source for the switcher).

### 1.6 Credential shapes (synthetic)

OAuth credential (active file `.credentials.json`, Keychain item, and backup payload are all this JSON text):
`{"claudeAiOauth": {"accessToken": "sk-ant-oat01-EXAMPLE", "refreshToken": "sk-ant-ort01-EXAMPLE", "expiresAt": 1893456000000,
"scopes": ["user:inference"], "subscriptionType": "max"}}`, optionally with sibling top-level keys. Sibling keys split in two:
- Machine-shared (live copy is authoritative on activation): `mcpOAuth`, `mcpOAuthClientConfig`, `mcpXaaIdp`, `mcpXaaIdpConfig`,
  `pluginSecrets`.
- Account-scoped (stay with the slot): `claudeAiOauth`, `trustedDeviceToken`, and anything unknown (unknown keys are treated as
  slot-owned and a debug line is logged naming them).

Managed API key: a bare string starting `sk-ant-` that is NOT an OAuth token (OAuth token prefixes are `sk-ant-oat` and
`sk-ant-ort`). Anything starting with `{` is never an API key. Leading/trailing whitespace is ignored for classification.
Claude's global config stores an active API key as `primaryApiKey` and the approval memory as
`customApiKeyResponses: {"approved": [<last 20 chars of key>, ...], "rejected": []}`; approval value is exactly the last 20 characters
of the stripped key.

### 1.7 macOS Keychain items (generic passwords, via `/usr/bin/security`)

| Service | Account | Holds |
|---|---|---|
| `Claude Code-credentials` | keychain account name (below) | active OAuth credential of the default profile (Claude's own item) |
| `Claude Code-credentials-<h>` | same | active credential of a profile with an explicit config dir; `<h>` = first 8 hex of sha256 of the NFC-normalised raw config-dir string as exported, never resolved (helper lives in session code) |
| `Claude Code` | same | active managed API key (Claude's own item) |
| `claude-swap` | `account-<N>-<email>` | slot N's backup |
| `claude-swap` | `account-<N>-<email>.prev` | slot N's previous generation |
| `claude-swap` | `account-None-<email>` | legacy alias (delete only) |

Account name for Claude's items: `$USER` if set and non-empty, else the OS user name of the effective uid, else the literal
`claude-code-user`. Value text is stored as hex through `-X`, so it must be printable text (all credentials are ASCII JSON or keys).
Provider stores (`providers/_credentials.py`, antigravity) also use this wrapper with their own service names; those names belong to
the providers spec.

---------------------------------------------------------------------------------------------------------------------------------
## 2. Public API other modules depend on

Legend for callers: **P** = providers/* (codex, grok, antigravity, _auto, _credentials, _stops); **H** = handoff; **T** = transplant;
**M** = shiftbar_mac; **S** = stats_merge; **E** = enroll; **U** = upstream-derived modules being rewritten (switcher, session, cli,
transfer, autoswitch, menubar, update_check, tui, usage_store, launch_agent, snapshot_source, json_output); **t** = tests (ours unless
noted "up" for upstream tests that will be rewritten).

### 2.1 `paths`
- `get_claude_config_home() -> Path` (H, T, U, t): see 1.1.
- `get_default_claude_config_home() -> Path` (H, S, U): `~/.claude`.
- `get_global_config_path() -> Path` (U, t-up): 1.2 with env awareness.
- `get_default_global_config_path() -> Path` (U): 1.2 ignoring the env var.
- `get_credentials_path() -> Path` (U): `<config home>/.credentials.json`.
- `get_backup_root() -> Path` (P, H, S, U, t: stats_merge and handoff tests monkeypatch `get_backup_root` on the importing module or
  redirect HOME): `~/.claude-swap-backup`.
- `_pick_global_config(legacy: Path, modern: Path) -> Path` (E; despite the underscore it is imported by enroll): 1.2 rule.
- Constant `LEGACY_BACKUP_DIRNAME = ".claude-swap-backup"` (only used by dropped migration code and its tests).

### 2.2 `fsutil` (leaf module; imports nothing from the package)
- `read_text_with_retry(path, *, attempts=10, initial_delay=0.002) -> str` (P: every provider, S-adjacent, U): UTF-8 read.
- `replace_with_retry(src, dst, *, attempts=10, initial_delay=0.002) -> None` (P, S, U): atomic replace of dst by src.
Both: `attempts < 1` raises `ValueError`. Retry rule in 4.1.

### 2.3 `locking`
- `class FileLock(lock_path: Path, timeout: float = 10.0)` (S, U): methods `acquire(timeout: float | None = None) -> bool`,
  `release() -> None`, context manager (`__enter__` returns the lock and raises `LockError` with a "another instance may be running"
  style message when acquisition fails; `__exit__` releases). Attributes `lock_path`, `timeout`. Used by S as
  `FileLock(<store>/.stats-sync.lock, timeout=0)` meaning "try once and give up". Semantics in 4.2.

### 2.4 `settings` (see section 3 for keys)
- `atomic_write_json(path: Path, data: dict) -> None` (S, U): shared writer, rules in 4.3.
- `load_settings(backup_root: Path) -> AutoSwitchSettings` (P: `_auto`, U).
- `load_ui_settings(backup_root) -> UiSettings` (U), `save_settings(backup_root, AutoSwitchSettings)` (t-up),
  `settings_path(backup_root) -> Path`, `parse_model_names(value: str | None) -> tuple[str, ...]` (U),
  `setting_spec(dotted_key) -> SettingSpec`, `parse_setting_value(spec, raw: str)`, `format_setting_value(value) -> str`,
  `set_setting(backup_root, dotted_key, raw) -> value`, `unset_setting(backup_root, dotted_key) -> bool`,
  `effective_settings(backup_root) -> list[(spec, value, explicitly_set)]`, `merged_with_cli(settings, args) -> AutoSwitchSettings`,
  dataclasses `AutoSwitchSettings`, `UiSettings`, `SettingSpec`, registry `SETTING_SPECS`, constants `SETTINGS_FILENAME`,
  `SETTINGS_SCHEMA_VERSION = 1`. (U: cli, autoswitch, menubar, tui.)
  `settings` also imports `ConfigError` and `fsutil.replace_with_retry`.

### 2.5 `mappings`
- `normalize_path(p) -> str` (U cli, t-up): expand `~`, make absolute, resolve symlinks, then `os.path.normcase` (lowercases on
  Windows, no-op on macOS). This string is the dictionary key and the folder text the tray displays.
- `class MappingStore(backup_dir)` (M, U, t: test_shiftbar_mac): `path` attribute = `<backup_dir>/mappings.json`;
  `load() -> dict[key, entry]`, `all()` (alias of load), `get(path) -> entry | None` (exact key only, no ancestor walk),
  `set(path, email, org_uuid) -> None`, `remove(path) -> bool`, `prune_account(email, org_uuid) -> int`,
  `resolve(cwd) -> (key, entry) | None`. The constructor takes the DIRECTORY, not the file. M builds it from `switcher.backup_dir`.
- `SCHEMA_VERSION = 1` (referenced by switcher).

### 2.6 `exceptions` (hierarchy is the contract; everything below `ClaudeSwitchError`)
`ClaudeSwitchError` (base; M, E-adjacent, U) > `CredentialError` > {`CredentialReadError`, `CredentialWriteError`};
`ConfigError`; `SwitchError`; `SessionError`; `LockError` > `ClaudeCodeLockTimeout`; `AccountNotFoundError`; `ValidationError`;
`TransferError` (E raises it; the dock tests assert on it); `MigrationError` and `MigrationIncomplete` (drop, section 8).
All carry only a message. The CLI turns any `ClaudeSwitchError` into its error envelope, so engine code must never let a plain
`TypeError`/`AttributeError` stand in for one of these. M tests import `ClaudeSwitchError` and `CredentialReadError`.

### 2.7 `models`
- `get_timestamp() -> str` (E, U): current UTC time as `YYYY-MM-DDTHH:MM:SSZ` (second precision, literal `Z`).
- `normalize_alias(name) -> str` (U cli/switcher/transfer): strip, lowercase; raise `ValueError` for: empty; all digits (reserved
  for slot numbers); leading `-`; any character outside `a-z 0-9 _ . -`.
- `Platform` enum with `detect()` (U, credentials, paths): `MACOS` for `sys.platform == "darwin"`, `WINDOWS` for `"win32"`; anything
  else is a third value. Use `sys.platform`, never `platform.system()` (the latter does a WMI query on Windows that can hang).
- Dataclasses used by other areas (keep only if those areas survive): `AccountInfo` (email, uuid, organization_uuid,
  organization_name, added, number; `from_dict(number, dict)` and `to_dict()` use camelCase keys `organizationUuid`,
  `organizationName`; `display_label` = `email [OrgName]` or `email [personal]`), `AccountSnapshot`/`AccountsSnapshot` (TUI/menubar
  read models), `SwitchTransaction` (switcher rollback helper). Nothing in the "ours" set touches these.

### 2.8 `macos_keychain` (callers P, U, t). Must always be called as module attributes (`macos_keychain.get_password(...)`), never
bound with `from ... import`, because tests (the autouse in-memory fake in conftest, and provider tests) monkeypatch the module.
- `get_password(service, account) -> str | None`; `set_password(service, account, password) -> None`;
  `delete_password(service, account) -> None`; `keychain_account_name() -> str`; `item_exists(service, account) -> bool` (only the
  old migration used it, drop); exception `KeychainError`; tuple `KEYCHAIN_ERRORS = (KeychainError, subprocess.TimeoutExpired,
  OSError)` (the exact set callers catch to mean "Keychain unusable"); constant `SECURITY_STDIN_LINE_LIMIT = 4096 - 64`.
- Names that tests and P reach into, so they must exist with these names: module attribute `subprocess` (tests replace
  `subprocess.run`), `_SECURITY` (the pinned path `/usr/bin/security`, tests compare argv against it), and `_quote(value) -> str`
  (P's `_credentials` builds its own `security -i` command line with it).
- Behaviour: section 4.4.

### 2.9 `claude_locks` (callers U switcher and session, t)
- `credentials_lock_dir() -> Path` = sibling `<config home name>.lock` next to the config home (default `~/.claude.lock`).
- `oauth_refresh_lock_dir() -> Path` = `<config home>/.oauth_refresh.lock`.
- `config_lock_dir() -> Path` = global config path + `.lock` (default `~/.claude.json.lock`).
- `proper_lockfile(lock_dir, *, timeout=None, staleness=10.0)` context manager.
- `claude_credentials_lock(*, timeout=None, config_home=None)` context manager; `claude_config_lock(*, timeout=None)` context manager.
- Constants (tests patch them): `CREDENTIALS_STALENESS_S = 60.0`, `CONFIG_STALENESS_S = 10.0`, `TOUCH_INTERVAL_S = 3.0`,
  `DEFAULT_TIMEOUT_S = 9.0` (read at call time so tests can shorten it). Rules in 4.5.

### 2.10 `process_detection` (callers P, U, t: test_session_seal_e2e imports `is_pid_alive`)
- `is_pid_alive(pid: int) -> bool` (P: codex, grok, antigravity, _auto, _stops; U).
- `process_created(pid) -> int | None` (U session; Windows FILETIME integer, else None).
- `scan_sessions(claude_dir: Path | None = None) -> (list[ClaudeSession], int)` (U session, switcher): live sessions plus count of
  records that could not be read.
- `list_sessions(claude_dir=None) -> list[ClaudeSession]`, `list_ide_instances(claude_dir=None) -> list[IdeInstance]`,
  `get_running_instances(claude_dir=None) -> (sessions, ide_instances)` (U switcher).
- Dataclasses: `ClaudeSession(pid:int, session_id:str, cwd:str, started_at:int ms, kind:str, entrypoint:str, status:str|None)`,
  `IdeInstance(port:int, pid:int, ide_name:str, workspace_folders:list[str])`.
- Also exported and tested: `get_claude_dir()`, `process_started_at(pid)`, `process_start_ticks(pid)`, `process_is_claude(pid)`,
  `pid_matches_record(pid, proc_start)`, `PID_REUSE_SLACK_S = 120`, `_is_pid_alive_windows(pid)` (a test imports it by name).
  Rules in 4.6.

### 2.11 `credentials` (callers: U switcher, transfer, session, tests-up; none of the "ours" set imports it)
Module level:
- `ActiveCredentials` named tuple `(value: str | None, keychain_unavailable: bool, degraded: bool = False)`.
- `looks_like_api_key(credentials: str | None) -> bool` (U switcher, transfer): 1.6 rule.
- `shared_credential_fields(credentials) -> dict | None`: for an OAuth JSON object returns only the machine-shared keys present
  (possibly `{}`); returns None if the input is not a JSON object or is an API key.
- `merge_shared_credential_fields(target_credentials, shared_fields) -> str`: if the target is not a JSON object containing
  `claudeAiOauth`, return it unchanged. Otherwise drop every machine-shared key from the target and add exactly the ones in
  `shared_fields` (presence and absence both come from the live side), serialised as one JSON document.
- `approved_form(api_key) -> str`: last 20 characters of the stripped key.
- Constants: `SECURITY_SERVICE = "claude-swap"`, `CLAUDE_CODE_KEYCHAIN_SERVICE = "Claude Code-credentials"`,
  `CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE = "Claude Code"`, `KEYCHAIN_RECHECK_COOLDOWN_S = 60.0`, `SHARED_CREDENTIAL_KEYS`
  (frozenset of the five keys in 1.6), `ACCOUNT_CREDENTIAL_KEYS` = {`claudeAiOauth`, `trustedDeviceToken`}.
- `CredentialStore(host)`: `host` is any object with attributes `platform` (Platform), `credentials_dir` (Path), `_logger`
  (logging.Logger) and optionally `lock_file` (Path); attributes are read at call time so tests can change `host.platform` after
  construction. The store never calls a host method. It keeps process-local state only (4.9). Public-by-use operations
  (underscore names are what the switcher and tests call today; a rewrite may rename them if it updates its callers, but behaviour
  must match):
  - active read: `_read_active_credentials() -> ActiveCredentials`; `_read_credentials() -> str | None` (the `.value` of the former;
    `""` none found, None on file read error).
  - active write: `_write_credentials(credentials: str)` (routes by kind), `_write_oauth_credentials`, `_write_managed_credentials`,
    `_clear_managed_key`, `_clear_oauth_credential`; attribute `_last_active_credentials_backend` ("keychain" or "file") for the
    post-switch message.
  - backups: `_read_account_credentials(num, email, failed: list | None = None) -> str` (`""` when missing),
    `_read_account_credentials_ex(num, email) -> (value, unreadable: bool)`, `_write_account_credentials(num, email, creds)`,
    `_delete_account_credentials(num, email)` (best effort), `delete_account_credentials_strict(num, email)` (raises
    `CredentialError` unless emptiness is assured), `delete_previous_backup(num, email)`, `_read_previous_backup(num, email)`.
  - stash: `_write_unclaimed_credential(credentials, context: dict) -> id`, `_list_unclaimed_credentials() -> dict[id, dict]`,
    `_read_unclaimed_credential(id) -> (value, unreadable)`, `_remove_unclaimed_credential(id)`, `_read_stash_manifest_ex() ->
    (entries, "ok"|"unreadable"|"corrupt")`, `_mutate_stash_manifest(mutate)`.
  - routing probe: `_use_keychain() -> bool` (tests monkeypatch it to False on the class), `_keychain_unreadable` property.
  - helpers: `_backup_enc_path`, `_prev_backup_path`, `_backup_username`, `_kc_read_backup`, `_kc_write_backup`, `_kc_delete_backup`.

---------------------------------------------------------------------------------------------------------------------------------
## 3. Settings (`<backup root>/settings.json`)

File: JSON object, 2-space indent, `{"schemaVersion": 1, "autoswitch": {...}, "ui": {...}}`. Keys inside sections are camelCase;
the dataclass fields are snake_case. Unknown top-level keys, unknown sections and unknown keys inside known sections must survive
every write. `schemaVersion` is written as 1 if missing and otherwise preserved as found.

| Dotted key | Field | Type | Default | Valid range / choices |
|---|---|---|---|---|
| `autoswitch.threshold` | threshold | float | 90.0 | 50.0 to 99.9 |
| `autoswitch.intervalSeconds` | interval_seconds | float | 60.0 | 15.0 to 3600.0 |
| `autoswitch.cooldownSeconds` | cooldown_seconds | float | 300.0 | 0.0 to 86400.0 |
| `autoswitch.switchBufferSeconds` | switch_buffer_seconds | int | 0 | 0 to 300 |
| `autoswitch.hysteresisPct` | hysteresis_pct | float | 10.0 | 0.0 to 50.0 |
| `autoswitch.strategy` | strategy | choice | `best` | `best`, `consume-first` |
| `autoswitch.includeApiKeyAccounts` | include_api_key_accounts | bool | false | |
| `autoswitch.unhealthyTicks` | unhealthy_ticks | int | 3 | 1 to 100 |
| `autoswitch.model` | model | string or null | null | free text: comma-separated model display names or `all` |
| `ui.theme` | theme | choice | `auto` | `dark`, `light`, `auto` |

The registry (dotted key -> spec with section, json key, field, kind, lo, hi, choices, help text, derived default) is the single
source of truth for both lenient load and strict set. Help strings are shown by `cswap config`; keep them short.

Loading is forgiving and never raises: a missing file, unparseable file, non-object root, non-object section or unexpected field
type yields defaults for the affected part (with a logged warning for corrupt files). Numbers (int or float, but NOT booleans) are
clamped into range; non-numbers fall back to the default; ints are truncated from the clamped value; bool kind is coerced with
truthiness; string kind keeps a non-empty string else None; choice kind outside the list logs a warning and uses the default.
`ui.theme` outside the list returns the default `UiSettings`.

Strict set (`cswap config set`): parse the CLI string: bool accepts `true/1/yes/false/0/no` case-insensitively; choice must match
exactly; string must be non-empty after stripping (error text points at `config unset`); int/float must parse and lie within the
range inclusive, else `ConfigError` naming the key and the bound(s). Unknown key raises `ConfigError` listing valid keys. A set
writes only that one key (plus `schemaVersion`), so defaults are never frozen into the file. Because it is a read-modify-write, a
corrupt or non-object existing file raises `ConfigError` (never replaced from an empty read); an absent file starts from `{}`.
Unset removes the key, deletes the section if it becomes empty, and returns False without writing when the key was not present.
`format_setting_value`: None -> `(none)`, bool -> `true`/`false`, whole floats printed without the decimal part, else `str`.
`effective_settings`: "explicitly set" means the key is present in the raw file, even if equal to the default.
`merged_with_cli`: argparse attributes `threshold, interval, cooldown, switch_buffer, include_api_key_accounts, model, strategy`
override matching fields when not None, then the clamp is re-applied; with no overrides the input is returned unchanged.
`parse_model_names`: split on commas, trim, drop empties, dedupe case-insensitively keeping the first spelling, return a tuple.
`save_settings` (tests only): writes every autoswitch key from the dataclass, preserving everything else.

---------------------------------------------------------------------------------------------------------------------------------
## 4. Rules that matter for correctness

### 4.1 Windows transient file errors (fsutil)
On Windows only, an `OSError` whose `winerror` is 5 (access denied), 32 (sharing violation) or 33 (lock violation) is retried:
sleep starting at 2 ms, doubling each time, capped at 250 ms, up to `attempts` total tries (default 10, about 0.75 s worst case); the last
failure is re-raised unchanged. Applies to both the read and the replace helper. On POSIX nothing is retried (an EACCES is a real
problem and must surface immediately). Non-contention errors (missing source, cross-device) surface on the first attempt on every
platform. Reason: antivirus and the search indexer open freshly written files for a few ms; the roster is replaced by rename, so
readers hit the window too.

### 4.2 `FileLock`
Exclusive, cross-process, advisory lock on a lock file opened for writing (parent dirs created on acquire). Windows: byte-range
lock of 1 byte via the C runtime; POSIX: `flock` exclusive non-blocking. Acquire polls every 0.1 s until the deadline; on timeout
it closes the file and returns False (`timeout=0` means one attempt). Returns True when acquired. `release` unlocks and closes; a second
release is a harmless no-op; an unlock failure on Windows is ignored. The lock is NOT re-entrant: acquiring a held lock from the same
process on a second `FileLock` object times out. A process that exits releases it. The lock file is never deleted.

### 4.3 `atomic_write_json`
Serialise with 2-space indent, UTF-8. Create a temp file in the SAME directory as the target (`mkstemp`, suffix `.tmp`), write all bytes,
close, then `replace_with_retry` onto the target, then on POSIX chmod the target 0600; the parent directory is chmod 0700 first on POSIX.
On any failure remove the temp file and re-raise. If the target path is a symlink, write THROUGH it: resolve it, put the temp file
beside the resolved target, replace the resolved target, leave the link intact (a dangling link still writes where it points). The 0700
chmod applies to the link's own parent, never the resolved target's parent. Other writers in this area (mappings, active credentials,
global config, sealed files) use the same temp-in-same-dir plus replace pattern.

### 4.4 macOS Keychain wrapper
- Binary: always the absolute `/usr/bin/security`, never resolved through PATH. Every spawn has a 5 second timeout.
- `get_password`: `find-generic-password -a <account> -w -s <service>`. rc 0 returns stdout minus exactly one trailing newline; rc 44
  returns None; any other rc raises `KeychainError` (message includes rc and stripped stderr); a timeout raises `KeychainError`.
- `set_password`: create-or-update (`-U`) with the value passed as hex (`-X`). Preferred transport: `security -i` with the command on
  stdin so the secret never appears in argv; the line is `add-generic-password -U -a "<account>" -s "<service>" -X <hex>` plus
  newline, with account and service double-quoted and `\` and `"` escaped. If the encoded command exceeds `SECURITY_STDIN_LINE_LIMIT`
  bytes, fall back to argv form (hex in argv) rather than letting the interactive reader truncate silently. Non-zero rc or a timeout
  raises `KeychainError`.
- `delete_password`: `delete-generic-password -a -s`; rc 0 and rc 44 both mean success; other rc or timeout raises `KeychainError`.
- `item_exists`: attribute-only lookup (no `-w`, so no prompt); True only for rc 0; never raises. Dropped with the migrations.
- The module imports on every OS and only shells out at call time.

### 4.5 Claude Code's own advisory locks (claude_locks)
Protocol is the npm `proper-lockfile` convention: the lock is a DIRECTORY; `mkdir` success is acquisition. Rules:
1. Acquire: create parent directories, then try to make the directory. If it already exists: if the wait budget (default 9 s per lock,
   read when called) is exceeded raise `ClaudeCodeLockTimeout` (message names the lock and says Claude Code appears to be refreshing
   credentials and to retry shortly); else read its mtime; if the directory vanished, retry at once; if `now - mtime > staleness`,
   try to remove it as a dead holder's lock and retry (if removal fails, sleep 50 ms); otherwise sleep 0.25 to 0.5 s (random) and retry.
2. While held, a daemon thread refreshes the directory's mtime every `TOUCH_INTERVAL_S` (3 s; Claude touches every 5 s) and exits quietly
   if the directory disappears.
3. Release: stop the thread (join up to 1 s) and remove the directory. If it is already gone, log a warning that it vanished while held;
   other removal errors are logged as warnings, never raised.
4. Staleness: credential locks 60 s (never steal from a live Claude), config lock 10 s.
5. `claude_credentials_lock` takes TWO locks sequentially in Claude's order: first `<config home>/.oauth_refresh.lock`, then the legacy
   sibling `<config home>.lock`; releases in reverse. With `config_home=` given it uses that directory's pair instead (session
   profiles). If the primary is contended the legacy lock is never touched. Worst-case wait is about twice the per-lock timeout.
   Nothing may be mutated before the locks are held, so a timeout leaves state untouched and is safe to retry.
6. `claude_config_lock` guards `~/.claude.json` writes via `<global config path>.lock`, 10 s staleness.
Claude may remove or recreate these directories at any time; never treat their existence as proof of a live Claude Code.

### 4.6 Process detection
- `is_pid_alive`: false for pid <= 1. POSIX: signal 0; "permission denied" counts as alive; any other OSError is dead. Windows: open the
  process with limited-query rights; success means alive; failure with ACCESS_DENIED (5) means alive; anything else, including any
  exception, means dead.
- `process_created(pid)`: Windows only; the creation time as an integer FILETIME (100 ns units since 1601), None when unknowable or
  on other OSes.
- Session records are JSON files `<pid>.json` with keys `pid`, `sessionId`, `cwd`, `startedAt` (ms), `kind`, `entrypoint`, optional
  `status`, optional `procStart`. A record is LIVE only when its pid is alive AND the pid still belongs to the claude that wrote it:
  - no `procStart`: passes.
  - digits only, Linux: equals field 22 of `/proc/<pid>/stat` (count fields after the LAST closing parenthesis).
  - digits only, Windows: process creation FILETIME within 2 seconds of the stamp; unknowable passes.
  - otherwise a `ps -o lstart` text like `Wed Sep  2 20:35:59 2026` parsed by hand (month names by table, UTC); a process whose
    start is more than `PID_REUSE_SLACK_S` (120 s) after the recorded one is a recycled pid and fails only if it also does not look like
    claude (comm/args contain "claude", case-insensitive); unparseable or unknowable passes.
  - Principle: "cannot tell" always counts as live; an unknown must never turn a live session into "nobody here". `ps` runs with
    `LC_ALL=C TZ=UTC` and a 5 s timeout; on Windows or on any failure it answers None.
- Keyed sessions: a file `<pid>.<hash>.key` with no `<pid>.json` is a live claude too (written before the record, and the only trace
  of unpersisted or agent-team sessions). It counts if its pid is alive and the process did not start more than 2 s after the key's
  mtime; it yields a session with empty id and cwd, `started_at` 0, kind `interactive`, entrypoint `cli`.
- `scan_sessions` returns `([], 0)` when the sessions directory does not exist; raises `OSError` if the path exists and is not a
  directory; lists the directory with an API that raises on access errors (a directory it cannot list is an error, not "empty").
  Every record that fails to read or parse for ANY reason (bad JSON, wrong types, non-object, huge pid, recursion limit, I/O) is counted
  in the second return value and skipped. Callers that guard destructive steps must treat a non-zero count as "a session might be
  live". `list_sessions` is the scan-only view that drops the count; never use it for a guard.
- IDE lockfiles: `ide/<port>.lock` JSON with `pid`, `ideName` (default `Unknown IDE`), `workspaceFolders` (default empty); only live pids
  are returned; unreadable files are skipped silently.
- All reads use the config home from `get_claude_config_home()` unless a directory is passed.

### 4.7 Logging
`setup_logging(log_dir: Path, debug: bool = False) -> logging.Logger` (U switcher): configures the logger named `claude-swap`.
Level INFO, or DEBUG when `debug`. Existing handlers are cleared first (so repeated calls do not duplicate output). File handler:
`<log_dir>/claude-swap.log`, rotating at 1 MiB with 3 backups, always accepts DEBUG records, format
`<asctime> - <LEVELNAME> - <message>`. The handler is lazy: it creates the log directory only when the first record is actually
written, so a no-op command never materialises the backup root. With `debug`, also a stderr stream handler at DEBUG with format
`<LEVELNAME>: <message>`. Never log tokens, credential bodies or refresh tokens (also: exception text from Keychain failures may
contain stderr; log it, but provider code must not echo secrets into messages).

### 4.8 Generic cache helper (only update_check uses it; drop with it if update_check is dropped)
`<backup root>/cache/<name>` JSON `{"timestamp": <epoch float>, "data": <any JSON>}`. `read_cache(path, ttl, default=MISSING)` returns
`data` if the file is fresh (age < ttl), else `default` (the `MISSING` sentinel unless given), swallowing I/O, decode, key and type
errors. `write_cache(path, data)` creates parent dirs and writes (not atomic). `CACHE_DIR` is computed at import; since paths must be
call-time, a rewrite should compute it lazily.

### 4.9 Credential store behaviour

Active credential read (non-mutating), in this order, returning `ActiveCredentials`:
1. macOS and Keychain currently usable: read the active OAuth Keychain item(s), up to 2 attempts per item with 0.3 s between them.
   Which service: if `CLAUDE_SECURESTORAGE_CONFIG_DIR` is defined, it alone decides (empty value means the plain `Claude Code-credentials`
   service, otherwise the hashed name of that value, with NO fallback); else if `CLAUDE_CONFIG_DIR` is unset or empty, the plain service;
   else the hashed name of the raw env value, plus the plain service as a second try only when the config dir resolves (symlinks
   collapsed) to the default `~/.claude`. Stop at the first non-empty hit. A Keychain failure ends the walk.
2. The plaintext `<config home>/.credentials.json` (every platform). Non-empty text wins. A read error returns value None.
3. The managed API key: macOS Keychain item `Claude Code` (only when the active profile IS the default profile and the Keychain is
   usable), then `primaryApiKey` in the global config. A custom profile never reads the unsuffixed `Claude Code` item.
4. Nothing: value `""`.
Flags: `keychain_unavailable` is True only when the OAuth Keychain read failed and nothing else supplied a value; `degraded` is True
whenever the OAuth Keychain read failed even if a fallback supplied bytes (those bytes may be a stale generation because Claude rotates
tokens keychain-only on macOS). A degraded credential may be shown or adopted but its refresh token must never be spent. If the
Keychain is already known unusable this process, an empty answer reports unavailable rather than "no credentials", unless a
verified-clean file-mode pin settled it.

Active write: `looks_like_api_key` picks the axis; exactly one auth axis may be active afterwards.
- OAuth: macOS writes Keychain when usable (then rewrites an already-present `.credentials.json` with the same content so its mtime
  bumps and running Claude sessions reload; never creates or deletes one). If the Keychain write fails or the Keychain is unusable,
  or on Windows, write `<config home>/.credentials.json` atomically (temp in same dir, replace, 0600 on POSIX), then on macOS
  best-effort delete the active Keychain item (Claude reads Keychain first, so a stale item would shadow the file) and pin file mode.
  Then clear any managed API key (Keychain `Claude Code` item on macOS, `primaryApiKey` in the global config; leave `approved`).
- API key: record `approved_form(key)` in `customApiKeyResponses.approved` (always, on every platform, no duplicates, keep `rejected`),
  store the key in the Keychain `Claude Code` item when macOS and usable (then remove `primaryApiKey` from config) else set
  `primaryApiKey`; then clear the OAuth credential (Keychain item and the `.credentials.json` file). If it fell back to config on
  macOS, pin file mode (unverified residual).
- Global config updates (`primaryApiKey`, `customApiKeyResponses`) are key-scoped read-modify-write through temp+replace with 0600; every
  other key (`oauthAccount`, projects, mcpServers...) is preserved. If the config exists but cannot be parsed, REFUSE with
  `CredentialWriteError` rather than overwrite it; an absent config is a legitimate start. `_clear_managed_key` never raises: if the
  config is unreadable it logs a warning and leaves it.
- Failures raise `CredentialWriteError`; record `"keychain"` or `"file"` as the backend of the last active write.

Keychain capability state (per store object, per process, in memory only):
- Off macOS the Keychain is never used. On macOS it is used until an operation FAILS (`KEYCHAIN_ERRORS`), then the store drops to file
  mode for the rest of this CLI invocation so one run cannot split between backends. A failure schedules a re-probe 60 s later on a
  monotonic clock; a long-running daemon (tray backend, TUI) then tries the Keychain again, a short CLI never reaches the deadline.
  A success clears the "an operation failed" observation. Only the three `KEYCHAIN_ERRORS` classes are caught; programming errors
  propagate.
- A fallback WRITE pins file mode permanently (no re-probe), because its best-effort delete of the old Keychain item may have failed
  and a later Keychain read could resurrect a stale account. The pin records whether that delete was confirmed; if confirmed, the
  earlier failure flags are cleared, otherwise "unreadable/degraded" stays true until a later successful Keychain read.
- `_keychain_unreadable` answers "has a Keychain operation failed and not been superseded by a success", asked through `_use_keychain` so
  the re-probe can lapse it. A pinned file mode alone is not a failure.
- Backup reads report their own verdict per call (through the `failed` list or the `_ex` tuple), never through a shared flag, because
  the TUI and sentinels read concurrently.

Backup storage (per slot N and email):
- Windows and anything without a usable Keychain: the sealed `.enc` file only. macOS with a usable Keychain: Keychain item in service
  `claude-swap`; a fallback `.enc` can exist when the Keychain was unusable at write time.
- READ is `.enc`-wins on every platform: if the `.enc` exists and decodes to non-empty text, that is the answer (legacy plain-base64 on
  Windows is re-sealed best-effort afterwards; see below). A corrupt, undecodable or empty `.enc` is NOT a read failure: on macOS fall
  through to the Keychain item; elsewhere return `""`. An `.enc` that exists but raises an OS error, or a directory that cannot be
  searched, IS a read failure (reported), and the Keychain is then still tried on macOS. Existence is determined by a stat that raises, not
  by an `exists()` call that swallows errors on newer Pythons. A Keychain error on the fallback read is a failure; a genuine miss (rc 44)
  is not. `_ex` returns `("", True)` when the empty result came from a failure and `("", False)` for a true absence.
- WRITE: first retain the current generation as `.prev` (single generation, best effort, routed the same way: Keychain `.prev` item when
  the Keychain is in use else `.enc.prev` file; skipped when the current backup is unreadable, absent, or identical to the new bytes;
  a retention failure never blocks the write). Then: Keychain usable: write the Keychain item and then delete any `.enc` (if the delete
  fails, rewrite the `.enc` with the fresh bytes; if that fails, raise), so a recovered Keychain cannot be shadowed by an old file. Keychain
  unusable or write failed: write the `.enc` atomically, raise on failure, then on macOS best-effort delete the Keychain copy.
- DELETE (best effort): remove `.enc`, the Keychain item on macOS, and the `.prev` in both backends, also for the legacy `None` alias.
  Strict delete (used by swap/move transactions) performs the best-effort sweep, then deletes the served backends with errors
  propagating (a missing file or rc 44 is success), then re-reads with the `_ex` reader and raises `CredentialError` if a value is still
  served or the read is unreadable.
- `.prev` read follows `.enc.prev`-wins like the main read; returns `""` for absent or corrupt.
- Legacy re-seal (Windows only): after returning a legacy plain-base64 file's content, if the store lock (`host.lock_file`, `FileLock`
  with timeout 0) is free right now and the file is unchanged, rewrite it DPAPI-sealed; skip silently otherwise; never changes what the
  caller read and never raises. Optional nicety; the read of both formats is mandatory.
- Sealed files are written temp-in-same-dir then replaced; 0600 on POSIX. The `credentials/` directory is created on demand.

Unclaimed stash:
- Written BEFORE any overwrite of live bytes that were positively attributed to someone other than the outgoing slot; its success is
  the licence to overwrite, so any failure raises. Entry bytes file first, manifest row second (an entry without a row is recoverable; a
  row without bytes is not). Always plain sealed files, never the Keychain, so a flaky Keychain cannot block a switch.
- Manifest read has three verdicts: ok (including absent), unreadable (the file exists but cannot be read), corrupt (unparseable, not
  UTF-8, or no `entries` object). Read-modify-write runs under the manifest's own lock file with the default 10 s timeout (not the slot
  lock). An unreadable manifest aborts the mutation with `CredentialReadError` so a healthy manifest is never replaced from an empty
  read; a corrupt one proceeds and is first renamed aside to `.corrupt-<epoch>` so evidence survives.
- Listing = manifest rows plus every `.unclaimed-*.enc` file lacking a row (row `{"createdAt": null}`). "Do any entry files exist" is
  answered with a directory iteration that raises, and an unknowable answer counts as TRUE. Entry read returns `("", True)` for an OS
  read error and `("", False)` for absent or undecodable. Removal deletes the file (missing is fine) then drops the row; removal of the row
  failing is logged by callers, not fatal.

### 4.10 Things callers rely on implicitly
- Roster reads (`sequence.json`) go through `read_text_with_retry`, and a non-dict payload or unparseable roster is refused with
  `ConfigError`, never treated as empty (that would let the next write rebuild the roster from nothing). That helper lives in the
  switcher but the tests for it sit with fsutil.
- The tray and Mac app read `mappings.json` and `sequence.json` directly while the engine writes them, so every JSON write here is
  all-or-nothing (temp + replace) and never in place.

### 4.11 Mappings semantics
`mappings.json` = `{"schemaVersion": 1, "mappings": {"<normalized folder>": {"email": "...", "organizationUuid": "", "added":
"<UTC ISO>"}}}`, 2-space indent, written with mkstemp prefix `.mappings-` suffix `.tmp`, 0600 on POSIX, directory chmod 0700 on POSIX,
`replace_with_retry`, temp cleaned on failure. `organizationUuid` is a string, empty for personal. Identity is the `(email,
organizationUuid)` pair, never the slot number (slots are reused). `load` returns `{}` for a missing file, unreadable file,
invalid JSON, non-object root, or `mappings` that is not an object. `set` upserts and refreshes `added`. `remove` returns whether
anything was deleted and writes only then. `prune_account` removes every entry matching the pair (empty/None org compare equal) and
returns the count, writing only if any. `resolve(cwd)`: normalise, then among keys equal to or an ancestor directory of the target
(a sibling that merely shares a string prefix does NOT match), return the longest key. The C# `ProjectMap` reads this file and applies
the same longest-ancestor rule with ordinal-ignore-case on Windows; it ignores entries with an empty key or email.

---------------------------------------------------------------------------------------------------------------------------------
## 5. Exceptions policy summary
- Raise `ConfigError` for unreadable/invalid settings, roster, or config writes that would destroy data; `CredentialReadError` /
  `CredentialWriteError` for credential I/O; `LockError` for `FileLock` acquisition failure; `ClaudeCodeLockTimeout` for Claude's locks
  (a subclass of `LockError`, so catching `LockError` catches both); `ValidationError` for bad user input (alias rules raise plain
  `ValueError` in `normalize_alias`, converted by callers); `TransferError` for enroll/export/import problems.

---------------------------------------------------------------------------------------------------------------------------------
## 6. Test fixtures the new test suite must keep providing (conftest is upstream-derived and being rewritten)
The "ours" tests depend on these behaviours of the shared fixtures:
1. An autouse isolation fixture that clears `CLAUDE_CONFIG_DIR` and `CLAUDE_SECURESTORAGE_CONFIG_DIR` (and `XDG_DATA_HOME` only if
   kept), redirects HOME/USERPROFILE and `pathlib.Path.home` to a throwaway directory, and creates `<home>/.claude`.
2. An autouse `block_real_keychain` fixture that replaces `macos_keychain.get_password/set_password/delete_password` (and
   `item_exists` if kept) with an in-memory store exposing a `.data` mapping that tests read and clear, unless a test is marked
   `no_keychain_fake`. The provider macOS tests rely on `.data` values and on `monkeypatch.setattr` of those names.
3. A `temp_home` fixture (HOME and USERPROFILE and `Path.home` pointing at `<tmp>/home` containing `.claude`).
4. A guard that fails a test attempting to write the real backup root, real config home, or real home-level `.claude.json*`/`.claude.lock`
   files. (The old guard also froze the migration flag path; drop that entry.)
5. A stub for the OAuth profile fetch so no network is reached.

---------------------------------------------------------------------------------------------------------------------------------
## 7. Test scenarios worth keeping (one line each)

paths
- Config home defaults to `~/.claude`; `CLAUDE_CONFIG_DIR` overrides it; empty value is ignored.
- Global config defaults to `~/.claude.json`; with the env var set it is `<dir>/.claude.json`.
- A non-empty legacy `.config.json` wins; an empty read-only one loses; an empty writable one wins only if the modern file is absent;
  a directory or unstattable legacy loses.
- Default-profile helpers ignore the env var.
- Backup root is `~/.claude-swap-backup` on Windows and macOS; credentials path is under the active config home.

fsutil
- Windows error codes 5, 32, 33 retry then succeed; budget exhaustion re-raises the last error; other errors and POSIX do not retry;
  `attempts < 1` raises `ValueError`; same matrix for the read helper.

locking
- Acquire/release; context manager creates parent dirs; second holder times out (False, and `LockError` through the context manager);
  reacquire after release; double release is safe; a second process is blocked; lock frees when the holder process exits; `timeout=0`
  is a single attempt.

claude_locks
- Acquire creates the dir, release removes it; contention times out with `ClaudeCodeLockTimeout`; stale lock (older than staleness) is
  taken over; release tolerates a stolen lock; toucher keeps mtime fresh; missing parent is created; default and env-overridden
  paths for all three lock dirs; credentials lock takes primary then legacy, never touches legacy when primary is contended, releases
  primary when legacy is contended; 60 s staleness for credential locks vs 10 s for config; `config_home=` selects a profile's pair.

process_detection
- Liveness: own pid alive, dead pid, pid 0/1/negative false, EPERM alive, Windows access-denied alive, Windows failure false.
- `lstart` parsing (valid, garbage rejected), `/proc` stat field 22 (parenthesised names with spaces), unknowable cases return None.
- `pid_matches_record`: unstamped passes; same ticks passes; different ticks fails; wall-clock younger-than-slack passes; a recycled
  non-claude pid fails; unknowable passes; Windows FILETIME within 2 s passes.
- `scan_sessions`: missing dir gives `([], 0)`; non-directory raises; dead pid skipped; each bad-record kind (bad JSON, non-object, wrong
  types, huge pid, deep nesting, undecodable bytes) counted and skipped; keyed session without a record counted; keyed session started
  after its key is skipped; IDE lockfiles listed only when live.

mappings
- Round trip set/get exact; get on unmapped is None; resolve exact, nested inherits, longest ancestor wins, sibling-prefix does not
  match, unmapped is None; set overwrites; remove; prune_account counts; missing and corrupt file load as empty; normalisation
  expands `~`, resolves, applies case folding; persisted shape includes `schemaVersion: 1`.

settings
- Defaults when missing, corrupt, wrong root type, wrong section type; clamping of each numeric key at both bounds; bool is not a
  number; unknown choice falls back with a warning; unknown keys and sections survive set/unset/save; set writes only its own key;
  set refuses a corrupt file; unset deletes an emptied section and does not write when absent; `parse_model_names` dedupe; strict
  parse errors for each kind; `merged_with_cli` clamps; `effective_settings` marks explicit-equal-default as set; file ends up 0600
  and the directory 0700 on POSIX; a symlinked settings file stays a symlink and the target receives the data.

macos_keychain (fake `subprocess.run`)
- `get_password` rc 0 strips one newline, rc 44 None, other rc raises, timeout raises `KeychainError`; `set_password` uses stdin
  `security -i` with hex and quoting, keeps secrets out of argv, switches to argv above the limit, raises on failure/timeout;
  `delete_password` accepts 0 and 44; account name falls back from `$USER` to OS user to `claude-code-user`; the binary is the absolute
  path.

credentials
- Active read order (Keychain, file, managed key); retry once on a Keychain error; hashed service for a custom profile; plain service
  fallback only for an explicit default-dir env; secure-storage override has no fallback; flags `keychain_unavailable` and `degraded`
  in each combination; unreadable file returns value None.
- `looks_like_api_key` accepts any bare `sk-ant-` key except OAuth prefixes and never JSON.
- Shared-field extract and merge: allowlisted keys follow the live side (including absence), other keys follow the target, API keys and
  non-credential text pass through unchanged.
- Active write on each axis clears the other; approved memory is the last 20 chars and not duplicated; Keychain write failure falls back
  to the file, deletes the Keychain residue and pins file mode; a torn global config is never overwritten.
- Backup `.enc` wins over the Keychain; corrupt `.enc` falls to the Keychain on macOS; unreadable `.enc` is reported as unreadable;
  Keychain write removes the `.enc`; delete sweeps `.enc`, Keychain, `.prev`, and legacy `None` alias; strict delete fails closed.
- `.prev` retained once per overwrite, not when unchanged or when the current copy is unreadable.
- Stash: write is entry-first, ids unique for identical bytes, unreadable manifest aborts a mutation, corrupt manifest is set aside and
  replaced, orphan entry files are listed, concurrent mutators lose no rows.
- Sealed file format: Windows `dpapi1:` prefix; legacy plain base64 still readable; junk base64 rejected.

logging
- File handler is lazy (no directory until the first record), rotation settings, calling twice does not duplicate handlers, debug adds a
  console handler.

---------------------------------------------------------------------------------------------------------------------------------
## 8. Drop list (nothing in Shiftbar needs it; evidence)

| Item | Evidence | Note |
|---|---|---|
| `migrations.py` (both keyring migrations, runner, `.migrations.json` state, `MIGRATIONS` registry) | only caller is `ClaudeAccountSwitcher.__init__`; the migrations exist for installs of claude-swap 0.10 and older (Windows Credential Manager, macOS `keyring` service); brief says drop | Existing `.migrations.json` files are simply ignored. Also drop the lazy `import keyring` cleanup in the switcher's purge (it deletes the old `keyring` service entries) and the `KEYRING_SERVICE` constant if nothing else uses it (antigravity defines its own). |
| `exceptions.MigrationIncomplete` | raised only by `migrations.py` | |
| `exceptions.MigrationError`, `paths.migrate_legacy_backup_dir`, `migration_flag_for`, `_target_has_meaningful_data`, `_wipe_throwaway_artifacts`, `get_legacy_backup_root`, `LEGACY_BACKUP_DIRNAME` | only for the Linux/WSL XDG move (`~/.claude-swap-backup` -> `$XDG_DATA_HOME/claude-swap`); `get_backup_root` returns the legacy path on Windows/macOS so the move is a no-op there; callers: switcher constructor, cli error handler, upstream tests and the old conftest guard | Remove with the XDG branch of `get_backup_root` and `import shutil/stat` residue. |
| `Platform.LINUX` / `WSL` handling (`WSL_DISTRO_NAME`) | no Shiftbar code compares them; `get_backup_root` XDG branch is the only consumer | Keep a single "other" value so tests can run on a Linux host. |
| `macos_keychain.item_exists` | only `migrations.py` and conftest/test fakes | |
| `process_detection.process_start_ticks` / `_stat_start_ticks` (`/proc`) | Linux-only branch; Windows and macOS never have `/proc` | Safe to keep as a harmless None-returning path only if the old tests are ported; otherwise drop the Linux stamp comparison (digit stamps on Windows are FILETIMEs). |
| `process_detection.get_claude_dir` | thin alias of `get_claude_config_home`; used only by its own test | |
| `cache.py` (`CACHE_DIR`, `read_cache`, `write_cache`, `MISSING`) | single production caller is `update_check.py` (PyPI self-update check); brief replaces upgrade with a GitHub-releases pointer | Drop unless a new update check is written; `usage_store` has its own persistence. |
| `credentials._reseal_legacy` | optional hardening of pre-DPAPI files; reading both formats is what matters | May be dropped to cut lines; the one-way upgrade then happens on the next normal write. |
| `settings.save_settings` | only tests call it (cli uses `set_setting`) | |
| `settings.SettingSpec.help` text beyond what `cswap config` prints | cosmetic | |
| `models.AccountInfo` | only imported by `tests/test_switcher.py` | |
| `models.AccountSnapshot`, `AccountsSnapshot`, `SwitchTransaction` | used by switcher/TUI/menubar/snapshot_source only; if the TUI is dropped, the two snapshot classes go; `SwitchTransaction` belongs inside the switcher | Not part of the storage contract. |
| `settings.UiSettings` / `ui.theme` / `load_ui_settings` | only cli/tui theme code and tests | Keep only if the CLI keeps a colour theme; keep the key accepted in settings.json either way so existing files stay valid. |

Not droppable even though they look internal: `_pick_global_config` (enroll), `macos_keychain._quote`, `_SECURITY`, `subprocess` attribute
and `SECURITY_STDIN_LINE_LIMIT` (provider credential code and its tests), `process_detection.is_pid_alive` (five provider modules),
`settings.atomic_write_json` (stats_merge), `locking.FileLock` (stats_merge), `fsutil.*` (providers, stats_merge).
