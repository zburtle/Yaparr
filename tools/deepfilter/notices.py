"""Writes THIRD-PARTY-NOTICES-DeepFilterNet.txt: the license of every Rust package inside the DeepFilterNet3 libraries, from the packages cargo has fetched.
Run in this folder after a build:  python notices.py"""
import collections, glob, json, os, re, subprocess

seen, packages = set(), {}
for target in ("x86_64-pc-windows-msvc", "x86_64-unknown-linux-gnu", "aarch64-unknown-linux-gnu", "aarch64-linux-android"):
    data = json.loads(subprocess.run(["cargo", "metadata", "--format-version", "1", "--locked", "--filter-platform", target], capture_output=True, check=True).stdout.decode("utf-8"))
    by_id, nodes = {p["id"]: p for p in data["packages"]}, {n["id"]: n for n in data["resolve"]["nodes"]}
    todo, done = [data["resolve"]["root"]], set()
    while todo:
        at = todo.pop()
        if at in done: continue
        done.add(at)
        packages[at] = by_id[at]
        for d in nodes[at]["deps"]:
            built_in = any(k["kind"] is None for k in d["dep_kinds"])          # not only for building or testing
            macro = any("proc-macro" in t["kind"] for t in by_id[d["pkg"]]["targets"])
            if built_in and not macro: todo.append(d["pkg"])

texts, missing = collections.defaultdict(list), []
for p in sorted(packages.values(), key=lambda p: (p["name"], p["version"])):
    if p["name"] == "yaparr_deepfilter": continue
    folder, name = os.path.dirname(p["manifest_path"]), f'{p["name"]} {p["version"]} ({p["license"]})'
    files = [f for f in glob.glob(os.path.join(glob.escape(folder), "*")) + glob.glob(os.path.join(glob.escape(folder), "..", "LICENSE*")) * (p["name"] == "deep_filter")
             if re.match(r"(?i)(licen[sc]e|copying|unlicense|notice|copyright)", os.path.basename(f)) and os.path.isfile(f)]
    # Where a package may be used under MIT, that is the license used, and Apache's long text is not needed.
    mit = [f for f in files if "Permission is hereby granted, free of charge" in open(f, encoding="utf-8", errors="replace").read()]
    chosen = mit or files
    if not chosen: missing.append(name)
    for f in chosen:
        texts[re.sub(r"[ \t]+\n", "\n", open(f, encoding="utf-8", errors="replace").read().replace("\r\n", "\n")).strip()].append(name)

line = "-" * 78
out = ["The DeepFilterNet3 library inside Yaparr (advanced noise suppression) is made of these Rust packages.",
       "DeepFilterNet itself, and its model, are by Hendrik Schröter: https://github.com/Rikorose/DeepFilterNet", ""]
for text, names in sorted(texts.items(), key=lambda t: t[1][0]):
    out += [line, *dict.fromkeys(names), line, "", text, ""]
if missing:
    out += [line, "These name their license but carry no text of it (MIT, or Apache 2.0 at your choice, as named; the texts are above):", *missing, ""]
root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
open(os.path.join(root, "THIRD-PARTY-NOTICES-DeepFilterNet.txt"), "w", encoding="utf-8", newline="\n").write("\n".join(out))
print(len(packages) - 1, "packages,", len(texts), "texts; no text:", missing)
print(collections.Counter(p["license"] for p in packages.values()))
