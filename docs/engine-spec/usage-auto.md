# Spec: usage store, poll policy, pace, snapshot source, JSON output, auto-switch

Dirty-side description of the behaviour the clean rewrite must reproduce. Describes WHAT, not HOW.
Sources: src/claude_swap/{usage_store,poll_policy,pace,snapshot_source,json_output,autoswitch}.py, the payload builders in
switcher.py (list/status/switch), cli.py (`auto`, `import-usage`, `list --refresh`), transfer.py (import-usage),
providers/{_auto,codex,grok,antigravity}.py, dock/Shiftbar/{Models,Engine,TrayApp,ResumeStopped}.cs, and the "ours" tests.

Conventions: "slot" = account number (int in JSON, str in internal dicts and in the usage store). "epoch" = seconds since 1970
as float. "ISO-Z" = UTC, second precision, trailing `Z` (e.g. `2026-11-29T10:15:00Z`). "raw ISO" = the string exactly as the
Anthropic usage API sent it (usually fractional seconds plus `+00:00`); the engine never reformats it.

---------------------------------------------------------------------------------------------------------------------------

## 1. The `--json` contract (schema_version 1)

### 1.0 General rules
- Every Claude payload printed by the CLI in JSON mode is ONE JSON document on stdout, `json.dumps(..., indent=2)`,
  UTF-8, followed by a newline. Nothing else may be printed to stdout in JSON mode (warnings become fields; human chatter goes
  to stderr or is suppressed). The C# side parses stdout as a whole document and ignores unknown fields: the contract is
  additive. Field names are camelCase everywhere (the C# `Json.Options` is case-insensitive camelCase, numbers may arrive as
  strings but the engine always emits real numbers).
- `schemaVersion` is the integer `1` on every payload that has one. Bump only on a breaking change. Importers
  (`import-usage`) refuse any other value.
- Exit code: 0 on success (including no-op switches); 1 on a handled error (see 1.6); 130 on Ctrl-C (message to stderr in JSON
  mode, stdout not guaranteed parseable).
- Nullable keys are emitted as `null`; "additive" keys are OMITTED when empty/false/unknown (stated per field below).
- Compact vs indented: `list`, `status`, `switch`, `config`, and the error envelope from the main parser are indented (2).
  `auto` event lines, the `cswap auto` startup error envelope, handoff/transplant/provider output are single-line compact
  documents.

### 1.1 Usage object (`usage`, `lastGoodUsage`) — produced by `usage_to_json(usage, fetched_at=None)`
Built from the internal usage dict (section 2.4). Every sub-key is present ONLY if the source had it; an empty source yields
`{}`.

| key | type | meaning |
|---|---|---|
| `fiveHour` | window | 5-hour window |
| `sevenDay` | window + pace fields | 7-day window |
| `spend` | spend | pay-as-you-go extra usage (only when the API reported all of used/limit/utilization) |
| `scoped` | array of (window + `name` + pace fields) | per-model weekly windows, in API order |

Window object:
- `pct` number (float, percent used, 0-100+; passed through as the API gave it, not rounded). Always present.
- `resetsAt` string raw ISO, present only if the source window carried a reset time.
- `countdown` string and `clock` string: present only when computable. Recomputed at serialization time from `resetsAt`
  (NOT the fetch-time strings), because a measurement may be served hours after its fetch. If `resetsAt` is missing or
  unparseable the fetch-time strings stored with the measurement are used if they exist; else both keys are omitted.
  - `countdown`: time until reset, floored to whole minutes, never negative: `"Nd Nh"` when >= 1 day, else `"Nh Nm"` when
    >= 1 hour, else `"Nm"`. Past resets read `"0m"`.
  - `clock`: absolute reset time in the machine's LOCAL zone: `"HH:MM"` (24 h) if the reset's local date equals today's local
    date, else `"Mon D HH:MM"` (English 3-letter month, day without leading zero, e.g. `"Dec 5 08:59"`).
- `name` (scoped only) string, the model display name from the API (`"Fable"`, `"Opus"`, ...). Always present on scoped items.
- Pace fields (SEVEN-DAY and SCOPED windows only, NEVER `fiveHour`/`spend`); emitted only when a fetch timestamp was supplied
  AND pace is computable and not suppressed (section 3):
  - `expectedPct` number, rounded to 1 decimal (percent of the week "on schedule" usage would have reached).
  - `aheadOfPace` bool: actual - expected >= 15 points.
  - `projectedExhaustionAt` ISO-Z, only when a burn rate exists (elapsed > 0 and pct > 0). Equals the fetch time when pct >= 100.
  - `willLastToReset` bool, always present when the other pace fields are (pct 0 yields `true`).
  The tray (Summary.cs) reads exactly these three booleans/timestamps; they must keep these names and types.

Spend object: `used` number (currency units, i.e. API cents / 100), `limit` number (cents / 100), `pct` number, `currency`
string (default `"USD"`), optional `resetsAt`, optional `countdown` + `clock` (same rule as windows). No pace fields.

`usage_to_json` input robustness: it is also fed by the Codex/Grok/Antigravity engines with dicts shaped
`{five_hour|seven_day: {pct, resets_at?}, scoped: [{name, pct, resets_at?}], spend?}` without countdown/clock; it must derive
countdown/clock from `resets_at`. Providers call it WITHOUT a fetch timestamp, so provider windows never carry pace fields.

### 1.2 `usageStatus` values (string enum, exhaustive)
`ok`, `token_expired`, `api_key`, `keychain_unavailable`, `relogin_required`, `foreign_credential`, `no_credentials`,
`unavailable`. Mapping from the collected entry:
- usage dict -> `ok` and `usage` is non-null.
- sentinel "token expired" -> `token_expired` (the active token expired and could not be renewed this pass, or a live session's
  credential was refused; only that session/Claude Code can renew it).
- sentinel "api key" -> `api_key` (managed API-key account, no subscription quota).
- sentinel "keychain unavailable" -> `keychain_unavailable` (credential store unreadable: locked/denied/timeout; distinct from
  an empty slot so the user is not told to re-login).
- sentinel "re-login needed" -> `relogin_required` (refresh-token lineage dead; account quarantined from fetching until a
  fresh `login`/`add`).
