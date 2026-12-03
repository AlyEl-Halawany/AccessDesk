import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chromium } from 'playwright';

const baseUrl = process.env.ACCESSDESK_URL ?? 'http://127.0.0.1:5173';

test('employee request completes manager and owner approvals', async () => {
  const browser = await chromium.launch({ headless: true });
  const page = await browser.newPage();

  async function login(accountLabel) {
    await page.goto(`${baseUrl}/login`);
    await page.getByRole('button', { name: accountLabel }).click();
    await page.getByRole('button', { name: 'Sign In' }).click();
    await page.waitForURL(`${baseUrl}/`);
  }

  try {
    await login('Employee (Charlie)');
    await page.goto(`${baseUrl}/requests/new`);
    const applicationSelect = page.locator('select').first();
    const applicationOption = applicationSelect.locator('option').filter({ hasText: 'GitHub Enterprise' }).first();
    await applicationSelect.selectOption(await applicationOption.getAttribute('value'));
    await page.locator('textarea').fill(
      'The release team needs repository access to prepare the quarterly deployment.'
    );
    await page.getByRole('button', { name: 'Submit request' }).click();
    await page.getByRole('heading', { name: 'My requests' }).waitFor();
    await page.getByText('quarterly deployment').waitFor();

    await login('Manager (Alice)');
    await page.goto(`${baseUrl}/approvals`);
    const managerCard = page.getByText('quarterly deployment').locator('xpath=../..');
    await managerCard.getByRole('button', { name: 'Approve' }).click();
    await page.getByText('quarterly deployment').waitFor({ state: 'detached' });

    await login('App Owner (Bob)');
    await page.goto(`${baseUrl}/approvals`);
    const ownerCard = page.getByText('quarterly deployment').locator('xpath=../..');
    await ownerCard.getByRole('button', { name: 'Approve' }).click();
    await page.getByText('quarterly deployment').waitFor({ state: 'detached' });

    await login('Employee (Charlie)');
    await page.goto(`${baseUrl}/my-access`);
    await page.getByText('GitHub Enterprise').waitFor();
    assert.equal(await page.getByText('quarterly deployment').count(), 1);
  } finally {
    await browser.close();
  }
});
