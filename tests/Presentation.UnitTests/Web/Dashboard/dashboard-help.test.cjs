// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.resolve(__dirname, '../../../../src/Presentation.Web/Dashboard/Pages/_DashboardLayout.cshtml'), 'utf8');
const setup = source.match(/function setupTooltips\(\) \{[\s\S]*?\n        \}/)[0];

test('help added after setup responds to taps and consumes Escape only while open', () => {
    const listeners = {};
    const document = {
        addEventListener(type, handler, capture) { listeners[type] = { handler, capture }; },
        querySelectorAll: () => []
    };
    const calls = [];
    let open = false;
    const tooltip = {
        show() { open = true; calls.push('show'); },
        hide() { open = false; calls.push('hide'); }
    };
    const bootstrap = { Tooltip: { getOrCreateInstance: () => tooltip, getInstance: () => tooltip } };
    vm.runInNewContext(setup + '\nsetupTooltips();', { document, bootstrap, syncSidebarTooltips() {} });
    const button = {
        focus(options) { assert.equal(options.preventScroll, true); calls.push('focus'); },
        hasAttribute: name => name === 'aria-describedby' && open
    };
    const icon = { closest: selector => selector === '[data-dashboard-help]' || open ? button : null };
    const escape = {
        target: icon, key: 'Escape',
        preventDefault() { calls.push('prevent'); },
        stopPropagation() { calls.push('stop'); }
    };
    assert.equal(listeners.keydown.capture, true);
    listeners.click.handler({ target: icon });
    listeners.keydown.handler({ ...escape, key: 'Tab' });
    listeners.keydown.handler(escape);
    listeners.keydown.handler(escape);
    assert.deepEqual(calls, ['focus', 'show', 'prevent', 'stop', 'hide']);
});
