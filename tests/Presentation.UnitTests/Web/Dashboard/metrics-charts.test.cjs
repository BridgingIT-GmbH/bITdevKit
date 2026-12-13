// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Run: node --test tests/Presentation.UnitTests/Web/Dashboard/metrics-charts.test.cjs
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const rootPath = path.resolve(__dirname, '../../../../');
const layout = fs.readFileSync(path.join(rootPath, 'src/Presentation.Web/Dashboard/Pages/_DashboardLayout.cshtml'), 'utf8');
const chartSettings = layout.match(/window\.bdkDashboard\.plotlyConfig = [\s\S]*?window\.bdkDashboard\.createPlotlyLayout = [\s\S]*?\n        \};/)[0];
const factory = layout.match(/window\.bdkDashboard\.createRefresher = (function\(options\) \{[\s\S]*?\n        \});/)[1];
const chartSource = fs.readFileSync(path.join(rootPath, 'src/Presentation.Web/Dashboard/Pages/WorkloadCharts.cshtml'), 'utf8').match(/<script>([\s\S]*?)<\/script>/)[1];
const nodeSource = fs.readFileSync(path.join(rootPath, 'src/Presentation.Web/Dashboard/Pages/ChartNodeSelector.cshtml'), 'utf8').match(/<script>([\s\S]*?)<\/script>/)[1];
const pageSource = fs.readFileSync(path.join(rootPath, 'src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml'), 'utf8').match(/<script>([\s\S]*?)<\/script>/)[1];
const flush = async () => { for (let i = 0; i < 6; i++) await new Promise(setImmediate); };

const databaseId = 'a'.repeat(64), instanceId = 'b'.repeat(64);
function databasePayload(id = databaseId) {
    const point = (at, value) => ({ at: '2026-12-11T12:' + at + 'Z', value });
    const chart = (scope, title, unit, points, divisor = 1) => ({ scope, title, unit, divisor, headerId: 'header-' + title, series: [{ field: { label: title }, points }] });
    const engine = chart('instance', 'CPU utilization', '%', [point('00:00', 0), point('00:30', null), point('01:00', 37.5)]);
    return {
        choices: [databaseId, instanceId].map((resourceId, i) => ({ resourceId, group: 'Server', label: i ? 'Engine' : 'Catalog' })),
        charts: id === instanceId ? [engine] : [
            chart('database', 'Throughput', 'KiB/s', [point('00:00', 20480), point('00:30', null), point('01:00', 11520)], 1024),
            chart('database', 'Latency', 'ms', [point('00:00', 3), point('00:30', null), point('01:00', 2)]),
            chart('database', 'Size', 'MiB', [point('00:00', 10485760), point('05:00', 10747904)], 1048576), engine,
            chart('instance', 'Unsupported times', 'ms', [point('01:00', null)])
        ]
    };
}

