# Spec: session mode, transfer, OAuth (dirty side of the clean-room rewrite)

Sources read: src/claude_swap/{session,transfer,oauth}.py, enroll.py, cli.py (run/enroll/export/import dispatch),
dock/Shiftbar/*.cs call sites, shiftbar_mac.py, transplant.py, and the tests named below. Everything here is behavior,
formats, names and contracts. Examples use synthetic values only. Names in `backticks` are part of the API the new code
must keep unless the Drop list says otherwise.

"Switcher" below means the object other workers own (`ClaudeAccountSwitcher`); section 5.3 lists exactly what session.py
needs from it.

---------------------------------------------------------------------------------------------------------------------

## 1. `cswap run`

### 1.1 Entry and argument forms

- `run` is only recognized as the FIRST argv token (`cswap --debug run 2` is not supported; `cswap run 2 --debug` is).
  It is dispatched before the main parser exists. Not in `_SUBCOMMAND_FLAGS`.
- Form: `cswap run [NUM|EMAIL] [flags] [-- claude-args...]`.
- The first literal `--` splits argv. Everything before it is parsed by the run parser (prog name `cswap run`);
  everything after is forwarded to claude verbatim and in order, untouched (no re-quoting, no filtering). A second `--`
  inside the tail is just part of the tail.
- Flags (all optional):
  - `--no-share`: do not mirror customizations (settings/keybindings/CLAUDE.md/skills/commands/agents) and the user-scope
    MCP servers into the session profile; also removes previously mirrored items (only cswap-managed ones).
  - `--share-history` / `--no-share-history` (BooleanOptionalAction, default off): link `projects/` and `history.jsonl`
    from ~/.claude. Refused on Windows with a SessionError (see 1.5).
  - `--require-session`: refuse the same-account fast path (1.3) instead of running plain claude on the default login.
  - `--restore-rc`: append `--remote-control` to the forwarded args when the profile that will run last used Remote
    Control (see 1.6). The tray (Projects.cs `Launch.Run`, ContinueOn, TrayApp) and the Mac terminal script pass it when
    the "Restore Remote Control" setting is on. It must go BEFORE the `--`.
  - `--debug`: debug logging for the switcher.
- The tray's exact argv shapes (dock/Shiftbar):
  - `run N --require-session -- -p Hi --model haiku ...` (AutoPrime, only when the account is NOT the active one; for the
    active one: `run N -- ...` with no flag). Prime also runs with no API key/token/endpoint/config-dir env from the tray.
  - `run N -- -p --model haiku ...` (SessionTitles title request; prompt on stdin; claude's stdout JSON is parsed by the
    tray, so cswap must print NOTHING to stdout in the headless fast path beyond what it prints today, see 1.3 note).
  - `run [N] [--restore-rc] [-- claude args]` (Projects.Launch.Run, ContinueOn: `run N [--restore-rc] -- --resume <id>
    "<text>" [--remote-control]`). N omitted means "use the directory mapping".
  - TrayApp launches a console running `run N` for the "open terminal as account N" action.
  - macOS terminal scripts end in `exec <argv>` of the Shiftbar app/engine with the same argument shapes.
- Exit behavior: configuration/engine errors print `Error: <message>` to stderr and exit 1; Ctrl+C during setup prints a
  dimmed "Operation cancelled" and exits 130. Never reaches the post-command update check.
- Root guard (non-Windows): refuse to run as root outside a container (`_guard_root`).

### 1.2 Which account, and the mapped-directory lookup

1. With NUM|EMAIL: `resolve_account` gives (slot, email, org uuid). Unknown identifier is AccountNotFound; an email that
   matches several slots is a hard error (no prompt, because the command ends in an exec).
2. Without it: look up the current working directory in the mapping store (`cswap map`): the LONGEST mapped ancestor-or-self
   of cwd wins. The mapping entry carries `email` and `organizationUuid`; the slot is found by (email, org) identity.
   Outcomes:
   - slot found: continue exactly as if that number had been given (all flags honored).
   - mapping exists but its account was removed: print a warning "Mapped account <email> no longer exists - launching the
     default account." then run plain claude (1.4).
   - no mapping: print a dimmed "No account mapped for <cwd> - launching the default account." then plain claude.
3. API-key accounts (stored kind `api_key`) are rejected before anything else with a SessionError telling the user to use
   `cswap --switch-to` instead. Session mode is OAuth-only.
4. `claude` must be on PATH (`shutil.which("claude")`; on Windows this finds `claude.exe` or the `.cmd` shim). Missing is
   a SessionError "'claude' was not found on PATH. Install Claude Code first." This check is first, before account work.

### 1.3 Config dir selection (active vs not active)

Decision order after account resolution:

1. If the environment variable `CLAUDE_CONFIG_DIR` is already set (non-empty): print a warning that it is being
   overridden and DO NOT take the fast path (inside a session terminal "the active account" has no meaning). Go to step 3.
2. Otherwise compare the switcher's current live login `(email, org)` with the requested account:
   - Same account (it is the active default login): FAST PATH. Print dimmed "Account-N (email) is already the active
     default login - launching claude directly." and launch plain claude with the UNMODIFIED environment and the forwarded
     args (plus `--remote-control` if requested and the default config home last used RC). No profile, no copy, no
     scrubbing. With `--require-session` it instead raises SessionError saying the account is the active default login and
     a session would run on it (suggesting switching the default login first). Reason: two copies of one OAuth lineage
     drift when the server rotates refresh tokens.
   - Different account: continue.
3. Session path: any of the five auth-override variables set in the environment (section 2.6) are removed from the child's
   environment and a single warning lists their names ("Ignoring X, Y for this session - ..."). Then ensure the profile
   (section 2.3), print `Launching Account-N (email) [session mode]` (accent/muted colors, stdout), set
   `CLAUDE_CONFIG_DIR` to the profile dir (string form of the path as built, never resolved), and launch claude.
   No other env var is added or removed (in particular `CLAUDE_SECURESTORAGE_CONFIG_DIR` is NOT set).

Note for rewrite: the "Launching" and fast-path lines are printed to stdout BEFORE exec. The title/prime callers take
claude's last `{`-starting stdout line, so those banner lines are harmless, but keep them on stdout/stderr as today (they
are stdout today). If lean, they may move to stderr; the tray does not match on them. Decision left to the rewrite
author; if moved, update test_session expectations.

### 1.4 Plain launch (`exec_default`)

Used when no account is given and the cwd has no usable mapping. Same `claude`-on-PATH check, environment passed through
unmodified (nothing scrubbed), args = forwarded tail with the RC rule applied against `get_claude_config_home()`
(= `CLAUDE_CONFIG_DIR` if set else `~/.claude`).

### 1.5 Process hand-off (exec vs subprocess)

- POSIX/macOS: `os.execvpe(claude, [claude, *args], env)`. cswap's process is replaced; no lock may be held at this point
  (the setup path releases its file lock before returning). Exit code is claude's by construction.
- Windows: stay resident as a thin wrapper: run claude as a child with the prepared env and the console shared, mirror its
  exit code via `sys.exit(rc)`. Ctrl+C is delivered to claude and the wrapper treats it as exit code 130. After the child
  exits, a seal callback runs (section 2.5); a second Ctrl+C during the callback skips it (the next list sweep seals).
  Reason: os.exec* on Windows detaches the console.
- `--share-history` on Windows: SessionError "not supported on Windows yet" (copies would fork history).
- Windows additionally, before setup: sweep-seal every idle profile, then register a run marker (2.5) for this wrapper.
  If setup raises (any BaseException), the callback still runs to drop the marker, then the error propagates.
- After setup on Windows, if `.credentials.json` is missing from the profile (a backup write elsewhere invalidated it
  between setup and launch), run setup once more; if still missing, SessionError "lost its login while starting. Retry."

### 1.6 `--restore-rc` rule

`with_restored_rc(args, config_dir, restore)`: returns args unchanged when `restore` is false or the args already contain
`--remote-control`/`--rc` (or `=`-forms); otherwise, if `last_session_used_remote_control(config_dir, cwd)` is true,
returns args + `["--remote-control"]` (appended at the end of the forwarded list).

`last_session_used_remote_control(config_dir, cwd)`:
- False if `<config_dir>/settings.json` parses as an object with `remoteControlAtStartup` exactly `true` (claude starts RC
  itself). Unparseable/missing settings are ignored (treated as absent).
- Transcript choice: `<config_dir>/projects/<project-dir-name(cwd)>/*.jsonl` newest by mtime; if that folder has none,
  newest `projects/*/*.jsonl` anywhere in the profile. Subagent transcripts (deeper nesting) are not considered.
- `project_dir_name(path)` = absolute path with every char outside `[A-Za-z0-9]` replaced by `-` (must equal claude's
  folder naming; `handoff.project_dir_name` is the sibling implementation used by transplant).
- Scan: read up to 2 MiB from the head and 2 MiB from the tail of that one file (the same window if the file is small);
  a line counts when it contains the bytes `bridge-session` AND parses as a JSON object with `type == "bridge-session"`.
  Malformed lines are skipped. Any OSError gives False.
- Public helper names: `last_session_used_remote_control`, `with_restored_rc`, `project_dir_name`.

---------------------------------------------------------------------------------------------------------------------

## 2. On-disk and Keychain formats

### 2.1 Directory layout

`<backup_dir>` is the switcher's backup root (also holds `sequence.json`, `credentials/`, mappings...).

```
<backup_dir>/sessions/<num>-<slug>/                 session profile = the CLAUDE_CONFIG_DIR given to claude
    .credentials.json         plaintext OAuth credential (seed; claude rotates it in place). Mode 0600 off-Windows.
    .claude.json              claude's own config; carries oauthAccount; merged (never replaced) on re-bootstrap
    .claude.json.lock/        claude's own proper-lockfile directory (cswap takes the same lock when it edits the file)
    settings.json, keybindings.json, CLAUDE.md, skills/, commands/, agents/    mirrored items (2.4)
    projects/, history.jsonl                           per-account, or linked when --share-history (POSIX)
    sessions/<pid>.json, sessions/<pid>.<hash>.key     claude's own live-session records (not ours)
    .cswap-shared.json        manifest of mirrored entries (2.4)
    .cswap-mcp-mirror-v1      empty marker: this profile's mcpServers key is mirror-managed (2.4)
    .cswap-mcp-displaced.json one-time stash of session-local MCP definitions (2.4)
    .cswap-runs/<pid>         Windows run markers (2.5)
