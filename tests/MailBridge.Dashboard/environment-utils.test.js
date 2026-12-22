'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {
    DEFAULT_VARIABLE_NAME,
    resolveEnvironmentVariableName
} = require('../../src/MailBridge.Dashboard/wwwroot/environment-utils.js');

test('blank name uses the default when no saved variable exists', () => {
    assert.deepEqual(resolveEnvironmentVariableName('', []), {
        name: DEFAULT_VARIABLE_NAME,
        usedDefault: true,
        defaultExists: false
    });
    assert.deepEqual(resolveEnvironmentVariableName('   ', []), {
        name: DEFAULT_VARIABLE_NAME,
        usedDefault: true,
        defaultExists: false
    });
});

test('blank name uses the default alongside other saved variables', () => {
    const result = resolveEnvironmentVariableName('', [{ name: 'CUSTOM_SETTING' }]);
    assert.equal(result.name, DEFAULT_VARIABLE_NAME);
    assert.equal(result.usedDefault, true);
    assert.equal(result.defaultExists, false);
});

test('blank name does not replace an existing default variable', () => {
    const result = resolveEnvironmentVariableName('', [
        { name: 'MAILBRIDGE_PROBE_PASSWORD' },
        { name: 'CUSTOM_SETTING' }
    ]);
    assert.deepEqual(result, {
        name: '',
        usedDefault: false,
        defaultExists: true
    });
});

test('existing default detection ignores case and surrounding whitespace', () => {
    const result = resolveEnvironmentVariableName('', [{ name: ' mailbridge_probe_password ' }]);
    assert.equal(result.defaultExists, true);
    assert.equal(result.name, '');
});

test('explicit names are preserved even when the default exists', () => {
    const entries = [{ name: 'MAILBRIDGE_PROBE_PASSWORD' }];
    assert.deepEqual(resolveEnvironmentVariableName('CUSTOM_SETTING', entries), {
        name: 'CUSTOM_SETTING',
        usedDefault: false,
        defaultExists: false
    });
    assert.deepEqual(resolveEnvironmentVariableName(' MAILBRIDGE_PROBE_PASSWORD ', entries), {
        name: 'MAILBRIDGE_PROBE_PASSWORD',
        usedDefault: false,
        defaultExists: false
    });
});

test('missing entry lists are treated as empty', () => {
    assert.deepEqual(resolveEnvironmentVariableName(undefined, null), {
        name: DEFAULT_VARIABLE_NAME,
        usedDefault: true,
        defaultExists: false
    });
});