function fixture({ bindControls = false, includePage = true, database = false, collectStatus = 202, rejected = 0 } = {}) {
    const listeners = new Map();
    function events() {
        return {
            addEventListener(name, callback) {
                const callbacks = listeners.get(this) || new Map();
                callbacks.set(name, [...(callbacks.get(name) || []), callback]);
                listeners.set(this, callbacks);
            },
            removeEventListener(name, callback) {
                const callbacks = listeners.get(this);
                if (callbacks) callbacks.set(name, (callbacks.get(name) || []).filter(value => value !== callback));
            }
        };
    }
    const scheduled = new Map();
    const requests = [], plots = [], purged = [];
    let payload = { enabled: true, observed: true, samples: [{ at: '2026-12-11T12:00:00Z', values: { cpu: 20, latency: 5 } }] };
    let jsonStatus = 200, nextTimer = 0, disconnected = false, confirmed = true, clearStatus = 200;
    const clearRequests = [], controlRequests = [], messages = [];
    let controlStatus = 200;
    const hosts = [{ clientWidth: 450 }, { clientWidth: 450 }];
    const state = { textContent: '' };
    const content = { innerHTML: 'initial tables', querySelector: () => null, querySelectorAll: () => [] };
    const interval = { ...events(), value: '5000', options: [{ value: '0' }, { value: '1000' }, { value: '5000' }] };
    const button = events();
    const clearButton = { ...events(), disabled: false, dataset: { clearUrl: '/ops/metrics/clear' } };
    const tools = { open: true };
    const runtimeState = { dataset: { collectionEnabled: 'true', storageEnabled: 'true', globalCollection: 'true', globalStorage: 'true', collectionScopes: '0', storageScopes: '0' } };
    const collectionButton = { ...events(), disabled: false, dataset: { controlUrl: '/ops/metrics/control/collection' } };
    const storageButton = { ...events(), disabled: false, dataset: { controlUrl: '/ops/metrics/control/storage' } };
    const status = { textContent: '', classList: { toggle() {} } };
    const root = {
        dataset: {
            prefix: 'metrics', url: '/ops/runtime/samples?view=dotnet',
            charts: JSON.stringify([
                { title: 'CPU', unit: '%', series: [{ instrumentName: 'cpu', label: 'Process' }] },
                { title: 'Latency', unit: 'ms', series: [{ instrumentName: 'latency', label: 'Interval mean', isDuration: true }] }
            ])
        },
        querySelector(selector) {
            if (selector === '[data-workload-state]') return state;
            if (selector === '#diagnostics-node') return nodeSelect;
            if (selector === '[data-more-chart-nodes]') return moreNodes;
            const chart = selector.match(/\[data-workload-chart="(\d+)"\]/);
            return chart ? hosts[Number(chart[1])] : null;
        },
        querySelectorAll: selector => selector === '.js-plotly-plot' ? hosts : []
    };
    const selectedForm = { ...events(), dataset: { pinned: 'nodeId=worker_a', content: '/ops/metrics/content?view=dotnet&nodeId=worker_a' } };
    function select(value) { return { ...events(), value, options: [], add(option) { this.options.push(option); }, replaceChildren(...options) { this.options = options; this.value = ''; } }; }
    const nodeSelect = select('worker_a'), runSelect = select('');
    const moreNodes = { ...events(), dataset: { cursor: '' } }, moreRuns = { ...events(), dataset: { cursor: '' } };
    const location = new URL('https://example.test/ops/metrics/dotnet');
    if (bindControls) {
        root.dataset.url += '&nodeId=worker_a&runId=0123456789abcdef0123456789abcdef';
        location.search = '?dashboardView=window&clientId=items';
        moreNodes.dataset = { moreChartNodes: '/ops/observability/runs', cursor: 'next' };
    }
    location.assign = url => { location.href = String(url); };
    const history = { replaceState(_, __, url) { location.href = new URL(url, location.origin).href; } };
    const elements = {
        'metrics-selection': selectedForm, 'metrics-node': nodeSelect, 'metrics-run': runSelect,
        'metrics-more-nodes': moreNodes, 'metrics-more-runs': moreRuns,
        'metrics-realtime-graph': root, 'dashboard-metrics-content': content,
        'metrics-refresh-status': status, 'metrics-refresh-interval': interval, 'metrics-refresh-now': button,
        'metrics-clear': clearButton, 'metrics-tools': tools, 'metrics-runtime-state': runtimeState,
        'metrics-collection': collectionButton, 'metrics-storage': storageButton
    };
    function element() {
        return {
            clientWidth: 450, children: [], setAttribute() {},
            closest(selector) { return selector === '.card' ? this.parentElement : null; },
            append(...items) { for (const item of items) { item.parentElement = this; this.children.push(item); } },
            remove() { this.parentElement.children = this.parentElement.children.filter(item => item !== this); }
        };
    }
    const resource = select(databaseId), applied = { dataset: { resourceId: databaseId, canCollect: 'true' } };
    const collect = { ...events(), dataset: { url: '/ops/metrics/database/collect' } };
    const collectRequests = [], links = [{ href: 'https://example.test/ops/metrics?nodeId=worker_a' }];
    const data = { textContent: JSON.stringify(databasePayload()) };
    let blocked, failed = false;
    if (database) {
        location.pathname = '/ops/metrics/database';
        selectedForm.dataset.pinned += '&resourceId=' + databaseId;
        selectedForm.dataset.content = '/ops/metrics/content?view=database&' + selectedForm.dataset.pinned;
        Object.assign(elements, {
            'metrics-resource': resource, 'metrics-database': applied, 'metrics-collect': collect,
            'metrics-more-resources': { ...events(), dataset: {} }, 'metrics-database-data': data,
            'metrics-database-charts': element(), 'metrics-chart-status': {}
        });
        Object.defineProperty(content, 'innerHTML', { set(value) {
            applied.dataset.resourceId = value;
            data.textContent = JSON.stringify(databasePayload(value));
        } });
    }
    const document = {
        ...events(), hidden: false,
        getElementById: name => name.startsWith('header-')
            ? { content: { firstElementChild: { cloneNode: () => ({ id: name }) } } }
            : elements[name],
        querySelector: selector => elements[selector.slice(1)] || null,
        querySelectorAll: () => links,
        createElement: name => name === 'template' ? { content: { querySelector: () => null } } : element()
    };
    const plotly = {
        async react(host, traces, layout, config) { plots.push({ host, traces, layout, config }); host.traces = traces; },
        purge(host) { purged.push(host); }
    };
    const window = {
        ...events(), location: { origin: 'https://example.test' }, scrollX: 0, scrollY: 0, scrollTo() {}, Plotly: plotly,
        setTimeout(callback, delay) { const id = ++nextTimer; scheduled.set(id, { callback, delay }); return id; },
        clearTimeout(id) { scheduled.delete(id); },
        bdkDashboard: {
            state: { get: (_, fallback = null) => fallback, set() {} },
            confirmAction: async () => confirmed,
            showMessage: async message => messages.push(message),
            resolveElement: value => typeof value === 'string' ? document.querySelector(value) : value || null,
            loadPlotly: async () => plotly,
            getChartTheme: () => ({ primary: 'primary', secondary: 'secondary' }),
            showRefreshError: element => { element.stale = true; },
            clearRefreshError: element => { element.stale = false; }
        }
    };
    const context = vm.createContext({
        window, document, URL, AbortController, history, location, Option: class { constructor(text, value) { this.text = text; this.value = value; } }, innerWidth: 1280,
        ResizeObserver: class { observe() {} disconnect() { disconnected = true; } },
        cancelAnimationFrame() {}, requestAnimationFrame: callback => { callback(); return 1; },
        fetch: async (url, options) => {
            if (database) {
                if (options?.method === 'POST') {
                    collectRequests.push({ url, options });
                    return { status: collectStatus, json: async () => ({ queued: 2 - rejected, rejected }) };
                }
                requests.push(url);
                const id = new URL(url).searchParams.get('resourceId');
                if (blocked) { const wait = blocked; blocked = null; await wait; }
                return { ok: !failed, headers: { get: () => 'text/html' }, text: async () => id };
            }
            if (options?.method === 'POST' && url.includes('/control/')) {
                controlRequests.push({ url, options });
                const [, activity, enabled] = url.match(/control\/(collection|storage)\/(true|false)$/);
                if (controlStatus === 200) { runtimeState.dataset[activity + 'Enabled'] = enabled; runtimeState.dataset['global' + activity[0].toUpperCase() + activity.slice(1)] = enabled; }
                return { ok: controlStatus === 200, status: controlStatus, redirected: false, json: async () => ({ delivery: { targetCount: 1, acceptedCount: 1, failureCount: 0 } }) };
            }
            if (options?.method === 'POST') {
                clearRequests.push({ url, options });
                if (clearStatus === 200) payload = { enabled: true, observed: false, samples: [] };
                return { ok: clearStatus === 200, status: clearStatus, redirected: false, json: async () => ({ cleared: true, generation: 2 }) };
            }
            requests.push(url);
            if (new URL(url).pathname === '/ops/observability/runs') {
                return { ok: true, json: async () => ({ runs: ['worker_b', 'worker_b'].map(nodeId => ({ node: { nodeId } })), hasMore: false }) };
            }
            const json = new URL(url).pathname === '/ops/runtime/samples';
            return {
                ok: !json || jsonStatus === 200, status: json ? jsonStatus : 200, redirected: false,
                headers: { get: () => json ? 'application/json' : 'text/html' },
                text: async () => json ? JSON.stringify(payload) : 'updated tables'
            };
        }
    });
    window.bdkDashboard.createRefresher = vm.runInContext('(' + factory + ')', context);
    vm.runInContext(chartSettings, context);
    if (bindControls) vm.runInContext(nodeSource, context);
    if (!database) vm.runInContext(chartSource
        .replace('@(Model.Prefix + "-realtime-graph")', 'metrics-realtime-graph')
        .replace('@JsonSerializer.Serialize(Model.BindRefreshControls)', String(bindControls)), context);
    if (includePage) vm.runInContext(pageSource.replace('@catalogPath', '/ops/metrics/runs'), context);
    function fire(target, name, event = {}) {
        for (const callback of listeners.get(target)?.get(name) || []) callback(event);
    }
    return {
        resource, applied, collect, collectRequests, links, status, moreNodes,
        holdRefresh() { let release; blocked = new Promise(resolve => { release = resolve; }); return release; },
        failRefresh() { failed = true; },
        root, content, interval, button, state, window, document, nodeSelect, runSelect, selectedForm, location, requests, plots, purged, scheduled, hosts, clearRequests, clearButton, tools, messages, controlRequests, collectionButton, storageButton, runtimeState,
        setPayload: value => { payload = value; }, fail: () => { jsonStatus = 503; },
        setConfirmation: value => { confirmed = value; }, failClear: () => { clearStatus = 503; },
        failControl: () => { controlStatus = 503; },
        toggle: async activity => { fire(activity === 'collection' ? collectionButton : storageButton, 'click'); await flush(); },
        clear: async () => { fire(clearButton, 'click'); await flush(); },
        refresh: async () => { fire(button, 'click'); await flush(); },
        fire, disconnected: () => disconnected,
        clickListeners: () => listeners.get(button)?.get('click')?.length || 0
    };
}

