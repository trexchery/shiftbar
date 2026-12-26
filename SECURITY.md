# Security policy

Please report vulnerabilities privately through GitHub:
**Security → Report a vulnerability** on this repository. Don't open a public issue.

Include what you found, how to reproduce it, and what an attacker could do with it.
Never include real access tokens, refresh tokens or credential files. Use made-up values.

In scope: Shiftbar's tray and menu bar apps, the bundled cswap engine, the build pipeline and release artifacts.
Bugs in Claude Code itself belong with Anthropic.

## What Shiftbar keeps, and where

- Account credentials stay on your machine: sealed with DPAPI on Windows, in the Keychain on macOS, and never in Git, logs or CI output.
- There is no telemetry, cloud sync or proxy. The bundled engine's only network calls are each provider's own usage and token requests (for the CLIs you use) and the check for a new release on GitHub. If you add other computers, it also reaches those over your SSH.
- Releases are unsigned (macOS builds are ad hoc signed, not notarized), so Windows and macOS warn on first open. Every Windows release ships a `.sha256` checksum: verify the zip against it before running.