- sentinel "foreign credential" -> `foreign_credential` (the live credential provably belongs to a different account than the
  slot; its quota is not this slot's, so it is suppressed; a switch repairs it).
- any other sentinel string, including "no credentials" -> `no_credentials`.
- no value (fetch failed / data too old to act on) -> `unavailable`.
All non-`ok` statuses carry `usage: null`. The tray renders (Models.cs StatusNote): token_expired -> "token expired — refreshes
on next Claude Code use"; relogin_required -> "login dead — re-enroll this account"; api_key -> "API key (no subscription
quota)"; no_credentials -> "no stored credentials"; foreign_credential -> "credential mismatch — switch to repair";
unavailable -> "usage unavailable" or "usage unavailable (<usageError>)"; `keychain_unavailable` falls to the default branch
(shows the raw status string). Providers also emit `usageNote` (see 1.8) which takes precedence for non-ok rows.

### 1.3 `cswap list --json` (alias `--list --json`; also `list --json --refresh`)
Root object:
- `schemaVersion` 1
- `activeAccountNumber` int | null (slot of the account whose credentials are live; null if none/unmanaged)
- `accounts` array of account rows (order = sequence order; may be empty)
- additive, only when non-empty: `duplicateAccountWarnings` array of strings (two slots hold the same credential
  fingerprint, or two slots record the same uuid+org), `lockstepUsageWarnings` array of strings (two slots report identical 5h
  AND 7d pct with identical non-null reset times: they may be the same account), `unclaimedCredentials` sorted array
  (credentials parked in the stash with no owning slot; element type = whatever the credential layer reports, strings today).
- When no sequence file exists: `{"schemaVersion":1,"activeAccountNumber":null,"accounts":[]}` and NO interactive prompt in
  JSON mode.

Account row (Claude):
- `number` int (slot)
- `email` string
- `organizationName` string ("" when personal)
- `organizationUuid` string ("" when personal)
- `isOrganization` bool = organizationUuid non-empty
- `active` bool
- `usageStatus` string (1.2)
- `usage` usage object | null. It is the DECISION-GRADE value: last-good measurement only while recent enough to act on
  (section 2.3), else null with `unavailable`.
- `alias` string, only if set.
- `disabled` `true`, only when the slot is held out of rotation (omitted, never `false`).
- `loginExpiresAt` ISO-Z, only when the stored credential records `refreshTokenExpiresAt` (epoch milliseconds in the
  credential; value > 0 and numeric). Means the date the login itself lapses (not the access token).
- When `usage` is non-null: `usageFetchedAt` ISO-Z (when the measurement was taken) and `usageAgeSeconds` number rounded to
  1 decimal (age at serialization). Both are omitted if the entry has no fetch time. `usageFetchedAt` is the store's
  fetchedAt even when trust was extended past 5 minutes.
- When `usage` is null:
  - display-grade last-good (independent of how old, only needs a dict and a fetch time): `lastGoodUsage` usage object (WITH
    pace fields, computed against that old fetch time), `lastGoodFetchedAt` ISO-Z, `lastGoodAgeSeconds` number (1 decimal).
    The tray draws it greyed as "stale".
  - failure explanation, only when `usageStatus == "unavailable"` and a last error is recorded: `usageError` string (error
    kind such as `http-429`, `http-401`, `timeout`, `network`, `bad-response`, `no-access-token`, `refresh-failed`, or an
    exception type name), and `usageRetryAt` ISO-Z only while the store is still backing off from it (a lapsed backoff is
    withheld). Other statuses never carry `usageError`.
- Pace fields inside `usage`/`lastGoodUsage` are computed against `usageFetchedAt` / `lastGoodFetchedAt` respectively.

Tray model (Models.cs `Account`) reads: number, email, active, usageStatus, usage, lastGoodUsage, usageAgeSeconds,
lastGoodAgeSeconds, alias, disabled, loginExpiresAt, usageError, organizationUuid, usageNote, plan, usageFetchedAt. `Spend`
needs used, limit, pct, currency, resetsAt. `Window` needs pct, resetsAt, name, aheadOfPace, willLastToReset,
projectedExhaustionAt. Everything else is ignored.

### 1.4 `cswap status --json`
Root object always has `schemaVersion` and `active`:
- no live identity: `{"schemaVersion":1,"active":null}`
- live identity but no managed accounts, or identity matches no slot: `{"schemaVersion":1,"active":{"email":"x","managed":false}}`
- managed: `{"schemaVersion":1,"active":{...},"totalManagedAccounts":N}` where `active` carries `number`, `email`,
  `organizationName`, `organizationUuid`, `isOrganization`, `managed: true`, `usageStatus`, `usage`, optional `alias`, and the
  SAME freshness/last-good/failure additive fields as a list row (usageFetchedAt/usageAgeSeconds, or lastGood*, or
  usageError/usageRetryAt). It has no `active: true` key, no `disabled`, no `loginExpiresAt`.
- Usage comes from the same store-backed collector as `list` (same throttling, same decision-grade rule).

### 1.5 Switch results (`switch`, `switch <id>` / `--switch-to`, `--json`)
Common shape (`switch` payload), returned for success AND for every no-op:
- `schemaVersion` 1
- `switched` bool = (from != to) by identity ref, not "a write happened"
- `from` account ref | null, `to` account ref | null. Account ref = `{"number": int|null, "email": string}`. `number` is
  null for an unmanaged live account. `from` is null on a fresh machine (no live login). For no-ops `from == to` (both the
  account the user stayed on); `to` can be null only for the "only one account" no-op when the slot cannot be resolved.
- `strategy` string: `rotation` (plain), `best`, `next-available`, or `direct` (`switch <id>`).
- `reason` string | null. Values: `switched`, `already-active`, `activated` (forced self-activation from the stored backup,
  `--force`), `unmanaged-account`, `only-one-account`, `usage-unavailable`, `already-best`, `candidates-exhausted`,
  `no-valid-target`. Providers (Codex/Grok/Antigravity) use `null` on success and the literal `"already active"` (with a
  space) on a no-op, plus `note`.
- `message` string (human sentence, e.g. `Switched to Account-2 (b@x.com)`, `Already on Account-2 (b@x.com)`,
  `Activated Account-2 (b@x.com) from stored backup`, `Only one account is managed. Add more accounts to switch between.`,
  `Active account is not managed; run cswap --add-account`).
- `warnings` array of strings (never null): skipped accounts ("Skipped Account-3 (disabled)", "... (no stored
  credentials/config)", "... (at 5h/7d limit)" or the binding window names), typo warning for `--model`, live-session
  warnings from the switch itself.
- Only with `--strategy` + model limits in force (CLI `--model` or setting `autoswitch.model`): `models` array of strings
  and `modelSource` (`"cli"` or `"autoswitch.model"`), added by the CLI after the call.
- Provider switch results add `note` (string: restart advice) on success; Grok may add `warning` string. The tray reads:
  switched, from, to, reason, note, message, warnings.
Selected no-op rules (reason strings are the contract; the sentences are free):
- `best`: stays when current usage unknown / no other account has usage / some candidate unknown and none provably better
  (`usage-unavailable`); stays when provably the best (`already-best`); stays when current is best and everything is at its
  limit (`candidates-exhausted`). Moves only to an account with STRICTLY more headroom (ties favour staying).
- `next-available`/rotation: rotation order skips disabled slots, slots without stored credentials/config, and (next-available
  only) slots at 5h/7d (or model-scoped) limit; if every other slot was skipped for being at the limit ->
  `candidates-exhausted`; if all skipped otherwise -> `no-valid-target`.
- Anchoring a rotation that lands on the active slot is a no-op `already-active` unless live credentials diverged from the
  slot's backup (then it reconciles and switches).

### 1.6 Error envelope (every `--json` command that handles a failure)
`{"schemaVersion":1,"error":{"type":"<ExceptionClassName>","message":"<text>"}}`, exit code 1. `type` is the Python class
name of the handled engine error; known names: ClaudeSwitchError, CredentialError, CredentialReadError,
CredentialWriteError, ConfigError, SwitchError, SessionError, LockError, ClaudeCodeLockTimeout, AccountNotFoundError,
ValidationError, TransferError, MigrationError, MigrationIncomplete; provider/handoff/transplant modules use their own
(CodexError, GrokError, AgyError, HandoffError, TransplantError, plus the stdlib name for arbitrary OSError/ValueError in
the provider `auto` path). The C# side only reads `error.message` (falling back to `type`) and redacts it. `message` must
never contain credentials. A bad argument vector to a provider/handoff/transplant command yields the envelope with message
`"invalid arguments"` (exit 1). Argument errors of the main parser go through argparse (stderr, exit 2), not the envelope.

### 1.7 `cswap auto --json` event stream (and `--once`)
One compact JSON object per line on stdout, flushed per line. Each event has:
`schemaVersion` 1, `event` (kind string), `ts` (ISO-Z at creation), plus kind-specific fields. Consumers must ignore unknown
kinds/fields. The C# `AutoEvent` reads: event, from, to, trigger, reason, detail, message, email, dryRun, earliestResetAt.

| event | fields |
|---|---|
| `poll` | `active` account ref | null; `headroomPct` object slot-string -> number|null (100 - binding utilization, null = unknown); `threshold` number; `fetchErrors` object slot-string -> error kind (only accounts with null usage and a recorded error; key omitted if empty); `windowsPct` object slot-string -> object window-label -> pct (labels `5h`,`7d`, then configured scoped model names; key omitted if empty; accounts without windows omitted) |
| `switch` | `trigger` (`proactive`,`at-limit`,`failover`,`consume-first`), `from` ref|null, `to` ref|null, `warnings` array, `dryRun` bool (true for `--dry-run`: describes the move without making it) |
| `no-switch` | `reason` string (catalog in 4.6), `detail` string ("" if none) |
| `account-quarantined` | `number` string, `email`, `reason` (`invalid_grant` or `identity-conflict`) |
| `account-unquarantined` | `number` string, `email`, `reason` (`credentials-replaced` or `account-replaced`) |
| `all-exhausted` | `earliestResetAt` ISO (UTC, `Z`; may carry fractional seconds when the API's reset did) | null |
| `sleep` | `seconds` number (1 decimal), `until` ISO-Z (loop mode only; emitted when the next delay exceeds 1.5x the interval) |
| `error` | `message` string, `transient` bool (always true today) |
| `config-warning` | `message` string (a configured `autoswitch.model` name no account reports) |
Note `number` in quarantine events is a STRING while `from`/`to`/`active` refs use an int `number`. `--once` prints the `poll`
event first, then the deciding event(s), exit code = outcome (4.1).

### 1.8 Provider (Codex / Grok / Antigravity) list and auto payloads
`cswap <provider> list --json` root: `schemaVersion`, `activeAccountNumber`, `accounts`. Row: `number`, `email`, `active`,
optional `alias`, optional `plan` (Codex short label, e.g. `plus`), `usageStatus` (`ok`, `unavailable`, `token_expired`,
`no_credentials`), `usage` (usage object WITHOUT pace) | null, `usageAgeSeconds` (ok rows, 1 decimal; NO usageFetchedAt),
`lastGoodUsage` + `lastGoodAgeSeconds` for stale readings, `usageError` (`http-NNN`, `timeout`, `network`, `no-windows`),
`usageNote` string explanation for non-ok rows, `disabled: true` added by the shared auto wrapper when the slot is disabled.
Provider windows may use scoped `name`s that are not models (e.g. "Workspace credits", "Limit reached").
`cswap <provider> auto --json` prints ONE event object (compact, NO schemaVersion, NO ts): `switch` {from,to,trigger
`threshold`|`at-limit`, dryRun true when --dry-run}, `no-switch` {reason: `no-active-account`, `usage-unknown`,
`below-threshold`, `manual-pin`, or the switch result's reason / `not-switched`}, `all-exhausted` {from, earliestResetAt?},
`error` {message "<ExcType>: <text>"}. Exit codes: 0 switched; 2 anything else that is not an error (including
`all-exhausted` and dry-run); 3 error; 1 only for bad arguments. (Documented text says 3 = blocked; the code returns 3 only
for errors. Keep the observed behaviour; test_provider_auto pins 0/2/3.)
`cswap <provider> enable|disable N --json` -> `{"schemaVersion":1,"number":N,"disabled":bool}`.
`cswap <provider> stops --json [--since EPOCH]` -> `{"schemaVersion":1,"provider":"codex|grok|agy","stops":[...]}`
(owned by providers/_stops.py, not specified here). `cswap codex seamless on|off|status --json` ->
`{"schemaVersion":1,"seamless":bool[,"changed":bool][,"reason":string]}` (providers/codex.py, not autoswitch).

### 1.9 Other schema-v1 documents that share the constants (owned elsewhere, listed for the module boundary)
`config --json` (`schemaVersion`, `path`, `settings[{key,value,isSet}]`), `config get --json`, handoff `{schemaVersion,path,
source,...}`, transplant, provider add/remove/run/login-env payloads. All use `SCHEMA_VERSION` and `error_envelope`.

### 1.10 The inverse: `usage_from_json` (document -> internal usage dict)
Used only by `import-usage`. Accepts a `usage` object as in 1.1 and rebuilds the internal dict: `fiveHour`->`five_hour`,
`sevenDay`->`seven_day`, `spend`, `scoped`. Keeps only what the API measured (pct, resetsAt -> `resets_at`, spend
used/limit/currency, scoped name); derived fields (countdown, clock, pace) are dropped and the fetch-time countdown/clock
strings rebuilt from `resets_at`. Validation (raise ValueError with a field-path message, which the importer wraps in a
TransferError, refusing the whole document before writing anything):
- usage is an object; windows are objects; `pct` is a finite non-negative number (bool rejected) and becomes float;
- `resetsAt`, if non-null, is a string parseable as ISO-8601 (Python `fromisoformat`; `Z` accepted); null is tolerated and
  means no reset;
- spend: windows rules plus `used` and `limit` finite numbers and `currency` string;
- `scoped` is a list; each item has a non-empty string `name`;
- at least one window must be present ("carries no windows").
The C# producer (ResumeStopped.LimitReport) sends `{"schemaVersion":1,"accounts":[{email, organizationUuid, usageStatus:"ok",
usageAgeSeconds, usage:{fiveHour,sevenDay,scoped}}]}` with null members omitted (null windows are rejected), `resetsAt`
serialized by .NET as an offset ISO string, never `spend`.

---------------------------------------------------------------------------------------------------------------------------

## 2. Usage cache (the usage store)

### 2.1 File, location, locking
- File `<backup_root>/cache/usage.json`, lock file `<backup_root>/cache/.usage.lock`. `backup_root` is `~/.claude-swap-backup`
  on Windows and macOS (no XDG branch in the lean engine). Written atomically via the shared JSON writer (temp file + replace,
  writes THROUGH a symlink, 0600 file / 0700 dir on POSIX).
- Content: `{"schemaVersion": 2, "accounts": {"<slot>": row}}`. A missing file, unreadable file, non-object, any other
  `schemaVersion` (including a version-less legacy snapshot) reads as EMPTY (nothing is migrated, nothing is an error).
- Reads are lock-free (atomic replace guarantees a whole file). Every write is read-modify-write under the cross-process
  `FileLock`. The lock is NEVER held across network I/O: the protocol is (a) lock, decide, stamp a lease, unlock; (b) fetch
  with no lock; (c) lock, re-read, merge the outcome, clear the lease, write, unlock.
- Rows belong to an IDENTITY: `(email, organizationUuid)` stored inside the row. A row whose identity differs from the
  caller's current identity for that slot is invisible to reads and replaced by a fresh row on write (slot reuse never serves
  the previous account's usage). Rows for slots the caller did not name are left untouched (`--status` touches one slot).

### 2.2 Row fields (on-disk names; existing files must keep loading)
`email` str, `organizationUuid` str ("" personal), `fetchedAt` epoch of the last SUCCESSFUL fetch, `lastGood` the internal
usage dict (2.4) or null (a success with no window data stores null), `lastAttemptAt` epoch of the last attempt/claim,
`claimId` str|null (fencing token), `claimUntil` epoch (0.0 after release), `consecutiveFailures` int, `lastError` str|null,
`backoffUntil` epoch|null, `nextPollAt` epoch|null, `pollIntervalS` number|null, `last429At` epoch (never cleared by success),
`authDeadStrikes` int, `struckFingerprint` str|null, `rejectedFingerprint` str|null, `heldUntil` epoch (absent when no hold).
Reading is tolerant: non-numeric timestamps read as absent; non-dict `lastGood` as absent; counts coerce via int-or-0.
Sentinel states ("api key", "token expired", ...) are NEVER persisted; they are derived each pass and overlaid on the read
model (the only sentinel-related persistence is the `rejectedFingerprint` stamp).

### 2.3 Read model and freshness rules
Per account the collector hands out a read model (`UsageEntry`) with: sentinel (overlay), last_good, fetched_at, age_s =
now - fetched_at (age of last_good), last_attempt_at, consecutive_failures, last_error, backoff_until, next_poll_at,
poll_interval_s, last_429_at, auth_dead_strikes, struck_fingerprint, rejected_fingerprint, trust_extended, claim_until,
held_until. Predicates: `fresh(now, ttl=180)` = fetched and age <= ttl; `in_backoff(now)`; `held(now)`; `claimed(now)` (live
lease: claimUntil in the future; rows with no claimUntil fall back to lastAttemptAt within 10 s of now);
`recent_429(now)`; `token_dead(threshold=1, stored_fp=None)`.

Constants (seconds unless noted):
- SERVE_TTL = 180: an entry younger than this is served from the store with no fetch (sustained per-token rate <= 1 / 3 min no
  matter how many surfaces run). Also the "stale" line for fetch eligibility.
- STALE_OK = 300: last_good is decision-trusted (JSON `usage`, auto-switch, `best`/`next-available`) while age <= 300.
- TRUST_MAX_AGE = 3600 and RATE_LIMIT_TRUST_MAX_AGE = 7200: ceilings on EXTENDED trust (below).
- CLAIM_TTL = 90 (lease length), LEGACY_CLAIM_TTL = 10.

`decision_value()` = sentinel if set; else last_good if (age <= 300 OR trust_extended); else None (unknown).
`trust_extended` (computed in `entries()`): true when the staleness is deliberate AND within the ceiling:
- deliberate = consecutive_failures > 0, or now < nextPollAt, or a live lease, or an active hold;
- ceiling = for a last error of exactly `http-429`: now < min(earliest FUTURE reset among the relevant windows of last_good,
  fetchedAt + 7200) — a 429 is only a polling throttle, usage within a window is monotone, so last_good is a lower bound
  until the soonest relevant window resets (a past earliest reset => untrusted; no reset info => age ceiling alone); for any
  other error or no error: age <= 3600.
  "Relevant windows" = 5h, 7d, and the model-scoped windows named by `autoswitch.model` (`all` = every scoped window).
- Intent: a forever-failing account must eventually read as unknown (the engine's unknown-path takes over), but a
  throttled-yet-healthy account must stay usable.
Display (human, tray) may show older last-good annotated with its age; only `decision_value` feeds `usage` / decisions.
JSON `list`/`status` therefore show `usage` (<= 5 min or extended) or, failing that, `lastGoodUsage` (any age).

### 2.4 Internal usage dict (what `lastGood` stores; the shape `oauth.build_usage_result` produces)
`{"five_hour": W, "seven_day": W, "spend": S, "scoped": [N...]}` all optional, at least one present (else the result is
None). W = `{pct float, resets_at? raw ISO, countdown?, clock?}` (countdown/clock only when resets_at present, fetch-time
strings). S = `{used, limit, pct, currency, resets_at?, countdown?, clock?}` from API `extra_usage` (only if enabled and
used_credits, monthly_limit and utilization all non-null; cents / 100). N = `{name, pct, resets_at?, countdown?, clock?}` from
the API `limits[]` entries of kind weekly-scoped (scope.model.display_name, `percent`). Providers store the same shape
minus countdown/clock in their own cache files.

### 2.5 Fetch eligibility and leasing (`reserve`, `claim`, `record`)
`reserve(nums, identities, respect_plans, repair_overslept)` atomically (under the lock) re-checks eligibility and stamps
`lastAttemptAt`, a fresh random `claimId`, `claimUntil = now + 90` for each winner, returning slot -> claimId (slots that fail
are simply not returned). A row with a different identity is replaced by a fresh row and is always eligible. Eligibility, ALL of:
- not quarantined (`authDeadStrikes < 1`),
- not in failure backoff (`now >= backoffUntil`),
- not held (`now >= heldUntil`),
- not under a live lease,
- and by mode:
  - on-demand callers (`list`, `status`, strategies, dashboards; `respect_plans=true`): STALE (no `fetchedAt` or age > 180)
    AND poll-due (`nextPollAt` null, or now >= nextPollAt, or the plan is "overslept", see 2.7);
  - `list --refresh` (force flag; `respect_plans=false`): stale (age > 180) is enough — a not-yet-due plan is ignored, but
    backoff/hold/lease/quarantine and the 180 s TTL are NOT bypassed (tested: test_dock_engine TestForcedRefresh);
  - the auto engine (`respect_plans=false` with an explicit candidate set): poll-due OR stale, so an urgent plan may refetch
    inside the TTL; with `repair_overslept` ("scheduled" mode) it becomes: poll-due, or stale-and-(no plan or overslept).
`claim` (unconditional lease stamp; no eligibility check) also exists for callers that decide elsewhere.
`record(outcomes, identities, claims=None, plans=None)` merges outcomes, returns the set of ACCEPTED slots:
- Fenced: when `claims` is given, an outcome is applied only if the row's `claimId` still equals the caller's id AND the row
  identity still matches; otherwise it is dropped silently (late writer). Unfenced (no claims): skipped while another live
  lease exists, otherwise applied (replacing a mismatched row).
- Outcome kinds (`FetchRecord`): success (`error` and `sentinel` None; `usage` may be None), failure (`error` str, optional
  `retry_after_s`, `struck_fp`), sentinel (`sentinel` str, optional `rejected_fp`).
- Every applied outcome clears the lease (`claimId` null, `claimUntil` 0).
- Sentinel: nothing else is written except `rejectedFingerprint` if supplied.
- Success: `lastAttemptAt` and `fetchedAt` = now, `lastGood` = usage, plan (nextPollAt, pollIntervalS) written in the same
  transaction if supplied, `consecutiveFailures` 0, `lastError` null, `backoffUntil` null, `rejectedFingerprint` null,
  `authDeadStrikes` 0.
- Failure: `lastAttemptAt` = now, `consecutiveFailures` += 1, `lastError` = error, if `http-429` then `last429At` = now,
  `backoffUntil` = now + backoff(2.6); if the error is permanent (`invalid_grant`, `no_refresh_token`) `authDeadStrikes` += 1 and
  `struckFingerprint` = supplied fp. A failure NEVER touches `lastGood`/`fetchedAt` (stale-on-error).
- Failed fetches keep their (past-due) plan; the failure backoff paces them.

### 2.6 Failure backoff
Let n = consecutive failures after increment, `base(n) = min(30 * 2^(min(n-1, 32)), 600)` seconds. With Retry-After r (seconds,
non-negative; HTTP-date form ignored) and `rate_limited` = (error == `http-429`):
- r absent: wait = base(n).
- r = 0: rate_limited -> `min(max(base(n), 300), 600)`; otherwise base(n).
- r > 0: asked = r; if r > 600 and rate_limited then asked = r + 900; asked = min(asked, 4500 if rate_limited else 3600);
  wait = max(asked, base(n)).
Rationale (keep the numbers): the usage endpoint enforces ~28-30 requests per rolling hour per identity; a 429 with
Retry-After 0 is the saturated edge (probe no faster than every 5 min); blocks usually ask 3600 and re-block ~15 min after
lapsing, hence the 900 s margin; cap 4500 = 3600 + 900.
`recent_429(now)`: anchor = last429At, pushed out to `backoffUntil` when the last error is `http-429` and the backoff ends
later; true while `now < anchor + 3600`.

### 2.7 Quarantine (dead refresh token)
One `invalid_grant`/`no_refresh_token` strike quarantines the slot (`AUTH_DEAD_STRIKES = 1`): no more fetches (not eligible in
`reserve`, skipped by `due_candidate`) and the collector overlays `relogin_required`. The strike is bound to the credential
GENERATION that was POSTed (`struckFingerprint`): `token_dead(stored_fp)` is false as soon as the stored credential's
fingerprint differs from the struck one (any path that rewrites the credential heals it). Rows struck before fingerprints
existed bind unconditionally. A success resets strikes. `clear_dead_token(nums, identities)` zeroes strikes, struck
fingerprint, failures, error, backoff and the lease (called after login/add/import refreshes a slot). For the ACTIVE slot,
"stored" is both the live credential and the slot backup; the strike holds while ANY readable source still matches; an
unreadable second source must not erase a strike.

### 2.8 Poll plans (`poll_policy`) — the throttle every surface inherits
Plans `(nextPollAt, pollIntervalS)` are computed after each SUCCESSFUL fetch by whichever collector fetched, and persisted in
the same `record` transaction, so a dashboard repainting every second, a one-shot `cswap list` and the auto engine produce
identical network behaviour. Constants: MIN_INTERVAL 180, URGENT_INTERVAL 60, ACTIVE_MAX_INTERVAL 300,
CANDIDATE_DEFAULT_INTERVAL 300, CANDIDATE_MAX_INTERVAL 600, EXHAUSTED_INTERVAL 600, MOVEMENT_DELTA_PCT 1.0, JITTER_FRAC 0.1,
POST_429_MIN_INTERVAL 360, RECENT_429_WINDOW 3600, POST_429_BACKOFF_MULT 1.5, POST_429_MAX_INTERVAL 1800, EDGE_BACKOFF 300,
ESCALATION_MARGIN_PCT 15, RESET_SLACK 60. Budget target: average <= 1 request / 3 min per identity.
`plan_after_fetch(prev_interval, prev_usage, new_usage, is_active, threshold, models, recent_429, now, rng)` ->
`(next_poll_at, interval)`:
1. `default` = 180 if active else 300; `ceiling` = 300 if active else 600; `base` = prev_interval or default.
2. `binding_pct(u)` = 100 - account_headroom(u, models) = max pct over relevant windows (5h, 7d, named scoped), None if none.
3. If either binding pct (prev, new) is None: not moving, interval = default. Else if |new - prev| >= 1.0: moving, interval =
   max(180, base/2). Else (not moving): interval = min(ceiling, max(180, 1.5 * base)).
4. Urgent: if active and moving and not recent_429 and new_pct >= threshold - 15 -> interval = 60.
5. If recent_429: interval = min(1800, max(interval, max(1.5 * base, 360))).
6. If the account is exhausted (headroom <= 0): interval = max(interval, 600).
7. `next_poll_at = now + interval * (1 + 0.1 * (2*rng() - 1))` (rng uniform [0,1)).
8. Never later than the next relevant reset + 60: if exhausted, cap at (latest reset among the windows at >= 100%, if in the
   future) + 60; otherwise cap at (earliest future reset among relevant windows) + 60.
Helpers: `limiting_reset_ts` (epoch when the last of the >=100% relevant windows resets), `earliest_future_reset_ts`,
`parse_reset_ts` (ISO with `Z` -> epoch, None on garbage), `binding_pct`. `set_poll_plan` writes plans directly (used after a
switch to pull the new active account's plan: next = max(now, fetchedAt + 180), interval 180, only ever earlier; skipped when the
account was never measured).
"Overslept" plan: a stored `nextPollAt` later than `now + max(interval or 600, 600) * 1.1 + 60` cannot have come from the
planner (older versions parked an account until a far reset). It counts as due for `reserve(repair_overslept=true)` and for
`due_candidate`.
`due_candidate(candidates, entries, now)` -> the one slot to fetch next (the auto engine's single alternate per tick): among
candidates with no sentinel, not quarantined, not in backoff, not held, and (no plan, or plan due, or plan overslept), the one
with the oldest max(fetchedAt, lastAttemptAt) (never-seen first); None if none.
Pacing helpers (used by the provider engines): `pacer()` returns a callable to invoke right before each network request of one
sequential pass: the first returns at once, each later call first sleeps a random gap in `USAGE_GAP_S = (2.0, 7.0)`, with the
total sleep per pass capped at `USAGE_SPREAD_MAX_S = 30` (then back-to-back). Tests monkeypatch `poll_policy.JITTER_FRAC`,
`poll_policy.USAGE_GAP_S`, `poll_policy.random.uniform`, `poll_policy.time.sleep`: keep those module attributes.
Provider caches (own files, not this store): `FETCH_TTL_S = 180`, `FORCED_MIN_S = 60` per provider module.

### 2.9 `import-usage` and `--hold`
`cswap import-usage <path|-> [--hold SECONDS]` adopts readings another machine took (`list --json` output; "-" = stdin;
`--hold` only valid with import-usage, finite and >= 0, else parser error). Flow:
- Document must be a JSON object, `schemaVersion == 1`, `accounts` a list; else TransferError
  (`unsupported usage document schemaVersion: X (expected 1, ...)`, `usage document has no accounts list`, `usage file not
  found: P`, non-object row, missing email, ...). ALL rows are validated before anything is written.
- Per row: needs string non-empty `email`; `organizationUuid` string or absent/null (=""); rows whose `usageStatus != "ok"`
  are skipped; `usageAgeSeconds` must be a finite number >= 0 (bool rejected); `usage` parsed by `usage_from_json`; the local
  slot is matched on (email, organizationUuid) via the sequence data (migrated); no local match -> skipped; two rows matching one
  slot -> TransferError.
- `UsageStore.adopt(readings, identities, hold_s)`: per slot, `fetchedAt` = now - max(0, age) (the age, not a timestamp, so
  clocks need not agree). It replaces `lastGood`/`fetchedAt` ONLY IF newer than the stored measurement (a fresher local reading
  is kept). Fetch state (failures, backoff, plan, lease) is untouched. Returns the set whose lastGood was replaced.
- `hold_s` semantics: None leaves any hold alone; 0 lifts it; > 0 sets `heldUntil = min(now + hold, storedFetchedAt + 3600,
  earliest reset among 5h/7d/ALL scoped windows of the stored lastGood)`; if that is <= now the hold is removed. The latest
  hold replaces an earlier one. A held slot is skipped by `reserve` and `due_candidate`, is not marked token-expired by the
  collector, and keeps its last_good decision-trusted (`trust_extended`) until the hold lapses or the 3600 s ceiling.
- Human output on stderr only: `Adopted usage for E -> slot N` / `Kept slot N's own reading for E: it is newer`, then
  `Done: A adopted, K kept, S skipped` (+ `; fetching held for up to Ts` or `; holds lifted`). Exit 0; errors via the
  envelope/stderr with exit 1. The tray's limit-report call omits `--hold`.

