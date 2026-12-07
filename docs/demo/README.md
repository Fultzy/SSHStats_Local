# Demo data for screenshots

Made-up readings so the README pictures don't show a real server.

- `demo_web.py` serves the web dashboard (`server/web/index.html`) with fake live,
  history and backup data: `python3 docs/demo/demo_web.py --port 8765 --step 1 --warmup 150`,
  then open http://127.0.0.1:8765/ (no password).
- `capture_web.js` and `capture_web_gif.js` take the web screenshots and the tour video
  with Playwright (`node docs/demo/capture_web.js http://127.0.0.1:8765 docs/screenshots`).
  Turn the video into a GIF with ffmpeg.
- `demo-ssh.ps1` runs the console viewer on `demo-stream.jsonl` / `demo-history.json`
  instead of a server: `powershell -ExecutionPolicy Bypass -File docs\demo\demo-ssh.ps1`
  (add `-History` for the history view, in a 171-column window).
  `make_console_demo.py` rewrites those two files.
- The desktop app pictures are from a real server with the address, user name,
  IPs and PC name replaced.
