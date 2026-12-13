// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const TARGET_URL = process.env.INCIDENT_URL;
const output = process.env.INCIDENT_OUTPUT;

async function verifyIncident(page, width) {
    const run = '00000000000000000000000000000001';
    const start = TARGET_URL + '/ops/metrics/dotnet?nodeId=worker_a&range=15m&runId=' + run;
    const consoleErrors = [];
    page.on('pageerror', e => consoleErrors.push(e.message));
    page.on('requestfailed', r => console.log(r.url().split('?')[0], r.failure()?.errorText));
    const visit = async url => {
        const response = await page.goto(url, { waitUntil: 'domcontentloaded' });
        assert.equal(response.status(), 200, new URL(url).pathname);
    };
    await visit(start);
    const selector = '[data-workload-chart="0"]';
    await page.waitForFunction(s => document.querySelector(s)?.data?.some(t => t.y.includes(99)), selector);
    assert.ok(await page.locator(selector).evaluate(el => el.data.every(trace => !trace.y.includes(77) && !/worker_|[0-9a-f]{32}/.test(trace.name))));
    const themes = await page.evaluate(() => Object.keys(window.bdkTheme.palettes));
    assert.ok(themes.length > 0);
    await page.setViewportSize({ width, height: 900 });
    for (const theme of themes) {
        await page.evaluate(name => window.bdkTheme.applyTheme(name), theme);
        await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
        const fits = await page.evaluate(() => {
            const controls = document.querySelector('[data-incident-range]').getBoundingClientRect();
            return controls.width > 0 && controls.right <= innerWidth && document.documentElement.scrollWidth <= innerWidth && !document.querySelector('.modebar');
        });
        assert.ok(fits, theme + ' @ ' + width);
    }
    assert.equal(await page.getByRole('button', { name: 'Investigate', exact: true }).count(), 0);
    await page.screenshot({ path: path.join(output, 'dashboard-' + width + '.png') });

    const from = '2026-12-10T11:55:12.345Z', to = '2026-12-10T11:57:54.321Z';
    await page.evaluate(([selector, from, to]) => window.Plotly.relayout(document.querySelector(selector), { 'xaxis.range': [from, to] }).then(() => true), [selector, from, to]);
    await page.locator('[data-dashboard-chart-expand="CPU usage"]').click();
    const modal = page.locator('dialog[open].dashboard-chart-focus');
    assert.equal(await modal.locator('.js-plotly-plot').count(), 1);
    assert.equal(await page.getByRole('button', { name: 'Investigate', exact: true }).count(), 0);
    assert.equal(await modal.locator('[data-dashboard-help]').count(), 1);
    await page.keyboard.press('Escape');
    await modal.waitFor({ state: 'hidden' });
    assert.equal(new URL(page.url()).searchParams.get('range'), '15m');
    await page.locator('#incident-range').selectOption('custom');
    await page.locator('#incident-from').fill(from.slice(0, -1));
    await page.locator('#incident-to').fill(to.slice(0, -1));
    await page.locator('#incident-apply').click();
    await page.waitForURL(u => u.searchParams.get('fromUtc') === from);
    const applied = new URL(page.url());
    assert.equal(applied.searchParams.get('toUtc'), to);
    assert.equal(applied.searchParams.get('nodeId'), 'worker_a');
    assert.equal(applied.searchParams.get('runId'), run);

    // Check existing bookmarks independently of chart controls.
    const windowQuery = new URLSearchParams({ fromUtc: from, toUtc: to, nodeId: 'worker_a', runId: run, origin: 'dotnet' });
    const errorUrl = new URL(TARGET_URL + '/ops/errors');
    errorUrl.search = new URLSearchParams({ incident: 'true', from, to, nodeId: 'worker_a', runId: run, origin: 'dotnet', level: 'Error' });
    const links = {
        Errors: errorUrl.href,
        Requests: TARGET_URL + '/ops/profiling/requests?incident=true&overlap=true&' + windowQuery,
        Runtime: TARGET_URL + '/ops/profiling/runtime?incident=true&' + windowQuery,
        Database: TARGET_URL + '/ops/metrics/database?' + windowQuery
    };
    const denied = await page.request.get(links.Errors);
    assert.equal(denied.status(), 401);
    await denied.dispose();
    for (const [key, link] of Object.entries(links)) {
        await visit(link);
        const back = page.getByRole('link', { name: 'Back to metrics' });
        await back.click();
        await page.waitForURL(u => u.pathname.endsWith('/metrics/dotnet') && u.searchParams.get('fromUtc') === from);
        assert.equal(new URL(page.url()).searchParams.get('toUtc'), to, key);
        assert.equal(new URL(page.url()).searchParams.get('runId'), run, key);
    }
    const storage = TARGET_URL + '/ops/storage/blobs/diagnostics';
    await page.route(storage + '/data**', async route => {
        const response = await route.fetch({ headers: { ...route.request().headers(), 'X-Incident-Fixture': process.env.INCIDENT_KEY } });
        const payload = await response.json();
        await route.fulfill({ response, json: { ...payload, stale: true, complete: false } });
    });
    await visit(storage + '?nodeId=worker_a&fromUtc=' + from + '&toUtc=' + to + '&clientId=reports');
    await page.getByText('Stale history', { exact: true }).waitFor();
    assert.equal(await page.getByText(/Stale (history|measurements)/).count(), 1);
    const chart = page.locator('#storage-speed-chart');
    await chart.locator('svg.main-svg').first().waitFor();
    await page.waitForFunction(() => document.getElementById('storage-speed-chart')?.data?.some(t => t.y.includes(37)));
    const expand = page.locator('[data-dashboard-chart-expand]').first();
    await expand.focus();
    await page.keyboard.press('Enter');
    await modal.waitFor();
    assert.equal(await page.getByRole('button', { name: 'Investigate', exact: true }).count(), 0);
    await page.keyboard.press('Escape');
    await modal.waitFor({ state: 'hidden' });
    assert.ok(await expand.evaluate(element => element === document.activeElement));
    const errors = new URL(errorUrl);
    errors.searchParams.delete('runId');
    errors.searchParams.set('origin', 'blobs');
    errors.searchParams.set('originView', 'diagnostics');
    errors.searchParams.set('origin_clientId', 'reports');
    await visit(errors.href);
    await page.getByRole('link', { name: 'Back to metrics' }).click();
    await page.waitForURL(u => u.pathname.endsWith('/blobs/diagnostics') && u.searchParams.get('fromUtc') === from);
    assert.equal(new URL(page.url()).searchParams.get('clientId'), 'reports');
    assert.deepEqual(consoleErrors, []);
    return { width, themes, storageStale: true, keyboard: true, unauthenticated: 401, bookmarks: links, consoleErrors, storageLink: errors.href, from, to };
}

(async () => {
    const browser = await chromium.launch({ headless: process.platform === 'linux' && !process.env.DISPLAY, channel: 'chromium' });
    try {
        const checks = [];
        for (const width of [375, 1440]) {
            const page = await browser.newPage({ ignoreHTTPSErrors: true });
            page.setDefaultTimeout(15000);
            await page.route(TARGET_URL + '/**', route => route.continue({ headers: { ...route.request().headers(), 'X-Incident-Fixture': process.env.INCIDENT_KEY } }));
            try { checks.push(await verifyIncident(page, width)); }
            catch (error) {
                console.error(await page.evaluate(() => document.body.innerText.slice(0, 1300)));
                await page.screenshot({ path: path.join(output, 'failure.png') });
                throw error;
            }
            finally { await page.close(); }
        }
        await fs.writeFile(path.join(output, 'checks.json'), JSON.stringify(checks, null, 2));
    } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
