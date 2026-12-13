const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.resolve(__dirname, '../../../../src/Presentation.Web.Storage/Pages/StorageUsageScript.cshtml'), 'utf8');
const script = source.match(/<script>([\s\S]*?)<\/script>/)[1];
const registeredType = 'Contoso.Orders.Invoice, Contoso.Application';
const legacyType = 'Contoso.Legacy.Invoice, Contoso.Application';

class Element {
    constructor() { this.children = []; this.events = {}; this.value = ''; this.clientWidth = 600; }
    append(...items) { this.children.push(...items); }
    add(item) { this.append(item); }
    replaceChildren(...items) { this.children = items; }
    get options() { return this.children; }
    get firstElementChild() { return this.children[0]; }
    addEventListener(name, callback) { this.events[name] = callback; }
    requestSubmit() { this.events.submit({ preventDefault() {} }); }
}

class Select extends Element {
    get value() { return this.selected || ''; }
    set value(value) { this.selected = this.children?.some(option => option.value === value) ? value : ''; }
}

class Option extends Element {
    constructor(text, value) { super(); this.text = text; this.textContent = text; this.value = value; }
}

async function fixture({ selected = '', scopes = [registeredType, legacyType], feature = 'Documents', collectionAvailable = true,
    sendCollection = async () => ({ status: 202, json: async () => ({ message: 'Snapshot collection queued.' }) }) } = {}) {
    const elements = new Map();
    const element = id => {
        if (!elements.has(id)) elements.set(id, new Element());
        return elements.get(id);
    };
    const rootPath = '/ops/storage/' + feature.toLowerCase() + '/usage';
    element('storage-usage').dataset = { feature, url: rootPath + '/data', collectUrl: rootPath + '/collect' };
    const client = new Select(); client.add(new Option('All clients', '')); elements.set('usage-client', client);
    const scope = feature === 'Documents' ? new Select() : new Element();
    if (feature === 'Documents') scope.add(new Option('All document types', ''));
    elements.set('usage-scope', scope);
    const observation = { value: 100, isStale: false };
    const totals = { itemCount: observation, directoryCount: observation, payloadBytes: observation, originalBytes: observation, storedBytes: observation, compressionRatio: 1 };
    const payload = {
        clients: [{ clientId: 'orders', clientName: 'default', documentType: registeredType }],
        collectionAvailable,
        history: [],
        snapshot: { totals, scopes: [], physicalSize: { dataBytes: 100, dimensionsBytes: 10, totalBytes: 110 }, state: 'Available', isPartial: false }
    };
    const setScopes = values => { payload.snapshot.scopes = values.map(value => ({ ...totals, scope: value, state: 'Available' })); };
    setScopes(scopes);
    const search = selected ? '?scope=' + encodeURIComponent(selected) : '';
    const location = { origin: 'https://dashboard.test', search, href: 'https://dashboard.test/ops/storage/documents/usage' + search };
    let configuration, pending, refreshes = 0;
    const requests = [];
    const refresher = { refresh() { refreshes++; pending = configuration.applyResponse(null, JSON.stringify(payload)); return pending; }, cancel() {} };
    const context = {
        document: { getElementById: element, createElement: () => new Element(), addEventListener() {}, removeEventListener() {} },
        window: {
            innerWidth: 1280, addEventListener() {},
            bdkDashboard: {
                createRefresher: options => { configuration = options; return refresher; },
                loadPlotly: async () => ({ react: async (host, traces, layout) => { host.layout = layout; } }), getChartTheme: () => ({}),
                createPlotlyLayout: options => ({ ...options, xaxis: {}, yaxis: {} })
            }
        },
        location, history: { replaceState(_state, _title, url) { location.href = url.href; } },
        URL, URLSearchParams, Option,
        fetch: async (url, options) => { requests.push({ url, ...options }); return await sendCollection(); },
        ResizeObserver: class { observe() {} disconnect() {} }, requestAnimationFrame: () => 1, cancelAnimationFrame() {}
    };
    await vm.runInNewContext(script, context);
    await pending;
    return {
        scope,
        itemChart: element('usage-items-chart'),
        requests,
        collectButton: element('usage-collect'),
        collectionStatus: element('usage-collection-status'),
        collect: () => element('usage-collect').events.click(),
        refreshCount: () => refreshes,
        requestScope: () => new URL(configuration.buildUrl()).searchParams.get('scope'),
        pageScope: () => new URL(location.href).searchParams.get('scope'),
        refresh: async values => { setScopes(values); await refresher.refresh(); },
        apply: async () => { element('usage-filters').requestSubmit(); await pending; },
        reset: async () => { element('usage-reset').events.click(); await pending; }
    };
}