test('Metrics owns one refresh cadence and updates tables and stable charts together', async () => {
    const sut = fixture();
    await flush();
    assert.equal(sut.interval.value, '5000');
    assert.equal(sut.clickListeners(), 1);
    assert.equal(sut.scheduled.size, 1);
    assert.equal(sut.requests.length, 1);
    assert.equal(sut.plots.length, 2);
    assert.equal(sut.plots[0].layout.yaxis.title.text, '%');
    assert.equal(sut.plots[1].layout.yaxis.title.text, 'ms');
    for (const plot of sut.plots) {
        assert.equal(plot.layout.dragmode, 'zoom');
        assert.ok(plot.layout.uirevision);
        assert.equal(plot.config.doubleClick, 'autosize');
        assert.equal(plot.config.scrollZoom, false);
        assert.equal(plot.config.displayModeBar, false);
    }

    sut.setPayload({ enabled: true, observed: true, samples: [{ at: '2026-12-11T12:00:01Z', values: { cpu: 35, latency: null } }] });
    await sut.refresh();
    assert.equal(sut.content.innerHTML, 'updated tables');
    assert.deepEqual(sut.requests.map(url => new URL(url).pathname), ['/ops/runtime/samples', '/ops/metrics/content', '/ops/runtime/samples']);
    assert.deepEqual(Array.from(sut.hosts[0].traces[0].y), [35]);
    assert.deepEqual(Array.from(sut.hosts[1].traces[0].y), [null]);
    assert.equal(sut.plots[2].host, sut.plots[0].host);
    assert.equal(sut.plots[2].layout.uirevision, sut.plots[0].layout.uirevision);
    assert.equal(sut.scheduled.size, 1);
    sut.window.bdkMetricsGraphState.dispose();
});