### 2.10 Collector behaviour the store depends on (lives in switcher.py; summarised for the contract)
- `list`/`status`/strategies call the collector with "everyone may be fetched" (`fetch=None`); the auto engine passes an
  explicit set; `fetch=set()` = pure store read (no network eligibility). Dashboards that host their own engine read with
  `store_only`.
- Sentinels are derived per pass (never stored): API-key credential -> "api key"; no usable access token -> "keychain
  unavailable" (this slot's own read failed/denied) or "no credentials"; quarantine -> "re-login needed"; active account whose
  token is expired and that was not fetched this pass (and not held) -> "token expired".
- After a fetch, `record` is called once per BATCH; plans are computed for each success with `recent_429` evaluated on the
  pre-fetch row.
- Fetch error kinds recorded (`lastError`): `http-<status>`, `timeout`, `network`, `bad-response`, `no-access-token`,
  `refresh-failed`, exception type names; refresh-path kinds used by auto: `store-unmirrored`, `invalid_client`,
  `consume-busy`, `stash-unreadable`, `invalid_grant`, `no_refresh_token`.
- Threshold and model list used for planning come from the hosting auto engine when one is running (`set_poll_policy_inputs`),
  else from settings.json (re-read when its mtime changes).

---------------------------------------------------------------------------------------------------------------------------

