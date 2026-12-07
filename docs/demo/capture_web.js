// Screenshots of the web dashboard served by demo_web.py.
// node docs/demo/capture_web.js http://127.0.0.1:8799 docs/screenshots
const { chromium } = require("playwright");
const [base, out] = [process.argv[2] || "http://127.0.0.1:8765", process.argv[3] || "docs/screenshots"];
(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1400, height: 900 }, deviceScaleFactor: 2,
    timezoneId: "America/Chicago", locale: "en-US", colorScheme: "dark" });
  await p.goto(base + "/");
  await p.waitForTimeout(25000);            // let the live charts fill
  await p.screenshot({ path: out + "/web-overview.png", fullPage: true });
  for (const t of ["history", "instances", "backups"]) {
    await p.setViewportSize({ width: 1400, height: 400 });
    await p.click(`#tabs button[data-tab="${t}"]`);
    await p.waitForTimeout(t === "history" ? 2500 : 1200);
    await p.screenshot({ path: `${out}/web-${t}.png`, fullPage: true });
  }
  await b.close();
})();