test('refresh reads server history without appending browser samples and retains plots on failure', async () => {
    const sut = fixture();
    await flush();
    await sut.refresh();
    assert.equal(sut.hosts[0].traces[0].y.length, 1);
    const previous = sut.hosts[0].traces;
    sut.fail();
    await sut.refresh();
    assert.equal(sut.root.stale, true);
    assert.equal(sut.hosts[0].traces, previous);
    sut.window.bdkMetricsGraphState.dispose();
});

test('unavailable sources render gaps and disposal purges chart resources', async () => {
    const sut = fixture();
    await flush();
    sut.setPayload({ enabled: false, observed: false, samples: [{ at: '2026-12-11T12:00:01Z', values: { cpu: null, latency: null } }] });
    await sut.refresh();
    assert.match(sut.state.textContent, /Metrics unavailable/);
    assert.deepEqual(Array.from(sut.hosts[0].traces[0].y), [null]);
    sut.window.bdkMetricsGraphState.dispose();
    assert.equal(sut.disconnected(), true);
    assert.equal(sut.purged.length, 2);
    const before = sut.requests.length;
    await sut.window.bdkMetricsGraphState.refresh();
    assert.equal(sut.requests.length, before);
});

test('standalone diagnostics retain their toolbar binding and default one-second refresh', async () => {
    const sut = fixture({ bindControls: true, includePage: false });
    await flush();
    assert.equal(sut.clickListeners(), 1);
    assert.equal(sut.interval.value, '1000');
    assert.equal(sut.scheduled.size, 1);
    await sut.refresh();
    assert.equal(sut.requests.length, 2);
    sut.window.bdkMetricsGraphState.dispose();
    assert.equal(sut.scheduled.size, 0);
});