## 3. Pace math

Applies to weekly windows only: `seven_day` and every `scoped` window. Never `five_hour`, never `spend`.
Inputs: window dict `{pct, resets_at}` (the NEXT reset, ISO, tz-aware or naive-as-local), `fetched_at` (epoch of the
measurement, NOT wall-clock now: a stale re-served measurement is judged by the clock it was taken at). Parameters (defaults):
period P = 7 days = 604800 s, suppress S = 86400 s, ahead threshold A = 15 points.

`compute_pace` -> None when: the window is not a dict, `fetched_at` is None, `pct` not a number, `resets_at` missing / not a
string / unparseable, or elapsed < S.
Otherwise, with R = epoch of `resets_at`:
- remaining = (R - fetched_at) mod P (Python modulo: result in [0, P) for any sign, so a stale `resets_at` many cycles in the
  past/future still resolves);
- elapsed e = 0 if remaining = 0 else P - remaining;
- suppressed (None) if e < S (first 24 h after a reset; also e = 0 at an exact boundary);
- expected = min(100, 100 * e / P); actual = pct (as float); ahead = (actual - expected) >= A.
Result record: expected, actual, elapsed, period, ahead.
`projected_exhaustion_ts(pace, fetched_at)`:
- None if e <= 0 or actual <= 0 (no measurable rate);
- rate ρ = actual / e (percent per second); remaining% = 100 - actual;
- if remaining% <= 0 -> fetched_at; else fetched_at + remaining% / ρ.
`will_last_to_reset(pace)`:
- True if actual <= 0; None if e <= 0 (or ρ <= 0); else projected_total = actual + ρ * (P - e) = actual * P / e; result =
  (projected_total <= 100). Equivalent to actual <= expected: it flips exactly at the expected line, so a window can report
  `willLastToReset:false` with no (ahead) marker (the marker also needs the 15-point gap).
JSON mapping (1.1): `expectedPct` = round(expected, 1); `aheadOfPace`; `projectedExhaustionAt` (ISO-Z, only when non-None);
`willLastToReset` (only when non-None). No pace key at all when `compute_pace` is None or `fetched_at` is None.
Pace has NO influence on polling. The human surfaces (menubar/TUI) only draw the `(ahead)` marker; the projection stays
JSON-only. Edge cases to pin: exactly 24 h elapsed is NOT suppressed; just under is; elapsed 1 day -> expected ~14.3; stale
`resets_at` 3 cycles old still works; pct >= 100 -> eta = fetched_at; pct 0 -> no eta, willLast true.

---------------------------------------------------------------------------------------------------------------------------

## 4. Auto-switch

