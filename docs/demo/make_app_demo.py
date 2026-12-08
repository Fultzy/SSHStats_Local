#!/usr/bin/env python3
"""Write made-up readings for the desktop app's History pictures (Shots.cs):
docs/demo/app/history-<points>.json and docs/demo/app/sample.json.
    python3 docs/demo/make_app_demo.py 500 180
The desktop workflow draws them with ServerPerfApp.exe --render-history."""
import importlib.util, json, os, sys
HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("demo_web", os.path.join(HERE, "demo_web.py"))
d = importlib.util.module_from_spec(spec); spec.loader.exec_module(d)
out = os.path.join(HERE, "app")
os.makedirs(out, exist_ok=True)
for p in [int(x) for x in sys.argv[1:]] or [180]:
    with open(os.path.join(out, "history-%d.json" % p), "w") as f:
        json.dump(d.history("24h", p), f, separators=(",", ":"))
with open(os.path.join(out, "sample.json"), "w") as f:
    json.dump(d.live(), f, separators=(",", ":"))