test('zoom survives refresh and resets when a different document type with the same short name is applied', async () => {
    const sut = await fixture({ selected: registeredType });
    const initial = sut.itemChart.layout.uirevision;
    sut.scope.value = legacyType;
    await sut.refresh([registeredType, legacyType]);
    assert.equal(sut.itemChart.layout.uirevision, initial);
    await sut.apply();
    assert.notEqual(sut.itemChart.layout.uirevision, initial);
});

test('observed document types without a registered client remain selectable with short labels and distinct identities', async () => {
    const sut = await fixture();

    assert.equal(sut.scope.options.length, 3);
    assert.deepEqual(new Set(sut.scope.options.map(option => option.value)), new Set(['', registeredType, legacyType]));
    assert.ok(sut.scope.options.filter(option => option.value).every(option => option.text === 'Invoice'));
    assert.equal(sut.scope.options.find(option => option.value === legacyType).title, legacyType);
    sut.scope.value = legacyType;
    await sut.apply();
    assert.equal(sut.requestScope(), legacyType);
    assert.equal(sut.pageScope(), legacyType);
});

for (const feature of ['Documents', 'Blobs', 'Files']) {
    test(`${feature} Tools action submits a feature-wide request without refreshing cached data`, async () => {
        const sut = await fixture({ feature, selected: legacyType });

        await sut.collect();

        assert.equal(sut.requests.length, 1);
        assert.equal(sut.requests[0].url, '/ops/storage/' + feature.toLowerCase() + '/usage/collect');
        assert.equal(sut.requests[0].method, 'POST');
        assert.equal(sut.requests[0].headers['X-Requested-With'], 'fetch');
        assert.equal(sut.requests[0].credentials, 'same-origin');
        assert.equal(sut.refreshCount(), 1);
        assert.equal(sut.requestScope(), legacyType);
        assert.equal(sut.collectionStatus.textContent, 'Snapshot collection queued.');
    });
}

test('collection admission disables repeated clicks and remains disabled during a concurrent cache refresh', async () => {
    let finish;
    const response = new Promise(resolve => { finish = resolve; });
    const sut = await fixture({ sendCollection: () => response });
    const first = sut.collect();

    await sut.collect();
    await sut.refresh([registeredType]);

    assert.equal(sut.requests.length, 1);
    assert.equal(sut.collectButton.disabled, true);
    finish({ status: 202, json: async () => ({ message: 'Queued' }) });
    await first;
    assert.equal(sut.collectButton.disabled, false);
});

test('unavailable collection cannot submit a request', async () => {
    const sut = await fixture({ collectionAvailable: false });

    await sut.collect();

    assert.equal(sut.collectButton.disabled, true);
    assert.equal(sut.requests.length, 0);
});

test('collection rejection displays the server message and permits retry', async () => {
    const sut = await fixture({ sendCollection: async () => ({ status: 503, json: async () => ({ detail: 'Collector busy' }) }) });

    await sut.collect();

    assert.equal(sut.collectionStatus.textContent, 'Collector busy');
    assert.equal(sut.collectButton.disabled, false);
    assert.equal(sut.refreshCount(), 1);
});

test('a redirected login page is not reported as an accepted collection', async () => {
    const sut = await fixture({ sendCollection: async () => ({ status: 200, json: async () => { throw new SyntaxError('HTML response'); } }) });

    await sut.collect();

    assert.match(sut.collectionStatus.textContent, /could not be queued/);
    assert.equal(sut.collectButton.disabled, false);
});

for (const observed of [true, false]) {
    test(`restoring a document scope preserves its full identifier through Apply when observed=${observed}`, async () => {
        const sut = await fixture({ selected: legacyType, scopes: observed ? [registeredType, legacyType] : [registeredType] });

        assert.equal(sut.scope.value, legacyType);
        await sut.apply();
        assert.equal(sut.scope.value, legacyType);
        assert.equal(sut.requestScope(), legacyType);
        assert.equal(sut.pageScope(), legacyType);
    });
}

test('refresh retains an unapplied type selection when it is absent from the next sample', async () => {
    const sut = await fixture();
    sut.scope.value = legacyType;

    await sut.refresh([registeredType]);

    assert.equal(sut.scope.value, legacyType);
    assert.equal(sut.requestScope(), null);
    await sut.apply();
    assert.equal(sut.requestScope(), legacyType);
    await sut.reset();
    assert.equal(sut.scope.value, '');
    assert.equal(sut.requestScope(), null);
    assert.equal(sut.pageScope(), null);
});
