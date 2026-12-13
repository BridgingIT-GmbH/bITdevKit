// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const vm = require('node:vm');
const fs = require('node:fs');
const source = fs.readFileSync(path.join(__dirname, '../../../../src/Presentation.Web/Dashboard/Pages/IncidentRangeScript.cshtml'), 'utf8')
    .split('<script>')[1].split('</script>')[0]
    .replace('const plots =', 'dashboard.resolve = resolve; const plots =');
const range = { fromUtc: '2026-12-10T09:30:45.123Z', toUtc: '2026-12-10T09:31:45.123Z' };
function setup() {
    const events = {}, controls = {}, dashboard = {};
    const form = {
        dataset: { incidentRange: '15m' },
        querySelector(key) {
            return controls[key] ||= { dataset: {}, focus() {}, addEventListener(name, callback) { events[key + name] = callback; } };
        },
        addEventListener(name, callback) { events[name] = callback; }
    };
    const location = new URL('https://host/tenant/db?nodeId=worker_a&range=15m&scope=A%26B');
    const history = { pushState(_, title, url) { location.href = url.href; } };
    const window = { bdkDashboard: dashboard, addEventListener() {}, Plotly: { relayout(host, values) { host.reset = values; } } };
    const document = { getElementById: () => null, querySelector: () => form, querySelectorAll: () => [], addEventListener() {} };
    vm.runInNewContext(source, { window, document, history, location, URL, URLSearchParams, Date });
    const incident = dashboard.bindIncidentRange(() => {});
    return { events, controls, incident, location, dashboard };
}
test('preset refresh stays relative, a failed change restores the prior selection', () => {
    const { controls, events, incident, location } = setup();
    controls['#incident-range'].value = '7d';
    events['#incident-rangechange']();
    assert.equal(new URL(incident.url('/read')).searchParams.get('range'), '7d');
    assert.equal(location.searchParams.get('range'), '15m');
    incident.rejectRange();
    assert.equal(controls['#incident-range'].value, '15m');
    assert.equal(new URL(incident.url('/read')).searchParams.get('range'), '15m');
    for (const bad of ['range=1y', 'range=1h&range=6h', 'fromUtc=garbage', 'fromUtc=2026-09-10T12:00&toUtc=2026-09-10T12:00']) {
        assert.equal(setup().dashboard.resolve(new URLSearchParams(bad), '15m'), null);
    }
});
test('chart zoom clips to UTC coverage, survives refresh and double click resets without changing the page', () => {
    const { incident, location } = setup();
    incident.acceptRange({ coverage: range });
    const host = { on(name, fn) { this[name] = fn; } };
    incident.layout(host, { xaxis: {}, uirevision: 'worker_a' });
    incident.attach(host);
    host.plotly_relayout({ 'xaxis.range': ['2026-12-10 09:00:00', '2026-12-10 09:30:49.555'] });
    const next = { xaxis: {}, uirevision: 'worker_a' };
    incident.layout(host, next);
    assert.deepEqual([...next.xaxis.range], [range.fromUtc, '2026-12-10T09:30:49.555Z']);
    assert.equal(host.plotly_doubleclick(), false);
    assert.deepEqual([...host.reset['xaxis.range']], [range.fromUtc, range.toUtc]);
    assert.equal(location.searchParams.get('range'), '15m');
});
test('custom UTC replaces the preset only after acceptance and preserves the selected node', () => {
    const { incident, location, controls, events } = setup();
    controls['#incident-range'].value = 'custom';
    events['#incident-rangechange']();
    controls['#incident-from'].value = range.fromUtc.slice(0, -1);
    controls['#incident-to'].value = range.toUtc.slice(0, -1);
    events.submit({ preventDefault() {} });
    assert.equal(location.searchParams.get('range'), '15m');
    const pending = new URL(incident.url('/read'));
    assert.equal(pending.searchParams.get('fromUtc'), range.fromUtc);
    assert.equal(pending.searchParams.get('toUtc'), range.toUtc);
    incident.acceptRange({ coverage: range });
    assert.equal(location.searchParams.get('nodeId'), 'worker_a');
    assert.equal(location.searchParams.get('fromUtc'), range.fromUtc);
    assert.equal(location.searchParams.get('toUtc'), range.toUtc);
    assert.equal(location.searchParams.has('range'), false);
});

test('transport success preserves coverage, observation instant and useful recovery actions', () => {
    const { incident, controls } = setup();
    const status = controls['[data-incident-status]'], recovery = controls['[data-incident-recovery]'];
    const facts = { ...range, lastObservedUtc: range.fromUtc, coverage: 'partial', reasons: ['budget'] };
    incident.acceptRange({ coverage: facts });
    assert.equal(status.textContent, 'Partial history');
    assert.equal(recovery.textContent, 'Narrow range');
    assert.match(status.title, /Last observation .*45.123Z/);
    incident.rejectRange();
    assert.match(status.title, /Last observation .*45.123Z/);
    assert.equal(recovery.textContent, 'Retry');
    incident.acceptRange({ stale: true, coverage: facts });
    assert.equal(status.textContent, 'Stale history');
    incident.acceptRange({ stale: true, coverage: { ...facts, reasons: ['paused'] } });
    assert.equal(status.textContent, 'Storage paused');
    assert.equal(recovery.hidden, true);
    incident.acceptRange({ coverage: { ...facts, coverage: 'unavailable', reasons: ['unsupported'] } });
    assert.equal(status.textContent, 'History unavailable');
    assert.equal(recovery.hidden, true);
    incident.acceptRange({ coverage: { ...range, coverage: 'empty' } });
    assert.equal(recovery.textContent, 'Change range');
    incident.acceptRange({ coverage: { ...range, coverage: 'complete' } });
    assert.equal(status.textContent, '');
    assert.equal(recovery.hidden, true);
});