### 4.1 Command surface and process model
`cswap auto [flags]` — must be the FIRST argument (pre-dispatched like `run`/`config`). Flags: `--once` (one tick, exit code =
outcome), `--json` (JSON event per line instead of human lines), `--interval SECONDS` (loop poll interval; settings range
15-3600, default 60), `--threshold PCT` (50-99.9, default 90), `--cooldown SECONDS` (default 300), `--switch-buffer SECONDS`
(int 0-300, default 0), `--model NAMES` (comma list of scoped-model display names, or `all`), `--include-api-key-accounts` /
`--no-...` (tri-state; default off), `--strategy {best,consume-first}`, `--dry-run` (decide and report, never switch, never
write state, never release quarantines, never follow logins), `--debug`. CLI values override settings.json (`autoswitch.*`
keys: threshold, intervalSeconds, cooldownSeconds, switchBufferSeconds, hysteresisPct, strategy, includeApiKeyAccounts,
unhealthyTicks, model); overrides are clamped to the same ranges. Refuses to run as root on POSIX outside a container.
- `--once`: one tick; exit code `TickOutcome`: 0 SWITCHED, 1 ERROR, 2 NO_ACTION, 3 BLOCKED (wanted to switch but nothing viable
  / all exhausted). A tick never raises: any exception becomes an `error` event + exit 1.
- loop (default): ticks forever until SIGTERM / `stop()` (exit 0) or Ctrl-C (message, exit 130). Sleeps between ticks (4.7).
  Human mode prints a banner `Auto-switch running: threshold T%, every Ns[ (dry-run)] — Ctrl-C to stop`, then one line per
  event prefixed by `HH:MM:SS`.
