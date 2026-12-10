import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';

const require = createRequire(import.meta.url);
const pwPath = process.env.PW_MODULE_PATH || path.resolve('.test-artifacts/live/pw/node_modules/playwright-core');
const { chromium } = require(pwPath);

const BASE_URL = process.env.JELLYFIN_TEST_URL || 'http://127.0.0.1:18080';
const ADMIN_USER = process.env.JELLYFIN_ADMIN_USER || 'testadmin';
const ADMIN_PASS = process.env.JELLYFIN_ADMIN_PASS;
if (!ADMIN_PASS) throw new Error('JELLYFIN_ADMIN_PASS is required.');
const CHROME_PATH = process.env.CHROME_PATH || (fs.existsSync(path.join(process.env.HOME, '.cache/ms-playwright/chromium-1243/chrome-linux64/chrome')) ? path.join(process.env.HOME, '.cache/ms-playwright/chromium-1243/chrome-linux64/chrome') : chromium.executablePath());
const SCREENSHOT_DIR = process.env.SCREENSHOT_DIR || path.resolve('.test-artifacts/live/screenshots');
const FIXTURE_DIR = process.env.BROWSER_FIXTURE_DIR || path.resolve('.test-artifacts/live/browser-fixtures');

fs.mkdirSync(SCREENSHOT_DIR, { recursive: true });
fs.mkdirSync(FIXTURE_DIR, { recursive: true });

// Create synthetic browser fixtures:
// - 18 MiB movie for desktop reload/resume test (takes 3x 8 MiB chunks)
// - 2 MiB movie for mobile upload test
// - same-size file with an altered middle for resume verification
const desktopMovie = path.join(FIXTURE_DIR, 'Desert.Moon.2025.1080p.WEB-DL.mkv');
const desktopWrong = path.join(FIXTURE_DIR, 'Wrong.File.2025.mkv');
const desktopSubEn = path.join(FIXTURE_DIR, 'Desert.Moon.2025.eng.srt');
const desktopSubAr = path.join(FIXTURE_DIR, 'الصحراء.ar.forced.srt');
const mobileMovie = path.join(FIXTURE_DIR, 'Mobile.Short.2026.mp4');
const mobileSub = path.join(FIXTURE_DIR, 'Mobile.Short.2026.en.hi.srt');

{
  const buf18 = Buffer.alloc(18 * 1024 * 1024, 0x33);
  buf18.write('DESERT_MOON_HEADER', 0);
  fs.writeFileSync(desktopMovie, buf18);

  const wrongBuf = Buffer.from(buf18);
  wrongBuf[9 * 1024 * 1024] ^= 0xff; // identical length, head and tail; altered middle
  fs.writeFileSync(desktopWrong, wrongBuf);

  fs.writeFileSync(desktopSubEn, '1\n00:00:00,100 --> 00:00:01,500\nEnglish line\n');
  fs.writeFileSync(desktopSubAr, '1\n00:00:00,100 --> 00:00:01,500\nسطر عربي\n');

  const buf2 = Buffer.alloc(2 * 1024 * 1024, 0x55);
  fs.writeFileSync(mobileMovie, buf2);
  fs.writeFileSync(mobileSub, '1\n00:00:00,100 --> 00:00:01,500\n[Music]\n');
}

