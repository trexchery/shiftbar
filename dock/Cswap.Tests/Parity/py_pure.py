"""What the Python engine says of texts, for the comparison: reads one JSON object on stdin, writes one."""
import base64
import json
import sys

from claude_swap import link, machines, snapshot, turns

asked = json.load(sys.stdin)
said = {
    "looks": [snapshot.looks_secret(base64.b64decode(data), name) for data, name in asked["looks"]],
    "masked": [turns.masked(c) for c in asked["commands"]],
    "portable": [machines.portable(c) for c in asked["commands"]],
    "names": [[bool(snapshot.PRIVATE_NAME.search(n)), bool(snapshot.SOURCE.search(n)), bool(snapshot.ACTS.search(n)),
               bool(snapshot.SETTINGS.search(n)), bool(snapshot.FIELDS.search(n)), snapshot._gits_own(n)] for n in asked["names"]],
    "near": [link.near(a) for a in asked["near"]],
    "tidy": [link.tidy(t) for t in asked["tidy"]],
    "facts": [machines._facts(t) for t in asked["facts"]],
    "history": [turns.history_key(folder, command) for folder, command in asked["history"]],
    "sign": [link._sign(key, "here", once, port) for key, once, port in asked["sign"]],
    "scripts": [machines.LOAD, machines.LEARN, machines.FIRST, machines.RUN],
    "instructions": [turns.instructions(p) for p in asked["programs"]],
}
json.dump(said, sys.stdout)
