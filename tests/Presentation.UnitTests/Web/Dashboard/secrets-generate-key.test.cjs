const test = require('node:test');
const assert = require('node:assert/strict');
const { webcrypto } = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.resolve(__dirname, '../../../../src/Presentation.Web/Secrets/Dashboard/Pages/GenerateMasterKey.cshtml'), 'utf8');
const script = source.split('<script>')[1].split('</script>')[0];

function fixture(crypto = webcrypto) {
    const key = { textContent: '' };
    const copy = { disabled: true, dataset: {} };
    const error = { textContent: '' };
    const listeners = {};
    const addEventListener = (name, handler) => { listeners[name] = handler; };
    const dialog = {
        addEventListener,
        querySelector: selector => ({ 'code': key, '.modal-body button': copy, '[role="alert"]': error })[selector]
    };
    const document = { getElementById: id => id === 'secret-generate-key-dialog' && dialog };
    vm.runInNewContext(script, { document, window: { crypto, addEventListener }, btoa });
    return { key, copy, error, open: listeners['shown.bs.modal'], close: listeners['hidden.bs.modal'], leave: listeners.pagehide };
}

test('opening the dialog generates a fresh 32-byte Base64 key locally and dismissal clears both copies', () => {
    const sut = fixture();
    const assertCleared = () => {
        assert.equal(sut.key.textContent, '');
        assert.equal(sut.copy.dataset.dashboardCopy, undefined);
        assert.equal(sut.copy.disabled, true);
    };
    assertCleared();
    sut.open();
    const first = sut.key.textContent;
    const bytes = Buffer.from(first, 'base64');
    assert.equal(bytes.length, 32);
    assert.equal(bytes.toString('base64'), first);
    assert.equal(sut.copy.dataset.dashboardCopy, first);
    assert.equal(sut.copy.disabled, false);
    sut.close();
    assertCleared();
    sut.open();
    assert.notEqual(sut.key.textContent, first);
    assert.equal(sut.key.textContent.length, 44);
    sut.leave();
    assertCleared();
});

test('a failed source of randomness leaves no key or copy action and clears the byte buffer', () => {
    let bytes;
    const sut = fixture({ getRandomValues(buffer) {
        bytes = buffer;
        bytes.fill(123);
        throw new Error('unavailable');
    } });
    sut.open();
    assert.ok(bytes.every(value => value === 0));
    assert.equal(sut.key.textContent, '');
    assert.equal(sut.copy.dataset.dashboardCopy, undefined);
    assert.equal(sut.copy.disabled, true);
    assert.match(sut.error.textContent, /could not generate/);
    sut.close();
    assert.equal(sut.error.textContent, '');
});
