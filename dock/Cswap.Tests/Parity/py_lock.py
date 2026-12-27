"""Holds (or tries) a FileLock of the Python engine: py_lock.py <file> hold|try."""
import sys
from pathlib import Path

from claude_swap.locking import FileLock

lock = FileLock(Path(sys.argv[1]), timeout=0)
if sys.argv[2] == "try":
    print("got" if lock.acquire() else "held")
else:
    assert lock.acquire()
    print("holding", flush=True)
    sys.stdin.readline()
    lock.release()
