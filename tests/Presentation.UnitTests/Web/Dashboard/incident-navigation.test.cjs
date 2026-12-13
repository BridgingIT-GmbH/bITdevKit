// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const vm = require('node:vm');
const fs = require('node:fs');

const read = page => fs.readFileSync(path.join(__dirname, '../../../../src/Presentation.Web/Dashboard/Pages/', page + '.cshtml'), 'utf8');
const rangeCode = read('IncidentRangeScript').split('<script>')[1].split('</script>')[0];
const nodeCode = read('ChartNodeSelector').split('<script>')[1].split('</script>')[0];
const refreshCode = read('_DashboardLayout').match(/window\.bdkDashboard\.createRefresher = function\(options\) \{[\s\S]*?\n        \};/)[0];

function setup() {
    const location = new URL('https://host/tenant/ops/jobs?range=15m&nodeId=worker_a');
    const visited = [location.href], loads = [], events = {}, controls = {}, requests = [], rendered = [], timers = new Set();
    const history = {
        replaceState(_, title, url) { location.href = visited[visited.length - 1] = url.href; },
        pushState(_, title, url) { visited.push(location.href = url.href); }
    };
    location.reload = () => loads.push(location.href);
    const element = key => controls[key] ||= {
        dataset: {},
        addEventListener(name, callback) {
            assert.equal(events[key + name], undefined, 'duplicate handler ' + key + name);
            events[key + name] = callback;
        }
    };
    const form = Object.assign(element('form'), {
        dataset: { incidentRange: '1h' },
        querySelector: element
    });
    const document = Object.assign(element('document'), {
        getElementById: () => null, querySelector: () => form, querySelectorAll: () => []
    });
    const root = {
        dataset: { url: '/tenant/ops/jobs/data?nodeId=worker_a' },
        querySelector: key => key === '#diagnostics-node' ? element(key) : null,
        querySelectorAll: () => []
    };
    const dashboard = { resolveElement: value => value, showRefreshError() {}, clearRefreshError() {} };
    const window = Object.assign(element('window'), {
        bdkDashboard: dashboard, location, scrollTo() {},
        setTimeout(callback, ms) { assert.equal(ms, 1000); timers.add(callback); return callback; },
        clearTimeout: id => timers.delete(id)
    });
    function fetch(url, { signal }) {
        return new Promise(resolve => requests.push({
            params: new URL(url).searchParams, signal,
            finish(data, status = 200) {
                resolve({ ok: status === 200, status, headers: { get: () => 'application/json' }, text: async () => data });
                return new Promise(done => setImmediate(done));
            }
        }));
    }
    class Clock extends Date { static now() { return Date.parse('2026-12-10T09:30:45.123Z'); } }
    vm.runInNewContext([refreshCode, nodeCode, rangeCode].join('\n'), {
        window, document, history, location, URL, URLSearchParams, Date: Clock, AbortController, fetch
    });
    const range = dashboard.bindIncidentRange(() => refresher.refresh());
    const node = dashboard.bindChartNode(root, () => refresher.refresh());
    const refresher = dashboard.createRefresher({
        contentElement: root, intervalElement: { value: '1000' }, responseType: 'json',
        buildUrl: () => range.url(node.buildUrl()),
        onError() { node.reject(); range.rejectRange(); },
        applyResponse(_, result) { node.accept(); range.acceptRange({}); rendered.push(result); }
    });
    const change = (key, value) => { controls[key].value = value; events[key + 'change'](); };
    return { refresher, range, events, controls, change, location, visited, loads, requests, rendered, timers };
}

test('a late response cannot overwrite a node and range switch, a rejected switch leaves one refresh timer', async () => {
    const sut = setup();
    sut.refresher.refresh();
    await new Promise(done => setImmediate(done));
    assert.equal(sut.requests[0].params.get('nodeId'), 'worker_a');
    sut.change('#diagnostics-node', 'worker_b');
    sut.change('#incident-range', '6h');
    assert.equal(sut.requests[0].signal.aborted, true);
    await sut.requests[0].finish('old response');
    assert.deepEqual(sut.rendered, []);
    assert.equal(sut.requests.length, 2);
    assert.equal(sut.requests[1].params.get('range'), '6h');
    assert.equal(sut.requests[1].params.get('nodeId'), 'worker_b');
    await sut.requests[1].finish('selected');
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_b');
    assert.equal(sut.location.searchParams.get('range'), '6h');
    assert.equal(sut.timers.size, 1);
    sut.change('#diagnostics-node', 'revoked');
    await new Promise(done => setImmediate(done));
    assert.equal(sut.timers.size, 0);
    await sut.requests[2].finish('forbidden', 403);
    assert.deepEqual(sut.rendered, ['selected']);
    assert.equal(sut.controls['#diagnostics-node'].value, 'worker_b');
    assert.equal(sut.timers.size, 1);
    assert.equal(sut.visited.length, 2);
    sut.refresher.cancel();
    assert.equal(sut.timers.size, 0);
});

test('Back and Forward reload the selected URL and never reuse a pending range', async () => {
    const sut = setup();
    sut.change('#incident-range', '7d');
    await new Promise(done => setImmediate(done));
    await sut.requests[0].finish('week');
    assert.equal(sut.range.visible(null).fromUtc, '2026-12-03T09:30:45.000Z');
    sut.change('#incident-range', '24h');
    for (const url of sut.visited) {
        sut.location.href = url;
        sut.events.windowpopstate();
    }
    assert.deepEqual(sut.loads.map(url => new URL(url).searchParams.get('range')), ['15m', '7d']);
    assert.equal(sut.visited.length, 2);
    sut.refresher.cancel();
});
