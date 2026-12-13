// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.resolve(__dirname, '../../../../src/Presentation.Web/Dashboard/Pages/ChartFocus.cshtml'), 'utf8');
const script = source.match(/<script>([\s\S]*?)<\/script>/)[1];

test('expansion moves only the selected live plot and restores keyboard focus on close', () => verifyExpansion(false));
test('expanded diagnostics share the node selector and restore its new value on close', () => verifyExpansion(true));

function verifyExpansion(nodeMetric) {
    let click, dialog, focused, tooltip;
    const resized = [];
    const window = {
        Plotly: { Plots: { async resize(plot) { resized.push(plot); } } },
        bootstrap: { Tooltip: { getOrCreateInstance(button, options) {
            tooltip = { button, options, dispose() { this.disposed = true; } };
            return tooltip;
        } } }
    };
    function createDialog() {
        const listeners = {};
        const heading = { append(title, help) { this.textContent = title; this.help = help; } };
        const close = { addEventListener(name, callback) { this[name] = callback; } };
        return {
            heading, closeButton: close, plots: [],
            setAttribute(name, value) { this[name] = value; },
            querySelector(selector) { return selector === '.modal-title' ? heading : close; },
            addEventListener(name, callback) { listeners[name] = callback; },
            append(...plots) { this.plots.push(...plots); },
            showModal() { dialog = this; },
            close() { listeners.close(); }
        };
    }
    let restoredPicker;
    const picker = {
        value: 'worker_a',
        replaceWith(slot) { slot.replaceWith = original => { restoredPicker = original; }; }
    };
    const document = {
        querySelector(selector) { return selector === '[data-chart-node-picker]' ? picker : null; },
        createComment() { return {}; },
        addEventListener(name, callback) { if (name === 'click') click = callback; },
        getElementById() { return { content: { firstElementChild: { cloneNode: createDialog } } }; },
        createElement() { return { style: {}, append() {} }; }
    };
    vm.runInNewContext(script, { document, window });

    function card(title) {
        const plot = {
            hasAttribute: name => nodeMetric && name === 'data-node-metric',
            isConnected: true, offsetHeight: 245, classList: { contains: () => true },
            replaceWith(slot) {
                card.plot = null;
                slot.replaceWith = original => { card.plot = original; };
            }
        };
        const help = {
            label: title + ' explanation', 'aria-describedby': 'card-tooltip',
            cloneNode() { return { ...this }; },
            removeAttribute(name) { delete this[name]; }
        };
        const header = { querySelector: () => help };
        const card = { plot, help, querySelector: () => card.plot };
        const trigger = {
            dataset: { dashboardChartExpand: title },
            closest: selector => selector === '.card' ? card : header, isConnected: true, focus() { focused = this; }
        };
        card.trigger = trigger;
        return card;
    }

    const memory = card('Memory History'), gc = card('GC Pressure History');
    const original = [memory.plot, gc.plot];
    click({ target: { closest: () => gc.trigger }, preventDefault() {} });
    assert.equal(dialog.heading.textContent, 'GC Pressure History');
    assert.equal(dialog.heading.help.label, gc.help.label);
    assert.equal(dialog.heading.help['aria-describedby'], undefined);
    assert.equal(gc.help['aria-describedby'], 'card-tooltip');
    assert.equal(tooltip.button, dialog.heading.help);
    assert.equal(tooltip.options.container, dialog);
    assert.deepEqual(dialog.plots, nodeMetric ? [picker, original[1]] : [original[1]]);
    assert.equal(memory.plot, original[0]);
    assert.equal(gc.plot, null);
    dialog.plots.at(-1).latest = 13;
    if (nodeMetric) dialog.plots[0].value = 'worker_b';
    dialog.closeButton.click();
    assert.equal(restoredPicker, nodeMetric ? picker : undefined);
    if (nodeMetric) assert.equal(restoredPicker.value, 'worker_b');
    assert.equal(tooltip.disposed, true);
    assert.equal(gc.plot, original[1]);
    assert.equal(gc.plot.latest, 13);
    assert.equal(focused, gc.trigger);
    assert.deepEqual(resized, [gc.plot, gc.plot]);
}