- Startup failure (ClaudeSwitchError): `--json` prints the compact error envelope to stdout, else a red line; exit 1.
- The Shiftbar tray (Windows and the macOS .NET backend) never uses loop mode: it runs
  `auto --once --json --strategy best --threshold T` every tick (360 s timeout, to cover the random switch buffer up to 300 s)
  and reads the exit code and events. It forces `best` regardless of the saved strategy (consume-first moves while the login
  still has room and fights the tray's own line) and forces the threshold from the tray's own setting. The tray surfaces:
  `switch` (not dry-run) notice from/to; `account-quarantined` (email + reason); `no-switch` reason `no-viable-target` (it
  explains that a pinned terminal holds the target); `error` message; `all-exhausted` earliestResetAt. It ignores
  `poll`/`sleep`/other `no-switch` reasons.
- macOS: the Apple Silicon app (shiftbar_mac) sets `hosts_auto_switch`, so the .NET backend owns auto-switch through
  `auto --once`; the in-process engine thread of the older menubar is not started. The in-process engine (menubar/TUI) is
  the same engine class driven by `run_loop`, with events delivered to a callback; it notifies on `switch` (non dry-run),
  `account-quarantined`, `all-exhausted`, `config-warning`. The LaunchAgent (`com.cswap.menubar`) only relaunches the menu bar
  app; it contains no switching logic.
- Provider engines have their own, simpler `<provider> auto` (1.8, 4.9).

### 4.2 Collaborators the engine needs from the switcher (the internal contract; see section 5)
current slot of the live login (None if none or unmanaged); `has_live_login`; list of switchable slots in sequence order (has
usable stored backups, not disabled); slot email, kind (`api_key`|`oauth`), identity (uuid/org), live-session PIDs for a slot;
store-backed usage entries per account with optional fetch set and `scheduled` flag; `switch_to(slot, json_output=True)`;
`consume_backup_grant` (refresh a stored credential under the per-slot consume gate); `read_account_credentials`;
`follow_logins()` (keeps a default login and its live window in step; called at the start of every non-dry-run tick;
failures are swallowed with a warning log); `follows_logins()` (False on macOS); `set_poll_policy_inputs(threshold, models)`;
`backup_dir`; `backfill_account_uuid`.

### 4.3 Per-tick decision (strategy `best`, the tray's path)
Definitions. `headroom(a) = 100 - max pct over the relevant windows` (5h, 7d, plus named scoped windows); None when the
decision value is not a dict (unknown / sentinel). `utilization = 100 - headroom`. `line` = threshold (default 90).
`hysteresis` = 10. "At limit" = headroom <= 0.
1. Read persisted state (4.5); on non-dry-run release quarantines whose credential was replaced (emit
   `account-unquarantined`). Quarantine set = keys of `state.quarantine`.
2. No active managed account: emit `poll` (active null, empty maps). If a live login exists but is unmanaged -> `no-switch`
   `unmanaged-active-account` (never act: a switch would overwrite it without a backup); else `no-switch`
   `no-active-account`. Outcome NO_ACTION.
3. Collect usage (4.4), emit `poll`.
4. First tick where every relevant non-API-key slot has readable usage: run the one-shot model-name typo check and emit
   `config-warning` for configured names no account reports. Bare `all` needs no match.
5. Active is an API-key account and `include_api_key_accounts` is off -> `no-switch` `active-api-key` (NO_ACTION).
6. Trigger selection:
   - active headroom known: reset unhealthy counter and idle-hold. If utilization < line: for `best` -> `no-switch`
     `below-threshold` with detail `<util>% < <line>%` (NO_ACTION; both sides formatted with 10 significant digits, e.g.
     85.555555 stays, 99.9 never shown as "100"). Else trigger = `at-limit` if headroom <= 0 else `proactive`.
   - active unknown: if the sentinel is "token expired" (owned by a live Claude Code that will self-heal): enter idle-hold
     (remember start time); while hold age <= 1800 s emit `no-switch` `active-idle` and return NO_ACTION with the SLOW
     cadence (4.7); after 1800 s fall through to unhealthy counting. Otherwise clear the idle-hold. Increment the unhealthy
     counter; below `unhealthyTicks` (default 3) emit `no-switch` `active-usage-unknown` detail `k/N before failover`
     (NO_ACTION). At N: trigger = `failover`.
7. Hand-picked hold: if trigger is not `at-limit` and `state.manualPin == current` -> `no-switch` `manual-pin`
   (NO_ACTION). The pin never holds against `at-limit`; it also blocks `failover` and `proactive`.
8. Cooldown: for `proactive` (and `consume-first`) if now - `state.lastSwitchAt` < `cooldownSeconds` (default 300) ->
   `no-switch` `cooldown` (NO_ACTION). `at-limit` and `failover` ignore cooldown.
9. Candidates = switchable slots except current and quarantined. Split OAuth vs API-key; API-key candidates count only when
   `include_api_key_accounts`, and only as a last resort for non-consume-first triggers. No candidates at all -> `no-switch`
   `no-candidates`, BLOCKED, slow cadence.
10. Rank OAuth candidates (4.4b). If none rank:
    - none of them has known usage -> `no-switch` `no-comparison` (detail `no candidate has readable usage`), BLOCKED;
    - else if every OAuth candidate is known and at limit (headroom <= 0) -> emit `all-exhausted` (earliestResetAt = the
      soonest moment any account becomes usable again, the active included; null if an exhausted account's reset is unknown/past),
      BLOCKED, and the next sleep targets that time (+60 s, bounded);
    - else `no-switch` `no-qualifying-candidate` (a candidate failed the hysteresis/threshold rule or is unreadable), BLOCKED,
      normal cadence.
    If API-key candidates exist and nothing else ranked (and trigger is not consume-first), they become the ordered list.
11. For each ranked target in order (never in dry-run, which emits the `switch` event with `dryRun:true` for the first and
    returns SWITCHED without refreshing anything):
    - "freshen" the target (4.6a): `ok` proceed; `identity-conflict` -> quarantine (reason `identity-conflict`), try next;
      `invalid_grant` -> quarantine (reason `invalid_grant`), next; `transient` -> remember, next; systemic kinds
      (`store-unmirrored`, `invalid_client`, `stash-unreadable`, `consume-busy`, in that precedence order) -> remember the MOST
      actionable one, next; `skip-live-session` (macOS only) -> next.
    - perform the switch (4.6b). A `SwitchError` while the target has a live `cswap run` session (its profile is ahead of the
      backup) skips to the next target; any other SwitchError propagates (tick -> `error` event, exit 1).
12. Nothing performed: if a systemic or transient failure was recorded -> `error` event, `transient:true`, message `could not
    freshen: <fixed sentence for the systemic kind>` or `could not freshen any candidate (network?)`; ERROR. Else `no-switch`
    `no-viable-target`; BLOCKED.

Fixed sentences for systemic kinds (wording free, meaning fixed): store-unmirrored = an environment variable
(`CLAUDE_SECURESTORAGE_CONFIG_DIR`) redirects secure storage, unset it / run from a normal shell; invalid_client = the OAuth
client registration was rejected (systemic, not the account); stash-unreadable = a stashed successor credential is unreadable,
unlock the keychain / fix the file, `cswap unclaimed` inspects it; consume-busy = another cswap surface holds the slot, retries next
pass.

### 4.4 Usage collection and candidate ranking
(a) Collection ("two-phase, O(1) baseline"):
- Phase A (store read, then limited fetch): nominate the ACTIVE slot for fetch when: it was never fetched; or its plan is due;
  or it has no plan and its age >= 180; or it carries a candidate-style plan (interval > 300) while age >= 300 and its
  binding pct < 100 (a role change the engine did not see; overrides the plan); or its plan is overslept. Also nominate ONE
  due candidate (`due_candidate`, stalest first) unless an idle-hold is in force (then nothing but the active is polled).
  Quarantined slots are never nominated. Fetch with `scheduled=true` except in the candidate-style-plan override case.
- Phase B (escalation): if there is at least one candidate and (active unknown and not "token expired") or active utilization
  >= threshold - 15, refetch the active and ALL candidates (the engine must not decide on stale candidate data), EXCEPT a
  candidate that is exhausted by decision-trusted data and carries a plan wider than 600 s into the future (keep its wide
  post-429 plan). The collector still enforces backoff/lease/hold, so "escalation" is best-effort.
- Result: entries per slot, decision values (dict | sentinel | None), headroom per slot. The `poll` event is built from these.
(b) Ranking (`_rank_candidates`), returns ordered OAuth targets: a candidate is skipped if headroom unknown, at limit
(headroom <= 0), or the "no-return" account (4.4c). For trigger `proactive` (and `consume-first`):
- normal case: candidate utilization must be < threshold AND candidate headroom - active headroom >= hysteresis (if active
  headroom is known); order by headroom descending (most room first).
- "every account above threshold" case (active AND every measured candidate at/over the line; requires active headroom
  known and at least one measured candidate): the percentage hysteresis is unmeetable, so rank by RECOVERY: each account's
  binding window (highest pct among relevant windows) and when it resets (None/past = infinity). A candidate is useful by
  recovery when active and best-candidate headroom are both <= 3 points (spent), or the candidate's or the active's binding
  reset is within 4 h; then it must come back at least 300 s sooner than the active. Otherwise (beyond the horizon) rank by
  headroom and require candidate headroom >= 2 * active headroom; a fallback list re-admits spent candidates (active <= 3,
  candidate headroom >= active, sooner by 300 s) only when nothing else qualifies. Sort: recovery group by (reset asc,
  headroom desc), headroom group by (headroom desc, reset asc).
For `at-limit` and `failover`: no threshold/hysteresis gates; any candidate with headroom > 0 qualifies, ordered by headroom
descending.
For `consume-first` (optional strategy): below the line the engine proactively moves to the OAuth account whose 7-day window
resets SOONEST (strictly sooner than the active's; past/unknown reset = unknown = excluded), provided it has headroom and sits
below the threshold; ties order by headroom. It is decided provisionally on the stored snapshot, then re-decided after an
escalated refetch (two-phase commit); a target whose usage is not `fresh` (<= 180 s) is refused with `no-switch`
`stale-usage` (NO_ACTION, retry next tick). With no OAuth peer: `no-switch` `below-threshold` (so exit codes match `best`);
with the active's weekly reset unknown: `reset-unknown`; with nothing sooner/with room: `already-consuming-soonest`.
(c) The "no-return" bar (anti-flap): for `proactive`/`consume-first` triggers only, the account the ENGINE last left
(`state.lastSwitchFrom`, valid only while `state.lastSwitchTo == current`; a record without `lastSwitchTo` keeps the bar) is
excluded from ranking, so the engine never undoes its previous move merely because the active burned down. The bar is
released when that account has demonstrably recovered since departure: headroom now > 2 * active headroom + 3 (or, without
active headroom, above `100 - threshold`), OR headroom >= departure headroom + 3, OR its binding reset is >= 300 s sooner than
at departure; a failover departure (no baseline) releases when the account would itself be a healthy landing (headroom >
`100 - threshold`) or comes back >= 300 s sooner than the active within the 4 h horizon; a state record with no departure
snapshot releases (absence of evidence releases). If the barred ranking is empty AND the account recovered, re-rank without
the bar. `at-limit`/`failover` never honour the bar.
Anti-flap contract to preserve even in a simpler implementation: two accounts hovering at the line must never ping-pong;
a switch only happens to a candidate that is below the line and at least `hysteresis` points better (or, when everything is
at the line, comes back meaningfully sooner); the same two accounts must not trade places on frozen inputs.

### 4.5 State files and the hold
- `<backup_root>/autoswitch_state.json`, lock `<backup_root>/.autoswitch_state.lock`, atomic JSON write, read-modify-write under
  the lock (never while holding another lock):
  `schemaVersion` 1, `quarantine` {slot-string: {`email`, `reason`, `at` ISO-Z, `refreshTokenFingerprint` str|null}},
  `lastSwitchAt` epoch, `lastSwitchTo` slot-string, `lastSwitchFrom` int | null, `leftHeadroom` number|null,
  `leftRecoveryAt` epoch | null (null = unknown/infinite), `leftTrigger` str, `manualPin` slot (int when written by
  `switch_recorded`; compared as strings). Unknown keys must be preserved. Missing/corrupt file reads as `{}`.
- Quarantine release: each real tick re-checks entries; an entry is released (event `account-unquarantined`) when the slot's
  email changed or vanished (`account-replaced`) or the stored credential's refresh-token fingerprint differs from the
  recorded one (`credentials-replaced`). Dry-run never releases. A quarantined slot is never a candidate and never polled.
- `switch_recorded(switcher, run, manual, state_path=None)`: used by every switch made OUTSIDE a tick (CLI `switch`,
  `switch-to`, menu bar, tray). Under the same state lock a tick's switch takes, it records the live slot before and after
  running the switch; if the live slot changed (and is not None) it writes `manualPin = new slot` when `manual` is true,
  else removes `manualPin`. A switch that changes nothing never pins. CLI mapping: `switch` and `switch-to <id>` are
  manual; `switch-to <id> --auto` (the tray's limit-error switch) is NOT manual and clears any pin. Serializing with the tick
  means a tick that decided before the manual switch sees the active changed and drops its move.
- An automatic switch (tick) removes `manualPin`, then records `lastSwitchAt/To/From`, departure snapshot, `leftTrigger`.
- Hand-picked stickiness: `manualPin == current` holds against proactive/consume-first/failover; it ends only when the account
  runs out (at-limit) or when something switches away.
- Disabled accounts are excluded everywhere (not switchable); API-key accounts only as last resort if opted in; the active
  disabled account stays live until the user moves.

### 4.6 Helpers with observable effects
(a) Freshen a target before activating it (only the slot's BACKUP is touched; the live credential belongs to Claude Code):
API-key slots: ok. A slot with live `cswap run` sessions: macOS -> `skip-live-session` (two copies of a rotating token cannot
be kept in step); elsewhere -> ok without refreshing (switching proceeds with a warning; `switch_to` itself refuses if the
profile is ahead). Unreadable stored credentials -> `transient`; no OAuth data -> `invalid_grant`. If the access token expires
within 10 minutes (twice Claude Code's 5-minute buffer) refresh through the consume gate (`consume_backup_grant`): success ->
check the token endpoint's identity against the slot (a different org, or a different account uuid, is `identity-conflict`; an
empty slot uuid is backfilled unless an org conflict exists); `invalid_grant`/`no_refresh_token` -> `invalid_grant`; systemic
kinds pass through; anything else -> `transient`.
(b) Perform: for proactive/consume-first only, wait a random uniform [0, switchBufferSeconds] (skipped for at-limit/failover,
for an at-limit consume-first, and when the setting is 0; interruptible by `stop()`); afterwards re-check: stopped, active
changed, target left rotation/quarantined, or target no longer freshens -> `no-switch` `decision-changed` (detail names why);
consume-first target no longer fresh -> `stale-usage`. Then under the state lock: re-check cooldown (`cooldown`), re-check the
active slot is still the one decided from (`decision-changed`), call `switch_to(target, json_output=True)`; if the result
says not switched -> `no-switch` `already-active` (detail = the result's reason); else write the state (4.5) and emit
`switch` with the result's `from`/`to`/`warnings`; SWITCHED.
(c) After any successful switch the switcher re-plans the new active slot's poll (3.8) — not the engine.

### 4.7 Loop timing (`run_loop`)
Delay after a tick: base interval I (default 60). BLOCKED with a known reset target: `clamp(until - now, I, 600)`;
BLOCKED and "static" (no candidates, truly exhausted, reset unknown): `max(I, 300)`; BLOCKED on something that may resolve
any tick (hysteresis, unreadable): normal. NO_ACTION during idle-hold: `max(I, 300)`. Otherwise `I * (0.9 + 0.2*rand)` and then
SHORTENED (never lengthened) to the active slot's stored `nextPollAt` but never below 60 s (so urgent plans are honoured).
When the delay exceeds 1.5 * I emit `sleep`. The wait is interruptible by `stop()` (exits 0 at the next top of loop; engines are
single-use) and `wake()` (tick now). `apply_threshold(pct)` swaps the threshold for the next tick and updates the poll-policy
inputs (used by the TUI; models are fixed at construction). A failing tick never kills the loop. Engine construction pins the
threshold/model inputs into the switcher's poll planner so cadence follows the CLI-merged settings.

### 4.8 Event/human rendering
`human()` lines (loop mode, not JSON): `poll` -> `Account-N (email): X% used (switch at T%) | others: #n: 5h 12% · 7d 40%, ...`
(`? (error)` for unknown); `switch` -> `Switched Account-A -> Account-B (email) (trigger)` or `[dry-run] would switch ...`;
`no-switch` -> `no switch: reason (detail)`; `account-quarantined` -> `Account-N (email) quarantined: reason. Log in with it and
run 'cswap --add-account --slot N' to recover.`; `account-unquarantined` -> `... back in rotation (reason)`; `all-exhausted`
-> `all accounts exhausted; earliest reset X` / `...; no reset time known`; `sleep`; `error: msg (will retry)`;
`warning: msg`. Colours: switch accent, error/quarantine yellow, poll/no-switch/sleep dim. The wording is free; the JSON is the
contract.

### 4.9 Provider `auto` rule (providers/_auto.py is ours and stays; included because it shares events and settings)
Pure decision over a provider's own `list` rows: active peak = highest `pct` among `fiveHour`, `sevenDay`, `scoped[]` (only for
`usageStatus == "ok"`; else unknown). Unknown -> `usage-unknown`; peak < threshold -> `below-threshold`; hand pin on the
active and peak < 100 -> `manual-pin`; else the target is the non-active, non-disabled, non-held-by-a-live-`run`, readable
account with peak < threshold - hysteresis, lowest peak first (tie: lower number); trigger `at-limit` at peak >= 100, else
`threshold`; none -> `all-exhausted` with `earliestResetAt` = soonest of the latest reset among windows at/over
(threshold - hysteresis) across active and others. State `<store_dir>/auto.json` `{"disabled":[n],"manualPin":n}`. A provider
`switch` by hand sets `manualPin`; an automatic switch clears it; `remove` forgets the slot. Threshold/hysteresis default from
`load_settings(get_backup_root())` (`threshold`, `hysteresis_pct`).

---------------------------------------------------------------------------------------------------------------------------

## 5. Internal API used outside these files

Names the new code must keep (callers in parentheses). Signatures are the observable ones.

`json_output`
- `SCHEMA_VERSION` = 1 (providers/*, _auto, handoff, transplant, transfer as JSON_SCHEMA_VERSION, autoswitch).
- `error_envelope(exc) -> dict` (cli, providers/*, _auto, handoff, transplant).
- `usage_to_json(usage: dict, fetched_at: float | None = None) -> dict` (codex, grok, antigravity — WITHOUT fetched_at; switcher).
- `usage_from_json(obj) -> dict` (transfer.import_usage); raises ValueError.
- `usage_fields(entry: dict|str|None, fetched_at=None) -> (status_str, usage|None)` (switcher; tests/test_api_key_accounts).
- `account_row(number, email, org_name, org_uuid, active, usage_entry, *, usage_fetched_at, usage_age_s, last_good_usage,
  last_error, backoff_until, alias="", disabled=False, login_expires_at=None) -> dict` (switcher list).
- `account_ref(number|None, email) -> {"number","email"}` (switcher, autoswitch state shapes).
- `usage_freshness_fields`, `last_good_usage_fields`, `usage_failure_fields` (switcher status; `last_good_usage_fields`
  returns {} unless usage is a dict AND fetched_at is not None).
- Sentinel constants as the exact strings: USAGE_NO_CREDENTIALS "no credentials", USAGE_TOKEN_EXPIRED "token expired",
  USAGE_API_KEY "api key", USAGE_KEYCHAIN_UNAVAILABLE "keychain unavailable", USAGE_RELOGIN_REQUIRED "re-login needed",
  USAGE_FOREIGN_CREDENTIAL "foreign credential" (switcher, autoswitch, snapshot_source, tui widgets, tests).
- Quirk to keep: `account_row` computes `isOrganization` from organizationUuid truthiness.

`poll_policy` (providers use `pacer()`; tests/conftest and provider tests monkeypatch module attributes)
- `pacer() -> Callable[[], None]`; `usage_gap()`; constants `USAGE_GAP_S` (tuple, empty tuple disables gaps), `JITTER_FRAC`,
  `USAGE_SPREAD_MAX_S`, `SERVE_TTL_S` (re-exported by usage_store; tui/data reads `usage_store.SERVE_TTL_S`).
- `plan_after_fetch(...)` (switcher `_plans_after_fetch`), `binding_pct`, `limiting_reset_ts`, `earliest_future_reset_ts`,
  `parse_reset_ts` (usage_store, autoswitch aliases), constants listed in 2.8, `EXHAUSTED_INTERVAL_S` (autoswitch MAX_SLEEP).
- Tests set `poll_policy.random.uniform` and `poll_policy.time.sleep`: the module must `import random, time` and call them via
  the module attribute at call time.

`usage_store`
- `UsageStore(cache_dir: Path, clock=time.time)` with attributes `.path`, `.clock` (the auto tests and test_dock_engine replace
  `.clock` and also swap `switcher._usage_store`); methods `entries(identities, models=())`, `reserve(...)`, `claim(...)`,
  `record(outcomes, identities, claims=None, plans=None) -> set`, `adopt(readings, identities, hold_s=None) -> set`,
  `set_poll_plan(plans, identities)`, `clear_dead_token(nums, identities)`. `identities` = `{slot_str: (email, org_uuid)}`.
- `FetchRecord(usage=None, error=None, retry_after_s=None, sentinel=None, struck_fp=None, rejected_fp=None)`;
  `UsageEntry(...)` constructible with keyword subsets (tests build `UsageEntry(last_good=..., fetched_at=..., age_s=...)`,
  `UsageEntry(sentinel=...)`, `UsageEntry()`); `with_sentinel(entry, sentinel)`; `due_candidate(candidates, entries, now)`;
  `plan_oversleeps_interval(entry, now)`; constants `STALE_OK_S`, `SERVE_TTL_S`, `TRUST_MAX_AGE_S`, `CLAIM_TTL_S`,
  `AUTH_DEAD_STRIKES`, `PERMANENT_AUTH_ERRORS`, `SCHEMA_VERSION` (=2) (switcher, models.py, tui/data, tui/widgets, tests).
- test_dock_engine's TestForcedRefresh: records a success with `FetchRecord(usage=...)`, sets a plan, then asserts that with
  `switcher.force_usage_refresh = True` a stale (>180 s, plan not due) idle slot IS fetched but a 60 s-old one is NOT.
  The attribute name `force_usage_refresh` on the switcher is part of the contract (cli sets it from `--refresh`).

`snapshot_source`
- `SnapshotSource(switcher)`; `.take(*, full=False, store_only=False) -> AccountsSnapshot`; `account_identity(acc) ->
  (email, org_uuid, kind)`. Callers: menubar, tui/data, tui/app. `take` runs `accounts_snapshot(fetch=None)` (or `fetch=set()`
  when `store_only`); `full` has no effect (kept for API stability); the store paces the network. It keeps the previous
  snapshot and reconciles per account (same identity only): if the new reading is OLDER than the previous one (or lost its
  fetch time) keep the previous usage with `age_s` recomputed against the new snapshot's `taken_at`; else if the previous had
  the "token expired" sentinel and the fetch time did not advance and the new one has no sentinel, carry the sentinel
  forward (so a transient clear does not flicker). Thread-safe; blocking, so call from a worker thread. If no TUI/menubar
  survives the rewrite this module can go (see 6).
- Models used: `AccountsSnapshot(active_number, accounts tuple, taken_at)`, `AccountSnapshot(number str, email, org_name,
  org_uuid, is_active, kind, switchable, usage: UsageEntry, alias, disabled)`.

`autoswitch`
- `AutoSwitchEngine(switcher, settings: AutoSwitchSettings, on_event, *, dry_run=False, state_path=None, clock=time.time)`;
  `.tick() -> TickOutcome`, `.run_loop() -> int`, `.stop()`, `.wake()`, `.apply_threshold(pct)`, `.state_path`, `.settings`;
  `TickOutcome` enum (SWITCHED 0, ERROR 1, NO_ACTION 2, BLOCKED 3; `.value` is the exit code); event classes with `.kind`,
  `.to_json()`, `.human()`, `.ts` (PollEvent, SwitchEvent, NoSwitchEvent, QuarantineEvent, UnquarantineEvent, AllExhaustedEvent,
  SleepEvent, ErrorEvent, ConfigWarningEvent; base `AutoSwitchEvent`); `switch_recorded(...)` (cli switch/switch-to, menubar);
  `STATE_FILENAME`, `MANUAL_PIN`, `pct_label`. Callers: cli (`auto`, `switch`), menubar, tui/autoview. `AutoSwitchSettings`
  and `load_settings`/`merged_with_cli` live in settings.py.
- tests/test_follow_logins_race.py imports `EngineHarness` from tests/test_autoswitch.py (an upstream test file being
  replaced). The harness contract it needs: `EngineHarness(temp_home)`; `.seed(num, email, expires_at=None)` writes a managed
  slot (backup credentials + config + sequence entry with uuid `uuid-N`); `.make_live(email, num)` writes the live
  `.credentials.json`/`.claude.json`; `.switcher`; `.active_number()`; it forces the file backend with a patched
  `Path.home()`. Recreate it in the new test_autoswitch (or move it to conftest) or that ours-test breaks.
- Test knobs the harness uses: `switcher.usage_entries_by_account` patched to return hand-built `UsageEntry` objects;
  `switcher._usage_store.clock` replaced with a fake clock; engine `clock=` injected; `RecordingWait` stands in for the stop-event
  wait.

`pace`
- `compute_pace`, `projected_exhaustion_ts`, `will_last_to_reset`, `PaceResult`, constants (`WEEKLY_PERIOD_S`,
  `SUPPRESS_AFTER_RESET_S`, `AHEAD_THRESHOLD_PCT`); used by json_output, menubar, tui/widgets (the `(ahead)` marker).

Switcher entry points the payloads hang on (not in scope to re-specify, but they define call shapes): `list_accounts(
show_token_status=False, json_output=False, fetch=None) -> dict|None`; `status(json_output=False)`; `switch(strategy=None,
json_output=False, models=(), model_source=None)`; `switch_to(identifier, json_output=False, force=False, exclusive=False,
protect_live_default=False)`; `usage_entries_by_account(fetch=None, *, scheduled=False)`; `accounts_snapshot(fetch=None)`;
`current_account_number()`; `switchable_account_numbers()`; `set_poll_policy_inputs`; `force_usage_refresh`; `_usage_store`.
Provider modules need only `main(argv)`, `cmd_list(refresh) -> dict`, `cmd_switch(n) -> dict`, `store_dir() -> Path`.

Cross-boundary facts the C# side hard-codes (`Engine.cs`): `list --json [--refresh]` (all 4 providers via a provider word
prefix), `switch N --json`, `switch --strategy best --json`, `switch N --json --auto [--exclusive]` (`--exclusive` on macOS
only; refuses an account a `cswap run` window holds), `import-usage -` (30 s timeout, ungated), `stats-sync --json`,
`auto --once --json --strategy best --threshold T`, `<provider> auto --json --threshold T [--hysteresis H]`,
`<provider> stops --json --since EPOCH`, `config --json`. Threshold is formatted with up to one decimal, invariant culture.
The tray treats `list --refresh` as "someone is looking: re-read readings older than the engine's 3-minute floor".

---------------------------------------------------------------------------------------------------------------------------

## 6. Drop list (with evidence) and recommendations

Drop or simplify:
- `SnapshotSource` reconciliation and the whole `snapshot_source` module IF the TUI and the upstream menubar are dropped:
  its only callers are tui/data, tui/app, menubar (all in the replace list). The Shiftbar tray/Mac app read `list --json`
  instead. `full=` parameter is documented as having no effect. If the Mac menubar (menubar.py hosts shiftbar_mac) survives,
  keep a thin `take(store_only=...)`.
- Human renderers `human()` for all events beyond a one-line dump: only the loop-mode terminal output uses them; the tray and
  scripts use JSON. Keep one concise line per event.
- `LEGACY_CLAIM_TTL_S` fallback (rows with no `claimUntil`, 10 s lease): additive-schema overlap with ancient collectors; the
  lease field has existed for all shipped builds that write the v2 file. Treat a missing `claimUntil` as unclaimed.
- `ConfigWarningEvent` / `_check_model_names`: the tray ignores `config-warning`; only the old menubar notifies. Keep only if
  `autoswitch.model` is kept (settings and `switch --model` still use it). The `switch --model` inert-name warning in
  `switch` JSON `warnings` is the same idea.
- The elaborate no-return-bar release machinery (`_left_account_recovered`, leftHeadroom/leftRecoveryAt/leftTrigger, ratio +
  spent + hysteresis axes): about 700 lines of anti-flap heuristics driven by sweep-found flaps, none of it reachable from the
  tray's stated needs except "do not ping-pong". A lean implementation may replace it with: bar the last-left account for
  proactive moves until it is >= `hysteresis` points better than at departure or the active is at-limit. Keep the on-disk
  `lastSwitch*` keys readable and keep `leftHeadroom`-style keys tolerated/ignored.
- `consume-first` strategy: the tray never selects it (Engine.AutoOnceArgs forces `best`, with a comment explaining why);
  it exists only as an opt-in `autoswitch.strategy` choice (settings spec + test_config_cli list the key). Either keep the
  simple documented behaviour (4.4b) or drop the choice value together with its ~1000 lines (two-phase commit, `stale-usage`,
  `reset-unknown`, `already-consuming-soonest`). Decide with the settings owner; `strategy` must still accept `best`.
- `--debug`, `--include-api-key-accounts` flags on `auto`: no caller in the tray or tests; settings keys cover them. Low value.
- Idle-hold "slow crawl" and `IDLE_HOLD_MAX_S`: keep behaviour but it can be a single timestamp comparison.
- `lockstepUsageWarnings`/`duplicateAccountWarnings`/`unclaimedCredentials` JSON keys: no consumer in dock/ or macos/ (grep
  clean); they are diagnostic only. Keep `duplicateAccountWarnings` cheaply if the check is easy; `lockstepUsageWarnings` is a
  heuristic tied to issue #117 and can go. Both are additive so dropping is schema-safe.
- Upstream issue-number rationale blocks and sweep narratives in comments: do not carry over.
- `SnapshotSource.account_identity` single definition: only matters while two consumers must agree.

Keep (consumed):
- All `list`/`status`/`switch` fields in 1.3-1.5 (Models.cs, AccountRow, Summary, SwitchLine, QuotaAlerts, AutoPrime read them);
  pace fields (Summary.cs uses `aheadOfPace`, `willLastToReset`, `projectedExhaustionAt`); `usageFetchedAt` (AutoPrime,
  SwitchLine); `loginExpiresAt` (AccountRow "login expires" note); `usageError`; `lastGood*`; `disabled`; `alias`;
  `organizationUuid` (tray's limit report round-trips it into `import-usage`).
- Event kinds `switch`, `no-switch` (reason `no-viable-target` is special-cased by the tray), `account-quarantined`,
  `all-exhausted`, `error`; exit codes 0/1/2/3.
- `import-usage` with validation exactly as 2.9; `--hold`; `list --refresh`; `switch --auto`/`--exclusive` flags.
- Store file format v2 and its field names (users' existing files; two concurrent processes may share it across an upgrade).

---------------------------------------------------------------------------------------------------------------------------

## 7. Test scenarios worth keeping (one-liners)

json_output
- A usage dict round-trips to camelCase keys with raw `resetsAt` preserved and countdown/clock recomputed from it, not from the cached strings.
- Missing/unparseable `resets_at` falls back to cached strings; no `resets_at` and no cache -> no countdown/clock keys.
- Spend used/limit are cents/100, with resets-derived strings; scoped windows carry `name` and pace fields; `fiveHour` never gets pace fields.
- Pace fields appear only when `fetched_at` is given and the cycle is > 24 h old; none within the suppression window.
- `usage_fields` maps each sentinel (incl. API key, keychain, relogin, foreign credential, unknown strings) and `None` to the right status.
- `account_row` includes `alias`/`disabled`/`loginExpiresAt` only when set and never emits `disabled:false`.
- An `unavailable` row carries `usageError` (+ `usageRetryAt` only during live backoff); explained statuses never repeat an old error.
- Stale beyond 5 minutes without extended trust reports `unavailable` plus `lastGood*` fields, not `ok` with old numbers.
- Empty (no sequence file) list prints an empty accounts list and never prompts; status covers no-active, unmanaged, managed (+ alias, + last-good).
- Switch no-ops report `from == to`; unmanaged live account returns `unmanaged-account` without adding it; forced self-activation reports `activated`; ambiguous email in JSON mode raises (envelope), never prompts.
- `usage_from_json` rejects negative/bool/non-finite pct, bad `resetsAt`, missing spend fields, empty scoped name, windowless usage; accepts a window without reset.
- `error_envelope` shape: schemaVersion, error.type = class name, error.message.

pace
- 1 day in: expected ~14.3; exact boundary and < 24 h are suppressed; stale `resets_at` many cycles old still resolves.
- Ahead flag flips at expected + 15; behind pace is false but still returned.
- Projection: linear ETA; pct >= 100 returns fetched_at; pct 0 has no projection; willLast flips exactly at pct == expected; slightly-ahead can be `willLast:false` with no ahead marker.

poll_policy
- First fetch uses defaults (180 active / 300 candidate); unmoved decays x1.5 to the ceiling; movement halves with a 180 floor; sub-1-point wiggle is not movement; unknown pct uses the default.
- Urgent 60 s only for an active account moving inside the 15-point band, never for candidates, never with a recent 429; snaps back to the floor when movement stops.
- Recent 429 floors at 360, grows x1.5 toward 1800, and decays when the window lapses; without recency the narrow ceiling holds.
- Next poll never later than the next reset + 60; at-limit account keeps a bounded 600 s probe but is pulled to an imminent reset; past/missing resets are ignored.
- Jitter stays within +/-10%; the pacer sleeps a fresh 2-7 s gap before every call but the first and stops sleeping after 30 s total.
- Budget invariants: sustained floor and urgent episodes stay under the hourly cap; edge backoff probes slower than capacity frees.

usage_store
- Success resets failures/backoff/strikes; failure never touches lastGood/fetchedAt; backoff curve 30,60,... capped 600; Retry-After 0 floors at 300 on 429 only; Retry-After + 900 margin capped at 4500 (429) / 3600 (others); max(asked, base).
- Fenced record: a late writer with a replaced claim or identity is ignored; unfenced record defers to a live lease but not an expired one.
- `reserve` eligibility matrix: quarantine, backoff, hold, live lease each block; on-demand needs stale AND poll-due; auto mode takes due-or-stale; `--refresh` ignores a future plan but not the 180 s TTL.
- Two collectors racing reserve: exactly one wins the slot.
- Identity guard: a row for another (email, org) is invisible and replaced on write; legacy/other-schema file reads as empty.
- Trust: 5-minute decision window; deliberate staleness extends to 3600; a 429-stale reading is trusted until the soonest relevant reset or 7200 s; past soonest reset is untrusted; scoped models count only when named.
- Dead token: one `invalid_grant` quarantines; replaced credential (different fingerprint) heals; `clear_dead_token` resets; success resets.
- `adopt`: newer wins, older is kept; hold = min(now+hold, stored+3600, earliest reset incl. scoped); hold 0 lifts, None leaves; held slot skipped by reserve and due_candidate; fetch state untouched.
- `due_candidate`: stalest first, never-seen first, skips sentinel/quarantined/backoff/held/not-yet-due, overslept plan counts as due.
- Overslept-plan repair: a plan parked days ahead with a short learned interval is refetched.

import-usage (transfer)
- Matches by (email, org); skips non-ok and unmanaged; rejects wrong schemaVersion, missing/negative/bool age, duplicate slot; validates every row before writing any; prints the Done summary; `--hold` only with import-usage.

autoswitch
- Below threshold -> `no-switch below-threshold` with detail strings; at threshold with a healthy candidate >= hysteresis better -> switch trigger `proactive`; at 100% -> `at-limit`.
- Candidate must itself sit below the threshold and beat the active by hysteresis; two accounts hovering at the line never switch (no ping-pong over many frozen ticks).
- Burn-down walk: active burning, peer frozen -> never returns to the account just left unless it recovered; at-limit always escapes.
- Unknown active usage counts unhealthy ticks (`k/N`), fails over at N; "token expired" active holds idle up to 30 min then counts.
- Hand-picked pin: held against proactive and failover, released at-limit; automatic switch clears it; `switch_recorded` pins only on a real change; `--auto` clears.
- Cooldown blocks proactive only; at-limit and failover bypass it; random buffer applies only to proactive/consume-first and is skipped when already at limit.
- Decision changed during the buffer (user switched, target quarantined/disabled, stop) -> `decision-changed`, no switch.
- Quarantine lifecycle: dead refresh (`invalid_grant`) and identity conflict quarantine and skip to the next candidate; quarantine releases when the credential fingerprint changes or the slot is replaced; dry-run never writes or releases.
- All exhausted: `all-exhausted` with earliest reset = latest reset per account among its >=100% windows, min across accounts; unknown reset -> null and bounded cadence; BLOCKED exit 3.
- Escalation: within 15 points of the line (or active unknown) all candidates are refetched before deciding; below it only the active plus one due candidate; exhausted candidates with wide plans are not hammered.
- Model-aware: `autoswitch.model` folds named scoped windows into headroom, reset math and scheduling; unknown name warns once; `all` matches every scoped window.
- API-key accounts: active API-key -> `active-api-key`; as targets only when opted in and only as last resort.
- Systemic refresh failures report the most actionable cause (store-unmirrored > invalid_client > stash-unreadable > consume-busy); transient -> `error` "could not freshen any candidate (network?)", exit 1.
- Live-session candidate: macOS skips it (`skip-live-session`); elsewhere proceeds; a SwitchError from a profile ahead of the backup moves to the next candidate.
- Loop: stop() before start exits at once; wake() cuts the sleep; delay shortened to the stored next-poll but not below 60; `sleep` event only when delay > 1.5x interval; threshold session override applies next tick.
- Events: every JSON event carries schemaVersion/event/ts; `number` in quarantine events is a string; `--dry-run` switch event has `dryRun:true`, exit 0 and writes nothing.
- Exit codes: 0/1/2/3 mapping for `--once`; startup ClaudeSwitchError prints the compact envelope in JSON mode and exits 1.

provider auto (tests/test_provider_auto.py, keep as is)
- Stays while the active has room; leaves at the line for the most-room account that sits hysteresis below it; excluded/unread/held-by-run accounts are never chosen; hand-picked stays until 100%; automatic switch ends the hold; dry-run exits 2 with `dryRun`; failures exit 3 with `{"event":"error","message":"OSError: ..."}`; disable marks list rows and remove forgets.
