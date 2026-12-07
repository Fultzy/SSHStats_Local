// Records a short tour of the web dashboard (demo_web.py --warmup 150 --step 1) to a .webm.
// node docs/demo/capture_web_gif.js http://127.0.0.1:8765 /tmp/rec
const { chromium } = require("playwright");
const [base, dir] = [process.argv[2], process.argv[3]];
(async () => {
  const b = await chromium.launch();
  const ctx = await b.newContext({ viewport: { width: 1400, height: 900 }, timezoneId: "America/Chicago", locale: "en-US",
    recordVideo: { dir, size: { width: 1400, height: 900 } } });
  const p = await ctx.newPage();
  await p.goto(base + "/");
  await p.waitForTimeout(20000);                 // warm-up (trimmed off)
  console.log("TOUR_START", Date.now());
  await p.mouse.move(700, 450);
  await p.waitForTimeout(6000);                  // live overview ticking
  const tabs = async t => { await p.hover(`#tabs button[data-tab="${t}"]`); await p.waitForTimeout(400); await p.click(`#tabs button[data-tab="${t}"]`); };
  await tabs("history"); await p.waitForTimeout(1500);
  const bb = await p.locator("#hc0 .hit").boundingBox();
  for (let k = 0; k <= 30; k++) { await p.mouse.move(bb.x + bb.width * (0.15 + 0.7 * k / 30), bb.y + 80); await p.waitForTimeout(70); }
  await p.waitForTimeout(800);
  for (const s of ["7d", "1h"]) { await p.click(`#spans button[data-span="${s}"]`); await p.waitForTimeout(1800); }
  await p.click(`#spans button[data-span="24h"]`);
  await tabs("instances"); await p.waitForTimeout(3500);
  await tabs("backups"); await p.waitForTimeout(3000);
  await tabs("overview"); await p.waitForTimeout(2500);
  await ctx.close(); await b.close();
})();
