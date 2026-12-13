// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const web = path.resolve(__dirname, '../../../../src/Presentation.Web');
const page = fs.readFileSync(path.join(web, 'Metrics/Dashboard/Pages/Index.cshtml'), 'utf8');
const layout = fs.readFileSync(path.join(web, 'Dashboard/Pages/_DashboardLayout.cshtml'), 'utf8');
const factory = layout.match(/window\.bdkDashboard\.createRefresher = (function\(options\) \{[\s\S]*?\n        \});/)[1];
const script = page.match(/<script>([\s\S]*?)<\/script>/)[1];
const settle = () => new Promise(resolve => setImmediate(resolve));

function fixture() {
    const id = name => elements[name];
    const elements = {};
    for (const name of ['selection', 'node', 'run', 'more-nodes', 'more-runs', 'refresh-status', 'refresh-interval',
        'refresh-now', 'clear', 'health-state', 'health-attention', 'collection', 'storage', 'runtime-state']) {
        elements['metrics-' + name] = {
            dataset: {}, classList: { toggle() {} },
            addEventListener(type, callback) { this[type] = callback; }
        };
    }
    const form = id('metrics-selection');
    form.dataset = { pinned: 'nodeId=worker_a', content: '/ops/metrics/content?view=health&nodeId=worker_a' };
    id('metrics-refresh-interval').value = '5000';
    id('metrics-health-state').dataset.attention = 'true';
    id('metrics-runtime-state').dataset = { storageEnabled: 'true', collectionEnabled: 'true' };
    const badge = id('metrics-health-attention');
    badge.hidden = true;
    const content = elements['dashboard-metrics-content'] = {
        row: { open: true, dataset: { preserveKey: 'worker_a:collector:system' } },
        querySelectorAll: selector => selector === 'details[data-preserve-key]' ? [content.row] : [],
        set innerHTML(text) {
            const response = JSON.parse(text);
            id('metrics-health-state').dataset.attention = String(response.attention);
            this.row = { open: false, dataset: { preserveKey: response.selection + ':collector:system' } };
        }
    };
    const document = {
        getElementById: id, addEventListener() {},
        createElement: () => ({ content: { querySelector: () => null } })
    };
    const location = new URL('https://host.test/ops/metrics/health');
    location.assign = url => { location.href = String(url); };
    let scheduled;
    const window = {
        location, scrollTo() {}, setTimeout(callback) { scheduled = callback; return 1; }, clearTimeout() { scheduled = null; },
        bdkDashboard: {
            resolveElement: selector => id(selector.slice(1)),
            state: { get: () => null },
            showRefreshError: () => { content.stale = true; },
            clearRefreshError: () => { content.stale = false; }
        }
    };
    const requests = [];
    const context = vm.createContext({
        document, window, location, URL, AbortController, history: { replaceState() {} },
        fetch: (url, options) => new Promise(resolve => {
            requests.push({ url, signal: options.signal, reply(attention, selection = 'worker_a', ok = true) {
                resolve({ ok, headers: { get: () => 'text/html' }, text: async () => JSON.stringify({ attention, selection }) });
            } });
        })
    });
    window.bdkDashboard.createRefresher = vm.runInContext('(' + factory + ')', context);
    vm.runInContext(script, context);
    return {
        badge, content, form, location, requests, id,
        async refresh(auto = false) {
            if (auto) scheduled();
            else id('metrics-refresh-now').click();
            await settle();
            return requests.at(-1);
        }
    };
}

test('the accepted fragment updates attention and preserves open disclosures only for the pinned selection', async () => {
    const sut = fixture();
    assert.equal(sut.badge.hidden, false);
    assert.equal(sut.requests.length, 0);
    const manual = await sut.refresh();
    assert.match(manual.url, /view=health&nodeId=worker_a/);
    manual.reply(false);
    await settle();
    assert.equal(sut.badge.hidden, true);
    assert.equal(sut.content.row.open, true);
    const interval = await sut.refresh(true);
    interval.reply(true, 'worker_b');
    await settle();
    assert.equal(sut.badge.hidden, false);
    assert.equal(sut.content.row.open, false);
    assert.equal(sut.requests.length, 2);
    assert.match(sut.id('metrics-collection').textContent, /Pause collection/);
    assert.equal(sut.id('metrics-clear').disabled, false);
});

test('a failed refresh leaves the previous report and badge, with the error in the refresh header', async () => {
    const sut = fixture();
    const previous = sut.content.row;
    (await sut.refresh()).reply(false, 'worker_a', false);
    await settle();
    assert.equal(sut.badge.hidden, false);
    assert.equal(sut.content.row, previous);
    assert.match(sut.id('metrics-refresh-status').textContent, /Refresh failed/);
});

test('changing the selection discards a late response from the previous owner', async () => {
    const sut = fixture();
    const pending = await sut.refresh();
    sut.id('metrics-node').value = 'worker_b';
    sut.form.submit({ preventDefault() {} });
    assert.equal(pending.signal.aborted, true);
    pending.reply(false);
    await settle();
    assert.equal(sut.badge.hidden, false);
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_b');
});
