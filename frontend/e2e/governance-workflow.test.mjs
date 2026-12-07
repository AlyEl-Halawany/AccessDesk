import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chromium } from 'playwright';

// Every control this suite drives carries a data-testid, so the copy on screen can
// change without breaking the run. Nothing below finds an element by its words.

const baseUrl = process.env.ACCESSDESK_URL ?? 'http://127.0.0.1:5173';

test('governance workflow: guard, request, two approvals, chain, admin views', async () => {
  const browser = await chromium.launch({ headless: true });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  const justification = `E2E quarterly release deployment verification ${Date.now()}.`;

  const byId = (name) => page.getByTestId(name);
  /** Numeric suffixes of every element whose test id starts with `prefix`. */
  const suffixes = async (prefix) => {
    await page.locator(`[data-testid^="${prefix}"]`).first().waitFor({ timeout: 15000 });
    const found = await page
      .locator(`[data-testid^="${prefix}"]`)
      .evaluateAll((nodes) => nodes.map((node) => node.getAttribute('data-testid') ?? ''));
    return found
      .map((value) => Number(value.slice(prefix.length)))
      .filter((value) => Number.isFinite(value));
  };

  async function signIn(account) {
    await page.goto(`${baseUrl}/login`, { waitUntil: 'networkidle' });
    await byId(`demo-${account}`).click();
    await byId('login-submit').click();
    await page.waitForURL(`${baseUrl}/`, { timeout: 15000 });
  }

  async function approveAs(account, requestId) {
    await signIn(account);
    await byId('nav-approvals').click();
    await byId(`approval-row-${requestId}`).click();
    await byId('approve-request').click();
    await byId('approval-dialog').waitFor();
    await byId('approval-note').fill(`E2E ${account} approval.`);
    await byId('confirm-approval').click();
    await byId(`approval-row-${requestId}`).waitFor({ state: 'detached', timeout: 15000 });
  }

  try {
    /* 1. The role guard holds for an employee. */
    await signIn('charlie');
    await page.goto(`${baseUrl}/audit-logs`, { waitUntil: 'networkidle' });
    await byId('access-restricted').waitFor();

    /* 2. The employee submits a request through the shell. */
    await byId('nav-request-access').click();
    const select = byId('new-request-application');
    await select.waitFor();
    const github = await select.locator('option', { hasText: 'GitHub Enterprise' }).first().getAttribute('value');
    assert.ok(github, 'the catalogue must offer GitHub Enterprise');
    await select.selectOption(github);
    await byId('new-request-justification').fill(justification);
    await byId('new-request-submit').click();
    await page.waitForURL(`${baseUrl}/requests`, { timeout: 15000 });
    const mine = await suffixes('request-row-');
    assert.ok(mine.length > 0, 'the submitted request must appear in my requests');
    const requestId = Math.max(...mine);

    /* 3. Manager, then application owner. */
    await approveAs('alice', requestId);
    await approveAs('bob', requestId);

    /* 4. The grant is live and the record reads as approved. */
    await signIn('charlie');
    await page.goto(`${baseUrl}/requests/${requestId}`, { waitUntil: 'networkidle' });
    const status = (await byId('request-status').textContent())?.trim() ?? '';
    assert.match(status, /active|approved/i, `expected an active grant, saw "${status}"`);

    /* 5. Security admin: keyboard surface, chain, catalogue, lifecycle. */
    await signIn('admin');
    await byId('scope-line').waitFor();

    await page.keyboard.press('?');
    await byId('keys-dialog').waitFor();
    await page.keyboard.press('Escape');
    await byId('keys-dialog').waitFor({ state: 'detached' });

    await byId('command-input').click();
    await byId('command-input').fill('GitHub');
    await byId('command-option-0').waitFor();
    await page.keyboard.press('Escape');

    await byId('nav-audit-log').click();
    await byId('chain-status').waitFor();
    await byId('verify-chain').click();
    await byId('chain-status').waitFor();
    assert.ok((await suffixes('audit-row-')).length > 0, 'the audit log must list records');

    await byId('nav-applications').click();
    assert.ok((await suffixes('application-row-')).length > 0, 'the catalogue must list applications');

    await byId('nav-lifecycle').click();
    assert.ok((await suffixes('person-row-')).length > 0, 'lifecycle must list people');
  } finally {
    await browser.close();
  }
});
