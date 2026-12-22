(function (root, factory) {
    'use strict';

    const api = factory();
    if (typeof module === 'object' && module.exports) {
        module.exports = api;
    } else {
        root.MailBridgeEnvironment = api;
    }
}(typeof globalThis !== 'undefined' ? globalThis : this, function () {
    'use strict';

    const DEFAULT_VARIABLE_NAME = 'MAILBRIDGE_PROBE_PASSWORD';

    function hasEntryWithName(entries, candidate) {
        if (!Array.isArray(entries)) {
            return false;
        }

        return entries.some((entry) => {
            const existing = entry && typeof entry.name === 'string' ? entry.name.trim().toUpperCase() : '';
            return existing === candidate;
        });
    }

    /**
     * Resolves the environment variable name to save from the form input.
     * An explicit name is preserved. A blank name falls back to
     * MAILBRIDGE_PROBE_PASSWORD only when no entry with that name exists, so an
     * existing value is never replaced by the default.
     */
    function resolveEnvironmentVariableName(rawName, entries) {
        const explicit = typeof rawName === 'string' ? rawName.trim() : '';
        if (explicit) {
            return { name: explicit, usedDefault: false, defaultExists: false };
        }

        if (hasEntryWithName(entries, DEFAULT_VARIABLE_NAME)) {
            return { name: '', usedDefault: false, defaultExists: true };
        }

        return { name: DEFAULT_VARIABLE_NAME, usedDefault: true, defaultExists: false };
    }

    return { DEFAULT_VARIABLE_NAME, resolveEnvironmentVariableName };
}));
