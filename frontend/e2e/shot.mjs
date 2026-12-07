import { chromium } from 'playwright';

const baseUrl = process.env.ACCESSDESK_URL ?? 'http://127.0.0.1:5173';
const out = process.env.OUT_DIR ?? '/tmp/shots';
const account = process.env.ACCOUNT ?? 'Security Admin';
const routes = (process.env.ROUTES ?? '/').split(',');
const fullPage = process.env.VIEWPORT_ONLY ? false : true;
const width = Number(process.env.WIDTH ?? 1440);
const suffix = process.env.SUFFIX ?? '';

const browser = await chromium.launch({ executablePath: '/usr/bin/google-chrome', headless: true, args: ['--no-sandbox'] });
const page = await browser.newPage({ viewport: { width, height: 1000 }, deviceScaleFactor: 1 });
page.on('pageerror', (e) => console.error('PAGEERROR', e.message));
page.on('console', (m) => { if (m.type() === 'error') console.error('CONSOLE', m.text()); });

try {
  await page.goto(`${baseUrl}/login`, { waitUntil: 'networkidle' });
  if (account !== 'none') {
    await page.getByRole('button', { name: account }).click();
    await page.getByRole('button', { name: /sign in/i }).click();
    await page.waitForURL(`${baseUrl}/`, { timeout: 15000 });
    await page.waitForTimeout(600);
  } else {
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(300);
  }
  for (const route of routes) {
    await page.goto(`${baseUrl}${route}`, { waitUntil: 'networkidle' });
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(400);
    const name = (route === '/' ? 'home' : route.replace(/^\//, '').replace(/\//g, '-')) + suffix;
    await page.screenshot({ path: `${out}/${name}.png`, fullPage });
    const overflow = await page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, client: document.documentElement.clientWidth }));
    console.log('shot', name, await page.title(), 'w', overflow.scroll, '/', overflow.client);
  }
} finally {
  await browser.close();
}
