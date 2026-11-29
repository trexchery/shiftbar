"""Exception hierarchy. The CLI turns any ClaudeSwitchError into its error envelope."""


class ClaudeSwitchError(Exception):
    """Base class for every expected engine failure."""


class CredentialError(ClaudeSwitchError):
    pass


class CredentialReadError(CredentialError):
    pass


class CredentialWriteError(CredentialError):
    pass


class ConfigError(ClaudeSwitchError):
    pass


class SwitchError(ClaudeSwitchError):
    pass


class SessionError(ClaudeSwitchError):
    pass


class LockError(ClaudeSwitchError):
    pass


class ClaudeCodeLockTimeout(LockError):
    pass


class AccountNotFoundError(ClaudeSwitchError):
    pass


class ValidationError(ClaudeSwitchError):
    pass


class TransferError(ClaudeSwitchError):
    pass
