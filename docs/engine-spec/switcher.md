# Spec: the account switcher (`ClaudeAccountSwitcher`) and the CLI commands built on it

Dirty-side description of `src/claude_swap/switcher.py` (about 7.7k lines), plus the thin CLI dispatch in `cli.py` that exposes it.
Rules are stated as behaviour. Storage layout and the credential store are in `spec/storage.md`; session profiles, export/import
format, enrollment and the OAuth HTTP contracts are in `spec/session.md`; the usage store and poll policy belong to the usage spec.
This file says what the switcher does with all of them. "U" = upstream-derived module that will be rewritten; "O" = ours, keep.

---------------------------------------------------------------------------------------------------------------------------------
## 0. Vocabulary

- **Slot / account number**: a positive integer; stored as a decimal STRING key in `sequence.json["accounts"]`, as an int in
  `sequence` and `activeAccountNumber`. Gaps are normal (`remove` leaves them). A new slot is `max(existing keys) + 1`, or 1 when
  there are none; freed numbers are never reused automatically.
- **Identity** of an account = the pair `(email, organizationUuid or "")`. Everything that asks "is this account managed" compares
  that pair exactly (case-sensitive, first match in the roster's key order). Two slots may share an email if their orgs differ.
- **Live login** = the default Claude Code profile's identity (`oauthAccount` in `~/.claude.json`, or under `CLAUDE_CONFIG_DIR`) plus
  its active credential store. "Live identity" below means the (email, org) read from that config file. The recorded
  `activeAccountNumber` is only a hint; the live identity wins whenever they disagree.
- **Kind**: `oauth` (default, also for setup-tokens) or `api_key` (record has `"kind": "api_key"`, credential is a bare `sk-ant-...`
  value that does not start with `sk-ant-oat` / `sk-ant-ort`).
- **Backup** = the per-slot stored credential (credential store) + per-slot config copy `configs/.claude-config-<N>-<email>.json`.
- **Session profile** = the per-slot config dir used by `cswap run` (see session spec). **Live session** = a Claude process running
  against it (recorded in the profile's session records, or a live `cswap run` wrapper marker for headless runs).
- **Stash / unclaimed** = append-only safety copies of live credential bytes that could not be attributed to a slot.
- **Sentinel** = a non-numeric usage state: `token expired`, `api key`, `keychain unavailable`, `re-login needed`,
  `foreign credential`, `no credentials`.
- **Fingerprint** = lineage identity of a credential: hash of its refresh token (or of the raw token if none). Equal fingerprint =
  same token family even when the access token differs.
- **Hold / manual pin**: after a user-chosen switch the auto-switch engine keeps that account until its 5-hour or weekly limit runs
  out. It lives in `autoswitch_state.json`, written by `autoswitch.switch_recorded`, NOT by the switcher (section 5.3).

---------------------------------------------------------------------------------------------------------------------------------
## 1. State the switcher owns

### 1.1 `sequence.json` (roster)
Fields and writer rules are in storage.md 1.4. Additional rules the switcher enforces:
- Every write goes through one atomic writer: serialize with 2-space indent, write to a temp file in the same directory created
  owner-only, re-parse it to prove it is valid JSON (else raise `ConfigError("Generated invalid JSON")` and delete the temp),
  chmod 0600 on POSIX, then rename over the target with the Windows-tolerant replace. The rename is the commit point of every
  multi-step operation below.
- `lastUpdated` is refreshed on every roster write.
- Reading: "absent" returns nothing; "present but unreadable / torn / not an object" raises `ConfigError` (never reads as an empty
  roster, because callers write the roster back). The config-file reader (`~/.claude.json`) is the opposite for the one place
  that replaces a malformed config on purpose (section 3.9): absent and unreadable both give "nothing" unless the caller asks for
  strict mode, which raises `ConfigError` for a present-but-unreadable file and for a non-object payload.
- `sequence` is kept sorted ascending; rotation order IS ascending slot number.
- Records written before org support may lack `organizationUuid`/`organizationName`. Treat a missing value as `""`. (The old code
  rewrote the file once to backfill them from the live config or the slot's config copy; see drop list 7.)
- Direct-reader contract with the C# tray (`ResumeStopped.DefaultLogin`, `WindowsBrowserHost`): it parses
  `activeAccountNumber` and uses the file mtime as "time of last switch". Therefore EVERY successful switch (including a forced
  self-activation) must rewrite this file, and the file must stay valid JSON at all times (atomic rename).

### 1.2 Locks (cross-process)
- **Store lock** `<root>/.lock` (`FileLock`, default 10 s wait, non-reentrant, raises `LockError` on timeout). Held across every
  read-decide-write on the roster or backups: switch, swap, move, usage-refresh persists, follow_logins, adopting a session
  credential, backfilling a uuid, persisting rotated credentials. NOT held across any network call.
- **Claude Code's own advisory locks** (storage.md 4.5): credentials pair (`.oauth_refresh.lock` then `~/.claude.lock`) and config
  lock (`~/.claude.json.lock`). Held, together with the store lock, for the whole of a switch mutation (including its rollback).
  Lock order is always: store lock, then Claude Code credentials locks, then Claude Code config lock.
  `ClaudeCodeLockTimeout` (a `LockError`) means "nothing was changed, retry".
- **Per-slot consume lock** `credentials/.consume-<N>.lock`: one refresh-token consumption in flight per slot (section 4.5).
- Rule: no network I/O while holding the store lock or Claude Code's locks, with ONE bounded exception: the refresh POST of the
  active credential inside the active-refresh path (section 4.4) which uses a 6 s cap so a concurrent switch's 10 s lock wait still
  succeeds.

### 1.3 Process-local state (in memory, never persisted)
- Per-thread "active read verdict" (was the active credential read clean / keychain-unavailable / unreadable / degraded). Set when
  the roster info is built, consumed by the sentinel logic, resync and consume gate. Worker threads of the usage pool must inherit
  the verdict of the thread that built the info (otherwise it is lost).
- Probe verdict memo: map from (slot, caller email, stored email, org, uuid, fingerprint) to True (profile oracle affirmed this
  lineage belongs to the slot, or we produced it with a refresh POST) / False (oracle proved it foreign). Never cache failures or
  unverifiable answers. A lookup misses if ANY component of the slot's current identity differs from when the verdict was made.
- "Warned once" set of (slot, email, reason) so provenance warnings do not repeat every tick.
- Poll-policy inputs: `(threshold, models)` pinned by a hosted auto engine, else read from `settings.json` (re-read only when its
  mtime changes).
- `force_usage_refresh` flag (set by `list --refresh`): stale readings are fetched even when the idle poll plan says later.

---------------------------------------------------------------------------------------------------------------------------------
## 2. Cross-cutting rules

### 2.1 Never disturb running Claude Code sessions
1. The switcher never signals, kills, or restarts any process. It only reads process/session records.
2. Default-profile windows keep running through a switch. The live credential store is rewritten only under the store lock +
   both Claude Code lock sets, and only the `claudeAiOauth` login (plus machine-shared keys, 3.5) changes. `~/.claude.json` is
   modified by replacing ONLY its `oauthAccount` key, preserving every other key (projects, mcpServers, userID, ...). Windows
   picks the change up by file mtime on the next message; macOS Keychain caches for ~30 s. A restart is never required.
3. A session profile with a live Claude against it is read-only to the switcher. Its credential is never refreshed, overwritten,
   deleted or moved while live. When the backup changes under a live profile the profile only gets a "stale marker" so it
   re-bootstraps once it exits. Inactive-slot usage for a live profile is fetched read-only with the profile's own credential.
4. Operations that would pull state from under a live session profile (remove, swap, move, overwriting/migrating a slot in `add`,
   `purge`) refuse with `SessionError` while a live instance exists OR while any session record is unreadable (unreadable = unknown
   = refuse). Messages name the PIDs or the unreadable-record count.
5. `switch` onto an account that a live session profile also runs: warn (JSON: warning string) because two live copies of one
   rotating token family can strand one; with `--exclusive` refuse (`SwitchError`); and if the profile's credential is a newer
   generation than the backup, adopt it into the backup first (section 3.7) or refuse if that cannot be decided.
6. Mutating commands refuse when run from inside a `cswap run` shell (`CLAUDE_CONFIG_DIR` resolves inside
   `<root>/sessions`): `SwitchError` telling the user to unset it. Applies to: add, add-token (not enroll's import itself),
   remove, swap, move, alias set/unset, purge, enroll (CLI checks first), every switch form. Not applied to list/status/
   enable/disable/export/import.

### 2.2 Errors, exit codes, output channels (CLI contract)
- All handled failures are subclasses of `ClaudeSwitchError`: `CredentialReadError`/`CredentialWriteError` (under
  `CredentialError`), `ConfigError`, `SwitchError`, `SessionError`, `LockError` (+ `ClaudeCodeLockTimeout`), `AccountNotFoundError`,
  `ValidationError`, `TransferError`, `MigrationError`/`MigrationIncomplete` (the last two are drop candidates).
- Non-JSON: print `Error: <message>` to stderr (red when colour is on), exit 1. JSON mode (`--json` given): print the error
  envelope (section 5.1) to STDOUT with indent 2, exit 1, stderr empty. Ctrl-C: exit 130, prints "Operation cancelled" (stderr
  when `--json`). An unexpected non-`ClaudeSwitchError` exception is NOT caught: traceback, exit 1, no envelope (the tray then uses
  the last stderr line).
- Argparse/usage errors exit 2 (stderr). Cancelled interactive confirmations print "Cancelled" and exit 0.
- Messages the tray shows verbatim to the user (so they must stay human sentences): all `Error:` texts below.
- `--json` is accepted only with `list`, `status`, `switch` (bare or targeted); `--token-status` only with `list` and not with
  `--json`; `--strategy` only with bare `switch`; `--model` only with `--strategy`; `--slot` only with `add`/`add-token`;
  `--email` only with `add-token`; `--account`, `--full` only with `export`; `--alias` only with `add`; `--force` only with
  `import` or `switch <target>`; `--hold` only with `import-usage` and must be a finite number >= 0; `--exclusive`, `--auto`,
  `--protect-live-default` are accepted anywhere argparse allows but only act on `switch <target>`.
- Interactive prompts read stdin (`input()`); the tray closes stdin after writing at most `y\n` for `remove`.

### 2.3 Identifier resolution (shared by remove, switch, enable/disable, alias, swap, move, map, run)
Precedence: (1) all-digit string = slot number (existence is checked afterwards: "Account-N does not exist"); (2) alias
(case-insensitive, aliases never collide with numbers); (3) email, exact match. Zero matches -> `AccountNotFoundError("No account
found with identifier: X")`. An email matching several slots -> `ConfigError("Email 'X' is ambiguous — matches accounts: 1
[personal], 3 [OrgName]. Use account number instead (e.g., cswap --switch-to 1).")`.
Extra for `remove` and `switch <target>`: a non-numeric identifier that is neither an existing alias nor a syntactically valid
email raises `ValidationError("Invalid account identifier: X")`; for an ambiguous email in NON-JSON mode they instead print the
candidate list (`  N: email [org tag]`) and prompt "Enter account number to remove|switch to: "; a non-listed answer prints
"Cancelled" and returns. `resolve_account` (the public one) never prompts: ambiguity is always the `ConfigError`.
Email syntax check: `^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$`.
Org display tag everywhere = organization name, or the word `personal` when empty.

### 2.4 Alias rules
Trim and lower-case. Reject (raise `ValueError`, surfaced as `ValidationError(msg)`): empty; all digits ("cannot be purely
numeric (reserved for slot numbers)"); starting with `-`; any char outside `[a-z0-9_.-]`. Unique case-insensitively across the
roster (`ConfigError("Alias 'x' is already used by account N")`; `ValidationError` with the same text on the `add --alias` path).
Setting on the account that already owns the alias is allowed. Unsetting is idempotent.

---------------------------------------------------------------------------------------------------------------------------------
## 3. Operations

Printing style: coloured accent word then plain text; all human output to stdout unless stated; colour disabled when not a TTY /
NO_COLOR (the tray sets NO_COLOR=1).

### 3.1 `add` (capture the CURRENT default login) — `add_account(slot=None, assume_yes=False, alias=None)`
Used by the first-run flow in the tray (`cswap add`, only when `status --json` says the live account is unmanaged and the roster
is empty), the macOS menu bar, the TUI and humans. The tray's normal "add account" path is `enroll` (3.12), which never touches the
live login.
Preconditions / order:
1. Refuse in a session shell. Create `<root>`, `configs/`, `credentials/` (0700 on POSIX) and an empty roster
   (`activeAccountNumber: null`, empty `sequence`, `accounts`) if missing.
2. Normalize `alias` if given (`ValidationError` on invalid).
3. Read live identity (email, org uuid, account uuid) from ONE read of the config file. Missing/empty email ->
   `ConfigError("No active Claude account found. Please log in first.")`.
4. **Refresh-in-place branch** (no `--slot` and the identity already has a slot): check alias conflict (excluding this slot), read
   the capture credential (3.1.a), apply the three guards (3.1.b), read the config text (`ConfigError("Claude config file not
   found")` / `"Permission denied reading Claude config"`), re-check identity drift, then write the credential backup, the config
   backup, lift any dead-token strike for the slot, set alias if given, set `activeAccountNumber` to this slot, write the roster.
   Print `Updated credentials for Account N (email [tag]).` Return.
5. **New-slot branch**: if `--slot` given it must be >= 1 (`ConfigError("Slot number must be >= 1")`). If the same identity already
   lives in ANOTHER slot it is migrated (old slot removed after the new write). If the target slot is occupied by a DIFFERENT
   identity: warn "Slot N already occupied", print that account, and ask `Overwrite slot N? [y/N]` (skipped with `assume_yes`);
   anything but y/yes (or EOF/Ctrl-C) prints "Cancelled" and returns without change. Without `--slot` the number is
   max+1. An alias carried over from the overwritten same-identity record or the migrated record is preserved unless a new alias
   is passed; alias conflicts raise before anything is destroyed.
6. Read capture credential and config text and run the guards BEFORE any destructive step, then re-check identity drift.
7. Destructive part: delete the displaced slot's files (via the single removal chokepoint, which refuses under a live session
   and also deletes its session profile), drop it from the roster (write), prune its directory mappings; same for a migrated slot
   (no mapping prune: identity unchanged).
8. Write credential backup, config backup, lift dead-token strike, write the new roster record
   `{email, uuid, organizationUuid, organizationName, added}` (+alias), append the slot to `sequence` (sorted), set
   `activeAccountNumber`, write the roster. Print `Moved from slot X → Y` (if migrated) then `Added Account N: email [tag]`.
   A new `add` makes the added account the recorded active one (it IS the live login).
   (3.1.a) Capture credential source: if `CLAUDE_SECURESTORAGE_CONFIG_DIR` is defined, the credential is read from that profile
   only (defined-but-empty = default profile: unsuffixed Keychain item / `~/.claude/.credentials.json`); a miss yields "" (no
   fallback into other stores). Else if `CLAUDE_CONFIG_DIR` is unset, read the active store but REFUSE a degraded read
   (`CredentialReadError`: keychain unreadable, plaintext fallback may be a spent generation); capture the bytes of that very read.
   Else read that config dir's credential (strict on keychain); if it is the default dir, same as unset; finally fall back to
   `primaryApiKey` of that profile's global config. None -> `CredentialReadError("Failed to read credentials for current
   account")`; "" -> `CredentialReadError("No credentials found for current account")`.
   (3.1.b) Guards, in order: (i) a live raw API key is refused (`ValidationError`: add with `add-token`); (ii) ownership: if the
   credential has an unexpired access token, ask the profile endpoint whose token it is. Resolved identity disagreeing is a hard
   `ConfigError` ("The stored credential does not belong to X ..."): account uuid mismatch when the config has a uuid, else email
   mismatch (case-insensitive), then org mismatch when the response carries an org block. An unresolvable answer (no token,
   expired token, offline, partial response) is ADVISORY: print `Notice: could not verify ... Registering anyway` and continue;
   (iii) credential drift: re-read the capture credential; if its fingerprint changed since verification refuse
   (`ConfigError`, "rotated while it was being verified"; unreadable re-read = proceed). Identity drift (config changed between
   first read and write) refuses with `ConfigError("The active account changed while X was being verified ...")`.
   The ownership network call happens with NO lock held.

### 3.2 `add-token [TOKEN|-] [--email E] [--slot N]` — `add_account_from_token(token, email=None, slot=None, assume_yes=False)`
No network, no live-login access. Refuse in a session shell.
1. Token: `-` reads one line from stdin; empty string prompts (hidden) with "Token: ". Strip; empty -> `ValidationError("Token
   cannot be empty")`. A bare `sk-ant-...` not starting with `sk-ant-oat`/`sk-ant-ort` is an API key (kind `api_key`); anything
   else is treated as an OAuth setup-token.
2. `--email` must pass the email syntax check (`ValidationError("Invalid email format: E")`). Without it: if no `--slot`, take the
   next number; email = `setup-token-<N>@token.local` or `api-key-<N>@token.local`.
3. Cross-kind collision: if (email, "") exists as the other kind -> `ValidationError("'E' already exists as an OAuth|API-key
   account (slot N); cannot add it as an OAuth|API-key account. Pass a distinct --email.")`.
4. Stored credential: API key = the raw key; setup token = JSON `{"claudeAiOauth": {"accessToken": T, "scopes": ["user:inference"]}}`.
   Stored config = JSON `{"oauthAccount": {"emailAddress": E, "accountUuid": "", "organizationUuid": null, "organizationName": null}}`.
5. Existing (E, personal) and no `--slot`: overwrite both backups in place, lift dead-token strike, refresh `lastUpdated` (does NOT
   change `activeAccountNumber`), print `Updated token|API key for Account N (E [personal]).`
6. Otherwise same slot/overwrite/migrate/prompt logic as 3.1 step 5 and 7 (but no alias, no live reads, no guards), write backups,
   record `{email, uuid: "", organizationUuid: "", organizationName: "", added}` (+`kind: "api_key"`), append to `sequence`.
   It does NOT set `activeAccountNumber`. Print `Added Account N: E [personal] (from token|API key)`.
Token accounts are always personal (org ""). Their usage state is `token expired`/real usage for setup-tokens (inference scope only)
and `api key` for keys.

### 3.3 `remove <num|email|alias>` — `remove_account(identifier, assume_yes=False)`
Order: refuse in session shell; roster must exist (`ConfigError("No accounts are managed yet")`); resolve (2.3; may prompt);
"Account-N does not exist" if the record is missing; refuse if a live/unreadable session exists for the slot (before prompting);
if the slot is the recorded active one print a warning line; prompt `Are you sure you want to permanently remove Account-N
(email)? [y/N]` unless `assume_yes` (anything but y/Y prints "Cancelled", exit 0); delete credential backup + config backup +
session profile (dir, its Keychain entry, its stale marker); remove from `accounts` and `sequence`; write roster; print `Removed
Account-N (email)`; prune directory mappings for (email, org) and print `Removed K directory mapping(s) for this account` if any.
The live login is NOT logged out and `activeAccountNumber` is NOT cleared (it may point at a removed slot; every reader tolerates
this). Usage-cache rows are not pruned (the identity guard in the cache handles re-use of the number).

### 3.4 `disable` / `enable <id>` — `set_account_disabled(identifier, disabled)`
Roster must exist (`ConfigError`). Resolve with the non-interactive resolver. Idempotent: if already in the requested state print
`Account-N (email) is already disabled|enabled.` and write nothing. Otherwise set `disabled: true` (or delete the key), refresh
`lastUpdated`, write, print `Disabled|Enabled Account-N (email).` Extra hints: when disabling the active slot, a dim note that it
stays live; when no account remains in rotation, a warning pointing at `cswap enable`; when enabling, "It is back in the
rotation." Meaning: a disabled slot is skipped by bare/strategy `switch`, auto-switch candidate lists and
`switchable_account_numbers()`, but stays a valid explicit `switch <id>` target. Output has no JSON form (tray runs it plain).

### 3.5 Credential composition on activation (used by every switch)
When activating a target slot's stored credential, the written blob is the target's stored credential with the machine-shared
OAuth integration keys (`SHARED_CREDENTIAL_KEYS`, notably `mcpOAuth`) REPLACED by the live credential's current copies (absence
included). All other target fields stay with the slot (account-bound state such as `trustedDeviceToken` never leaks). If there is
no live JSON-object credential (fresh machine, or live is an API key) the target blob is written unchanged. API-key targets are
activated onto Claude Code's API-key axis by the credential store (storage.md 4.9).

### 3.6 `switch` family — shared pieces
Result shape and reasons are in section 5.2. `switched` is true iff the live identity after differs from before (`from != to`).
Entry points: `switch(strategy, json_output, models, model_source)` (bare / strategy) and `switch_to(identifier, json_output,
force, exclusive, protect_live_default)` (targeted). Both return the JSON payload only when `json_output`, else print and return
None. CLI wraps them in `autoswitch.switch_recorded` (5.3).

#### 3.6.1 Self-switch (target is already the live account)
Targeted switch without `--force` onto the slot the live identity already maps to is a no-op UNLESS the live credential has
diverged from the slot's stored backup in a way that can be classified. Rule: if live bytes equal the backup, or share its
fingerprint, or live is unreadable/empty -> no-op ("noop"). Else resolve the live token's owner via the profile endpoint BEFORE
taking locks: resolved -> run the full switch so the classifier (3.7.2) can resync or preserve; unresolved/offline -> still a
silent no-op (never surface endpoint trouble here; do not activate the possibly older backup over an unverified live token).
No-op human output: `Already on Account-N (email)` + a dim hint `To rewrite the live login from the stored backup (e.g. after
--import), run: cswap --switch-to N --force`. JSON: reason `already-active`, strategy `direct`, from == to.

#### 3.6.2 `switch <target>` — `switch_to`
Order: roster exists (`ConfigError("No accounts are managed yet")`); resolve (2.3); record must exist; self-switch check (3.6.1,
skipped by `--force`); then `_perform_switch(target, ...)` (3.7). `--force`: direct activation (3.7.1) with no backup of the live
login and no self-switch short-circuit; if the result is a self-activation the JSON reason becomes `activated`, message
`Activated Account-N (email) from stored backup`. Strategy label `direct`.

#### 3.6.3 Bare `switch` (rotation) and `--strategy best | next-available`
Label: `rotation` (no strategy), `best`, `next-available`. `--model NAMES` (comma list of per-model display names or `all`;
default from setting `autoswitch.model`; ignored with a plain rotation) folds the named per-model weekly windows into every
headroom comparison. When models are in play and not JSON, print `Using configured model limits: A, B (from --model|autoswitch.model)`.
Algorithm:
1. Roster must exist. Read live identity.
2. **No live identity (fresh machine, e.g. after `import`)**: target = recorded active slot, else first in `sequence`. A disabled
   or unswitchable target is skipped with a message (`Skipping Account-N (disabled)` / `(no stored credentials/config, re-add
   with cswap --add-account --slot N)`; JSON: same text without the prefix word in `warnings`) and the first later slot that is
   enabled and switchable is used. None left: `ConfigError("No accounts remain in rotation. Re-enable one with: cswap enable
   <num|email>")` if some are only disabled, else `ConfigError("No managed accounts have valid stored credentials/config.
   Re-add a slot with: cswap --add-account --slot <number>")`. Strategies are ignored on this path. Direct activation (3.7.1).
3. **Live account unmanaged**: JSON -> no-op result reason `unmanaged-account` (from == to == `{number:null,email}`), message
   "Active account is not managed; run cswap --add-account", NO side effect. Human -> print `Notice: Active account 'E' was not
   managed.`, run `add` (3.1), print that it was added as Account-N and ask to run switch again; return (no switch).
4. Fewer than two slots in `sequence`: no-op, reason `only-one-account`, message "Only one account is managed. Add more accounts
   to switch between." (`to` = the live slot or null).
5. `current` = slot of live identity, else recorded active slot.
6. **best**: gather decision-grade usage for every account (3.10, may fetch), warn on model names no account reports ("model(s)
   X match no account's usage windows (typo?)", only when all accounts' usage is readable). Candidates = other slots that are
   switchable and not disabled. Rules (headroom = 100 - highest utilization among 5h, 7d and the named scoped windows):
   current headroom unknown -> stay (`usage-unavailable`, "Current account usage is unavailable — staying on Account-N.");
   no candidate has a known headroom -> stay (`usage-unavailable`, "No other account has usage data to compare ..."); best known
   candidate strictly greater than current -> switch there (ties resolve to the earliest slot in rotation order and in favour of
   staying); otherwise stay with: some candidate unknown -> `usage-unavailable` ("No account with known usage has more remaining
   quota; some usage is unavailable — staying ..."); all known and current <= 0 -> `candidates-exhausted` ("All accounts are at
   their 5h/7d limit|usage limits — staying ..."); else `already-best` ("Already on the account with the most remaining quota
   (Account-N)."). No other switchable candidates at all falls through to rotation (which then reports no valid target).
7. **Rotation / next-available**: walk `sequence` starting after the anchor (anchor = recorded active slot for plain rotation;
   live slot for next-available; fall back to index 0), wrapping, once around. Skip disabled (`Skipping Account-N (disabled)`)
   and unswitchable slots (`(no stored credentials/config, re-add with ...)`). For `next-available` also skip slots whose
   headroom is known and <= 0 (`Skipping Account-N (at 5h/7d limit)` or naming the binding windows, e.g. `5h/Fable`); unknown
   headroom is never skipped. First survivor wins. If none and some were skipped for exhaustion -> no-op
   `candidates-exhausted` ("All other accounts are at their ... — staying on Account-N."); if none otherwise -> no-op
   `no-valid-target` ("No other accounts have valid stored credentials/config."; human adds the re-add hint).
8. If the chosen target equals the live slot (recorded active drifted), apply the self-switch rule 3.6.1: reason `already-active`,
   message `Already on Account-N (email)`; or reconcile via a full switch.
9. `_perform_switch(target)`.
Disabled/unswitchable skip lines go to stdout in human mode and into `warnings` in JSON mode; JSON mode prints NOTHING else.
The CLI adds `models` (list) and `modelSource` ("cli" or "autoswitch.model") to the payload when models were used.

### 3.7 `_perform_switch(target, emit_output, force_activate, provenance, exclusive, protect_live_default)`
Returns `{"from": ref|None, "to": ref, "warnings": [..]}`. `ref = {"number": int|None, "email": str}`. Human-only lines are
suppressed when `emit_output` is False and their text goes to `warnings` instead.

Phase A, before any lock (may use the network):
1. Refuse in a session shell.
2. If the target has a live session (or unreadable records): (a) if its session profile credential is a NEWER generation than the
   backup and cannot be adopted into the backup (3.8) -> `SwitchError` ("... session profile's credential has rotated past the
   stored backup ... backup is a consumed generation ..."); (b) with `exclusive` -> `SwitchError("Account-N (email) is in use by
   a session profile (PID ...); not switching the default login onto a second copy of its credential.")`; (c) else warn about the
   two-copies drift. With no live session: adopt a newer session-profile credential into the backup (3.8); if the profile is
   provably ahead but adoption is undecidable -> `SwitchError` (identity file unreadable / a claude just started).
   Platforms where `follows_logins()` is true (everything except macOS) pass `live=True` to the adoption so a held account can be
   activated: the window's own generation is snapshotted into the backup (read of profile, write of backup only).
3. Resolve the live credential's owner ("prefetch"): skipped for `--force`; callers that already did (3.6.1) pass it in. Only done
   when the live credential's bytes/fingerprint differ from the live slot's backup AND it has an access token; one profile
   endpoint call; any failure -> "unresolved". Result is trusted only while the live bytes have not moved.

Phase B, under store lock + Claude Code credential locks + config lock:
4. `protect_live_default` (flag; no current caller, see drop list): if any default-profile Claude session is active or its
   records unreadable (or the sessions dir cannot be inspected) -> `SwitchError("Default-profile Claude sessions are active or
   unreadable; automatic account switch deferred until they exit.")`, nothing touched.
5. Re-read roster; determine live slot from the live identity (not from the recorded number).
6. **Direct activation path** (3.7.1) when `force_activate`, or there is no live identity, or the live identity maps to no managed
   slot.
7. **Normal path** (3.7.2).

Phase C, after locks release: human mode prints `Switched to Account-N (email)`, then the full `list` view (a failure there prints
"(usage display unavailable — run `cswap --list` to retry)" and never fails the switch), a blank line, the follow-up hint, blank
line. Hint: macOS+Keychain write -> "Restart Claude Code to apply immediately — otherwise the session can take up to ~30 seconds
to pick up the new account."; file write -> "New account is active on your next message — no restart needed." Then (always, JSON too)
pull the new active slot's poll plan to the active floor (best effort, never fails the switch).

#### 3.7.1 Direct activation
`from` = null if there is no live identity at all; `{null, liveEmail}` for an unmanaged live login; numbered if `--force` over a
managed login. Steps: read the target's stored credential (tri-state errors, 3.7.3) and config copy (missing ->
`SwitchError("Account-N has no stored config backup. Re-add with: cswap --add-account --slot N")`; unparsable ->
`SwitchError("Invalid backup config: ...")`; no `oauthAccount` -> `SwitchError("Invalid oauthAccount in backup")`). Snapshot the live
credential and the live config text for rollback (unreadable credential read -> `CredentialReadError("Cannot snapshot live
credentials before activation")`; unreadable config -> `ConfigError`). If the live credential exists and differs from the
target's, stash it first with reason `displaced-live-login` (the safety copy is mandatory: a failed stash aborts with
`SwitchError("Could not preserve the live credential before activation ...")`, EXCEPT under `--force` where it only warns).
Then: write composed credential (3.5); splice `oauthAccount` into the existing config (if the config is readable) or, if it is
absent write the backup config whole; if present-but-unreadable, first copy the unreadable file aside (3.9) then write the backup
config whole; set `activeAccountNumber`, write roster. Any failure after the credential write restores the snapshotted
config text and credential, then re-raises. Print `Activated Account-N (email)` (human).

#### 3.7.2 Normal path (live login is a managed slot)
1. Read live credential and live config text. Credential read error -> `CredentialReadError("Failed to read current
   credentials")`; EMPTY -> `CredentialReadError("Current account credential is empty (Keychain unreadable?); refusing to
   overwrite its backup")` (an empty read must never overwrite the departing backup). Config missing/denied -> `ConfigError`.
2. Start a rollback record (original credential, config, slot, and a list of completed steps).
3. **Outgoing backup, gated by classification of the live credential** (this protects the departing slot's only refresh token):
   - `own-bytes` (identical to the slot's backup): refresh only the config backup.
   - `own-family` (same fingerprint, rotated access token) or `own-rotated` (different fingerprint but the profile endpoint
     resolved the live token to this slot's identity): write credential backup + config backup normally; for `own-rotated`, also
     fill the slot's empty `uuid` from the resolved identity when the roster is rewritten.
   - `wiped` (an OAuth blob whose accessToken AND refreshToken are both empty — Claude Code's invalid_grant reaction): write the
     config backup only; warn "The live credential's tokens were wiped ...; Account-N's stored backup was kept ...".
   - `foreign` (resolved, uuid-positively, to ANOTHER managed slot with a different lineage), `alien` (structurally complete
     identity - uuid+email+org - matching no managed slot), `known-foreign` (oracle failed now but an earlier verdict condemned
     this lineage): stash the live bytes as an unclaimed safety copy (reason = the kind; mandatory, failure aborts the switch),
     write NOTHING into the slot, warn with a recovery hint (`log in as it and run: cswap add [--slot N]`).
   - `foreign-synced` (resolved to another slot that already stores this exact lineage): write nothing, warn.
   - `unresolved` (mismatch but ownership cannot be established: offline, partial response, no token, bytes moved since pre-lock):
     fail OPEN — write credential + config backups as if own (most such divergences are routine rotations). Log only.
   Classification order: byte equality, fingerprint equality, wiped, (oracle missing/stale -> known-foreign memo else
   unresolved), then uuid-first matching: slot uuid equals resolved uuid (orgs compatible when both present) -> own-rotated; else
   find a slot by (resolved email, org), rejecting it if both sides carry a uuid and they differ; else find a slot by uuid+org;
   same slot -> own-rotated; no slot -> alien only if the resolved identity has email AND an org field present, else unresolved;
   a cross-slot attribution requires uuid equality, otherwise it is alien.
4. Read the target credential (3.7.3) and config copy (missing -> `SwitchError` as 3.7.1).
5. Write the composed credential to the live store (record step), parse the target config, require `oauthAccount` (`SwitchError`),
   splice it into the live config (record step) with the salvage rule (3.9), set `activeAccountNumber` and write the roster
   (record step; same write also carries any uuid fill).
6. Any exception: if at least one step completed, undo completed steps in reverse (restore credential, restore config text,
   restore previous active number), then raise `SwitchError("Switch failed and was rolled back: <cause>")` or, if an undo step
   failed, `SwitchError("Switch failed and rollback also failed: <cause>. Manual recovery may be needed.")`. If nothing completed,
   re-raise the original error. The outgoing backup write in step 3 is not undone.

#### 3.7.3 Reading the target's stored credential
Tri-state: value / absent / unreadable. Absent -> `SwitchError("Account-N has no stored credentials. Re-add with: cswap
--add-account --slot N")`. Unreadable (macOS Keychain locked or no GUI) -> `SwitchError("Account-N's backup is in the macOS
Keychain but it is unreadable right now (locked or no GUI session). Retry from a GUI terminal; do not re-add.")` — never advise
a re-add for an unreadable backup (it would burn the stored grant).

### 3.8 Session-profile adoption (support for 3.7 phase A and usage fetches)
"Profile ahead" = the session profile's credential has a different fingerprint than the backup AND a later `expiresAt`, the
profile is not stale-marked, its identity is not drifted (in-session `/login` as another account) and the backup is readable.
`adopt` (returns True advanced / False not ahead / None undecidable): under the store lock; refuses (None) when `live` is false
and the profile is not quiescent or a `cswap run` marker is live, or when the profile's identity file cannot be read; otherwise
writes the profile credential into the backup using the PURE store write (no session invalidation, since both now match).

### 3.9 Writing `~/.claude.json` and salvaging a torn one
Writes use the atomic JSON writer. When the existing config is present but unreadable/non-object, copy the original bytes aside
BEFORE replacing it: the copy is named `<original name>.unreadable-<epoch seconds>`, with `.1`, `.2`, ... appended if that name
exists (an earlier salvage is never overwritten; no `:` in the name, which Windows forbids); it gets mode 0600 even when the source
was 0644 and no copied metadata. Then warn (human: a warning line; JSON: an entry in `warnings`): `<file name> could not be parsed
— a copy was kept at <copy name>`, then write the backup config whole. If the copy itself fails, abort with `SwitchError("<path>
could not be parsed and the salvage copy failed (<err>); aborting rather than destroying it")` and replace nothing. A readable
`{}` is NOT salvage material: splice `oauthAccount` into it.

### 3.10 Usage collection (what `list`, `status`, strategies and the auto engine consume)
`_build_accounts_info`: for each slot in `sequence` order -> `(num:int, email, org_name, org_uuid, is_active:bool, creds:str,
alias)`. `is_active` iff the slot is the live identity's slot; active slot's `creds` = live active store (also records the read
verdict), others = their backup (`""` when absent or unreadable; the tri-state is re-asked where it matters).
`_collect_usage_entries(infos, fetch=None, scheduled=False) -> {slot: UsageEntry}` (the usage store owns persistence, pacing,
backoff, claims, plans; the switcher supplies identities and the fetch work):
1. Static sentinels (no network, recomputed each pass, never persisted): API-key credential -> `api key`; no credential/no access
   token -> `keychain unavailable` if THIS slot's own read was unreadable (active: keychain unavailable or read error), else
   `no credentials`.
2. Dead-token quarantine: an entry whose refresh-token lineage got permanently rejected (strike count at threshold AND the
   struck fingerprint still matches ANY stored source of the slot — for the active slot both live and backup) -> `re-login needed`
   and no fetching. A strike with no matching stored source is cleared from the store (heal).
3. The store decides eligibility atomically (`reserve`): `fetch=None` = every non-sentinel account is a candidate, honouring
   persisted poll plans (ignored when `force_usage_refresh`; the serve TTL still floors at one fetch per 180 s); an explicit set
   (auto engine) bypasses plans for its members.
4. Active account with an expired token that could not reach the fetch path this tick (backoff/claim/plan) and not held for an
   imported reading -> sentinel `token expired` so the engine idles instead of counting a gap.
5. Claimed accounts are fetched in parallel (one worker each, staggered by `poll_policy.usage_gap()` offsets, capped total spread
   30 s), results go back to the store (`record`) with next-poll plans for successes; sentinel/error results do not replan.
   A failed fetch keeps serving the last-good reading (stale-on-error). After recording, a just-struck account shows
   `re-login needed` in the same pass.
6. Result per slot = store entry with the sentinel overlaid.
**Per-account fetch (never raises):**
- *Active slot*: no access token -> `no credentials`. Unexpired token -> fetch usage with it (a 401 on a locally-valid token
  falls into recovery below, remembered as the fallback record). On success, unless the read was degraded, run the rotated-
  backup resync (4.6). If a memoized verdict says the served lineage is another account's -> sentinel `foreign credential`
  (usage not recorded). Expired (or 401) -> active refresh (4.4).
- *Inactive slot, live session profile exists for it*: strictly READ-ONLY. Fetch with the profile's newest credential (an expired
  one -> `token expired` without asking; a profile whose identity drifted is ignored and the backup is used as if idle). A 401 =
  the live claude rotated past our copy: record `token expired` and stamp the refused access-token fingerprint on the row so no
  pass asks again until the credential changes. Other errors (429 above all) keep their identity.
- *Inactive slot, session exited*: adopt the profile's newer generation into the backup first (3.8); an undecidable adoption keeps
  both copies untouched and falls back to the read-only fetch with the profile credential.
- *Inactive slot, idle*: fetch with the backup credential via the generic fetch-with-refresh helper, routing any refresh through
  the consume gate (4.5).
Human renderings: see 3.11.

### 3.11 `list` and `status`
`list_accounts(show_token_status=False, json_output=False, fetch=None)`:
- No roster: JSON -> `{"schemaVersion":1,"activeAccountNumber":null,"accounts":[]}` (never prompts); human -> "No accounts are
  managed yet." then the first-run prompt `No managed accounts found. Add current account (E) to managed list? [Y/n]` (n/N cancels).
- Else build infos, collect usage, then JSON payload (5.4) or human view. CLI extras before a `list` on Windows: run
  `SessionManager.seal_idle_profiles()` (silent) so terminals closed without an exit seal get sealed; `--refresh` sets
  `force_usage_refresh`.
Human view: `Accounts:` then per account `  N: <alias (email)|email> [tag] (active) (disabled)` and indented usage lines drawn from the
entry: sentinel -> its note (dim) plus `last seen P% used · AGE` when a last-good reading exists (not for `api key`); reading ->
tree lines `├`/`└` with rows `$$` (spend), `5h`, `7d`, then one per scoped model, each `<pct>%   resets <clock>  in <countdown>`
with `(ahead of pace)` on weekly windows and `(!)` on a scoped window at >=100%; readings older than the serve TTL get ` · AGE`
appended to the last line; no reading -> `usage unavailable (<last error note>)`. With `--token-status`, each non-API-key account
gets `  • <source>: <status>` lines (active: `active profile`; idle: `session profile` (or `session profile: ignored (different
account)`) and `stored backup`; text from `oauth.build_token_status`). After the accounts: duplicate-account and lockstep warnings
(5.4), then `Running instances:` grouped by (client label, folder) from process detection (failures swallowed). Sentinel note
texts: `token expired — refresh deferred this pass; retries automatically`, `live credential belongs to another account — a
switch repairs it`, `API key (no quota)`, `keychain unavailable — locked or in use; try again`, `re-login needed — refresh token
dead; log in with Claude Code, then run: cswap add`; error notes: `store-unmirrored`, `invalid_client`, `consume-busy`,
`stash-unreadable` have sentence forms (others print their raw kind).
`status(json_output)`: no live identity -> `Status: No active Claude account`; live but unmanaged -> `Status: E (not managed)`;
managed -> `Status: Account-N (E [tag])`, `  Total managed accounts: K`, then the usage lines of the ACTIVE account only (single-account
collect pass sharing the same store/gating). JSON -> 5.5.

### 3.12 `enroll <dir>` (module `enroll.py`, O; CLI checks session shell first)
Not a switcher method: builds a one-account export envelope from an isolated login dir (credentials via the strict config-dir reader,
config via the `.config.json`/`.claude.json` pick, both slimmed) with slot = `max(existing)+1`, then calls
`import_accounts(switcher, "<enroll>", force=True, text=envelope)`. Net effect: new identity -> new slot at max+1; existing identity
-> overwritten IN PLACE (this is how a dead token is repaired); live login, running sessions and `activeAccountNumber` untouched
(except the import's seeding rule: when the roster has no active number, the envelope's active account is seeded — enroll's
envelope has `activeAccountNumber: null`, so never). Prints `Enrolled <email>`. The caller deletes the dir. Required switcher
surface: `_get_sequence_data_migrated`, and whatever `import_accounts` uses (3.14).

### 3.13 `swap <a> <b>` and `move <account> <slot>`
CLI output: swap -> `Swapped Account A and Account B:` then `  N: email` for both numbers ascending; move: same slot -> `Already in
slot N: email`; occupied -> the Swapped block; empty -> `Moved email to slot N`. No JSON.
`swap_accounts`: refuse in session shell; roster must exist; whole resolve-validate-mutate under the store lock. Resolve both
(errors: not found, `ValidationError("Cannot swap an account with itself")`); refuse if either has a live/unreadable session; read
both slots' credential backups with the tri-state reader (unreadable -> `ConfigError("Account-N's stored credential could not be
read (keychain unavailable?); nothing was changed. Retry once it is readable again.")`) and config copies BEFORE any change.
Same-email swap (backup keys overlap): first park both slots' material in durable owner-only temp files (exclusive-create, never
overwriting a leftover from an interrupted swap — a leftover makes the swap refuse and name it); staging failure aborts with no
change. Then: exchange the session profile directories (best effort; a failed move only costs history); for each destination
key write the owner's credential/config if it exists, else actively clear (strict) so no stale material remains; swap the two
roster records (aliases travel with the account), renumber `sequence` and keep it sorted, swap `activeAccountNumber` if it names
either; write the roster (COMMIT). Failure before commit: restore both slots' old keys (from memory or the staged files), keep the
staged files on disk if any restore step fails, re-raise. After commit (best effort, errors logged): delete the old-key backups
(only when emails differ), delete the retained previous-generation copies of the destination keys, delete staging (warn if a
staging file cannot be removed: it holds plaintext). Directory mappings key on (email, org) and need no change. Usage rows and
auto-switch quarantine entries are keyed by slot and self-heal through their identity checks.
`move_account(account, target)`: refuse in session shell; roster must exist; target must be a positive integer string
(`ValidationError("Target slot must be a positive slot number, got: 'x' (use `swap` to trade two accounts by identifier)")`),
normalized ("01" -> "1"), and <= max(99, highest existing slot) (`ValidationError("Target slot N is out of range (1-M): ...")`).
Inside one lock hold: resolve; same slot -> no-op `(src, target, False)`; occupied -> exactly `swap`; empty -> relocate: refuse
under a live session, read the tri-state backup + config, move the session profile dir best effort, write the target keys (clear
if no material), move the roster record, renumber `sequence` sorted, move `activeAccountNumber`, write (COMMIT), then delete the old
keys and the retained previous copy of the target key (best effort, logged). Failure before commit: delete anything written under
the target key and put the profile dir back. Returns `(source_num, target_num, swapped)`.

### 3.14 Export, import, import-usage (module `transfer.py`; behaviour in spec/session.md section 3; switcher surface listed here)
`export_accounts(switcher, destination, account=None, full=False)`, `import_accounts(switcher, source, force=False, text=None)`,
`import_usage(switcher, source, hold_s=None)`. They use these switcher members: `_get_sequence_data_migrated`, `_get_sequence_data`,
`_resolve_account_identifier`, `_get_current_account`, `_read_credentials` (live creds of the active account in export),
`_read_account_credentials`, `_read_account_config`, `_get_claude_config_path`, `_validate_email`, `_setup_directories`,
`_init_sequence_file`, `_get_next_account_number`, `_find_account_slot`, `_write_account_credentials`, `_write_account_config`,
`_write_json`, `sequence_file`, `_usage_store` (`entries`, `clear_dead_token`, `adopt`), `_slot_token_dead`, `_live_session_pids`,
`platform`. Rules tied to the switcher:
- Export: the ACTIVE account is exported from the LIVE credential and live config (fresher than its backup); other slots from
  backups; with an explicit `--account` a missing backup is an error, with all accounts it is skipped with a stderr note;
  record fields `number,email,uuid,organizationUuid,organizationName,added,credentials,config` (+`kind: api_key`, +`alias`); slim
  by default (only `oauthAccount` and `claudeAiOauth`), `--full` keeps everything; `activeAccountNumber` only if that slot was
  exported; destination `-` = stdout; file written atomically 0600; a plaintext-tokens warning goes to stderr.
- Import: validate every account before any write; skip (with note) existing identities unless `--force`; a plain import still
  REPLACES a slot whose usage row is quarantined as refresh-token-dead (`_slot_token_dead`: the same verdict the collectors use,
  checking both live and backup for the active slot, and "unreadable = cannot condemn"); new identities keep their exported
  slot number when free, else max+1; credential write goes through `_write_account_credentials` (so non-live session profiles
  are invalidated and live ones marked stale; a warning names live PIDs), then lift dead-token strike; seed
  `activeAccountNumber` only when the roster has none; if the live login's slot was rewritten print the `cswap --switch-to N
  --force` note.
- Import-usage: adopt readings by (email, org) into the usage store with age; rows without `usageStatus == "ok"` or unmanaged are
  skipped; `--hold SECONDS` keeps local collectors from fetching those accounts for that long (0 lifts, absent keeps); the tray
  pipes a `list --json` document in via `import-usage -`.

### 3.15 `unclaimed [--purge ID]`
Lists entries of the unclaimed stash (`list_unclaimed_credentials() -> {id: meta}`, includes orphaned entry files): each line
`<id>  slot <configSlot or ?>  <reason or "orphaned (no manifest row)">`, or dim "No unclaimed credential entries". `--purge ID`:
unknown id -> stderr `Error: no unclaimed entry ID`, exit 1; else delete bytes + manifest row, print `Purged ID`.

### 3.16 Directory mappings (`map`, `unmap`, `slot_for_directory`, `list_mappings`)
`map` resolves the account with `resolve_account`, stores `(path, email, org)` in the mapping store (warn if the dir does not
exist but map anyway) and prints `Mapped <path> → Account-N (email) (was X)`; `unmap` removes it; `list_mappings` prints
`Directory mappings:` rows `  <path> → N: email [tag]` or `(account removed)`. `slot_for_directory(dir)` returns `(slot, email)`:
`(None, None)` no mapping; `(None, email)` mapping whose account was removed; else the slot. Removing/overwriting an identity
prunes its mappings (3.3). Mapping file semantics are in storage.md 4.11.

### 3.17 `purge`
Order: refuse in session shell; scan every `<root>/sessions/*` dir; any live instance -> `SessionError("Live session-mode Claude
instance(s) found: ... Exit them first, then retry --purge.")`; unreadable records -> `SessionError` (cannot tell if live).
Print the list of things to be removed and "Note: This does NOT affect your current Claude Code login."; prompt `Are you sure you
want to purge all data? [y/N]` (only y/Y proceeds; else "Cancelled"). Then: for each roster account delete its credential
backups (file; and on macOS the Keychain item `account-<N>-<email>` plus the legacy `account-None-<email>` item); delete every
session profile's macOS Keychain entry BEFORE deleting the directory (the service name is derived from the path); close the log
handlers (Windows); remove the whole backup root recursively; print `Removed:` list and `Purge complete.` The live login is never
touched. The CLI skips the update-check notice after purge.

### 3.18 `follow_logins()` -> `{"status": "alone"|"synced"|"refreshed"|"busy"|"refresh-failed"[, "error": kind]}`
Called by the auto engine every tick on platforms where `follows_logins()` is true (everything except macOS; on macOS it returns
`alone` immediately and the engine instead treats a live-session-held account as refused/skipped). Purpose: when the default
login's account also runs in a live `cswap run` window, both hold the same rotating token family; keep them identical.
1. Under the store lock: find the live slot (live identity); require a profile dir, a live session for it, and no identity drift;
   else `alone`.
2. If the profile is stale-marked: copy the backup's generation down only if strictly newer than both copies, clear the marker,
   `synced` (nothing to copy -> `alone`).
3. Else, under BOTH config dirs' Claude Code credential locks (3 s each), compare the default login, the profile credential: the
   one with the latest `expiresAt` (usable = has a refresh token) overwrites the older copy's `claudeAiOauth` object only (each
   file keeps its other fields; unreadable/foreign files untouched). Nothing usable -> `alone`.
4. If the newest login expires within 20 minutes (`FOLLOW_REFRESH_MS`): write it into the slot backup, release the store lock,
   refresh it through the consume gate (4.5) — one refresher for both windows. Gate error or empty -> `refresh-failed` (+error).
   Re-take the store lock, re-verify the same account still holds the default login (else `alone`: the new generation stays in
   that account's backup), write the refreshed login to both copies, clear the stale marker, `refreshed`.
5. A Claude Code lock timeout anywhere -> `busy` (the stale marker stays if the post-refresh write could not run; the next tick
   heals it from the backup; a later tick must never write older copies over the backup's newer generation).
The switch race guarantee (tests): a switch landing between read and write never causes another account's login to be written
into this account's profile or backup.

---------------------------------------------------------------------------------------------------------------------------------
## 4. Credential-safety machinery (policy only)

### 4.1 Invariants
- A refresh token is one-time-use. A consumed generation must never be discarded: after a refresh POST succeeds, the successor
  must reach at least one store (backup preferably both) or the stash.
- Live bytes are never consumed or written into a slot unless their lineage is attributed to that slot (backup lineage match,
  profile-oracle verdict, or our own refresh POST). Unattributable live bytes that are DEAD (expired) with a usable backup are
  healed by restoring the backup to the live store.
- Never consume a credential read in a degraded way (Keychain read failed, fallback served): defer.
- Never POST a grant for a slot whose stored credential vanished mid-flight; stash the successor instead.
- The identity oracle (profile endpoint) is advisory: failures degrade to the old behaviour, never block a switch.

### 4.2 Stash (`credentials/.unclaimed-*`)
Created by: switch-time preservation (kinds `foreign`, `alien`, `known-foreign`, `displaced-live-login`), and by the consume gate
(reasons `consume-gate-cas-conflict`, `-slot-removed`, `-store-unreadable`, `-persist-failed`, `-persist-lock-failed`,
`-unpersisted` is in-memory only). Context fields recorded: `reason`, `configSlot`, `fingerprint`, `consumedFp` (gate stashes),
`liveOauthAccount`, `resolvedIdentity`, `credentialsMtime` (switch stashes). Nothing is ever auto-deleted except adoption retiring.
Adoption (inside the consume gate, slot lock held): scan the manifest for rows of this slot; a row whose `consumedFp` equals the
slot's CURRENT fingerprint holds the live successor -> write it into the slot via the normal backup writer and retire the row
(retire failures are logged, never fatal). Rows with reason `cas-conflict` that cannot match, and rows whose bytes are provably
gone, are retired on sight. A manifest that is unreadable, or corrupt while entry files exist, or any matching row whose bytes
are unreadable => raise `CredentialReadError` (caller reports `stash-unreadable`, defers; do not POST a possibly spent generation).

### 4.3 Dead-token strikes
A strike (usage store) binds to the fingerprint of the credential whose refresh got `invalid_grant`/`no_refresh_token`. Lifted by
any successful credential write for the slot (`add`, `add-token`, `import`, `enroll`) via `clear_dead_token`. Quarantine
(`re-login needed`) only while a stored source still carries the struck fingerprint.

### 4.4 Refresh of the active (default) account's expired token
Only when the read is not degraded and `CLAUDE_SECURESTORAGE_CONFIG_DIR` is unset (set -> error kind `store-unmirrored`, nothing
consumed). Decide how to recover from what is stored: live attributable to the backup lineage -> refresh the live copy (backup if
live lacks a refresh token); live empty -> refresh from backup; live unchanged since the collector read but not the backup's
lineage -> the later `expiresAt` selects a candidate: backup newer -> use the backup (restore or refresh from it, never POST the
dead live grant); live newer -> only POST it if a memoized verdict attributes it, else defer (warn once); live differs from both
the collector's read and the backup -> another actor is mutating: defer. Unattributable live and unusable backup -> defer.
Inside store lock + consume lock + Claude Code credential locks (re-read live; abort/defer if the live identity no longer matches
(email AND org); if a live Claude already rotated to a complete, unexpired pair -> ADOPT it, consume nothing, resync the backup
only when attributable now, else adopt for usage only; known-foreign -> sentinel `foreign credential`). If the chosen backup copy
is itself complete and unexpired (a previous refresh persisted it but the live write failed) restore it with no POST. Otherwise
POST with a 6 s cap. Permanent rejection (`invalid_grant`/`no_refresh_token`/no credentials) -> first check the source of the
POSTed bytes did not move meanwhile (moved = transient `refresh-failed`), else report the permanent error with the strike bound
to the consumed fingerprint. Network error -> `refresh-failed`. Success -> memoize the new lineage as ours, write backup and live
store (config lock only around the live write); a failed live write -> `token expired` (backup keeps the successor). Lock held
elsewhere or any unexpected failure -> defer (never raises). Then fetch usage with the new credential.

### 4.5 `consume_backup_grant(num, email, snapshot) -> RefreshOutcome(credentials, error, token_account, consumed_fp, stashed)`
The one serialized way an INACTIVE slot's grant is consumed (also used by follow_logins and the auto engine's pre-switch freshen).
Caller must not hold the store lock. Error kinds returned (never raised): `store-unmirrored`, `consume-busy` (the consume lock is
held by another gate), `transient`, `stash-unreadable`, plus the refresher's own kinds (`invalid_grant`, `no_refresh_token`,
network kinds). Steps:
1. If `CLAUDE_SECURESTORAGE_CONFIG_DIR` is set -> `store-unmirrored`.
2. Take the per-slot consume lock without waiting beyond the lock default; failure -> `consume-busy`.
3. Under the store lock: re-read the backup (unreadable -> `transient`; absent -> `transient`, spend nothing); adopt a stashed
   successor if one applies (4.2); if no live claude owns the slot's profile and the profile (not stale, not drifted) holds a
   newer complete generation than the stored one, write it into the backup and consume THAT. Remember the fingerprint of the bytes
   about to be POSTed (`consumed_fp`). Store lock timeout or any unexpected error here -> `transient` (no grant spent).
4. If the re-read credential's access token differs from the caller's snapshot and is unexpired, the world already moved: return
   it as success, POST nothing.
5. POST the refresh (outside every lock). Failure -> return the refresher's error with `consumed_fp` (strikes bind to the POSTed
   bytes).
6. Persist under the store lock with a compare-and-set on the fingerprint: store unreadable -> stash successor
   (`consume-gate-store-unreadable`), nothing rewritten; store empty (slot removed) -> stash (`...-slot-removed`); lineage moved
   during the POST -> stash ours (`...-cas-conflict`) and adopt the store's newer credential as the result; else write it.
   Lock failure -> stash (`...-persist-lock-failed`); any other failure -> stash (`...-persist-failed`); if stash also fails the
   successor survives only in the return value (log loudly).
7. When the successor was stashed instead of persisted for a reason in {persist-failed, persist-lock-failed, unpersisted,
   store-unreadable} return it with error `transient` so callers do not treat the slot as freshened (a removed slot and a CAS
   conflict are NOT demoted: nothing left to retry / the slot is already freshened).
`persist_backup_credentials(num, email, creds)` (public): take the store lock and write a rotated credential (inactive slots only;
must not be called with the lock held). `backfill_account_uuid(num, uuid, expected_email=None, expected_org=None)`: under the lock,
fill an EMPTY uuid only, and only if the slot still has the expected identity; never rewrites an existing uuid.

### 4.6 Rotated-backup resync (active slot, fresh token served)
After a successful usage fetch with an unexpired live credential whose fingerprint differs from the backup's (or the backup is
empty) and which carries a complete token pair: ask the profile oracle (no lock held) unless memoized; affirm -> under store lock +
Claude Code credential locks re-check live identity, verdict and live bytes (same lineage, complete pair) and write the live
credential into the backup; foreign verdict -> leave the backup alone (warn once); unresolvable/unverifiable -> skip this pass.
Best effort, never raises, never done from a degraded read.

### 4.7 Slot identity oracle matching (`_resolved_matches_slot_identity`)
Given a profile-endpoint result, tri-state: True = same account (uuid match with compatible org; or, with no stored uuid, exact
(email, org) match with the resolved org present — backfill the slot uuid then); False = definitively another account (uuid
conflict; same email but different org; structurally complete identity matching neither); None = unverifiable (no stored uuid and
too partial to decide) — treated like a probe failure, never cached.

### 4.8 Diagnostics attached to `list --json`
- `duplicateAccountWarnings`: slots whose credential fingerprints are identical, or whose non-empty (uuid, org) pairs repeat.
- `lockstepUsageWarnings`: two slots reporting identical 5h and 7d percentages with identical non-null reset times.
- `unclaimedCredentials`: sorted ids of stash entries.
Keys are omitted when empty (except none). Human `list` prints the first two as warnings.

---------------------------------------------------------------------------------------------------------------------------------
## 5. JSON contract (`--json`)

All payloads: UTF-8, `json.dumps(payload, indent=2)` (ASCII-escaped, one object), printed to stdout by the CLI only after success.
C# parser (`Models.cs`): camelCase, case-insensitive, unknown fields ignored (the contract is additive), numbers may be strings.

### 5.1 Error envelope (all `--json` commands, and `config --json`)
`{"schemaVersion": 1, "error": {"type": "<exception class name>", "message": "<text>"}}`, exit 1. The tray (`Engine.RunJsonAsync`)
checks for an `error` key first and throws with the message; otherwise a non-zero exit or empty stdout throws with the last stderr
line. Types seen: `ConfigError`, `SwitchError`, `AccountNotFoundError`, `ValidationError`, `SessionError`, `CredentialReadError`,
`LockError`/`ClaudeCodeLockTimeout`, `TransferError`.

### 5.2 `switch ... --json` result
`{"schemaVersion":1, "switched": bool, "from": ref|null, "to": ref|null, "strategy": "rotation"|"best"|"next-available"|"direct",
"reason": str, "message": str, "warnings": [str]}`; `ref = {"number": int|null, "email": str}`.
`reason` values and when: `switched` ("Switched to Account-N (email)"), `already-active` ("Already on Account-N (email)", from == to),
`activated` (forced self-activation; "Activated Account-N (email) from stored backup"), `unmanaged-account`, `only-one-account`,
`usage-unavailable`, `already-best`, `candidates-exhausted`, `no-valid-target`. For every `switched:false` payload `from == to`
(the account the user stays on); `to` may be null only for `only-one-account` with an unknown slot. `from` is null after a switch on
a machine with no live login. With strategy + models the CLI appends `"models": [..]` and `"modelSource": "cli"|"autoswitch.model"`.
`warnings` carries the lines that human mode would have printed: skips, ownership-mismatch/wiped notices, live-session warning,
salvage notice, model-typo notice, stash-failure notice under `--force`.
Tray consumers: `Switched`, `From`, `To`, `Reason`, `Message`, `Warnings` (note: the tray's `Note` field is unused by this engine).
The auto engine (`autoswitch`) relies on `switched`, `reason`, `from.number`, `to`, `warnings` of `switch_to(n, json_output=True)`.

### 5.3 Side effect on every CLI switch: `switch_recorded(manual=...)`
Run under the auto-switch state lock (`.autoswitch_state.lock` next to `autoswitch_state.json`): read the live slot before and after;
if it changed, set `manualPin = <new slot>` when the switch was manual (bare/strategy `switch`, or `switch <t>` WITHOUT `--auto`),
else delete `manualPin` (`--auto` = the tray's limit-error switch). `schemaVersion` of that state file is written too. The switcher
itself never reads or writes this file; the contract is: the CLI wrapper does it for every switch, and `switch --auto` never sets
a pin.

### 5.4 `list --json`
`{"schemaVersion":1, "activeAccountNumber": int|null, "accounts":[row...]}` plus optional `duplicateAccountWarnings`,
`lockstepUsageWarnings` ([str]), `unclaimedCredentials` ([id]) when non-empty (the tray fixture shows an empty list; absent is
fine). Accounts in `sequence` order. Row:
`number:int, email, organizationName:str (""), organizationUuid:str (""), isOrganization:bool, active:bool,
usageStatus, usage: object|null`; optional `alias`, `disabled: true` (present only when held out), `loginExpiresAt` (ISO UTC from the
stored login's refresh-token expiry when known). When `usage` is non-null: `usageFetchedAt` (ISO UTC Z), `usageAgeSeconds`
(1 decimal). When `usage` is null: `lastGoodUsage` (same shape as `usage`), `lastGoodFetchedAt`, `lastGoodAgeSeconds` (only when a
last-good reading exists), and for `usageStatus == "unavailable"` with a recorded error: `usageError` (kind such as `http-429`,
`timeout`) and, only while a backoff is live, `usageRetryAt`.
`usageStatus` mapping: usage dict -> `ok`; `token expired` -> `token_expired`; `api key` -> `api_key`; `keychain unavailable` ->
`keychain_unavailable`; `re-login needed` -> `relogin_required`; `foreign credential` -> `foreign_credential`; any other string
sentinel (`no credentials`) -> `no_credentials`; none -> `unavailable`. `usage` is the DECISION-grade value: the last-good reading
only while at most `STALE_OK_S` old, else null (older readings appear only as `lastGoodUsage`).
`usage` object (keys only when present in the source): `fiveHour: {pct, resetsAt, countdown, clock}`, `sevenDay: {... plus pace
fields}`, `spend: {used, limit, pct, currency, resetsAt, countdown, clock}`, `scoped: [{name, pct, resetsAt, countdown, clock,
pace fields}]`. `countdown`/`clock` are recomputed at serialization from `resetsAt`. Pace fields (weekly windows and scoped only,
only when computable and not suppressed): `expectedPct` (1 dp), `aheadOfPace: bool`, `projectedExhaustionAt` (ISO, optional),
`willLastToReset: bool` (optional). Tray reads: `pct`, `resetsAt`, `name`, `aheadOfPace`, `willLastToReset`, `projectedExhaustionAt`,
spend `used/limit/pct/currency/resetsAt`, row `usageFetchedAt`, `usageAgeSeconds`, `lastGoodAgeSeconds`, `lastGoodUsage`, `alias`,
`disabled`, `loginExpiresAt`, `usageError`, `organizationUuid`. `import-usage` additionally requires `usageStatus`, `usageAgeSeconds`,
`email`, `organizationUuid` and `usage` of `ok` rows and uses `usage_from_json` (inverse of the projection; spec/session.md 3.4).

### 5.5 `status --json`
No live identity: `{"schemaVersion":1,"active":null}`. Live but unmanaged (or empty roster): `{"schemaVersion":1,"active":{"email":E,
"managed":false}}` (the tray only tests `active.managed == false`). Managed: `{"schemaVersion":1,"active":{number,email,
organizationName,organizationUuid,isOrganization,managed:true,usageStatus,usage[,alias][,usageFetchedAt,usageAgeSeconds |
lastGoodUsage,lastGoodFetchedAt,lastGoodAgeSeconds,usageError,usageRetryAt]}, "totalManagedAccounts": N}`.

### 5.6 Commands without a JSON form
add, add-token, remove, enable, disable, alias, swap, move, unclaimed, export/import (stderr summaries), import-usage (stderr),
map/unmap, purge, enroll. The tray treats their exit code and last stderr line as the result.

---------------------------------------------------------------------------------------------------------------------------------
## 6. Internal API used outside `switcher.py`

Constructor `ClaudeAccountSwitcher(debug: bool = False)`: no other args; reads `Path.home()` and `get_backup_root()`; sets up
logging (lazy file handler), a `UsageStore(<root>/cache)`, a `CredentialStore(self)`; does NOT create directories (that happens in
`_setup_directories()` on first write). Attributes: `home`, `platform` (settable by tests), `backup_dir`, `sequence_file`,
`configs_dir`, `credentials_dir`, `lock_file`, `_logger`, `_usage_store` (tests replace it with a fake-clock store; `.clock`
attribute is also overwritten by tests), `_store` (`CredentialStore`), `force_usage_refresh` (bool, CLI sets it), `FOLLOW_REFRESH_MS`.
Callers key: C = cli, A = autoswitch, S = session, T = transfer/enroll, M = menubar/tui/snapshot_source/shiftbar_mac, X = transplant,
t = tests (O tests pin names marked **t-O**).

| Member | Signature -> return | Behaviour (this spec) | Callers |
|---|---|---|---|
| `add_account` | `(slot: int\|None=None, assume_yes=False, alias=None) -> None` | 3.1 | C, M |
| `add_account_from_token` | `(token, email=None, slot=None, assume_yes=False) -> None` | 3.2 | C, M |
| `remove_account` | `(identifier, assume_yes=False) -> None` | 3.3 | C, M |
| `set_account_disabled` | `(identifier, disabled: bool) -> None` | 3.4 | C, M |
| `switch` | `(strategy=None, json_output=False, models=(), model_source=None) -> dict\|None` | 3.6.3 | C, M |
| `switch_to` | `(identifier, json_output=False, force=False, exclusive=False, protect_live_default=False) -> dict\|None` | 3.6.2; A calls `switch_to(number, json_output=True)`; **t-O** follow-logins race tests | C, A, M, t-O |
| `list_accounts` | `(show_token_status=False, json_output=False, fetch: set[str]\|None=None) -> dict\|None` | 3.11; **t-O** TestForcedRefresh uses `json_output=True` | C, t-O |
| `status` | `(json_output=False) -> dict\|None` | 3.11 | C |
| `purge` | `() -> None` | 3.17 | C |
| `swap_accounts` | `(first, second) -> (num_a, num_b)` | 3.13 | C |
| `move_account` | `(account, target: str) -> (src, target, swapped: bool)` | 3.13 | C |
| `set_alias` / `unset_alias` / `list_aliases` | `(id, alias) -> (num, normalized)` / `(id) -> num` / `() -> [(num, alias, email)]` sorted by int slot | 2.4 (alias cmd output: `Set alias 'x' for Account N`, `Removed alias for Account N`, `Aliases:` + `  N: alias (email)`, or "No aliases set"); `set_alias` and `unset_alias` also called by shiftbar_mac with a slot string | C, M-shiftbar_mac (**t-O** mocks) |
| `resolve_account` | `(identifier) -> (num: str, email: str, org_uuid: str)` | 2.3 non-interactive | C (map/run), S, X (transplant), M-shiftbar_mac (**t-O** mock) |
| `slot_for_directory` / `list_mappings` | 3.16 | C | C |
| `list_unclaimed_credentials` | `() -> {id: meta}` | 3.15 | C |
| `current_account_number` | `() -> str\|None` | slot of live identity; never falls back to the recorded number | A, C-side wrappers |
| `has_live_login` | `() -> bool` | live config carries an identity | A |
| `account_email` | `(num) -> str` | stored email or "" | A |
| `account_kind_for` | `(num) -> "api_key"\|"oauth"` | | A |
| `account_identity` | `(num) -> {"email","organizationUuid","uuid"}` | stored identity | A |
| `switchable_account_numbers` | `() -> [str]` | rotation order, usable backups only, not disabled | A |
| `is_account_disabled` / `disabled_account_numbers` | `(num) -> bool` / `() -> [str]` | | M/TUI |
| `usage_by_account` | `() -> {num: usage dict\|sentinel str\|None}` | decision-grade | internal, A |
| `usage_entries_by_account` | `(fetch: set[str]\|None=None, *, scheduled=False) -> {num: UsageEntry}` | 3.10; tests patch it (`patch.object(switcher, "usage_entries_by_account", return_value=entries)`) | A, t |
| `accounts_snapshot` | `(fetch=None) -> AccountsSnapshot(active_number, accounts: tuple[AccountSnapshot], taken_at)` | one coherent pass; `AccountSnapshot(number, email, org_name, org_uuid, is_active, kind, switchable, usage: UsageEntry, alias, disabled)` | M (menubar, tui via `snapshot_source`) |
| `usage_fetch_stamps` | `() -> {num: fetched_at\|None}` | pure file read of the usage store | M-TUI |
| `set_poll_policy_inputs(threshold, models)` / `clear_poll_policy_inputs()` | pin/unpin poll planning inputs | A, M-TUI |
| `read_account_credentials(num, email)` / `write_account_credentials(num, email, creds)` / `read_account_config(num, email)` | public wrappers; write takes NO lock (caller holds it) and still performs session invalidation | A, S |
| `persist_backup_credentials(num, email, creds)` | 4.5 | A |
| `backfill_account_uuid(num, uuid, expected_email=None, expected_org=None)` | 4.5 | A |
| `consume_backup_grant(num, email, snapshot) -> oauth.RefreshOutcome` | 4.5; **t-O** patches it with `(num, email, newest)` and expects a `RefreshOutcome(credentials, error)` | A, S, t-O |
| `follows_logins() -> bool`, `follow_logins() -> dict` | 3.18; **t-O** test_follow_logins_race | A, t-O |
| `live_session_pids_for(num, email) -> [int]` | scan + `cswap run` wrapper markers | A |
| `force_usage_refresh` | attribute | C, t-O |
| `_get_current_account` | `() -> (email, org_uuid)\|None` | live identity | C, M, X (**t-O** transplant, test mocks the class), T |
| `_get_sequence_data` / `_get_sequence_data_migrated` | `() -> dict\|None` | strict read; the migrated one is `enroll`/`transfer`'s entry (new code may fold both into one) | T, S, M, **t-O** |
| `_write_json(path, data)`, `_setup_directories()`, `_init_sequence_file()`, `_write_account_credentials`, `_write_account_config`, `_read_account_credentials`, `_read_credentials`, `_read_account_config` | as above | T, S, **t-O** (test_dock_engine seeds the roster and asserts backups through these names) |
| `_session_dir(num, email)`, `_live_session_pids(num, email)`, `_follow_sync(session_dir, fresh=None, fresh_only=False)` | patched by **t-O** follow tests | t-O |
| `_store` | the `CredentialStore`; **t-O** reads `_store._read_account_credentials(num, email)` | t-O, C (`_store._remove_unclaimed_credential`) |
| `_find_account_slot(data, email, org)` (static) | first-match identity search | T |
| `_resolve_account_identifier`, `_validate_email`, `_get_next_account_number`, `_slot_token_dead`, `_read_account_credentials_ex`, `_get_claude_config_path`, `_invalidate_session_credentials`, `_adopt_session_credential`, `_account_kind` | | T, S |
| `_refuse_session_shell()` | | C (`enroll`) |
| `_is_running_in_container()` | | C (root guard; drop) |
| `_logger` | `logging.Logger` | M, migrations |

Not users of the switcher: `providers/*`, `handoff`, `stats_merge`, `goblins`, `dpapi`, `test_backend_host`, `test_handoff`,
`test_provider_*`, `test_stats_merge`, `test_session_seal_e2e`. `transplant.claude_config_dir()` builds `ClaudeAccountSwitcher()`
and calls `resolve_account`, `_get_current_account`, `backup_dir`. `shiftbar_mac.add_account()` calls `enroll(ClaudeAccountSwitcher(), tmp)`;
its menu code uses `switcher.backup_dir`, `set_alias`, `unset_alias`, `resolve_account`. The macOS menu bar (`menubar.run`) and the
`--accounts` TUI use `accounts_snapshot`, `switch`, `switch_to`, `remove_account(assume_yes=True)`, `set_account_disabled`,
`add_account`, `add_account_from_token`, `_get_current_account`, `_get_claude_config_path`, `backup_dir`, `_logger`.
Test harness note: the O test `test_follow_logins_race` builds its rig from `tests.test_autoswitch.EngineHarness`, which
instantiates the switcher under patched `Path.home`/`XDG_DATA_HOME`, sets `switcher.platform = Platform.LINUX`, calls
`_setup_directories()`/`_init_sequence_file()`, replaces `_usage_store.clock`, and seeds slots via `_write_account_credentials`,
`_write_account_config` and the roster via `_get_sequence_data`/`_write_json`. The rewritten harness must keep an equivalent
(on a supported platform value) so these O tests keep running.

---------------------------------------------------------------------------------------------------------------------------------
## 7. Drop list (nothing in Shiftbar needs it; evidence)

1. Linux/WSL/Unknown platform paths: `Platform.LINUX|WSL|UNKNOWN`, `_is_running_in_container` (reads `/.dockerenv`,
   `/proc/1/cgroup`, `/proc/self/mountinfo`), the XDG legacy-dir migration in the constructor (`migrate_legacy_backup_dir`,
   `get_legacy_backup_root`), the "Legacy backup directory" purge branch and message. Evidence: on Windows/macOS the legacy root
   equals the root (constructor comment), caller of the container check is only the POSIX root guard (`cli.py` ~1510, ~880); the
   tray/mac app never run as root. Keep a simple "refuse to run as root on macOS" only if desired.
2. `run_migrations(self)` in the constructor and `MigrationError`/`MigrationIncomplete`, `_sweep_legacy_keyring`, `KEYRING_SERVICE`
   (keyring -> files/security migration for <=0.10.x; brief says drop). `.migrations.json` is no longer read.
3. `_migrate_org_fields` / `_get_sequence_data_migrated` as an on-disk rewrite: replace with tolerant reads (missing org = "").
   Evidence: only needed for rosters from before org support (fixture `sample_sequence_data_pre_v06` is used only by upstream
   tests); O test `TestForcedRefresh` seeds records WITHOUT org keys and works with tolerant reads.
4. `--protect-live-default` / the `protect_live_default` parameter of `switch_to` and `_perform_switch`. Evidence: no caller in
   `dock/` (git: commit 2bdbb1c removed the tray's use, "Let auto-switch move the default login while its sessions are live");
   only `cli.py` forwarding and upstream tests (`tests/test_cli.py` 312-347, `test_switcher.py` ~8793). It is an accepted-and-
   documented flag in `--help`, so removing it is a user-visible flag removal: owner decision; recommended drop.
5. `lockstepUsageWarnings` / `_lockstep_usage_warnings` (issue-117 heuristic). Evidence: no consumer (`Models.cs` ignores it; only
   `json_output.py`, `switcher.py`, tests). `duplicateAccountWarnings` is cheap and offline; keep or drop with it. Keep
   `unclaimedCredentials` (one line).
6. TUI/menubar-only members: `accounts_snapshot`, `AccountSnapshot`/`AccountsSnapshot`, `usage_fetch_stamps`,
   `clear_poll_policy_inputs`, `is_account_disabled`, `disabled_account_numbers`. Needed ONLY while `tui`, `watch`, `menubar` and the
   macOS `--accounts` view exist; they are in `cswap --help`, and `shiftbar_mac.main` calls `menubar.run(ClaudeAccountSwitcher(),
   ...)` and `tui.app.CswapApp`, so they stay unless the owner retires those commands. Windows tray uses none of them.
7. Interactive extras: the ambiguous-email chooser in `remove` and `switch <email>` (tray passes slot numbers; `resolve_account`
   already hard-errors) and `_first_run_setup` (only reached by human `list` with no roster; the tray uses `--json`). Optional drop;
   if dropped, ambiguity becomes the `ConfigError` of 2.3.
8. Same-email swap durable staging files (`_stage_overlap_material` and the leftover-refusal logic): a lean version may snapshot in
   memory and roll back, accepting loss if the process dies mid-swap. This is a guarantee downgrade, not dead code; the case
   needs two slots with the same email in different orgs. Owner decision.
9. `SwitchTransaction` as a public model class (used only by `_perform_switch` and `models.py`): keep the behaviour (3.7.2 step 6),
   not the class.
10. Credential-store proxy properties on the switcher (`_keychain_usable_cache`, `_keychain_disabled_until`,
    `_last_active_credentials_backend`, `_kc_call`, `_use_keychain`, `_kc_read_backup`, `_kc_write_backup`, `_backup_enc_path`,
    `_write_backup_enc`, `_delete_backup_keychain_quiet`, `_uses_file_backup_backend`): exist so migrations/tests can poke the store
    through the switcher; callers should use `_store`. Only `_last_active_credentials_backend` (post-switch hint) must remain
    reachable.
11. `update-check` call in the CLI after commands and `upgrade` (brief: replace with a GitHub-releases pointer); not switcher.
12. Dead/duplicate wrappers: `_get_display_tag` (static, always "org name or personal"), `_account_exists` (thin), `_is_running_in_container`.

---------------------------------------------------------------------------------------------------------------------------------
## 8. Test scenarios worth keeping (one line each)

Identity, roster, aliases
- Resolution precedence is number, then alias, then email; an ambiguous email raises with slot list and org labels; alias match is case-insensitive.
- `normalize_alias` rejects empty, purely numeric, leading `-`, and illegal characters, and lowercases/strips.
- Setting an alias already used by another slot fails; re-setting the owner's own alias succeeds; `unset` on an aliasless account succeeds silently.
- Roster reads: absent = none, torn/non-object = `ConfigError` and the backup is untouched; org-less legacy records behave as personal.
- `_write_json` is atomic (temp + replace) and rejects content that does not round-trip.
- New slot number is max+1 even with gaps; first account is 1.
add / add-token
- `add` with an already-managed live identity refreshes in place, clears the dead-token strike, keeps alias, sets active.
- `add --slot N` onto a different identity prompts and, on "n"/EOF, changes nothing; with `assume_yes` it replaces and prunes that identity's mappings.
- `add --slot N` for an identity living in slot M migrates (removes M, keeps alias).
- `add` refuses: live API key, a credential the profile oracle resolves to a different uuid/email/org, a credential that rotated mid-verification, an identity that changed mid-verification, a degraded Keychain read; an unresolvable oracle only prints a notice and proceeds.
- `add` reads the credential from `CLAUDE_SECURESTORAGE_CONFIG_DIR` / `CLAUDE_CONFIG_DIR` profile, never the default store, when set.
- `add` inside a session shell is refused; so are remove, swap, move, alias, purge, switch.
- `add-token` classifies keys vs setup-tokens (`sk-ant-oat`/`ort` are never keys), wraps setup-tokens in `claudeAiOauth`, defaults the email to `setup-token-N@token.local`/`api-key-N@token.local`, refuses cross-kind email reuse, rejects empty token/invalid email, never sets the active slot, refreshes in place when the email exists.
- `add-token -` reads one stdin line; empty argument prompts.
remove / disable / enable
- `remove` refuses with a live or unreadable session record; deletes backup, config, session profile and stale marker; prunes mappings; does not log out the live login; `y\n` on stdin confirms.
- `disable` is idempotent, keeps the slot a valid explicit target, and removes it from rotation, `best`, `next-available`, `switchable_account_numbers`; `enable` restores sequence position; messages as 3.4.
switch
- Fresh machine (no live identity) activates the recorded active slot, walking past disabled/broken slots with skip messages; errors distinguish "no accounts in rotation" from "no valid stored credentials".
- Plain rotation advances in ascending slot order with wraparound, skips disabled and unswitchable slots, and reports `no-valid-target` when none remain.
- `next-available` skips accounts with known headroom <= 0 and names the binding window (including model windows); unknown usage is never skipped; all exhausted = no-op `candidates-exhausted`.
- `best` switches only to strictly more headroom; ties stay; unknown current usage stays; partially unknown comparison stays (`usage-unavailable`); all exhausted stays; unmeasured candidates never beat the current account.
- `--model` folds per-model weekly windows into comparisons; `all` folds every scoped window; a model no account reports yields a warning.
- Unmanaged live account: JSON returns `unmanaged-account` with no mutation; human auto-adds and asks to re-run.
- Single account returns `only-one-account`.
- `switch N` onto the live account is a silent no-op when live matches backup; diverged + resolvable owner runs a full reconcile; diverged + unresolvable stays a no-op; `--force` rewrites the live login from the backup (JSON reason `activated`) and stashes the displaced live credential first.
- Outgoing-backup classification: own-bytes (config only), own-family, own-rotated (uuid backfilled), wiped (config only + warning), foreign/alien/known-foreign (stash, never written into the slot), foreign-synced (nothing), unresolved (fail-open backup); an empty live read aborts and leaves the backup intact.
- A failed stash aborts a normal switch; under `--force` it only warns.
- Activation composes machine-shared keys (`mcpOAuth`) from the live credential, keeps account-bound keys from the slot, and leaves non-object credentials unchanged.
- The live `~/.claude.json` keeps all non-`oauthAccount` keys; a torn config is copied aside (unique name, 0600, no `:`) and replaced, with a visible warning; a readable `{}` is spliced.
- Any failure mid-switch restores the previous live credential and config and the previous active number; a failure to restore says "Manual recovery may be needed."
- Target with a stored backup that is unreadable (locked Keychain) fails with the "do not re-add" message; absent says re-add with the slot.
- Target with a live session: warning (exclusive: refusal); session profile ahead of backup is adopted when quiescent, refusal when undecidable or live.
- Every switch rewrites `sequence.json` and bumps `activeAccountNumber`; JSON mode prints exactly one object on stdout and nothing else.
- Switch runs under store lock + Claude Code's credential and config locks; a held Claude Code lock yields a retryable `ClaudeCodeLockTimeout` with nothing changed.
- `--auto` switches never set the manual pin; manual ones do (via `switch_recorded`).
swap / move
- Swap exchanges records (aliases travel), credential/config backups, session profile dirs, `sequence` order and `activeAccountNumber`; mappings unaffected.
- Same-email swap survives a failure at every write (rollback restores both slots); an interrupted swap's leftover staging file blocks the next swap with a pointer.
- Swap/move refuse with live/unreadable sessions and with unreadable backups; self-swap is a `ValidationError`.
- Move to an empty slot relocates everything and frees the old number; to an occupied slot equals swap; to the current slot is a no-op; targets <1, non-numeric, or above max(99, highest) are rejected; "01" normalizes.
list / status / usage
- `list --json` field set and statuses per 5.4 (including `lastGood*`, `usageError`, `usageRetryAt` only while backing off, `disabled` only when true, `loginExpiresAt`); stale usage beyond STALE_OK_S is null in `usage` but present in `lastGoodUsage`.
- API-key slot shows `api_key` and never triggers a usage fetch; empty credentials show `no_credentials` unless the slot's own read was unreadable (`keychain_unavailable`).
- `list --refresh` fetches stale-but-not-due idle accounts, never beats the 180 s serve TTL (O `TestForcedRefresh`).
- An inactive slot with a live session is fetched read-only; a 401 becomes `token_expired` and is not retried until the credential changes; a drifted profile is ignored.
- Expired active token: refresh under locks with adopt-if-already-rotated, no POST on a degraded read, no POST for unattributable live bytes, restore from backup when live is dead and backup usable, successor persisted to both stores, permanent rejection strikes the POSTed fingerprint, `CLAUDE_SECURESTORAGE_CONFIG_DIR` yields `store-unmirrored`.
- Consume gate: two concurrent consumers never POST the same grant; CAS conflict adopts the newer store lineage; slot removed mid-POST stashes instead of resurrecting; persist failures stash and demote to `transient`; a stashed successor is adopted on the next pass; unreadable stash/manifest defers with `stash-unreadable`.
- Duplicate-credential and same-uuid slots produce warnings; lockstep detection (if kept) needs both windows with resets.
- `status --json` three shapes (no login, unmanaged, managed) per 5.5.
follow_logins (O tests)
- A switch landing between read and write never copies another account's login into the profile or backup.
- A post-refresh write that times out is healed by the next tick from the backup, with exactly one refresh POST; later ticks never write older copies over the backup.
- A switch during the refresh grant never writes the new generation into the new account's default login.
- macOS: `follows_logins()` is false and `follow_logins()` returns `alone`.
transfer / enroll (see session spec for format)
- Enroll writes a sealed backup, leaves the live credential file byte-identical, adds the slot at max+1 without touching `activeAccountNumber`, and re-enroll overwrites the same slot in place (O `TestEnroll`).
- Import skips existing identities without `--force`, replaces a dead-token-quarantined slot, validates everything before writing, drops conflicting imported aliases with a warning, seeds `activeAccountNumber` only when unset.
- Import-usage adopts only `ok` rows matching a local (email, org), keeps newer local readings, `--hold` bounds and 0 lifts.
purge / unclaimed
- Purge refuses while a session is live or unreadable, requires `y`, deletes credentials (and Keychain items on macOS), session Keychain entries before the directories, then the root; never touches the live login.
- `unclaimed` lists ids with slot and reason (orphan wording when no manifest row); `--purge` unknown id errors, known id deletes bytes and row.
CLI
- Error envelope on any handled error with `--json`; plain errors to stderr with exit 1; Ctrl-C exit 130; flag-compatibility errors exit 2 with the messages in 2.2.