test('confirmed clear posts once, refreshes the active tab and replaces chart history', async () => {
    const sut = fixture();
    await flush();
    await sut.clear();
    assert.equal(sut.clearRequests.length, 1);
    assert.equal(sut.clearRequests[0].url, '/ops/metrics/clear');
    assert.equal(sut.clearRequests[0].options.headers['X-Requested-With'], 'fetch');
    assert.equal(sut.content.innerHTML, 'updated tables');
    assert.equal(sut.hosts[0].traces[0].x.length, 0);
    assert.equal(sut.clearButton.disabled, false);
    assert.equal(sut.tools.open, false);
    assert.equal(sut.scheduled.size, 1);
    sut.window.bdkMetricsGraphState.dispose();
});

test('cancelled clear preserves stored measurements without sending a mutation', async () => {
    const sut = fixture();
    await flush();
    sut.setConfirmation(false);
    await sut.clear();
    assert.equal(sut.clearRequests.length, 0);
    assert.equal(sut.hosts[0].traces[0].y[0], 20);
    assert.equal(sut.clearButton.disabled, false);
    sut.window.bdkMetricsGraphState.dispose();
});

test('failed clear retains prior data, reports failure and resumes refresh', async () => {
    const sut = fixture();
    await flush();
    sut.failClear();
    await sut.clear();
    assert.equal(sut.clearRequests.length, 1);
    assert.equal(sut.messages.length, 1);
    assert.equal(sut.hosts[0].traces[0].y[0], 20);
    assert.equal(sut.clearButton.disabled, false);
    assert.equal(sut.scheduled.size, 1);
    sut.window.bdkMetricsGraphState.dispose();
});


test('runtime tools independently pause and resume collection and storage without clearing history', async () => {
    const sut = fixture();
    await flush();
    assert.equal(sut.collectionButton.textContent, 'Pause collection · all active nodes');
    await sut.toggle('collection');
    assert.equal(sut.controlRequests[0].url, '/ops/metrics/control/collection/false');
    assert.equal(sut.controlRequests[0].options.headers['X-Requested-With'], 'fetch');
    assert.equal(sut.collectionButton.textContent, 'Resume collection · all active nodes');
    assert.equal(sut.storageButton.textContent, 'Pause storage · all active nodes');
    assert.equal(sut.hosts[0].traces[0].y[0], 20);
    await sut.toggle('storage');
    assert.equal(sut.clearButton.disabled, true);
    assert.equal(sut.storageButton.textContent, 'Resume storage · all active nodes');
    await sut.toggle('storage');
    assert.equal(sut.clearButton.disabled, false);
    assert.equal(sut.clearRequests.length, 0);
    assert.equal(sut.scheduled.size, 1);
    sut.window.bdkMetricsGraphState.dispose();
});

test('a code suspension preserves global tools so other nodes can still be controlled', async () => {
    const sut = fixture();
    await flush();
    sut.runtimeState.dataset.collectionEnabled = 'false';
    sut.runtimeState.dataset.collectionScopes = '2';
    await sut.refresh();
    assert.equal(sut.collectionButton.textContent, 'Pause collection · all active nodes');
    assert.equal(sut.collectionButton.disabled, false);
    assert.equal(sut.storageButton.disabled, false);
    sut.runtimeState.dataset.collectionScopes = '0';
    sut.runtimeState.dataset.collectionEnabled = 'true';
    await sut.refresh();
    assert.equal(sut.collectionButton.disabled, false);
    assert.equal(sut.collectionButton.textContent, 'Pause collection · all active nodes');
    sut.window.bdkMetricsGraphState.dispose();
});

test('failed runtime control keeps prior state and resumes the shared refresh cadence', async () => {
    const sut = fixture();
    await flush();
    sut.failControl();
    await sut.toggle('storage');
    assert.equal(sut.controlRequests.length, 1);
    assert.equal(sut.messages.length, 1);
    assert.equal(sut.storageButton.textContent, 'Pause storage · all active nodes');
    assert.equal(sut.storageButton.disabled, false);
    assert.equal(sut.clearButton.disabled, false);
    assert.equal(sut.scheduled.size, 1);
    sut.window.bdkMetricsGraphState.dispose();
});


