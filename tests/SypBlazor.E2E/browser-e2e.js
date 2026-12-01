'use strict';
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

const url = process.argv[2];
const output = process.argv[3];
const fogPath = path.join(output, 'data/source.fog');
const generationPath = path.join(output, 'app/wwwroot/.fog-commit-generation');
const checks = [];
function check(label, condition) {
  assert.ok(condition, label);
  checks.push(label);
  console.log('PASS', label);
}

(async () => {
  let browser, context, page;
  const errors = [];
  try {
    browser = await chromium.connectOverCDP(process.env.CDP_URL || 'http://127.0.0.1:9222');
    context = await browser.newContext({ viewport: { width: 1400, height: 900 } });
    page = await context.newPage();
    page.on('pageerror', error => errors.push(error.message));

    let response = await page.goto(url + '/index/e2e-alice');
    await page.getByText('E2E Alice', { exact: true }).first().waitFor();
    check('anonymous record display', response.status() === 200 &&
      await page.getByText('ред.', { exact: true }).count() === 0);
    await page.screenshot({ path: path.join(output, 'anonymous.png'), fullPage: true });

    await page.goto(url + '/login');
    await page.locator('input[placeholder="User Name"]').fill('e2e-operator');
    await page.locator('input[placeholder="Password"]').fill('browser-e2e-only');
    await page.getByRole('button', { name: 'Submit' }).click();
    await page.getByText('user=e2e-operator').waitFor();
    check('login and editor availability', await page.getByText('ред.', { exact: true }).count() === 1);

    await page.getByText('ред.', { exact: true }).click();
    await page.locator('tr:has(> td:first-child:text-is("имя")) input[type=text]')
      .fill('E2E Alice Browser Edited');
    await page.locator('tr:has(> td:first-child:text-is("описание")) textarea')
      .fill('SavedDescriptionFromE2E');
    await page.getByRole('button', { name: 'ok', exact: true }).click();
    await page.getByText('E2E Alice Browser Edited', { exact: true }).first().waitFor();
    const saved = fs.readFileSync(fogPath, 'utf8');
    check('edit persists in Fog and preserves RDF reference',
      saved.includes('E2E Alice Browser Edited') &&
      saved.includes('SavedDescriptionFromE2E') &&
      saved.includes('rdf:resource="e2e-bob"'));
    await page.reload();
    await page.getByText('E2E Alice Browser Edited', { exact: true }).first().waitFor();
    check('changes survive browser reload', (await page.locator('body').innerText())
      .includes('SavedDescriptionFromE2E'));
    await page.screenshot({ path: path.join(output, 'saved.png'), fullPage: true });

    const search = page.locator('input:not([type])').first();
    await page.locator('select').first().selectOption('http://fogid.net/o/person');
    await search.fill('E2E Alice Browser Edited');
    await search.press('Tab');
    await page.locator('a[href="javascript:void(0)"]')
      .filter({ hasText: 'E2E Alice Browser Edited' }).first().waitFor();
    check('search results are interactive', true);

    await page.goto(url + '/index/e2e-bob');
    await page.getByText('ред.', { exact: true }).waitFor();
    await page.waitForTimeout(300);
    await page.getByText('ред.', { exact: true }).click();
    await page.locator('tr:has(> td:first-child:text-is("имя")) input[type=text]')
      .fill('Unsaved Bob Should Not Appear');
    await page.getByRole('button', { name: 'cancel', exact: true }).click();
    check('cancel leaves Fog unchanged',
      !fs.readFileSync(fogPath, 'utf8').includes('Unsaved Bob Should Not Appear'));

    await page.locator('select').first().selectOption('http://fogid.net/o/person');
    const previousNewLinks = await page.getByText('нов.', { exact: true }).count();
    const newSearch = page.locator('input:not([type])').first();
    await newSearch.fill('Created From E2E Browser');
    await newSearch.press('Tab');
    await page.waitForFunction(expected =>
      [...document.querySelectorAll('a')].filter(a => a.textContent?.trim() === 'нов.').length > expected,
      previousNewLinks, { timeout: 12000 });
    await page.getByText('нов.', { exact: true }).first().click();
    await page.waitForURL(/\/index\/e2e-\d+$/, { timeout: 12000 });
    check('new entity persists and opens',
      fs.readFileSync(fogPath, 'utf8').includes('Created From E2E Browser'));

    await page.goto(url + '/index/e2e-bob');
    await page.getByText('ред.', { exact: true }).waitFor();
    await page.waitForTimeout(300);
    await page.getByText('ред.', { exact: true }).click();
    await page.locator('tr:has(> td:first-child:text-is("имя")) input[type=text]')
      .fill('Conflict Must Not Be Saved');
    const before = fs.readFileSync(fogPath, 'utf8');
    fs.writeFileSync(generationPath, 'e2e-external-generation');
    await page.getByRole('button', { name: 'ok', exact: true }).click();
    await page.locator('[role=alert]').waitFor({ timeout: 10000 });
    const message = await page.locator('[role=alert]').first().innerText();
    const body = await page.locator('body').innerText();
    check('stale-write conflict is explained without losing the Blazor circuit',
      message.includes('Данные изменены') &&
      !body.includes('An unhandled exception') &&
      fs.readFileSync(fogPath, 'utf8') === before &&
      await page.getByRole('button', { name: 'ok', exact: true }).count() === 1);
    await page.screenshot({ path: path.join(output, 'conflict.png'), fullPage: true });
    check('no unhandled browser page errors', errors.length === 0);
    fs.writeFileSync(path.join(output, 'results.json'),
      JSON.stringify({ result: 'PASS', checks, pageErrors: errors }, null, 2));
    console.log('SYPBLAZOR_BROWSER_E2E_PASSED', checks.length);
  } catch (error) {
    if (page) await page.screenshot({ path: path.join(output, 'failure.png'), fullPage: true }).catch(() => {});
    console.error('SYPBLAZOR_BROWSER_E2E_FAILED', error);
    process.exitCode = 1;
  } finally {
    await context?.close();
    await browser?.close();
  }
})();
