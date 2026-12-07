#!/usr/bin/env python3
"""Write made-up readings for the console viewer's demo mode (see demo-ssh.ps1):
docs/demo/demo-stream.jsonl (live samples) and docs/demo/demo-history.json."""
import importlib.util, json, os, time
HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("demo_web", os.path.join(HERE, "demo_web.py"))
d = importlib.util.module_from_spec(spec); spec.loader.exec_module(d)
start = time.time()
with open(os.path.join(HERE, "demo-stream.jsonl"), "w") as f:
    for i in range(45):
        d.T0 = start - i * 2.0           # walk the waves forward 2 s per sample
        r = d.live(); r["time"] = int(start) + 2 * i
        f.write(json.dumps(r, separators=(",", ":")) + "\n")
with open(os.path.join(HERE, "demo-history.json"), "w") as f:
    f.write(json.dumps(d.history("24h", 120), separators=(",", ":")) + "\n")