test('Metrics pins node and run selection in shareable URLs while All nodes removes a run', async () => {
    const sut = fixture(); await flush();
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_a');
    sut.nodeSelect.value = 'worker_b'; sut.runSelect.value = '0123456789abcdef0123456789abcdef';
    sut.fire(sut.selectedForm, 'submit', { preventDefault() {} });
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_b');
    assert.equal(sut.location.searchParams.get('runId'), '0123456789abcdef0123456789abcdef');
    sut.nodeSelect.value = ''; sut.fire(sut.selectedForm, 'submit', { preventDefault() {} });
    assert.equal(sut.location.searchParams.get('allNodes'), 'true');
    assert.equal(sut.location.searchParams.has('runId'), false);
    sut.window.bdkMetricsGraphState.dispose();
});

test('diagnostics load distinct nodes, pin the accepted selection, and keep the previous node on failure', async () => {
    const sut = fixture({ bindControls: true, includePage: false }); await flush();
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_a');
    assert.ok(sut.location.searchParams.has('runId'));
    sut.fire(sut.moreNodes, 'click'); await flush();
    assert.equal(new URL(sut.requests.at(-1)).search, '?cursor=next');
    assert.deepEqual(sut.nodeSelect.options.map(option => option.value), ['worker_b']);
    assert.equal(sut.moreNodes.hidden, true);

    for (const [node, key, value] of [['worker_b', 'nodeId', 'worker_b'], ['', 'allNodes', 'true'], ['worker_a', 'nodeId', 'worker_a']]) {
        sut.nodeSelect.value = node;
        sut.fire(sut.nodeSelect, 'change'); await flush();
        await sut.refresh();
        for (const params of [sut.location.searchParams, new URL(sut.requests.at(-1)).searchParams]) {
            assert.equal(params.get(key), value);
            assert.equal(params.has('runId'), false);
            assert.equal(params.has(node ? 'allNodes' : 'nodeId'), false);
        }
        assert.equal(sut.location.searchParams.get('clientId'), 'items');
        assert.equal(sut.location.searchParams.get('dashboardView'), 'window');
        assert.equal(new URL(sut.requests.at(-1)).searchParams.get('view'), 'dotnet');
        assert.equal(sut.plots.at(-1).layout.uirevision, sut.root.dataset.url);
        assert.equal(sut.scheduled.size, 1);
    }
    sut.fail();
    sut.nodeSelect.value = 'worker_b';
    sut.fire(sut.nodeSelect, 'change'); await flush();
    assert.equal(sut.nodeSelect.value, 'worker_a');
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_a');
    assert.equal(sut.root.stale, true);
    sut.window.bdkMetricsGraphState.dispose();
});

test('Metrics keeps simultaneous process CPU observations in independent traces with one legend entry', async () => {
    const sut = fixture(); await flush();
    sut.setPayload({ enabled: true, observed: true, samples: [], ownerSeries: [
        { nodeId: 'worker_a', label: 'worker_a/run_a', samples: [{ at: '2026-12-11T12:00:00Z', values: { cpu: 20 } }] },
        { nodeId: 'worker_a', label: 'worker_a/run_b', samples: [{ at: '2026-12-11T12:00:00Z', values: { cpu: 40 } }] }
    ] });
    await sut.refresh();
    assert.equal(sut.hosts[0].traces.length, 2);
    assert.deepEqual(Array.from(sut.hosts[0].traces[0].y), [20]);
    assert.deepEqual(Array.from(sut.hosts[0].traces[1].y), [40]);
    const [first, second] = sut.hosts[0].traces;
    assert.equal(first.name, 'Process');
    assert.equal(second.name, first.name);
    assert.equal(first.showlegend, true);
    assert.equal(second.showlegend, false);
    assert.equal(second.legendgroup, first.legendgroup);
    assert.deepEqual(second.line, first.line);
    assert.equal(second.hovertemplate, undefined);
    sut.window.bdkMetricsGraphState.dispose();
});

test('storage legends group read and write across nodes while hover identifies the source', async () => {
    const sut = fixture(); await flush();
    const owners = ['worker_a', 'worker_b'].map(nodeId => ({
        nodeId, label: nodeId + '/run', samples: [{ at: '2026-12-11T12:00:00Z', read: 1, write: 2 }]
    }));
    const traces = sut.window.bdkDashboard.metricTraces({ ownerSeries: owners, samples: [] },
        [{ instrumentName: 'read', label: 'Read' }, { instrumentName: 'write', label: 'Write' }], ['blue', 'green']);
    assert.deepEqual(traces.filter(trace => trace.showlegend).map(trace => trace.name), ['Read', 'Write']);
    assert.deepEqual(traces.map(trace => trace.y[0]), [1, 2, 1, 2]);
    assert.equal(traces[2].legendgroup, traces[0].legendgroup);
    assert.equal(traces[2].meta, 'worker_b');
    assert.match(traces[2].hovertemplate, /%\{meta\}/);
    sut.window.bdkMetricsGraphState.dispose();
});

