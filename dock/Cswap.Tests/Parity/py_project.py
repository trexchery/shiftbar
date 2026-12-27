"""snapshot.Project on the Python engine: py_project.py <folder> <base> take | <base> back <sent> <result>.

Writes JSON."""
import json
import sys

from claude_swap import snapshot

folder, base, verb = sys.argv[1:4]
try:
    project = snapshot.Project(folder, __import__("pathlib").Path(base))
    if verb == "take":
        commit, tree = project.take()
        print(json.dumps({"key": project.key, "rel": project.rel, "commit": commit, "tree": tree}))
    else:
        written, kept, refused = project.bring_back(sys.argv[4], sys.argv[5])
        print(json.dumps({"written": written, "kept": kept, "refused": refused}))
except snapshot.Stays as why:
    print(json.dumps({"stays": str(why)}))