<backup_dir>/sessions/.<num>-<slug>.cswap-stale-credentials     stale marker, SIBLING of the profile dir (2.7)
```

Compatibility: the tray computes the same path itself (ResumeStopped.NewProfileDir / ProfileDir enumerates `<N>-*`), reads
`<profile>/sessions/*.json|*.key` and `<profile>/.cswap-runs/*`. These names are a frozen contract with the C# side.

### 2.2 Names

- `slugify_email(email)`: NFC-normalize, then every character that is not an ASCII letter, digit, `.`, `_` or `-` becomes
  `_` (so `+`, `@`, non-ASCII, Windows-forbidden chars all become `_`; one char in, one char out per Unicode scalar).
  Example: `Alice+tag@Example.com` -> `Alice_tag_Example.com`. Need not be injective (the `<num>-` prefix disambiguates).
- `session_dir_for(backup_dir, num, email)` = `<backup_dir>/sessions/<num>-<slug>`. Callers: transplant, switcher
  (via `_session_dir`), tests (test_transplant compares against it; test_session_seal_e2e builds the same path by hand).
- `stale_marker_for(profile)` = `<profile parent>/.<profile dirname>.cswap-stale-credentials`.

### 2.3 Profile bootstrap (seed) and reuse

`setup_session(identifier, share, share_history) -> (profile_dir, num, email)` is the single entry. Order and rules:

1. Resolve account; reject API-key kind; compute the profile dir.
2. `stale` = (a stale marker exists, either location) AND (nothing live in the profile, see 2.5/5.2).
3. Fast reuse (no lock): when not stale and the probe (2.8) says valid (or "unknown" and local artifacts say usable):
   re-sync sharing and return. This is the hot path.
4. Otherwise do ONE pre-lock refresh of the backup credential, but only when: the backup credential has a refresh token
   (or its shape is unknown), the profile is quiescent, and no OTHER live `cswap run` wrapper marker uses the profile.
   The refresh goes through the switcher's consume gate (`consume_backup_grant`), which re-reads the freshest copy, rotates
   via the token endpoint and persists with a compare-and-swap. Outcomes handled:
   - gate error AND a successor credential came back (persist failed): hard SessionError, because bootstrapping would
     seed a spent refresh grant. Two messages: if the gate reports the successor `stashed`, tell the user to retry (next
     run adopts it); if not stashed, say it was neither stored nor stashed, fix the storage failure first, and that
     re-adding is the remedy if the slot strikes (`cswap --add-account --slot N`).
   - gate error with no credential (network-transient): warning "Could not refresh the token for Account-N; continuing
     with the stored credentials." and continue.
   - Setup-token accounts (no refresh token) skip silently.
   This step must never run while the store lock is held (network under a lock is forbidden).
5. Take the store lock with a 30 s timeout (bootstrap includes a probe subprocess, so longer than the default). Under it:
   - re-evaluate the stale marker; if still stale and quiescent: invalidate the profile's credential (switcher hook, 2.7)
     and clear the marker.
   - re-check validity. If valid: when the profile is not on the same credential generation as the backup (fingerprint
     compare; unreadable either side counts as "same") AND the profile is quiescent, re-seed it (a peer may have
     bootstrapped from a pre-rotation backup); then sync sharing and return.
   - If not valid and anything live uses the profile: SessionError "in use by a running Claude Code session and could not
     be verified. Retry after that session exits." (never re-seed or delete under a live claude).
   - Else bootstrap (below), sync sharing, then re-probe:
     - verdict `unknown` + artifacts say usable => treated as valid; `unknown`/`unreachable` otherwise => SessionError
       "could not be verified ... profile is left in place - check that claude is on PATH" (never deletes).
     - `invalid` => if still quiescent delete the profile (Keychain entry first, then rmtree, then clear the stale
       markers); SessionError "failed validation. Log in with that account and re-add it: cswap --add-account --slot N".
6. Lock released before any exec.

Bootstrap (seed) steps, caller holds the store lock:
- On macOS first delete the profile's hashed Keychain entry (claude reads the Keychain BEFORE the plaintext file, so a stale
  entry would shadow the seed). Best-effort; failures ignored.
- Read the backup credential through the switcher's "ex" reader (`(text, unreadable)`). Empty+unreadable (macOS locked
  Keychain) => SessionError saying the backup is unreadable right now, retry from a GUI terminal, do not re-add. Empty
  otherwise => SessionError "has no stored credentials. Re-add with: cswap --add-account --slot N".
- Read the backup config; need its `oauthAccount` or SessionError "has no stored config backup. Re-add ...".
- Create the profile dir (0700 off-Windows). Write `.credentials.json` atomically (temp file in the same dir, replace with
  Windows retry; 0600 off-Windows). Content = the backup credential text byte-for-byte (NOT re-serialized).
- Merge into `.claude.json` (create if missing): set `oauthAccount` to the backup's; set `hasCompletedOnboarding` true;
  set `theme` only if absent, taking the backup config's theme else `"dark"`. All other keys of an existing file survive
  (projects, history, trust). The `theme`+`hasCompletedOnboarding` pair is load-bearing: claude shows onboarding when
  either is missing. Written with the shared atomic JSON writer.
- Deliberate design: the seed is plaintext `.credentials.json` EVERYWHERE including macOS; cswap never writes the hashed
  Keychain item (claude migrates the file into its own hashed item on first write). Keep this.

Cleanup of failed profile: delete the Keychain entry first (name is derived from the path), rmtree ignoring errors, clear
both stale markers.

### 2.4 Sharing (mirror) rules

Mirrored from the DEFAULT profile `~/.claude` (never from `CLAUDE_CONFIG_DIR`, so a nested run does not source from
another session). Idempotent, runs on every launch, lock-free except the MCP write.

- `SHARED_ITEMS` = settings.json, keybindings.json, CLAUDE.md, skills, commands, agents (governed by share / `--no-share`).
- `HISTORY_ITEMS` = projects, history.jsonl (governed by `--share-history`, independent of `--no-share`). Never on Windows
  (the flag is forced off in the sync; links left by a POSIX-to-Windows move are dropped).
- Mechanism: POSIX = symlinks, Windows = real copies re-synced each launch (file copy2 / tree copy). The link target is the
  fully resolved source when the source is itself a symlink (avoids link-to-link, which claude's atomic settings write
  would clobber).
- Manifest `.cswap-shared.json`: `{"items": [<names>], "mode": "symlink"|"copy"}`, indent 2, written atomically (temp file
  prefix `.cswap-shared-`). On read only names from SHARED_ITEMS+HISTORY_ITEMS are honored; unreadable manifest = empty.
- Removal rules: when a flag is off, remove only what the manifest lists. History entries that are real (non-symlink)
  files/dirs are never removed even if the manifest lists them. With no active items, delete the manifest.
- A pre-existing non-managed real file/dir in the profile is never touched (dimmed "Not sharing X: the session profile
  already has its own copy."). An existing symlink at the dest is adopted into the manifest and repointed if needed.
  Source missing => prune our entry. Copy-mode replaces a link left by a previous POSIX profile.
- History preparation (POSIX): if the profile already has real history at the dest, and the profile is quiescent, MERGE it
  into the source: directories merged file-by-file (first writer wins, duplicates dropped), `history.jsonl` merged by
  appending lines not already present; created dirs 0700 at every level, files 0600; then the dest is removed so the link
  can be created. Not quiescent => skip this launch with a dimmed message. A missing source is created empty (dir 0700 /
  file 0600) so there is something to link. Failures log and skip, never abort the launch.
- MCP mirror (`mcpServers` top-level key of `.claude.json`): pure mirror of the default profile's user-scope
  `mcpServers` (read from the default global config path, honoring the `.config.json` legacy-vs-`.claude.json` choice).
  - Source `None` (missing/corrupt/non-object key) => leave the profile alone. Readable file without the key => source is
    `{}` and the key is removed from the profile.
  - Writes happen under claude's own `.claude.json.lock` directory lock (`proper_lockfile`), re-reading both sides inside
    the lock. Steady state (already equal and marker present) takes no lock and writes nothing.
  - First adoption (no marker yet): session-local entries that would be displaced (absent from source or differing) are
    saved ONCE to `.cswap-mcp-displaced.json` as `{"schemaVersion": 1, "mcpServers": {...}}`; an existing valid stash is
    kept (write-once); an invalid squatter (dir, symlink, wrong shape) blocks the reset; stash write failure aborts the
    reset. Prints a dimmed note when the stash is created. Then the marker `.cswap-mcp-mirror-v1` is touched only after a
    successful write.
  - `--no-share` removes the key only if the marker exists (profile adopted mirroring); never-adopted profiles are left
    alone.
  - Fail open: unreadable/malformed config, non-regular-file or symlinked `.claude.json`, non-dict `mcpServers`, lock
    timeout, or OSError => log a warning and skip; never block the launch.
- Folder trust carry-over: for the launch folder (cwd, as claude sees it: `abspath`, NOT resolved), if the default global
  config or any sibling profile's `.claude.json` records `projects[<folder or ancestor>].hasTrustDialogAccepted == true`
  (Windows compares case-insensitively with `\` folded to `/`), set `projects[<folder posix>].hasTrustDialogAccepted = true`
  in the profile's `.claude.json` under the same lock. Skip FIFOs, symlinks (POSIX), already-trusted, malformed. Keys use
  forward slashes. Fail open (claude simply asks).

### 2.5 Windows sealing (plaintext only while a terminal uses the profile)

Goal: the dormant credential lives only in the DPAPI-sealed backup (`<backup_dir>/credentials/.creds-<num>-<email>.enc`,
content prefix `dpapi1:` + base64 DPAPI blob; owned by credentials/dpapi). A profile holds plaintext
`.credentials.json` only between launch and last exit.

- Run marker: `<profile>/.cswap-runs/<wrapper pid>`, ASCII file whose content is the wrapper's process creation time as a
  Windows FILETIME integer (empty string if unknowable). Created under the store lock (30 s timeout) by `_register_run`
  BEFORE `setup_session` so a peer's exit seal cannot take the login from under a starting launch, and so a peer's setup
  skips its pre-launch consume while this one starts.
- Marker liveness: the PID must be alive; if the file holds an integer stamp it must equal the live process's creation
  time (PID recycling => dead); a non-numeric or unreadable stamp counts as live. Dead markers are deleted whenever they
  are scanned. Listing the directory failing raises (not knowing is not "nobody here"). The C# tray reimplements this
  (ResumeStopped.MarkerLive, 2 s tolerance).
- Seal (`_seal_profile`, never raises, all failures logged at debug): 
  1. "adopt" the profile's newer credential into the backup first (`_adopt_session_credential`); result `None` (live
     claude, unreadable record or identity) aborts. `False`/`True` continue.
  2. Under the store lock: abort if any live run marker or any live/unreadable claude record remains.
  3. Compare fingerprints (refresh-token hash) of profile vs backup; abort if either is empty/unreadable or they differ.
  4. If the two JSON objects differ in non-login siblings (MCP/plugin OAuth blobs, refreshed access token): require a
     readable, non-drifted profile identity, and copy the WHOLE profile credential text into the backup first.
  5. Invalidate the profile's credential: delete Keychain entry (macOS no-op elsewhere), unlink `.credentials.json`, clear
     stale markers. History, `.claude.json`, markers dir stay.
- `_seal_after_exit(profile, num, email, org)`: remove this wrapper's marker, then seal. Runs from the wrapper's exit hook.
- `seal_idle_profiles()`: sweep every account in sequence data whose profile has a `.credentials.json`; best-effort,
  silent (stdout must remain pure JSON). Called by `cswap list` on Windows ONLY (before the listing) and at the start of
  every Windows `run`. A window closed with the X button never ran its exit hook; the next `list` poll seals it.
- POSIX/macOS: nothing is sealed or registered (tests assert `posix_registers_nothing`).
- Observable e2e contract (tests/test_session_seal_e2e.py, Windows only): after a normal exit the profile has no
  `.credentials.json` but keeps `.claude.json`; the backup `.enc` holds the rotated tokens; two accounts run concurrently
  in distinct profiles; the same account launched twice shares one profile and seals only after the LAST exit; `list` never
  touches a running session's credential bytes; the active default account takes the fast path (no profile created,
  default login bytes unchanged); a killed wrapper leaves plaintext until a later `list` seals it (a stale record whose
  PID is reused makes the sweep hold off, which is accepted).

### 2.6 Auth-override environment variables

`AUTH_OVERRIDE_ENV_VARS` (public tuple; imported by shiftbar_mac and mirrored by the tray's PrimeUnset), exactly:
`ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `CLAUDE_CODE_OAUTH_TOKEN`, `CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR`,
`CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR`. They make claude skip account OAuth. Removed from: the session launch env (with the
warning above, only for names actually set non-empty) and the auth-status probe env. Not removed on the fast path or in
`exec_default`.

### 2.7 Staleness, invalidation, identity drift

- Stale marker: an empty file. Written by `mark_session_stale(profile) -> bool` (switcher calls it when the backup moves
  under a LIVE profile; it never pulls credentials out from under a running claude). Returns whether it landed (a read-only
  mount can deny it; the caller has no other record). `is_session_stale` reads BOTH the sibling location and the legacy
  child location (`<profile>/.cswap-stale-credentials`, written by older versions; read-only support). `clear_session_stale`
  removes both, each under its own error handling, and returns whether both are gone. Reason for the sibling: the faults the
  fallback exists for (EACCES on the profile dir) would also deny creating a child marker.
- A stale profile is re-bootstrapped on the next `run` only when quiescent; otherwise the marker survives.
- Invalidate (switcher-owned, listed in 5.3): delete the profile Keychain entry, unlink `.credentials.json`, clear markers;
  keeps `.claude.json` and history.
- Identity: `read_session_identity(profile) -> (email, orgUuid or "") | None` from `<profile>/.claude.json` `oauthAccount`
  (`emailAddress`, `organizationUuid`); None on missing dir/file/field or any read/parse error (including bad UTF-8).
  `session_identity_drifted(profile, email, org) -> bool`: True when the profile's email differs, or both orgs are non-empty
  and differ. Unreadable identity is NOT drift (read-side policy: trust the profile). Callers that WRITE the profile's
  credential into the backup must additionally require `read_session_identity` to be non-None.
  Cause of drift: an in-session `/login` to another account re-points the profile.

### 2.8 Validity probe and verdicts

`_session_validity(profile, email, org) -> "valid" | "invalid" | "unknown" | "unreachable"`:
- profile dir missing => invalid.
- Run `<which claude or "claude"> auth status --json` with env = current env minus AUTH_OVERRIDE vars plus
  `CLAUDE_CONFIG_DIR=<profile>`, capture output, timeout 10 s. (On Windows, resolve the `.cmd` shim through `which`.)
  - timeout => unknown; OSError spawning => unreachable; nonzero exit => invalid; stdout not a JSON object => unknown.
  - JSON must have `loggedIn` exactly true, `authMethod == "claude.ai"`, `email == email`, and, only if both `orgId` and the
    expected org are non-empty, equal. Else invalid. Else valid.
- `_is_session_valid`: unknown => decided by local artifacts: "credential material not positively absent" AND "identity not
  drifted". Unreachable => False without consulting artifacts. Callers that DESTROY (cleanup) must use the full verdict,
  never the boolean.
- Credential-material existence test (`_may_have_credential_material`): True if `.credentials.json` is non-empty/readable;
  on macOS also True if any candidate Keychain service returns an item OR the Keychain is unreadable (locked, denied,
  timeout: indeterminate leans present); False only when everything is positively empty (macOS absent = `security` rc 44).

### 2.9 Reading a profile's CURRENT credential (macOS Keychain aware)

- `keychain_service_name(config_dir: str|Path) -> str`: `"Claude Code-credentials-"` + first 8 hex chars of SHA-256 of the
  UTF-8 bytes of NFC-normalized `str(config_dir)`. Hash the EXACT string exported as `CLAUDE_CONFIG_DIR` (no resolve, no
  trailing-slash trimming; accepts `str` so callers holding the raw env value keep it). Known vector is pinned in
  test_session (`keychain_service_name_known_vector`); NFC and NFD spellings hash equal.
- Keychain account name = `macos_keychain.keychain_account_name()` (USER env, else OS user, else fixed fallback).
  Unsuffixed default item: service `Claude Code-credentials` (constant in credentials.py).
- `read_config_dir_credentials(config_dir: str, *, strict_keychain=False, keychain_service=None) -> str | None`:
  - dir missing => None.
  - macOS: candidate services in order = `[keychain_service]` alone when given (the unsuffixed default profile case), else
    the hashed name of the dir string, then, when the profile path is a symlink, the target's hashed name (absolute target:
    as is; relative target: lexical-collapsed spelling when it is a spelling of the link's own directory, then the raw join).
    First non-empty hit wins. Absent (rc 44) falls to the next candidate then to the plaintext file.
  - Keychain unreadable (locked/timeout/denied): non-strict => stop Keychain lookups and fall back to plaintext;
    strict => retry once after 0.3 s then raise `CredentialReadError` (message: unreadable, unlock the Keychain and retry).
    Strict is used by enrollment so a stale seed is never captured against the wrong email.
  - Non-macOS or no Keychain hit: read `<dir>/.credentials.json` as UTF-8; unreadable or undecodable => None.
- `read_session_credentials(profile: Path)` = same with defaults.
- `delete_macos_keychain_entry(profile)`: no-op off macOS; else best-effort `security delete-generic-password` for the
  hashed service + account name; absent counts as success; keychain errors swallowed. Needed before seeding and on
  profile removal, and by shiftbar_mac after the throwaway login dir is enrolled.
- Reasons a profile's rotated credential lives in the Keychain on macOS: once claude writes, it migrates the seed into the
  hashed item and the plaintext may be deleted. Therefore "current credential of a profile" = Keychain-first.

### 2.10 Live-session scanning wrappers

`scan_live_sessions(profile) -> (list[ClaudeSession], unreadable_count)` (empty if dir missing; delegates to
`process_detection.scan_sessions(claude_dir=profile)`); `profile_is_quiescent(profile)` = no live sessions AND zero
unreadable records; `live_run_markers(profile, ignore=None) -> bool` and `live_run_marker_pids(profile, ignore=None) ->
list[int]` (PIDs of live wrappers other than `ignore`; a headless `claude -p` writes no record, so the marker is the only
sign it owns the tokens).

---------------------------------------------------------------------------------------------------------------------

## 3. Export / import archive format (transfer.py, enroll.py)

### 3.1 Commands

- `cswap export PATH|- [--account NUM|EMAIL] [--full]` -> `--export`; `cswap import PATH|- [--force]` -> `--import`;
  `cswap import-usage PATH|- [--hold SECONDS]` -> `--import-usage`; `cswap enroll DIR` (pre-dispatched). All other output
  goes to STDERR so that `-` mode stdout is pure JSON. `export` prints a plain-text-tokens warning to stderr every time.
- The tray calls `import-usage -` (document on stdin, 30 s). Everything else is user/script level, plus enroll below.

### 3.2 Envelope (JSON, indent 2, trailing newline, UTF-8)

```
{
  "version": 1,                       FORMAT_VERSION; import rejects anything else
  "exportedAt": "2026-11-29T10:00:00Z",
  "exportedFrom": "windows|macos|linux|wsl|unknown",
  "swapVersion": "<package version>",
  "encrypted": false,                 import rejects true (user decrypts first; no built-in crypto)
  "activeAccountNumber": 1 | null,    null if that slot is not in the payload
  "accounts": [ { account entry }, ... ]
}
Account entry:
{
  "number": 1,                        positive int (bool and strings rejected)
  "email": "alice@example.com",
  "uuid": "...", "organizationUuid": "...", "organizationName": "...", "added": "<ISO>",
  "credentials": { "claudeAiOauth": {...} }   OAuth: JSON object; API-key account: the raw "sk-ant-..." string
  "config": { "oauthAccount": {...} },        object
  "kind": "api_key"                           only when an API-key account
  "alias": "work"                             only when set
}
```

- Default (slim) export: `config` = only `{"oauthAccount": ...}` (error if the stored config lacks an object oauthAccount);
  `credentials` = only `{"claudeAiOauth": ...}` when that key exists (legacy shapes without it export verbatim); API keys
  export as the stripped raw string with `kind: "api_key"`. `--full` keeps the whole config and the whole credential
  object (same-PC backup). Reason for slim: siblings are MCP/plugin OAuth or device-bound, and config carries source machine
  identity.
- Source of data per account: the active account (match by (email, org) against the live login) reads the LIVE credential
  and live global config (fresher tokens); a missing live credential/config is a hard error. Others read backup credential
  and backup config. Missing data: hard error when the user named the account; otherwise skip with a stderr line
  (`Skipping Account-N (email): ...`). If nothing exportable, error. Account order = ascending slot number.
- File destination: written atomically (mkstemp in the same dir, replace with retry), 0600 on POSIX, never world-readable
  even transiently; destination being a directory is an error; `~` expanded. Success line to stderr: `Exported N account(s)
  to <path>`.

### 3.3 Import

Two passes; nothing is written unless pass 1 accepts every account.

Pass 1 (validation) errors are `TransferError`:
- file missing; invalid JSON; not an object; `version != 1`; `encrypted is True`; `accounts` empty/not a list.
- per account: object; email matches `^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$` (blocks path traversal since email
  and slot flow into backup file names); `number` positive int; `organizationUuid`/`organizationName`/`uuid`/`added`/`alias`
  must be strings or absent/null; alias must pass `normalize_alias` (lowercased, `[a-z0-9_.-]+`, not purely numeric, not
  starting with `-`); `config` must be an object; credentials: API-key shape requires a raw `sk-ant-` value that is not an
  OAuth-token prefix (`looks_like_api_key`), OAuth shape requires an object. Duplicate (email, org) within the file and
  duplicate alias within the file are errors.
- Alias collision with a different local account: warn on stderr and drop the imported alias.
- Normalization: `added` defaults to now; credentials re-serialized as compact `json.dumps(obj)`; config as indent-2 JSON.

Pass 2 (writes), per entry in file order, re-reading the sequence data each time:
- Initialize directories and sequence file first.
- Existing slot found by (email, org): with `--force` => overwrite in place; without force => replace only if the slot's
  identity-matched usage row is quarantined as refresh-token-dead (`_slot_token_dead`, "auto-heal"); otherwise skip with
  `Skipped <email> (already exists, use --force)` (but still remember where the envelope's active account lives).
- New account: keep the exported slot number if free locally, else allocate the next free number.
- Writes: backup credential (through the switcher's credential write, whose chokepoint also invalidates/marks stale the
  slot's session profile), backup config, clear the slot's dead-token strike (identity-guarded), then the account record in
  sequence data `{email, uuid, organizationUuid, organizationName, added, [kind=api_key], [alias]}` plus sequence order,
  `lastUpdated`.
- When overwriting a slot with a live session-mode claude, warn on stderr that the profile keeps pre-import credentials
  until restarted through `cswap run`.
- `--force` on a slot that had a strike: extra lines that the strike was cleared, and a note when the imported credential
  generation (refresh-token fingerprint) equals the generation the strike condemned.
- After the loop: seed `activeAccountNumber` only if the destination had none, using the slot where the envelope's active
  account ended up (not the raw envelope slot). Never changes an existing local active selection.
- Summary stderr line: `Done: X imported, Y overwritten, Z skipped` (+ `, N replaced (dead token)` only when non-zero).
- If any written slot is the current live login, print a note to run `cswap --switch-to <slot> --force` to activate it
  (a plain switch would back the stale live credential over the import).
- Source `-` reads stdin. In-memory `text=` parameter lets enroll pass an envelope without touching disk; the `source`
  string is then ignored (enroll passes a placeholder).

### 3.4 `import-usage`

Input is the document `cswap list --json` prints, filtered by the tray: object with `schemaVersion` equal to
json_output.SCHEMA_VERSION and `accounts: [...]`. Per row: `email` (non-empty str), `organizationUuid` (str, may be
empty); rows whose `usageStatus != "ok"` are skipped; `usageAgeSeconds` finite non-negative number (bool rejected); `usage`
parsed by `json_output.usage_from_json` (fields `fiveHour`, `sevenDay`, `spend`, `scoped[]`, each window `{pct>=0,
resetsAt ISO}`; spend also `used`, `limit`, `currency`; at least one window). Row matched to a slot by (email, org);
unmatched rows skipped; a duplicate matched account is an error. Whole document is validated before the first write.
Handoff: `UsageStore.adopt(readings{slot:(usage, age_s)}, identities{slot:(email,org)}, hold_s=...)` returns the set it
adopted (newer own reading is kept). `--hold` seconds: bounds how long no local collector fetches those accounts;
0 lifts; absent keeps. Stderr lines `Adopted usage for <email> -> slot N` / `Kept slot N's own reading ...` and
`Done: A adopted, K kept, S skipped[; fetching held for up to Ns | ; holds lifted]`.
The tray's limit report (ResumeStopped.LimitReport) is the main producer: one row per refused account with `fiveHour` or
`sevenDay` (or `scoped`) forced to pct 100 and a future `resetsAt`, other windows copied from what it displays.

### 3.5 Enrollment (`enroll.py`, used by Windows tray, macOS app, and e2e)

- `build_envelope(config_dir: Path, slot: int) -> dict`: a one-account export envelope (no `exportedFrom`/`swapVersion`
  keys; `encrypted` false, `activeAccountNumber` null). Credential via `read_config_dir_credentials(str(dir),
  strict_keychain=True)` (imported by NAME into enroll so tests can patch `claude_swap.enroll.read_config_dir_credentials`);
  none => TransferError "no login found in <dir> (did `claude auth login` finish?)". Config path chosen by
  `paths._pick_global_config(dir/.config.json, dir/.claude.json)`; missing => TransferError. Credentials slimmed
  (`_slim_credentials`) and must contain a `claudeAiOauth` object; config slimmed (`_slim_config`); email from
  `oauthAccount.emailAddress` (missing => error). Entry fields from `oauthAccount`: `accountUuid`->`uuid`,
  `organizationUuid`, `organizationName`; `added` now.
- `enroll(switcher, config_dir) -> email`: resolves/expands the dir, picks the slot as max existing slot + 1, builds the
  envelope, and calls `import_accounts(..., force=True, text=<json>)` so an existing slot for the same identity is
  overwritten in place (a re-login repairs a dead refresh token) and the active account is not touched. Prints
  `Enrolled <email>` from the CLI. CLI refuses inside a session shell (`_refuse_session_shell`). Caller owns/deletes DIR.
- Names enroll imports from transfer (keep): `FORMAT_VERSION`, `_parse_payload`, `_slim_config`, `_slim_credentials`,
  `import_accounts`. Rename freely only if enroll.py is rewritten in the same change (it is ours; keep its behavior).
- macOS add flow (shiftbar_mac.add_account): `claude auth login` in a temp dir with `CLAUDE_CONFIG_DIR` and
  `CLAUDE_SECURESTORAGE_CONFIG_DIR` both set to it and AUTH_OVERRIDE vars removed, then `enroll`, then always
  `delete_macos_keychain_entry(temp dir)` on darwin. Windows add flow: tray runs the same login with only
  `CLAUDE_CONFIG_DIR`, checks `.credentials.json` exists, then `cswap enroll <dir>` and deletes the dir.

---------------------------------------------------------------------------------------------------------------------

## 4. HTTP contracts (oauth.py) - Anthropic endpoints

All calls are blocking urllib requests on the standard library (no third-party HTTP, honors the process's
HTTP(S)_PROXY env; the e2e test points it at a dead proxy to prove "network down" behavior). Never call while holding a
credential/config lock. Never log tokens; logging uses account NUMBER, not email, in warning lines.

Constants: client id `9d1c250a-e61b-44d9-88ed-5944d1962f5e`; beta header value `oauth-2025-04-20`; expiry buffer 5 minutes;
User-Agent `claude-swap/1.0` (rewrite may keep or rebrand; the server does not validate it today).

### 4.1 Token refresh

- `POST https://platform.claude.com/v1/oauth/token`, headers `Content-Type: application/json`, `User-Agent`, timeout default
  10 s (caller-overridable `timeout_s`).
- Request body JSON: `{"grant_type": "refresh_token", "refresh_token": "<rt>", "client_id": "<client id>"}`.
- Success response fields used: `access_token` (required), `expires_in` seconds (required), `refresh_token` (optional,
  replaces the stored one when present), `scope` (optional space-separated string, becomes the `scopes` list),
  `account` {`uuid`, `email_address`} and `organization` {`uuid`} (optional identity; see below).
- Result credential = the original credential JSON with only the `claudeAiOauth` object's `accessToken`, `expiresAt`
  (= now_ms + expires_in*1000), and optionally `refreshToken`/`scopes` replaced; all other keys (MCP/plugin siblings) and
  other `claudeAiOauth` fields (e.g. `refreshTokenExpiresAt`, `subscriptionType`) preserved; serialized compact.
- `try_refresh_oauth_credentials(credentials: str, timeout_s=10.0) -> RefreshOutcome`:
  - credential not parseable / not an object => `RefreshOutcome(None, "transient")` (a torn read is not a verdict).
  - object without a `claudeAiOauth` dict or without `refreshToken` => `(None, "no_refresh_token")` (permanent).
  - HTTP 400/401/403 whose body is JSON with top-level `error` equal to `invalid_grant` => `(None, "invalid_grant")`
    (lineage dead, permanent); equal to `invalid_client` => `(None, "invalid_client")` (systemic, OUR client id rejected;
    no slot is struck). Verdict reads ONLY the top-level `error` member (not a substring scan, not `error_description`).
  - Every other failure (other 4xx, 5xx, unparseable body, network error, timeout, any exception) => `(None, "transient")`.
  - Success => `RefreshOutcome(<new credential text>, None, token_account)`.
- `RefreshOutcome` frozen dataclass, positional order matters (tests build `RefreshOutcome(creds, None)`):
  `credentials: str|None`, `error: str|None`, `token_account: dict|None = None`, `consumed_fp: str|None = None`,
  `stashed: bool = False`. `consumed_fp`/`stashed` are filled by the switcher's consume gate, not by oauth.
  Error vocabulary: `None`, `invalid_grant`, `invalid_client`, `no_refresh_token`, `transient`, plus gate-only kinds
  `consume-busy`, `stash-unreadable`, `store-unmirrored`, `consume-gate-unpersisted` seen by session.py/usage code.
- `token_account` (from the refresh response, opportunistic): `{"uuid": str, "email": str|None, "organizationUuid":
  str|None}`; present only when `account.uuid` is a non-blank string (stripped); `email` from `account.email_address`;
  org from `organization.uuid`; non-string optionals become None; malformed => None. Never breaks the refresh.
- `refresh_oauth_credentials(credentials) -> str | None`: convenience wrapper returning `.credentials`.

### 4.2 Profile (identity oracle)

- `GET https://api.anthropic.com/api/oauth/profile`, headers `Authorization: Bearer <access token>`,
  `Content-Type: application/json`, `User-Agent`; timeout 5 s.
- Response fields used: `account.uuid` (REQUIRED non-blank string, stripped), `account.email` (optional), `organization.uuid`
  (optional). Returns `{"uuid", "email", "organizationUuid"}` (optionals str-or-None) or `None` on ANY failure: network,
  HTTP error, bad JSON, missing/non-dict `account`, missing/blank/non-string uuid. 401 specifically logs a WARNING to the log
  file ("proceeding without identity") and returns None; everything else logs at debug. Advisory only: callers fail open.
- Note the field name asymmetry: profile uses `account.email`, refresh response uses `account.email_address`.
- Tests monkeypatch `claude_swap.oauth.fetch_oauth_profile` (conftest) so callers must resolve it through the module
  attribute at call time.

### 4.3 Usage

- `GET https://api.anthropic.com/api/oauth/usage`, headers `Authorization: Bearer <access token>`,
  `anthropic-beta: oauth-2025-04-20`, `User-Agent`; timeout 5 s; returns the decoded JSON.
- Response fields consumed (`build_usage_result(data) -> dict | None`; None when nothing usable):
  - `five_hour` and `seven_day`: `{utilization: number (percent 0-100), resets_at: ISO-8601 string|null}` -> result keys
    `five_hour`/`seven_day` = `{pct, [resets_at, countdown, clock]}`. A null/empty window is omitted.
  - `extra_usage`: used only when `is_enabled` is truthy AND `used_credits`, `monthly_limit`, `utilization` are all non-null;
    amounts are in cents: result `spend = {used: used_credits/100, limit: monthly_limit/100, pct: utilization,
    currency: extra_usage.currency or "USD", [resets_at, countdown, clock]}`. Any null (e.g. unlimited) or parse error skips
    only the spend entry.
  - `limits[]`: entries with `scope.model.display_name` (string) and numeric `percent` become `scoped` list items
    `{name, pct, [resets_at, countdown, clock]}`; others skipped; no `scoped` key when empty. (Per-model weekly windows.)
  - `countdown`/`clock` are derived at fetch time by `format_reset(resets_at)`: countdown `"Nd Nh"` / `"Nh Nm"` / `"Nm"`
    (floored, never negative), clock local time `HH:MM` same day else `"Mon D HH:MM"`. `fresh_reset_strings(window)`
    recomputes from `resets_at` at render time, falling back to stored strings when `resets_at` is absent/unparseable.
- Result dict shape is persisted in the usage cache and echoed by `list --json` transforms (json_output): do NOT rename
  keys (`pct`, `resets_at`, `countdown`, `clock`, `used`, `limit`, `currency`, `name`, `five_hour`, `seven_day`, `spend`,
  `scoped`).
- Helpers over that dict: `relevant_windows(usage, models=())` -> list of `(label, pct, resets_at)`: `"5h"` and `"7d"`
  always when present with numeric pct, plus scoped windows whose display name (case-insensitive) is in `models`
  (`"all"` matches every scoped window). `account_headroom(usage, models=())` = `100 - max(pct)` over those windows, `None`
  when there are none (unknown, never auto-skipped).

### 4.4 Fetch-with-refresh orchestration

`try_fetch_usage_for_account(num, email, credentials, is_active, persist_credentials=None, refresh_via=None) ->
UsageOutcome`. `UsageOutcome` frozen dataclass: `usage: dict|None`, `error: str|None = None`, `retry_after_s: float|None =
None`, `struck_fp: str|None = None`.

1. No `claudeAiOauth.accessToken` => `UsageOutcome(None, error="no-access-token")`.
2. Proactive refresh ONLY for INACTIVE accounts (claude owns the active credential): when a refresh token exists and
   `expiresAt` (ms) is within 5 minutes of now or past (non-numeric expiry => not expired). Refresh goes through
   `refresh_via(num, email, snapshot)` when supplied (the switcher's consume gate, which also persists) else a direct
   `try_refresh_oauth_credentials` followed by the `persist_credentials(num, email, text)` callback.
   - success: use the new access token.
   - `invalid_grant` / `no_refresh_token`: STOP, do not hit the usage endpoint; return `UsageOutcome(None, error=<kind>,
     struck_fp=refresh.consumed_fp or fingerprint(credential))`.
   - deterministic refusals `store-unmirrored`, `invalid_client`, `consume-busy`, `stash-unreadable`: STOP with that error
     kind, no strike fingerprint.
   - transient: fall through and try the existing token.
3. Usage GET. On success => `UsageOutcome(build_usage_result(data))` (usage may be None for an empty response).
4. On HTTP 401 for an inactive account with a refresh token: refresh once (same routing as above) and retry the GET once
   with the new access token (missing new token => `refresh-failed`). If the refresh fails: error is the distinct kind for
   `invalid_grant`/`no_refresh_token` (with `struck_fp`) and for the deterministic kinds, else the generic `"refresh-failed"`.
5. Any other failure => `UsageOutcome(None, error=<kind>, retry_after_s=<parsed>)`.
   Active accounts never retry via refresh on 401 (the error kind is returned as is).
- Error kinds from `_classify_usage_error`: `http-<code>` (e.g. `http-429`), `timeout`, `network`, `bad-response` (JSON decode),
  or the exception class name. `Retry-After` is parsed from the header as a float seconds value, clamped at 0; HTTP-date
  forms and garbage are ignored (None).
- Backoff/rate limiting is NOT implemented here: this module only reports `kind` and `retry_after_s`; scheduling lives in
  usage_store/poll_policy (other specs). On `http-429` the warning log line says the usage-endpoint budget was reached and
  that it is backing off; the log line carries `retry-after Ns` when sent.
- Persist failure of a directly refreshed credential: log a warning and also print a stderr warning (never stdout; list
  --json relies on clean stdout) telling the user to re-add the account if the next refresh fails.
- Wrappers kept for callers: `fetch_usage(access_token) -> dict|None` (logs, never raises), `fetch_usage_for_account(...)
  -> dict|None` (= `.usage`), `request_usage_data(access_token)` (raw, raises). Tests and dock tests patch
  `claude_swap.oauth.try_fetch_usage_for_account`, so callers must look it up on the module at call time.

### 4.5 Credential utilities (pure, used everywhere)

- `extract_oauth_data(text) -> dict | None`: the `claudeAiOauth` dict or None (invalid JSON / missing / non-dict).
- `extract_access_token(text) -> str | None`.
- `credential_fingerprint(text) -> str | None`: `None` for empty input; if a non-empty string `refreshToken` exists:
  `"sha256:" + sha256(refresh token utf-8).hexdigest()`; else `"sha256-full:" + sha256(whole text).hexdigest()` (API keys,
  setup tokens). The two prefixes never collide. Stable across access-token rotation. THE generation identity used by
  session seal, adopt, import strike matching, gate CAS.
- `access_token_fingerprint(text) -> str | None`: `"sha256-at:" + sha256(access token)`; None when absent.
- `login_expires_at_iso(text) -> str | None`: `refreshTokenExpiresAt` (epoch ms, positive number, not bool) rendered as
  UTC ISO-8601 with seconds and a trailing `Z`; anything else => None ("unknown", never "now").
- `is_oauth_token_expired(expires_at_ms) -> bool` (False for non-numbers; true inside the 5 min buffer).
- `build_token_status(text) -> str | None` (debug line for `--token-status`): `oauth: unknown expiry, refresh token yes|no`
  or `oauth: fresh|expired, refresh token yes|no, expires <clock> in <countdown>`.
- "Login detection": there is no separate function in oauth.py. Login state comes from `claude auth status --json` (2.8),
  the credential/config readers, and `fetch_oauth_profile`.

---------------------------------------------------------------------------------------------------------------------

## 5. Internal API used outside the three files

### 5.1 From session.py

| Name | Signature | Behavior | Callers |
|---|---|---|---|
| `SessionManager` | `(switcher)`; `.run(identifier, claude_args, share=True, share_history=False, require_session=False, restore_rc=False) -> NoReturn`; `.exec_default(claude_args, restore_rc=False) -> NoReturn`; `.setup_session(identifier, share, share_history=False) -> (Path, num, email)`; `.seal_idle_profiles()` | see 1-2 | cli (run, list on win32); tests |
| `session_dir_for` | `(backup_dir: Path, num: str, email: str) -> Path` | 2.2 | transplant.claude_config_dir, switcher._session_dir, tests |
| `slugify_email` | `(email) -> str` | 2.2 | session_dir_for, test_session_seal_e2e |
| `RUN_MARKERS` | `".cswap-runs"` | marker dir name | test_session_seal_e2e (iterdir for wrapper pid) |
| `AUTH_OVERRIDE_ENV_VARS` | tuple[str] | 2.6 | shiftbar_mac.add_account, session |
| `delete_macos_keychain_entry` | `(profile: Path) -> None` | 2.9 | shiftbar_mac.add_account, switcher (invalidate, delete profile, purge), session |
| `read_config_dir_credentials` | `(config_dir: str, *, strict_keychain=False, keychain_service=None) -> str|None` | 2.9 | enroll (strict), switcher (capture/active read) |
| `read_session_credentials` | `(profile: Path) -> str|None` | 2.9 | switcher (adopt, follow logins, usage, switch guard) |
| `read_session_identity` / `session_identity_drifted` | 2.7 | switcher (many sites), test_follow_logins_race indirectly |
| `is_session_stale` / `clear_session_stale` / `mark_session_stale` | `(profile)->bool` | 2.7 | switcher (_post_backup_write, follow_logins, delete profile), test_follow_logins_race (`is_session_stale(prof.parent)`) |
| `live_run_markers` / `live_run_marker_pids` / `profile_is_quiescent` / `scan_live_sessions` | 2.10 | switcher (_live_session_pids, adopt, remove/purge guards, switch guards) |
| `keychain_service_name` | `(config_dir: str|Path) -> str` | 2.9 | credentials.py (active-store service resolution via CLAUDE_SECURESTORAGE_CONFIG_DIR / CLAUDE_CONFIG_DIR) |
| `project_dir_name`, `last_session_used_remote_control`, `with_restored_rc` | 1.6 | session, tests |

The Keychain resolution in credentials.py (other spec) depends on `keychain_service_name`: `CLAUDE_SECURESTORAGE_CONFIG_DIR`
defined wins over `CLAUDE_CONFIG_DIR`; defined-but-empty selects the unsuffixed default store; a profile equal to the default
home also tries the unsuffixed item.

### 5.2 From oauth.py

Used via `oauth.<name>` attribute access (module attributes are monkeypatched by tests) in: switcher, usage_store,
autoswitch, poll_policy, json_output, tui/data, tests. Names with usage counts of note: `try_refresh_oauth_credentials`,
`try_fetch_usage_for_account`, `credential_fingerprint`, `RefreshOutcome`, `UsageOutcome`, `fetch_oauth_profile`,
`account_headroom`, `extract_oauth_data`, `relevant_windows`, `_classify_usage_error`, `build_token_status`,
`is_oauth_token_expired`, `format_reset`, `extract_access_token`, `refresh_oauth_credentials`, `fetch_usage_for_account`,
`fetch_usage`, `access_token_fingerprint`, `fresh_reset_strings`, `request_usage_data`, `login_expires_at_iso`,
`build_usage_result`, `reset_clock_string`, `_DETERMINISTIC_REFRESH_ERRORS` (tuple of the four gate kinds),
`OAUTH_TOKEN_URL`, `OAUTH_CLIENT_ID`. Tests that patch by dotted string (so the target must remain a module-level attribute
and callers must NOT bind it with `from ... import`): `claude_swap.oauth.try_refresh_oauth_credentials`
(test_follow_logins_race: returns `RefreshOutcome(fresh_json, None)`), `claude_swap.oauth.try_fetch_usage_for_account`
(test_dock_engine: returns `UsageOutcome(None)`), `claude_swap.oauth.fetch_oauth_profile` (conftest autouse: returns None).
Also `oauth.urllib.request.urlopen` is patched by test_oauth (so keep `urllib.request` use inside the module).

### 5.3 What SessionManager requires from the switcher (contract to preserve)

`backup_dir`, `lock_file` (FileLock path), `platform` (Platform enum), `_logger`, `resolve_account(identifier) -> (num,
email, org)`, `_account_kind(num) -> "api_key"|oauth kind`, `_get_current_account() -> (email, org)|None`,
`_get_sequence_data()` (accounts map with `email`, `organizationUuid`), `read_account_credentials(num, email) -> str`,
`read_account_config(num, email) -> str`, `_read_account_credentials_ex(num, email) -> (text, unreadable_bool)`,
`_store._write_account_credentials(num, email, text)` (the pure write that does NOT invalidate the profile),
`_invalidate_session_credentials(num, email)`, `_adopt_session_credential(num, email, org, live=False) -> True|False|None`
(tri-state: True backup advanced; False profile not ahead; None undecidable, nothing written),
`consume_backup_grant(num, email, creds) -> RefreshOutcome`, `slot_for_directory(dir) -> (slot|None, email|None)`,
`follow_logins()` (test_follow_logins_race: returns status dicts `alone|busy|synced`; patches `_live_session_pids`,
`_follow_sync`, `consume_backup_grant`, `_session_dir`), `_session_dir(num, email)`.
Non-switcher collaborators: `process_detection.{ClaudeSession, is_pid_alive, process_created, scan_sessions}`,
`claude_locks.proper_lockfile`, `locking.FileLock(path, timeout=)`, `fsutil.replace_with_retry`,
`settings.atomic_write_json`, `paths.{get_claude_config_home, get_default_global_config_path}`, `printer.{accent, dimmed,
muted, warning}`, exceptions `SessionError`, `CredentialReadError`, `ClaudeCodeLockTimeout`, `macos_keychain.{get_password,
delete_password, keychain_account_name, KEYCHAIN_ERRORS}`.
Import-cycle rule that must survive: session must not import switcher at module level (switcher imports session lazily
inside methods; keep that or the equivalent).

### 5.4 Other callers

- transplant.claude_config_dir(account): uses `resolve_account`, `_get_current_account`, `session_dir_for` to decide which
  config dir `cswap run N` would use (default home when N is the active login and `CLAUDE_CONFIG_DIR` is unset, else the
  session profile). It MUST stay consistent with 1.3; test_transplant pins it.
- enroll / shiftbar_mac: 3.5. shiftbar_mac tests patch `claude_swap.enroll.read_config_dir_credentials` and assert it was
  called with `(str(dir), strict_keychain=True)`; keychain-only enrollment must not require `.credentials.json`.
- providers/*, handoff, stats_merge, dpapi, goblins: no imports from session/transfer/oauth (grep confirmed). Their
  separate HTTP/credential logic is out of this spec.

---------------------------------------------------------------------------------------------------------------------

## 6. Drop list (with evidence)

Everything below is in the three files today and is NOT reachable from the tray, the Mac app, our modules, our tests or a
`cswap --help` command, or serves a dropped platform.

1. Linux/WSL specifics: `Platform.LINUX/WSL/UNKNOWN` tags in `_PLATFORM_TAG` (keep "macos"/"windows" output; import must still
   ACCEPT archives exported from linux/wsl since `exportedFrom` is informational and unvalidated). Test
   `export_macos_keychain_import_linux_files` should become a macOS-to-Windows round trip. Evidence: scope decision in BRIEF.
2. `session.py` docstring-level POSIX-only history details: keep symlink history sharing for macOS only; no Linux branch.
   `--share-history` stays (CLI flag in `--help`), refused on Windows.
3. Legacy child stale-marker WRITER path is already gone (read-only compat). Keep READ of the legacy child marker only if a
   current user could still have one (0.x installs). Decision: keep read, drop nothing else. Evidence: `stale_marker_for`
   comment; no test needs a writer.
4. `keychain_service_name` symlink-target fallbacks (`_keychain_services` relative-target spellings, "lexical vs raw join"):
   exist for a third-party tool leasing profiles via symlinks. Nothing in Shiftbar creates symlinked profile dirs
   (grep of sessions/ in dock and mac: only `<N>-*` real dirs). Drop the relative/lexical spellings; keep at most
   "own name, then absolute symlink target". Drops tests `relative_symlink_target_is_normalised_before_hashing`,
   `lexical_target_naming_another_directory_is_not_consulted`, `raw_joined_target_spelling_still_matches`.
5. oauth.py: `fresh_reset_strings`, `reset_clock_string`, `build_token_status`, `format_reset` are display helpers. KEEP
   `format_reset` (used by `build_usage_result` and `json_output._window_from_json`) and `fresh_reset_strings`
   (json_output/tui). `build_token_status` only serves `list --token-status` (a flag in help): keep only if that flag stays.
   `tui/*` consumers are being rewritten; if the TUI is dropped (`tui`/`watch` verbs exist in `--help`, so they stay),
   nothing else changes here.
6. `refresh_oauth_credentials` and `fetch_usage` / `fetch_usage_for_account` thin wrappers: referenced only by tests
   (7 hits each in test_oauth), no production caller outside oauth.py. Drop and drop their tests, unless the switcher
   rewrite wants them. `request_usage_data` stays (tests patch urlopen through it).
7. `extract_access_token`: 8 hits, mostly tests plus switcher; keep (trivial).
8. Probe-timeout nuance stack (`_may_have_credential_material`, `_artifacts_say_usable`, tri-state verdict) is NOT dead:
   reachable on every Windows/macOS `run` under load (upstream #224/#225). Keep the behavior; the implementation can be
   one function plus one helper.
9. session.py `_probe_env` and the two near-identical env builders collapse to one helper. `_keychain_account_name` wrapper
   function is a pure alias: call `macos_keychain.keychain_account_name` directly.
10. `read_session_credentials` vs `read_config_dir_credentials`: keep both names (switcher/enroll import them), implement one.
11. transfer.py: `_atomic_write_file` duplicates fsutil/settings atomic writers; reuse the shared writer with mode 0600 and
    keep the "never world-readable even transiently" property (test `export_temp_file_never_created_world_readable`).
12. oauth.py `_persist` stderr/log double reporting can shrink to one stderr warning plus one log line; keep the stderr
    (not stdout) rule.
13. Not droppable although they look internal: `RUN_MARKERS`, `slugify_email`, `AUTH_OVERRIDE_ENV_VARS`, `_slim_config`,
    `_slim_credentials`, `_parse_payload`, `FORMAT_VERSION` (enroll/tests/e2e import them), `_DETERMINISTIC_REFRESH_ERRORS`.

---------------------------------------------------------------------------------------------------------------------

## 7. Test scenarios worth keeping (one-liners; all synthetic, no network, patched urlopen/probe)

run / launch
- run with unknown identifier and with an ambiguous email fails with exit 1 and a message; API-key account rejected up front.
- `claude` missing from PATH => SessionError; plain launch also.
- Args after `--` reach claude verbatim and in order; flags before `--` never do.
- Session launch env: `CLAUDE_CONFIG_DIR` = exact profile string, the five override vars absent, other env unchanged, warning names
  only vars actually set.
- Fast path for the active account: env untouched, no profile dir created, banner printed; with `--require-session`, SessionError.
- Preset `CLAUDE_CONFIG_DIR` disables the fast path and warns.
- No account + cwd mapped (including a mapped ancestor) => that slot; mapping to a removed account => warning + plain claude;
  no mapping => plain claude with unmodified env.
- POSIX: execvpe with (bin, [bin, *args], env); Windows: subprocess child, exit code mirrored, 130 on Ctrl+C, exit hook runs
  after claude and after Ctrl+C, hook's second Ctrl+C keeps claude's code.
- `--share-history` rejected on Windows.
- Restore-RC: appended once; not appended when args already contain `--remote-control`/`--rc` forms or settings has
  `remoteControlAtStartup`; transcript selection (cwd project first, else newest anywhere; subagent transcripts ignored; huge
  file read only at head+tail windows; malformed lines skipped; unreadable => no flag); never reads another profile's history;
  applies to fast path and plain launch against the right config dir.

profile lifecycle
- Seed writes credential text byte-for-byte, mode 0600 (POSIX), profile 0700, `.claude.json` has oauthAccount, onboarding flag and
  a theme; re-bootstrap preserves existing `.claude.json` keys.
- Reuse path performs no lock, no refresh, no writes beyond sharing sync.
- Stale marker: honored only when quiescent (re-bootstraps, clears marker), preserved while live; marker lives beside the
  profile dir, legacy child marker still honored; deleting a profile removes both.
- Live profile is never re-seeded or deleted even when the probe says invalid/unknown.
- Probe: valid / wrong email / wrong org / org lenient when either empty / non-zero exit / API-key authMethod / timeout leans valid
  only with credential material and no drift / OSError (unreachable) stays invalid / `.cmd` shim resolved through `which`.
- Failed validation cleans up (Keychain entry first, dir, markers) only when still quiescent.
- Pre-lock refresh: success seeds the rotated generation; transient failure warns and continues; persist failure refuses to
  seed from a spent grant, with different messages for stashed vs not stashed; setup-token accounts skip silently; refresh
  skipped under a live claude or a peer wrapper marker.
- macOS: stale hashed Keychain entry deleted before seeding; Keychain item shadows plaintext on read; absent item falls back
  to the file; strict mode retries once then raises; known SHA-256 vector for `keychain_service_name`; NFC/NFD equal;
  trailing slash preserved in the hash.

sharing
- Mirror only existing sources; idempotent; prune when source vanishes; never touch user-owned entries; `--no-share` removes only
  manifest entries; link target resolved through a symlinked source; Windows copy mode re-syncs; history never linked on Windows.
- History merge: collisions keep the target, history.jsonl merged by unique lines, deferred while live, modes 0700/0600.
- MCP mirror: add/edit/delete propagate; other `.claude.json` keys preserved; first adoption stashes displaced entries once
  (write-once, invalid stash blocks); steady state takes no lock; fail-open on bad source/target/symlink/held lock;
  `--no-share` before adoption leaves data alone, after adoption removes then restores on a share run.
- Folder trust carries from default config or a sibling profile, covers subfolders via ancestors, never rewrites an already
  trusted profile, judged by the unresolved cwd.

sealing (Windows, mostly the existing e2e)
- Normal exit seals and backup holds rotated tokens; concurrent distinct accounts stay apart; same account twice seals after
  the last exit; `list` never touches a running profile; closed window sealed by a later `list`; active account fast path
  leaves default login and creates no profile.
- Unit: marker liveness with recycled PID, dead marker cleanup, own marker not a peer, a live wrapper or live claude blocks the
  seal, identity drift/unreadable backup/unreadable record leave the profile alone, siblings reach the backup before the
  plaintext is deleted, a starting peer suppresses the pre-launch consume, register retry then refusal when the login vanished.

transfer
- Round trip export->import (slim and `--full`), alias round trip and collision, slot reallocation when the exported slot is
  taken, active seeded to the resolved slot, existing active preserved, `--force` overwrite in place, skip without force,
  auto-heal of a dead-token slot, strike lifted on import, stdout pure JSON, stdin import, file mode 0600 never wider, malformed
  later account writes nothing, path-traversal email / bad slot / bad version / encrypted flag / wrong credential types rejected,
  all-accounts export skips broken slots with a stderr line while a named broken account is a hard error, live account
  exported from the live store, API-key account round trip, session profile invalidated on force import, live-session warning.
- import-usage: rows matched by identity, malformed row writes nothing, newer own reading kept, hold/0-hold semantics,
  `usageStatus != ok` skipped, schemaVersion mismatch refused.
- enroll: keychain-only profile enrolls without a plaintext seed; unreadable Keychain refuses even when a stale seed exists;
  overwrites the same identity in place; active account unchanged.

oauth
- Refresh request body exact (grant_type, refresh_token, client_id), no other fields; success rotates access token/expiry/
  optional refresh token/scopes and preserves siblings; classification table: 400/401/403 + top-level `invalid_grant` =>
  permanent, `invalid_client` => systemic, 400 without marker => transient, 5xx with marker text => transient, substring in an
  unrelated envelope => transient, unparseable body => transient, network error => transient, torn/non-dict credential =>
  transient, complete dict without refresh token => `no_refresh_token`.
- Profile: resolves identity, 5 s timeout, 401 warns to log, bad/missing/blank/non-string uuid => None, optional fields
  normalized.
- Usage: build_usage_result for 5h/7d, null `resets_at`, extra_usage complete/unlimited/partial/disabled, `limits[]` scoped
  entries; `relevant_windows`/`account_headroom` with model folding, case-insensitivity, `all`; error classification and
  Retry-After (seconds only, clamped); proactive refresh only for inactive accounts; 401 retry once; active account never
  refreshed; permanent refresh failure skips the usage call and carries `struck_fp`; deterministic gate kinds keep their identity
  on both paths; persist failure warns on stderr.
- Fingerprint: stable across access-token rotation, changes with refresh-token rotation, full-content fallback, empty => None,
  prefixes never collide. `login_expires_at_iso`: ISO-Z for positive epoch ms, None for anything else.

follow-logins interplay (tests/test_follow_logins_race.py, must keep passing; they patch switcher methods)
- A switch landing between read and write never copies the other account's login into the profile.
- A post-refresh write that timed out is healed by the next tick from the backup without a second grant.
- A switch during the refresh grant never writes the new account's login into the default login.