test('Database renders sparse series with aligned UTC ranges and one fragment refresh cadence', async () => {
    const sut = fixture({ database: true }); await flush();
    assert.equal(sut.requests.length, 0);
    assert.equal(sut.clickListeners(), 1);
    assert.equal(sut.scheduled.size, 1);
    assert.deepEqual(sut.plots.map(plot => plot.layout.yaxis.title.text), ['KiB/s', 'ms', 'MiB', '%']);
    assert.ok(sut.plots.every(plot => plot.layout.yaxis.exponentformat === 'none'));
    assert.ok(sut.plots.every(plot => plot.config.displayModeBar === false));
    assert.deepEqual(sut.plots.map(plot => plot.host.parentElement.children[0].id),
        ['header-Throughput', 'header-Latency', 'header-Size', 'header-CPU utilization']);
    assert.match(sut.plots[0].traces[0].hovertemplate, /%\{y:,.6~f\} KiB\/s/);
    assert.ok(sut.plots.every(plot => plot.traces[0].connectgaps === false));
    for (const { layout, config } of sut.plots) {
        assert.equal(layout.dragmode, 'zoom');
        assert.equal(config.doubleClick, 'autosize');
        assert.equal(layout.xaxis.range, undefined);
        assert.equal(layout.xaxis.autorangeoptions.minallowed, Date.parse('2026-12-11T11:59:54Z'));
        assert.equal(layout.xaxis.autorangeoptions.maxallowed, Date.parse('2026-12-11T12:05:06Z'));
    }
    assert.deepEqual(Array.from(sut.plots[0].traces[0].y), [20, null, 11.25]);
    assert.deepEqual(Array.from(sut.plots[2].traces[0].y), [10, 10.25]);
    assert.deepEqual(Array.from(sut.plots[3].traces[0].y), [0, null, 37.5]);
    assert.equal(sut.plots[3].layout.yaxis.rangemode, 'tozero');
    assert.match(sut.plots[3].traces[0].hovertemplate, /%\{y:,.6~f\} %</);
    assert.ok(sut.plots.every(plot => plot.traces[0].name !== 'Unsupported times'));

    await sut.refresh();
    sut.scheduled.values().next().value.callback(); await flush();
    assert.equal(sut.requests.length, 2);
    assert.ok(sut.requests.every(url => new URL(url).searchParams.get('resourceId') === databaseId));
    assert.equal(sut.plots[0].host, sut.plots[8].host);
    assert.equal(sut.plots[0].layout.uirevision, sut.plots[8].layout.uirevision);
    sut.fire(sut.document, 'bdk-dashboard-theme-changed'); await flush();
    assert.equal(sut.plots[0].host, sut.plots[12].host);
    sut.document.hidden = true;
    sut.fire(sut.document, 'visibilitychange'); await sut.refresh();
    assert.equal(sut.requests.length, 2);
    sut.document.hidden = false;
    sut.fire(sut.document, 'visibilitychange'); await flush();
    assert.equal(sut.requests.length, 3);

    const previous = sut.plots.length;
    sut.failRefresh(); await sut.refresh();
    assert.equal(sut.content.stale, true);
    assert.match(sut.status.textContent, /Refresh failed/);
    assert.equal(sut.document.getElementById('metrics-chart-status').textContent, '');
    assert.equal(sut.plots.length, previous);
    assert.equal(sut.collect.disabled, true);
    sut.fire(sut.window, 'pagehide');
    assert.equal(sut.disconnected(), true);
    assert.equal(sut.purged.length, 4);
    assert.equal(sut.scheduled.size, 0);
});

test('Database chart status only appears when rendering fails and clears on recovery', async () => {
    const sut = fixture({ database: true }); await flush();
    const status = sut.document.getElementById('metrics-chart-status');
    assert.equal(status.textContent, '');

    const loadPlotly = sut.window.bdkDashboard.loadPlotly;
    sut.window.bdkDashboard.loadPlotly = async () => { throw new Error('Chart library unavailable'); };
    await sut.refresh();
    assert.match(status.textContent, /chart unavailable/i);

    sut.window.bdkDashboard.loadPlotly = loadPlotly;
    await sut.refresh();
    assert.equal(status.textContent, '');
    sut.window.bdkMetricsGraphState.dispose();
});

