"""Runs one cswap command on the Python engine for the comparison tests, shut off from the real world:

- the home, and every variable that names one, is the made-up one the caller set;
- urllib goes to the caller's local fake server (the URL becomes http://127.0.0.1:PORT/<scheme>/<host>/<path>);
- the Keychain and the Windows Credential Manager are a JSON file in the made-up folder;
- any attempt to open something of the real profile raises.

Usage: python py_engine.py <args of cswap>          (CSWAP_TEST_* variables: see below)
"""
import json
import os
import sys

_SERVER = os.environ.pop("CSWAP_TEST_SERVER")  # http://127.0.0.1:PORT
_SECRETS = os.environ.pop("CSWAP_TEST_SECRETS")  # the JSON file standing in for the OS credential stores
_REAL = [p for p in os.environ.pop("CSWAP_TEST_FORBIDDEN").split(os.pathsep) if p]
_FORBIDDEN = [os.path.normcase(os.path.abspath(p)) for p in _REAL]


def _audit(event, args):
    if event not in ("open", "os.mkdir", "os.rename", "os.remove", "os.rmdir", "os.listdir", "os.scandir"):
        return
    path = args[0] if args else None
    if not isinstance(path, (str, bytes, os.PathLike)):
        return
    target = os.path.normcase(os.path.abspath(os.fsdecode(path)))
    if any(target == root or target.startswith(root + os.sep) for root in _FORBIDDEN):
        raise RuntimeError(f"the comparison tried to touch the real profile: {target}")


sys.addaudithook(_audit)

import urllib.request  # noqa: E402

_open = urllib.request.OpenerDirector.open


def _redirected(self, fullurl, data=None, *args, **kwargs):
    request = fullurl if isinstance(fullurl, urllib.request.Request) else urllib.request.Request(fullurl, data)
    if not request.full_url.startswith(_SERVER):
        scheme, _, rest = request.full_url.partition("://")
        request.full_url = f"{_SERVER}/{scheme}/{rest}"
    return _open(self, request, data, *args, **kwargs)


urllib.request.OpenerDirector.open = _redirected


def _secrets():
    try:
        with open(_SECRETS, encoding="utf-8") as handle:
            return json.load(handle)
    except FileNotFoundError:
        return {}


def _save(data):
    with open(_SECRETS, "w", encoding="utf-8") as handle:
        json.dump(data, handle)


def _get(service, account):
    return _secrets().get(f"{service}\n{account}")


def _set(service, account, value):
    _save({**_secrets(), f"{service}\n{account}": value})


def _delete(service, account):
    data = _secrets()
    if data.pop(f"{service}\n{account}", None) is not None:
        _save(data)


from claude_swap import macos_keychain  # noqa: E402

macos_keychain.get_password, macos_keychain.set_password, macos_keychain.delete_password = _get, _set, _delete

from claude_swap.providers import _stops, antigravity  # noqa: E402

antigravity._wincred_read = lambda user: _get("wincred", user)
antigravity._wincred_write = lambda user, text: _set("wincred", user, text)
_stops.scan_codex.__defaults__ = (None, _stops.WINDOW_S, lambda: [], 0)  # never list the real processes

from claude_swap import cli  # noqa: E402

sys.argv = ["cswap", *sys.argv[1:]]
sys.exit(cli.main())
