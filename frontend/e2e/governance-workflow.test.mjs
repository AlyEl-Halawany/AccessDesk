import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chromium } from 'playwright';

const baseUrl = process.env.ACCESSDESK_URL ?? 'http://127.0.0.1:5173';

test('end-to-end governance: RBAC guard, multi-stage approvals, audit chain verification, and admin views', async () => {
  const browser = await chromium.launch({ headless: true });
  const page = await browser.newPage();
  const uniqueJustification = `E2E quarterly release deployment verification ${Date.now()}.`;

  async function login(accountLabel) {
    await page.goto(`${baseUrl}/login`, { waitUntil: 'networkidle' });
    await page.getByRole('button', { name: accountLabel }).click();
    await page.getByRole('button', { name: 'Sign in' }).click();
    await page.waitForURL(`${baseUrl}/`, { timeout: 15000 });
  }

  try {
    // 1. Employee RBAC guard check + submit request
    await login('Charlie Dev');
    await page.goto(`${baseUrl}/audit-logs`);
    await page.getByText('Access restricted').waitFor();

    await page.goto(`${baseUrl}/requests/new`);
    const applicationSelect = page.locator('select').first();
    const applicationOption = applicationSelect.locator('option').filter({ hasText: 'GitHub Enterprise' }).first();
    await applicationSelect.selectOption(await applicationOption.getAttribute('value'));
    await page.locator('textarea').fill(uniqueJustification);
    await page.getByRole('button', { name: 'Submit request' }).click();
    await page.getByRole('heading', { name: 'My requests' }).waitFor();
    await page.getByText(uniqueJustification).waitFor();

    // 2. Manager approval
    await login('Alice Manager');
    await page.goto(`${baseUrl}/approvals`);
    const managerCard = page.getByText(uniqueJustification).locator('xpath=../..');
    await managerCard.getByRole('button', { name: 'Approve', exact: true }).click();
    await page.getByRole('button', { name: 'Approve request' }).click();
    await page.getByText(uniqueJustification).waitFor({ state: 'detached' });

    // 3. AppOwner approval
    await login('Bob Owner');
    await page.goto(`${baseUrl}/approvals`);
    const ownerCard = page.getByText(uniqueJustification).locator('xpath=../..');
    await ownerCard.getByRole('button', { name: 'Approve', exact: true }).click();
    await page.getByRole('button', { name: 'Approve request' }).click();
    await page.getByText(uniqueJustification).waitFor({ state: 'detached' });

    // 4. SecurityAdmin verifies audit log hash chain, catalog/SoD, and JML console
    await login('Security Admin');
    await page.goto(`${baseUrl}/audit-logs`);
    await page.getByText('Chain intact').waitFor();
    assert.ok((await page.getByText(/Access Request · Approved By Owner/i).count()) >= 1);

    await page.goto(`${baseUrl}/applications`);
    await page.getByRole('heading', { name: 'Applications and policy' }).waitFor();
    await page.getByText('GitHub Enterprise').first().waitFor();

    await page.goto(`${baseUrl}/jml`);
    await page.getByRole('heading', { name: 'Lifecycle' }).waitFor();
    await page.getByText('Charlie Dev', { exact: true }).first().waitFor();
  } finally {
    await browser.close();
  }
});