async function loginJellyfin(page) {
  await page.goto(`${BASE_URL}/web/`, { waitUntil: 'networkidle' });
  const manualForm = page.locator('form.manualLoginForm');
  const isHidden = await manualForm.evaluate(el => el.classList.contains('hide')).catch(() => true);
  if (isHidden) {
    const manualBtn = page.locator('button.btnManual');
    if (await manualBtn.isVisible().catch(() => false)) {
      await manualBtn.click();
    }
  }
  await page.locator('#txtManualName').waitFor({ state: 'visible', timeout: 15000 });
  await page.fill('#txtManualName', ADMIN_USER);
  await page.fill('#txtManualPassword', ADMIN_PASS);
  await page.locator('form.manualLoginForm button[type="submit"]').click();
  await page.waitForURL(/#\/home/, { timeout: 20000 });
}

function attachErrorListeners(page, bucket) {
  page.on('pageerror', err => {
    // Jellyfin's React Query cancels requests on Dashboard unmount. Ignore only
    // that named exception with a stack proving its origin; plugin errors still fail.
    if (err.message === 'CancelledError' && /query-core|tanstack|react-query/.test(err.stack || '')) return;
    bucket.push(`pageerror: ${err.stack || err.message}`);
  });
  page.on('console', msg => {
    if (msg.type() !== 'error') {
      return;
    }
    const text = msg.text();
    const isStockNavigationNoise =
      text.includes('favicon')
      || text.includes('[Home] failed to get tab controller')
      || (text.includes('CancelledError') && text.includes('query-core'))
      || (text.includes('ERR_CONNECTION_RESET') && msg.location().url.includes('/Finalise'));
    if (!isStockNavigationNoise) {
      bucket.push(`console.error: ${text}`);
    }
  });
  page.on('response', res => {
    if (res.url().includes('/MediaUpload') && res.status() >= 500) {
      bucket.push(`HTTP ${res.status()} on ${res.url()}`);
    }
  });
}

function assertNoErrors(errors, contextLabel) {
  if (errors.length > 0) {
    throw new Error(`[${contextLabel}] Unexpected browser errors:\n${errors.join('\n')}`);
  }
}

async function main() {
  const browser = await chromium.launch({
    executablePath: CHROME_PATH,
    headless: true,
    args: ['--no-sandbox', '--disable-dev-shm-usage']
  });

  try {
    // ---------------------------------------------------------
    // 1. Desktop (1440x900) Full Workflow + Reload Resume Test
    // ---------------------------------------------------------
    const desktopCtx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
    const page = await desktopCtx.newPage();
    const desktopErrors = [];
    attachErrorListeners(page, desktopErrors);

    await loginJellyfin(page);

    // Navigate to Dashboard and verify Media Upload appears in Dashboard sidebar
    await page.goto(`${BASE_URL}/web/#/dashboard`, { waitUntil: 'networkidle' });
    const navLink = page.locator('a[href*="configurationpage?name=MediaUpload"]').first();
    await navLink.waitFor({ state: 'visible', timeout: 15000 });
    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '01-desktop-dashboard-sidebar.png'), fullPage: false });

    await navLink.click();
    await page.locator('#MediaUploadPage').waitFor({ state: 'visible', timeout: 15000 });
    await page.locator('#muDestinationSelect option').first().waitFor({ state: 'attached', timeout: 15000 });
    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '02-desktop-upload-initial.png'), fullPage: false });

    // Select movie + 2 subtitles
    await page.setInputFiles('#muFileInput', [desktopMovie, desktopSubEn, desktopSubAr]);
    await page.locator('#muReviewSection').waitFor({ state: 'visible', timeout: 10000 });
    await page.waitForFunction(() => {
      const btn = document.querySelector('#muStartUploadBtn');
      const preview = document.querySelector('#muDestinationPreview');
      return btn && !btn.disabled && preview && preview.textContent.includes('Desert Moon (2025)');
    }, { timeout: 15000 });

    const controlsNamed = await page.locator('#muSubtitlesList select').evaluateAll(nodes => nodes.every(n => n.getAttribute('aria-label')));
    if (!controlsNamed) throw new Error('Subtitle language control has no accessible name');
    await page.focus('#muAddSubBtn');
    const [subtitleChooser] = await Promise.all([page.waitForEvent('filechooser'), page.keyboard.press('Enter')]);
    if (await (await subtitleChooser.element()).getAttribute('id') !== 'muSubInput') throw new Error('Keyboard opened wrong file picker');
    await subtitleChooser.setFiles([]);
    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '03-desktop-review-plan.png'), fullPage: true });

    // Intercept chunk 2 briefly so Playwright clicks Pause deterministically mid-upload
    let chunkCount = 0;
    let releaseSecond;
    const secondGate = new Promise(resolve => { releaseSecond = resolve; });
    await page.route('**/MediaUpload/Sessions/*/Files/*', async route => {
      chunkCount++;
      if (chunkCount === 2) {
        await secondGate;
      }
      try {
        await route.continue();
      } catch {
        // Request may have been aborted by Pause/Reload during the delay.
      }
    });

    await page.click('#muStartUploadBtn');
    await page.locator('#muProgressSection').waitFor({ state: 'visible', timeout: 10000 });
    // Wait until chunk 1 commits (~8 MiB / 18 MiB => >40%) then click Pause
    await page.waitForFunction(() => {
      const pct = parseFloat((document.querySelector('#muOverallPct')?.textContent || '0').replace('%', ''));
      return !Number.isNaN(pct) && pct >= 40;
    }, { timeout: 15000 });

    await page.click('#muPauseBtn');

    await page.locator('#muResumeBtn').waitFor({ state: 'visible', timeout: 10000 });
    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '04-desktop-progress-paused.png'), fullPage: false });

    // Unroute before reload/resume
    releaseSecond();
    await page.unrouteAll({ behavior: 'ignoreErrors' });

    // Browser reload mid-upload!
    await page.reload({ waitUntil: 'networkidle' });
    await page.locator('#muResumeSection').waitFor({ state: 'visible', timeout: 15000 }).catch(async err => {
      console.log('RESUME_DEBUG', await page.locator('#muStatusBanner').textContent(), await page.evaluate(async () => {
        const token = window.ApiClient.accessToken();
        return (await fetch(window.ApiClient.getUrl('MediaUpload/Sessions'), {headers: {Authorization: `MediaBrowser Token="${token}"`}})).text();
      }));
      throw err;
    });
    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '05-desktop-reload-resume-banner.png'), fullPage: false });

    // Test wrong file fingerprint rejection
    const [wrongChooser] = await Promise.all([
      page.waitForEvent('filechooser'),
      page.locator('button:has-text("Resume (Select Files)")').first().click()
    ]);
    await wrongChooser.setFiles([desktopWrong, desktopSubEn, desktopSubAr]);
    await page.waitForFunction(() => {
      const b = document.querySelector('#muStatusBanner');
      return b && !b.classList.contains('mu-hidden') && b.textContent.includes('Could not verify local file');
    }, { timeout: 10000 });

    // Now pick the exact original files -> resume & complete!
    const [rightChooser] = await Promise.all([
      page.waitForEvent('filechooser'),
      page.locator('button:has-text("Resume (Select Files)")').first().click()
    ]);
    await rightChooser.setFiles([desktopMovie, desktopSubEn, desktopSubAr]);
    await page.waitForFunction(() => {
      const b = document.querySelector('#muStatusBanner');
      return b && b.classList.contains('mu-banner-success') && b.textContent.includes('Uploaded 3 file(s)');
    }, { timeout: 45000 });

    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '06-desktop-completed.png'), fullPage: false });

    // Visit Settings page and verify layout
    await page.click('#muSettingsLink');
    await page.locator('#MediaUploadSettingsPage').waitFor({ state: 'visible', timeout: 15000 });
    await page.locator('#muLocationsList .mu-loc-row').first().waitFor({ state: 'visible', timeout: 15000 });
    await page.screenshot({ path: path.join(SCREENSHOT_DIR, '07-desktop-settings.png'), fullPage: true });

    assertNoErrors(desktopErrors, 'Desktop');
    await desktopCtx.close();

    // ---------------------------------------------------------
    // 2. Mobile (390x844) Responsive Upload Verification
    // ---------------------------------------------------------
    const mobileCtx = await browser.newContext({
      viewport: { width: 390, height: 844 },
      isMobile: true,
      hasTouch: true
    });
    const mPage = await mobileCtx.newPage();
    const mobileErrors = [];
    attachErrorListeners(mPage, mobileErrors);

    await loginJellyfin(mPage);
    await mPage.goto(`${BASE_URL}/web/#/configurationpage?name=MediaUpload`, { waitUntil: 'networkidle' });
    await mPage.locator('#MediaUploadPage').waitFor({ state: 'visible', timeout: 15000 });
    await mPage.locator('#muDestinationSelect option').first().waitFor({ state: 'attached', timeout: 15000 });

    await mPage.setInputFiles('#muFileInput', [mobileMovie, mobileSub]);
    await mPage.waitForFunction(() => {
      const btn = document.querySelector('#muStartUploadBtn');
      return btn && !btn.disabled;
    }, { timeout: 15000 });

    // Verify no horizontal overflow on 390px viewport
    const overflow = await mPage.evaluate(() => ({
      scrollWidth: document.documentElement.scrollWidth,
      innerWidth: window.innerWidth
    }));
    if (overflow.scrollWidth > overflow.innerWidth + 2) {
      throw new Error(`Mobile horizontal overflow detected: scrollWidth=${overflow.scrollWidth} > innerWidth=${overflow.innerWidth}`);
    }

    await mPage.screenshot({ path: path.join(SCREENSHOT_DIR, '08-mobile-review.png'), fullPage: true });

    let lostFinalResponse = false;
    await mPage.route('**/MediaUpload/Sessions/*/Finalise', async route => {
      const response = await route.fetch();
      if (!response.ok()) throw new Error('Finalisation failed before simulated response loss');
      lostFinalResponse = true;
      await route.abort('connectionreset');
    });
    await mPage.click('#muStartUploadBtn');
    await mPage.waitForFunction(() => {
      const b = document.querySelector('#muStatusBanner');
      return b && b.classList.contains('mu-banner-success') && b.textContent.includes('Uploaded 2 file(s)');
    }, { timeout: 30000 });

    if (!lostFinalResponse) throw new Error('Lost finalisation response was not exercised');
    await mPage.screenshot({ path: path.join(SCREENSHOT_DIR, '09-mobile-completed.png'), fullPage: false });
    assertNoErrors(mobileErrors, 'Mobile');
    await mobileCtx.close();

    console.log('BROWSER_E2E_SUCCESS: Desktop & Mobile workflows, pause/reload/resume, fingerprint check, and screenshots passed.');
  } finally {
    await browser.close();
  }
}

main().catch(err => {
  console.error(err);
  process.exit(1);
});
