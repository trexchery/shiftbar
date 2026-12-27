"""Stands in for ssh in the tests: argv[1] is the computer, the script arrives on standard input."""
import sys

host = sys.argv[1]
script = sys.stdin.read()
FACTS = "system Linux x86_64\nname box\nram 5 10\ncores 8\nload 2,00 1 1\ndisk 3 9\n"
if host == "gone":
    print("ssh: connect to host gone port 22: Connection refused", file=sys.stderr)
    sys.exit(255)
if host == "silent":
    sys.exit(255)
if host == "odd":
    print("this is no shell")
elif "uname" in script:
    print(FACTS, end="")
    if "learn_path\n" in script and host != "nogit":
        print("git yes")
