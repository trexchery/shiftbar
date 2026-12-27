"""py_engine.py for the comparison of turns, snapshot, machines and link: the other computers are made up.

CSWAP_TEST_SSH: a script that stands in for ssh. Nothing is sent to the local network.
"""
import os
import runpy
import sys

_fake = os.environ.pop("CSWAP_TEST_SSH", None)
from claude_swap import link, machines  # noqa: E402

link._callers = lambda: []
link.addresses = lambda: []
link.computer_name = lambda: "Test computer"


def _ssh_command(host, awake=False):
    if not machines.HOST.fullmatch(host):
        raise ValueError("not a computer's name")
    return [sys.executable, _fake, host]


machines.ssh_command = _ssh_command
runpy.run_path(os.path.join(os.path.dirname(os.path.abspath(__file__)), "py_engine.py"), run_name="__main__")
