import { chromium } from 'playwright';
import { mkdir } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

// Captures the screens the README shows. Start the mock API and the dev server first:
//
//   node e2e/mock-api.mjs --port 5201        # the API stand-in the browser tests use
//   npm run dev                              # proxies /api to it
//   npm run capture:screenshots
//
// The screens are captured at 1440x1000. A screen taller than that is captured with the viewport
// grown to its content height instead of with fullPage, because the shell's hint row is fixed to
// the bottom of the viewport: fullPage would paint it across the middle of the image.
const baseUrl = process.env.ACCESSDESK_URL ?? 'http://127.0.0.1:5173';
const outputDir = fileURLToPath(new URL('../docs/screenshots/', import.meta.url));
await mkdir(outputDir, { recursive: true });

const browser = await chromium.launch({ headless: true, executablePath: process.env.ACCESSDESK_CHROME });
const page = await browser.newPage({ viewport: { width: 1440, height: 1000 }, deviceScaleFactor: 1 });
page.on('pageerror', (error) => console.error(`Browser error: ${error.message}`));

async function screenshot(name, extraHeight = 0) {
  await page.evaluate(async () => {
    await document.fonts.ready;
  });
  await page.mouse.move(1439, 999);
  await page.waitForTimeout(900);

  for (let attempt = 0; attempt < 2; attempt += 1) {
    const height = await page.evaluate(() => document.documentElement.scrollHeight);
    if (height <= 1000) break;
    await page.setViewportSize({ width: 1440, height: Math.min(height + extraHeight, 2000) });
    await page.waitForTimeout(300);
  }

  await page.screenshot({ path: `${outputDir}/${name}.png` });
  console.log(`Captured ${name}.png at ${page.url()}`);
  await page.setViewportSize({ width: 1440, height: 1000 });
}

async function login(accountLabel) {
  await page.goto(`${baseUrl}/login`, { waitUntil: 'networkidle' });
  await page.getByRole('button', { name: accountLabel }).click();
  await page.getByRole('button', { name: 'Sign in' }).click();
  await page.waitForURL(`${baseUrl}/`, { timeout: 20000 });
  await page.waitForTimeout(1000);
}

try {
  await page.goto(`${baseUrl}/login`, { waitUntil: 'networkidle' });
  await screenshot('login');

  await login('Charlie Dev');
  await screenshot('dashboard');
  await page.goto(`${baseUrl}/requests/new`, { waitUntil: 'networkidle' });
  const applicationSelect = page.locator('select').first();
  const githubOption = applicationSelect.locator('option').filter({ hasText: 'GitHub Enterprise' }).first();
  const githubApplicationId = await githubOption.getAttribute('value');
  if (!githubApplicationId) throw new Error('GitHub Enterprise was not available in the application list.');
  await applicationSelect.selectOption(githubApplicationId);
  await page.waitForTimeout(300);
  await screenshot('new-request');
  await page.goto(`${baseUrl}/my-access`, { waitUntil: 'networkidle' });
  await screenshot('my-access');

  await login('Alice Manager');
  await page.goto(`${baseUrl}/approvals`, { waitUntil: 'networkidle' });
  await screenshot('approval-inbox');
  await page.goto(`${baseUrl}/reviews`, { waitUntil: 'networkidle' });
  await screenshot('access-reviews');

  await login('Bob Owner');
  await page.goto(`${baseUrl}/approvals`, { waitUntil: 'networkidle' });
  await screenshot('approval-inbox-owner');

  await login('Security Admin');
  await page.goto(`${baseUrl}/audit-logs`, { waitUntil: 'networkidle' });
  await screenshot('audit-log');
  await page.goto(`${baseUrl}/security`, { waitUntil: 'networkidle' });
  // The panel's last line would otherwise sit under the shell's fixed hint row.
  await screenshot('security-queue', 70);
  await page.goto(`${baseUrl}/provisioning`, { waitUntil: 'networkidle' });
  await screenshot('provisioning');
  await page.goto(`${baseUrl}/applications`, { waitUntil: 'networkidle' });
  await screenshot('applications');
  await page.goto(`${baseUrl}/jml`, { waitUntil: 'networkidle' });
  await screenshot('lifecycle');
} finally {
  await browser.close();
}