test('Failed resource changes report the failure only in the refresh header', async () => {
    const sut = fixture({ database: true }); await flush();
    sut.failRefresh();
    sut.resource.value = instanceId;
    sut.fire(sut.resource, 'change');
    await flush();

    assert.match(sut.status.textContent, /Refresh failed/);
    assert.equal(sut.document.getElementById('metrics-chart-status').textContent, '');
    assert.equal(sut.applied.dataset.resourceId, databaseId);
    assert.equal(sut.collect.disabled, true);
    sut.window.bdkMetricsGraphState.dispose();
});

test('Database discards a late selection and pins resource, node and run across changes', async () => {
    const sut = fixture({ database: true }); await flush();
    const release = sut.holdRefresh();
    await sut.refresh();
    sut.resource.value = instanceId;
    sut.fire(sut.resource, 'change');
    assert.equal(sut.collect.disabled, true);
    release(); await flush();
    assert.equal(sut.plots.length, 5);
    assert.equal(sut.purged.length, 3);
    assert.equal(sut.plots[4].host, sut.plots[3].host);
    assert.notEqual(sut.plots[4].layout.uirevision, sut.plots[3].layout.uirevision);
    assert.equal(sut.resource.value, instanceId);
    assert.equal(sut.applied.dataset.resourceId, instanceId);
    assert.equal(sut.location.searchParams.get('resourceId'), instanceId);
    assert.equal(new URL(sut.links[0].href).searchParams.get('resourceId'), instanceId);
    assert.equal(new URL(sut.requests[1]).searchParams.get('resourceId'), instanceId);
    sut.runSelect.value = '0123456789abcdef0123456789abcdef';
    sut.fire(sut.selectedForm, 'submit', { preventDefault() {} });
    assert.equal(sut.location.searchParams.get('resourceId'), instanceId);
    assert.equal(sut.location.searchParams.get('nodeId'), 'worker_a');
    assert.equal(sut.location.searchParams.get('runId'), sut.runSelect.value);
    sut.window.bdkMetricsGraphState.dispose();
});

test('Collect snapshot posts a single resource and waits for publication on the shared refresher', async () => {
    const sut = fixture({ database: true }); await flush();
    sut.fire(sut.collect, 'click');
    assert.equal(sut.collect.disabled, true);
    sut.fire(sut.collect, 'click');
    await flush();
    assert.equal(sut.collectRequests.length, 1);
    assert.equal(sut.collectRequests[0].options.headers['X-Requested-With'], 'fetch');
    assert.equal(new URL(sut.collectRequests[0].url).search, '?resourceId=' + databaseId);
    assert.equal(sut.tools.open, false);
    assert.equal(sut.messages.length, 0);
    assert.equal(sut.status.textContent, 'Snapshot queued');
    assert.equal(sut.requests.length, 0);
    assert.equal(sut.scheduled.size, 1);
    sut.applied.dataset.canCollect = 'false';
    await sut.refresh();
    assert.match(sut.status.textContent, /^Updated /);
    assert.equal(sut.collect.disabled, true);
    sut.window.bdkMetricsGraphState.dispose();
});

test('Collect snapshot reports partial or failed queueing inline and leaves refresh available', async () => {
    for (const [options, expected] of [[{ rejected: 1 }, /1 queued · 1 rejected/], [{ collectStatus: 409 }, /inactive/], [{ collectStatus: 503 }, /could not be queued/]]) {
        const sut = fixture({ database: true, ...options }); await flush();
        sut.fire(sut.collect, 'click'); await flush();
        assert.match(sut.status.textContent, expected);
        assert.equal(sut.messages.length, 0);
        assert.equal(sut.collect.disabled, false);
        assert.equal(sut.scheduled.size, 1);
        sut.window.bdkMetricsGraphState.dispose();
    }
});

test('Changing the resource during collection refreshes the new selection without carrying the receipt over', async () => {
    const sut = fixture({ database: true }); await flush();
    sut.fire(sut.collect, 'click');
    sut.resource.value = instanceId;
    sut.fire(sut.resource, 'change');
    await flush();
    assert.equal(new URL(sut.collectRequests[0].url).searchParams.get('resourceId'), databaseId);
    assert.equal(sut.requests.length, 1);
    assert.equal(sut.applied.dataset.resourceId, instanceId);
    assert.match(sut.status.textContent, /^Updated /);
    assert.equal(sut.messages.length, 0);
    sut.window.bdkMetricsGraphState.dispose();
});
