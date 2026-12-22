(() => {
    'use strict';

    const STATUS_URL = '/api/v1/status';
    const LOGS_URL = '/api/v1/logs?lines=200';
    const POLL_INTERVAL_MS = 3000;
    const LOG_POLL_INTERVAL_MS = 2000;
    const BACKUP_POLL_INTERVAL_MS = 1000;
    const BACKUP_LIST_POLL_INTERVAL_MS = 5000;
    const LOG_LINE_LIMIT = 200;
    const LOG_FOLLOW_THRESHOLD_PX = 30;
    const ENVIRONMENT_NAME_PATTERN = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;
    const environmentUtils = window.MailBridgeEnvironment;
    const SMTP_SIZE_KEY = 'Smtp:MaxMessageSizeBytes';
    const BYTES_PER_MIB = 1024 * 1024;
    const SETTINGS_SECTION_TITLES = {
        synchronization: 'Synchronisation',
        requestBudget: 'Provider request budget',
        browser: 'Browser',
        mailServer: 'Mail server',
        logging: 'Logging',
        storage: 'Storage'
    };
    const DATA_DIRECTORY_SOURCE_LABELS = {
        argument: 'command line --data-dir',
        environment: 'MAILBRIDGE_DATA_DIR',
        pointer: 'saved pointer file',
        default: 'platform default'
    };
    const TAB_CONFIG = [
        { name: 'overview', buttonRef: 'tabOverview', panelRef: 'panelOverview' },
        { name: 'accounts', buttonRef: 'tabAccounts', panelRef: 'panelAccounts' },
        { name: 'mail', buttonRef: 'tabMail', panelRef: 'panelMail' },
        { name: 'backups', buttonRef: 'tabBackups', panelRef: 'panelBackups' },
        { name: 'logs', buttonRef: 'tabLogs', panelRef: 'panelLogs' },
        { name: 'settings', buttonRef: 'tabSettings', panelRef: 'panelSettings' }
    ];

    const state = {
        status: null,
        lastUpdated: null,
        connectionError: null,
        statusLoading: false,
        pending: new Set(),
        activeTab: 'overview',
        credential: null,
        removeAccount: null,
        folderBrowser: null,
        folderRequest: 0,
        folderMessageRequest: 0,
        openFolderDetails: new Set(),
        backups: {
            directory: '',
            items: null,
            loaded: false,
            loading: false,
            listError: null,
            error: null,
            statusError: null,
            operation: null,
            requesting: false,
            polling: false
        },
        backupFile: null,
        restore: null,
        restoreBusy: false,
        removeBackup: null,
        removeBackupBusy: false,
        environment: null,
        environmentRequest: 0,
        settings: {
            data: null,
            loaded: false,
            loading: false,
            saving: false,
            error: null,
            loadError: null,
            draft: {},
            initial: {},
            errors: {}
        },
        storage: {
            data: null,
            loaded: false,
            loading: false,
            error: null,
            loadError: null,
            moveBusy: false,
            cleanupBusy: false,
            restarting: false,
            cleanup: null,
            lastMigrationId: null,
            lastMigrationStatus: null
        },
        logs: {
            data: null,
            error: null,
            loading: false,
            paused: false,
            follow: true,
            scrollTop: 0
        }
    };

    const refs = {};
    const numberFormatter = new Intl.NumberFormat();
    const dateFormatter = new Intl.DateTimeFormat(undefined, {
        dateStyle: 'medium',
        timeStyle: 'short'
    });
    const timeFormatter = new Intl.DateTimeFormat(undefined, {
        timeStyle: 'medium'
    });
    const relativeFormatter = new Intl.RelativeTimeFormat(undefined, {
        numeric: 'auto',
        style: 'short'
    });

    function byId(id) {
        return document.getElementById(id);
    }

    function element(tagName, className, text) {
        const node = document.createElement(tagName);
        if (className) {
            node.className = className;
        }
        if (text !== undefined && text !== null) {
            node.textContent = String(text);
        }
        return node;
    }

    function icon(name, className = 'icon') {
        const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
        svg.setAttribute('class', className);
        svg.setAttribute('aria-hidden', 'true');
        svg.setAttribute('focusable', 'false');
        use.setAttribute('href', `#icon-${name}`);
        svg.append(use);
        return svg;
    }

    function setBusy(button, busy) {
        if (!button) {
            return;
        }
        if (busy) {
            button.setAttribute('aria-busy', 'true');
        } else {
            button.removeAttribute('aria-busy');
        }
    }

    function setInlineError(node, message) {
        const text = typeof message === 'string' ? message.trim() : '';
        node.textContent = text;
        node.hidden = !text;
    }

    function toDate(value) {
        if (!value) {
            return null;
        }
        const date = new Date(value);
        return Number.isNaN(date.getTime()) ? null : date;
    }

    function formatDate(value, fallback = 'Never') {
        const date = toDate(value);
        return date ? dateFormatter.format(date) : fallback;
    }

    function formatRelativeTime(value) {
        const date = toDate(value);
        if (!date) {
            return 'Never';
        }

        const elapsedSeconds = Math.round((date.getTime() - Date.now()) / 1000);
        const absoluteSeconds = Math.abs(elapsedSeconds);
        if (absoluteSeconds < 45) {
            return 'just now';
        }

        const ranges = [
            { limit: 3600, divisor: 60, unit: 'minute' },
            { limit: 86400, divisor: 3600, unit: 'hour' },
            { limit: 604800, divisor: 86400, unit: 'day' },
            { limit: Infinity, divisor: 604800, unit: 'week' }
        ];
        const range = ranges.find((item) => absoluteSeconds < item.limit);
        return relativeFormatter.format(Math.round(elapsedSeconds / range.divisor), range.unit);
    }

    function formatDuration(value) {
        const totalSeconds = Number(value);
        if (!Number.isFinite(totalSeconds) || totalSeconds < 0) {
            return 'unknown';
        }

        const seconds = Math.floor(totalSeconds);
        if (seconds < 60) {
            return `${seconds}s`;
        }

        const days = Math.floor(seconds / 86400);
        const hours = Math.floor((seconds % 86400) / 3600);
        const minutes = Math.floor((seconds % 3600) / 60);
        if (days > 0) {
            return `${days}d ${hours}h`;
        }
        if (hours > 0) {
            return `${hours}h ${minutes}m`;
        }
        return `${minutes}m`;
    }

    function formatCount(value) {
        const number = Number(value);
        return Number.isFinite(number) ? numberFormatter.format(number) : 'N/A';
    }

    function isKnownNumber(value) {
        return typeof value === 'number' && Number.isFinite(value);
    }

    function sumKnownNumbers(values) {
        let total = 0;
        let found = false;
        values.forEach((value) => {
            if (isKnownNumber(value)) {
                total += value;
                found = true;
            }
        });
        return found ? total : null;
    }

    function formatBytes(value) {
        const bytes = Number(value);
        if (!Number.isFinite(bytes) || bytes < 0) {
            return 'Unknown size';
        }
        if (bytes < 1024) {
            return `${numberFormatter.format(Math.round(bytes))} B`;
        }

        const units = ['KB', 'MB', 'GB', 'TB'];
        let amount = bytes / 1024;
        let unitIndex = 0;
        while (amount >= 1024 && unitIndex < units.length - 1) {
            amount /= 1024;
            unitIndex += 1;
        }
        const formatted = new Intl.NumberFormat(undefined, {
            maximumFractionDigits: amount >= 100 ? 0 : 1
        }).format(amount);
        return `${formatted} ${units[unitIndex]}`;
    }

    function plural(count, singular, pluralForm = `${singular}s`) {
        return Math.abs(Number(count)) === 1 ? singular : pluralForm;
    }

    function errorMessage(error) {
        return error instanceof Error ? error.message : String(error);
    }

    function responseMessage(data) {
        return data && typeof data.message === 'string' ? data.message.trim() : '';
    }

    async function parseJsonResponse(response) {
        const text = await response.text();
        if (!text) {
            return null;
        }
        try {
            return JSON.parse(text);
        } catch {
            return { message: text };
        }
    }

    async function fetchJson(path, options = {}) {
        const headers = new Headers(options.headers || {});
        headers.set('Accept', 'application/json');
        if (options.body !== undefined && !headers.has('Content-Type')) {
            headers.set('Content-Type', 'application/json');
        }

        const response = await fetch(path, {
            ...options,
            headers,
            cache: 'no-store'
        });
        const data = await parseJsonResponse(response);
        return { response, data };
    }

    function accountStateLabel(value) {
        const state = String(value || 'unknown');
        if (state.toLowerCase() === 'needs operator') {
            return 'Error – Attention Required';
        }
        return state;
    }

    function accountTone(account) {
        if (account.enabled !== true) {
            return 'unknown';
        }
        if (account.paused === true) {
            return 'warning';
        }

        switch (String(account.state || 'unknown').toLowerCase()) {
            case 'connected':
                return 'success';
            case 'connecting':
                return 'accent';
            case 'code required':
                return 'warning';
            case 'needs operator':
                return 'danger';
            case 'not connected':
            case 'service stopped':
                return 'danger';
            default:
                return 'unknown';
        }
    }

    function queueTone(value) {
        switch (String(value || 'unknown').toLowerCase()) {
            case 'sent':
            case 'delivered':
            case 'succeeded':
                return 'success';
            case 'pending':
            case 'queued':
            case 'retry':
                return 'warning';
            case 'sending':
                return 'accent';
            case 'failed':
            case 'error':
                return 'danger';
            default:
                return 'unknown';
        }
    }

    function createStatusBadge(text, tone = 'unknown', showDot = true) {
        const badge = element('span', `status-badge tone-${tone}`);
        if (showDot) {
            badge.append(element('span', 'status-dot'));
            badge.firstElementChild.setAttribute('aria-hidden', 'true');
        }
        badge.append(element('span', '', text || 'Unknown'));
        return badge;
    }

    function createButton({
        label,
        iconName,
        className = 'button button-small',
        focusKey,
        disabled = false,
        busy = false,
        title,
        onClick
    }) {
        const button = element('button', className);
        button.type = 'button';
        button.disabled = disabled;
        if (focusKey) {
            button.dataset.focusKey = focusKey;
        }
        if (title) {
            button.title = title;
        }
        setBusy(button, busy);
        if (iconName) {
            button.append(icon(iconName));
        }
        button.append(element('span', '', label));
        if (onClick) {
            button.addEventListener('click', () => {
                try {
                    const result = onClick();
                    if (result && typeof result.catch === 'function') {
                        result.catch((error) => {
                            console.error(error);
                            showToast(errorMessage(error), 'error');
                        });
                    }
                } catch (error) {
                    console.error(error);
                    showToast(errorMessage(error), 'error');
                }
            });
        }
        return button;
    }

    function createEmptyState(iconName, title, description, action) {
        const empty = element('div', 'empty-state');
        empty.append(icon(iconName, 'icon empty-icon'));
        empty.append(element('h3', '', title));
        empty.append(element('p', '', description));
        if (action) {
            empty.append(createButton({
                label: action.label,
                iconName: action.iconName,
                className: 'button button-primary-soft button-small',
                onClick: action.onClick
            }));
        }
        return empty;
    }

    function createLoadingState(message) {
        const loading = element('div', 'loading-state');
        loading.setAttribute('role', 'status');
        loading.append(icon('sync'), element('span', '', message));
        return loading;
    }

    function createErrorState(title, message, retry) {
        return createEmptyState('warning', title, message, retry ? {
            label: 'Try again',
            iconName: 'restart',
            onClick: retry
        } : null);
    }

    function createMetaChip(text, iconName) {
        const chip = element('span', 'meta-chip');
        if (iconName) {
            chip.append(icon(iconName));
        }
        chip.append(element('span', '', text));
        return chip;
    }

    function replaceContents(container, ...children) {
        const scrollTop = container.scrollTop;
        container.replaceChildren(...children);
        container.scrollTop = scrollTop;
    }

    function restoreFocus(focusKey) {
        if (!focusKey) {
            return;
        }
        const target = Array.from(document.querySelectorAll('[data-focus-key]'))
            .find((node) => node.dataset.focusKey === focusKey);
        if (target && !target.disabled && typeof target.focus === 'function') {
            target.focus({ preventScroll: true });
        }
    }

    function tabNameFromLocation() {
        const hash = window.location.hash.replace(/^#/, '').toLowerCase();
        return TAB_CONFIG.some((item) => item.name === hash) ? hash : 'overview';
    }

    function activateTab(name, { focus = false, updateLocation = true, scroll = true } = {}) {
        const target = TAB_CONFIG.find((item) => item.name === name) || TAB_CONFIG[0];
        const previous = state.activeTab;

        if (previous === 'logs' && target.name !== 'logs' && refs.logOutput) {
            state.logs.scrollTop = refs.logOutput.scrollTop;
        }

        state.activeTab = target.name;
        TAB_CONFIG.forEach((item) => {
            const selected = item.name === target.name;
            const button = refs[item.buttonRef];
            const panel = refs[item.panelRef];
            button.setAttribute('aria-selected', String(selected));
            button.tabIndex = selected ? 0 : -1;
            panel.hidden = !selected;
        });

        if (focus) {
            refs[target.buttonRef].focus();
        }

        const activeButton = refs[target.buttonRef];
        if (activeButton && typeof activeButton.scrollIntoView === 'function') {
            // Keeps the selected tab reachable when the tab bar scrolls on narrow screens.
            activeButton.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        }

        if (updateLocation) {
            const hash = target.name === 'overview' ? '' : `#${target.name}`;
            const nextLocation = `${window.location.pathname}${window.location.search}${hash}`;
            const currentLocation = `${window.location.pathname}${window.location.search}${window.location.hash}`;
            if (currentLocation !== nextLocation) {
                window.history.replaceState(null, '', nextLocation);
            }
        }

        if (target.name === 'logs') {
            window.requestAnimationFrame(() => {
                if (state.activeTab !== 'logs') {
                    return;
                }
                refs.logOutput.scrollTop = state.logs.follow
                    ? refs.logOutput.scrollHeight
                    : state.logs.scrollTop;
                updateLogFollowIndicator();
            });
        }

        if (target.name === 'settings') {
            void loadSettings();
            void loadStorage();
        }

        if (scroll && window.scrollY > 0) {
            try {
                window.scrollTo({ top: 0, behavior: 'instant' });
            } catch {
                window.scrollTo(0, 0);
            }
        }
    }

    function syncTopbarOffset() {
        const topbar = document.querySelector('.topbar');
        if (!topbar) {
            return;
        }
        const height = Math.round(topbar.getBoundingClientRect().height);
        if (height > 0) {
            document.documentElement.style.setProperty('--topbar-height', height + 'px');
        }
    }

    function initializeTabs() {
        activateTab(tabNameFromLocation(), { updateLocation: false, scroll: false });
    }

    function render() {
        const activeElement = document.activeElement;
        const focusKey = activeElement && activeElement.dataset
            ? activeElement.dataset.focusKey
            : null;

        renderConnection();
        renderHeader();
        renderSummary();
        renderListeners();
        renderAccounts();
        renderRecentMessages();
        renderQueue();
        renderFolders();
        syncBusyStates();
        restoreFocus(focusKey);
    }

    function renderConnection() {
        refs.connectionBanner.hidden = !state.connectionError;
        refs.connectionBanner.title = state.connectionError || '';
        if (state.connectionError) {
            refs.connectionMessage.textContent = state.status
                ? 'MailBridge is not responding. The last known status is shown while retrying every 3 seconds.'
                : 'MailBridge is not responding yet. Retrying every 3 seconds.';
        }
    }

    function renderHeader() {
        const status = state.status;
        const service = status && status.service ? status.service : null;
        const dashboard = status && status.dashboard ? status.dashboard : null;
        const running = service && service.running === true;

        refs.versionLabel.textContent = status && status.version
            ? `Version ${status.version}`
            : 'Version unavailable';

        if (dashboard) {
            refs.dashboardUptime.textContent = `Dashboard up ${formatDuration(dashboard.uptimeSeconds)}`;
            refs.dashboardUptime.title = dashboard.startedUtc
                ? `Started ${formatDate(dashboard.startedUtc, 'unknown')}`
                : '';
        } else {
            refs.dashboardUptime.textContent = 'Dashboard uptime unavailable';
            refs.dashboardUptime.title = '';
        }

        refs.servicePill.className = `service-pill ${running ? 'tone-success' : status ? 'tone-danger' : 'tone-unknown'}`;
        if (running) {
            const processId = service.processId === null || service.processId === undefined
                ? ''
                : `, pid ${service.processId}`;
            const uptime = `Up ${formatDuration(service.uptimeSeconds)}`;
            refs.serviceStatusText.textContent = `Running${processId}`;
            refs.serviceDetail.textContent = service.endpoint
                ? `${uptime} · ${service.endpoint}`
                : uptime;
            refs.servicePill.title = service.startedUtc
                ? `Service started ${formatDate(service.startedUtc, 'unknown')}`
                : 'Synchronization service is running';
        } else {
            refs.serviceStatusText.textContent = status ? 'Stopped' : 'Checking service';
            refs.serviceDetail.textContent = status
                ? 'Sync and listeners are offline'
                : 'Waiting for status';
            refs.servicePill.title = status
                ? 'Synchronization service is stopped'
                : 'Waiting for the first status response';
        }

        const updatedText = refs.lastUpdated.querySelector('span');
        if (state.lastUpdated) {
            updatedText.textContent = `Updated ${timeFormatter.format(state.lastUpdated)}`;
            refs.lastUpdated.title = `Last successful update ${dateFormatter.format(state.lastUpdated)}`;
        } else {
            updatedText.textContent = state.statusLoading ? 'Checking status' : 'Status unavailable';
            refs.lastUpdated.title = '';
        }
    }

    function differingFolderNames(accounts) {
        const names = [];
        (Array.isArray(accounts) ? accounts : []).forEach((account) => {
            const details = Array.isArray(account.folderDetails) ? account.folderDetails : [];
            details.forEach((folder) => {
                if (folder.isVirtual === true) {
                    return;
                }
                const stored = Number(folder.storedMessages);
                const providerTotal = isKnownNumber(folder.providerTotal) ? Number(folder.providerTotal) : null;
                if (providerTotal !== null && providerTotal !== stored && !names.includes(folder.name)) {
                    names.push(folder.name);
                }
            });
        });
        return names;
    }

    function renderSummary() {
        const status = state.status;
        const totals = status && status.totals ? status.totals : {};
        const accounts = status && Array.isArray(status.accounts) ? status.accounts : [];
        const queued = Number(totals.queuedMessages);
        const enabledAccounts = accounts.filter((account) => account.enabled === true).length;

        refs.totalMessages.textContent = status ? formatCount(totals.storedMessages) : 'N/A';
        refs.totalAttachments.textContent = status ? formatCount(totals.attachments) : 'N/A';
        refs.totalFolders.textContent = status ? formatCount(totals.folders) : 'N/A';
        refs.totalQueued.textContent = status ? formatCount(totals.queuedMessages) : 'N/A';
        refs.totalAccounts.textContent = status ? formatCount(totals.accounts) : 'N/A';

        // The headline is the number of messages the mailbox holds, which is what the archive has
        // and what the local mail server serves. It grows when mail arrives and when a backfill
        // learns of mail the provider's counters do not count, so it is the number that is right.
        // The provider's own counters live in the folders panel, where they belong.
        const providerTotal = status && isKnownNumber(totals.providerTotal) ? totals.providerTotal : null;
        const stored = status && isKnownNumber(totals.storedMessages) ? totals.storedMessages : null;
        refs.totalMessagesLabel.textContent = 'Messages in the mailbox';
        refs.totalMessages.textContent = stored === null ? 'N/A' : formatCount(stored);

        const pendingFolders = [];
        accounts.forEach((account) => {
            (Array.isArray(account.pendingFolders) ? account.pendingFolders : []).forEach((name) => {
                if (!pendingFolders.includes(name)) {
                    pendingFolders.push(name);
                }
            });
        });

        let storedMessagesNote = 'Waiting for status';
        let storedMessagesTitle = storedMessagesNote;
        if (status && stored === 0) {
            storedMessagesNote = 'Nothing stored yet';
        } else if (pendingFolders.length > 0) {
            storedMessagesNote = `Still fetching: ${pendingFolders.join(', ')}`;
        } else if (status) {
            storedMessagesNote = 'Across all folders';
        }

        const differing = differingFolderNames(accounts);
        if (stored !== null) {
            storedMessagesTitle = `The mailbox holds ${formatCount(stored)} messages across all folders.`
                + (providerTotal !== null && providerTotal !== stored
                    ? ` mail.com reports ${formatCount(providerTotal)} for the folders it counts`
                        + (differing.length > 0 ? `, and the counts differ for ${differing.join(', ')}.` : '.')
                    : '.');
        }

        refs.storedMessagesNote.textContent = storedMessagesNote;
        refs.storedMessagesNote.title = storedMessagesTitle;

        refs.queuedSummaryCard.classList.toggle('has-queue', Number.isFinite(queued) && queued > 0);
        refs.queueSummaryNote.textContent = !status
            ? 'Waiting for status'
            : queued > 0
                ? `${formatCount(queued)} awaiting delivery`
                : 'Nothing waiting';
        refs.accountSummaryNote.textContent = !status
            ? 'Waiting for status'
            : `${formatCount(enabledAccounts)} enabled`;
    }

    function renderListeners() {
        const status = state.status;
        if (!status) {
            refs.listenersList.replaceChildren(element('span', 'muted-text', 'Checking listener status...'));
            return;
        }

        const listeners = Array.isArray(status.listeners) ? status.listeners : [];
        if (listeners.length === 0) {
            const message = status.service && status.service.running === true
                ? 'No listeners are configured.'
                : 'Listener endpoints appear when the sync service is running.';
            refs.listenersList.replaceChildren(element('span', 'muted-text', message));
            return;
        }

        const items = listeners.map((listener) => {
            const running = listener.running === true;
            const item = element('div', `listener-item ${running ? 'tone-success' : 'tone-danger'}`);
            const dot = element('span', 'status-dot');
            dot.setAttribute('aria-hidden', 'true');
            item.append(
                dot,
                element('span', 'listener-protocol', listener.protocol || 'Protocol'),
                element('code', 'listener-endpoint', listener.endpoint || 'Endpoint unavailable'),
                element('span', 'listener-state', running ? 'Running' : 'Stopped')
            );
            return item;
        });
        refs.listenersList.replaceChildren(...items);
    }

    function accountInitials(account) {
        const source = String(account.displayName || account.address || '?').trim();
        const words = source.split(/\s+/).filter(Boolean);
        if (words.length > 1) {
            return `${words[0][0]}${words[1][0]}`.toUpperCase();
        }
        return source.slice(0, 2).toUpperCase() || '?';
    }

    function providerName(providerId) {
        return providerId === 'mailcom' ? 'mail.com' : String(providerId || 'Mail provider');
    }

    function createAccountStat(label, value, title, details = []) {
        const stat = element('div', 'account-stat');
        stat.append(element('span', 'account-stat-label', label));
        const valueNode = element('strong', 'account-stat-value', value);
        if (title) {
            valueNode.title = title;
        }
        stat.append(valueNode);
        details.filter(Boolean).forEach((detail) => {
            stat.append(element('span', 'account-stat-detail', detail));
        });
        return stat;
    }

    function isServiceRunning() {
        const service = state.status && state.status.service;
        return Boolean(service && service.running === true);
    }

    function currentSyncFolderName(account) {
        if (!account || !isServiceRunning()) {
            return '';
        }
        if (account.enabled !== true || account.paused === true) {
            return '';
        }
        const current = account.currentSyncFolder;
        return typeof current === 'string' ? current.trim() : '';
    }

    function pendingFolderNames(account) {
        if (!account || !Array.isArray(account.pendingFolders)) {
            return [];
        }
        return Array.from(new Set(account.pendingFolders
            .map((name) => String(name || '').trim())
            .filter(Boolean)));
    }

    function folderMatchesName(folder, name) {
        const target = String(name || '').trim().toLowerCase();
        if (!target) {
            return false;
        }
        const fullName = String(folder.fullName || '').trim().toLowerCase();
        const folderName = String(folder.name || '').trim().toLowerCase();
        return fullName === target || folderName === target;
    }

    function accountMessageStats(account) {
        const stored = isKnownNumber(account.messagesStored) ? account.messagesStored : null;
        const differing = differingFolderNames([account]);
        const title = stored !== null
            ? `The mailbox holds ${formatCount(stored)} messages across all folders.`
                + (differing.length > 0 ? ` The counts differ for ${differing.join(', ')}.` : '')
            : '';

        return {
            label: 'Messages in the mailbox',
            value: stored,
            title
        };
    }

    function createAccountSyncProgress(account) {
        const folderName = currentSyncFolderName(account);
        if (!folderName) {
            return null;
        }

        const folders = (Array.isArray(account.folderDetails) ? account.folderDetails : [])
            .filter((folder) => folder && folder.isVirtual !== true);
        const currentFolder = folders.find((folder) => folderMatchesName(folder, folderName)) || null;
        const stored = currentFolder
            ? (isKnownNumber(currentFolder.storedMessages) ? currentFolder.storedMessages : null)
            : (isKnownNumber(account.messagesStored) ? account.messagesStored : null);
        const provider = currentFolder
            ? (isKnownNumber(currentFolder.providerTotal) ? currentFolder.providerTotal : null)
            : (isKnownNumber(account.providerTotal) ? account.providerTotal : null);

        let countsText = 'Counts unavailable';
        if (stored !== null && provider !== null) {
            countsText = `${formatCount(stored)} / ${formatCount(provider)} stored`;
        } else if (stored !== null) {
            countsText = `${formatCount(stored)} stored`;
        } else if (provider !== null) {
            countsText = `${formatCount(provider)} provider`;
        }

        const row = element('div', 'account-sync-row');
        row.setAttribute('role', 'status');
        row.title = `Synchronizing ${folderName}: ${countsText}`;
        const copy = element('span', 'account-sync-copy');
        copy.append(
            element('strong', '', `Syncing ${folderName}`),
            element('span', '', countsText)
        );
        row.append(icon('sync', 'icon account-sync-icon'), copy);
        return row;
    }

    function createAccountFolders(account) {
        const id = String(account.id || '');
        const stateKey = id || String(account.address || account.displayName || '');
        const folderDetails = (Array.isArray(account.folderDetails) ? account.folderDetails : [])
            .filter((folder) => folder && folder.isVirtual !== true);
        const pendingNames = pendingFolderNames(account);
        const pending = new Set(pendingNames);
        const knownNames = new Set(folderDetails
            .map((folder) => String(folder.fullName || folder.name || 'Folder')));
        const pendingOnly = pendingNames
            .filter((name) => !knownNames.has(name))
            .map((name) => ({
                name: String(name).split(/[\\/]/).filter(Boolean).pop() || String(name),
                fullName: name,
                storedMessages: null,
                providerTotal: null
            }));
        const rows = folderDetails.concat(pendingOnly);
        const reportedFolderCount = isKnownNumber(account.folders) ? account.folders : 0;
        const folderCount = Math.max(reportedFolderCount, rows.length);
        if (folderCount === 0 && rows.length === 0) {
            return null;
        }

        const storedTotal = isKnownNumber(account.messagesStored)
            ? account.messagesStored
            : sumKnownNumbers(folderDetails.map((folder) => folder.storedMessages));
        const providerTotal = isKnownNumber(account.providerTotal)
            ? account.providerTotal
            : sumKnownNumbers(folderDetails.map((folder) => folder.providerTotal));
        const differing = differingFolderNames([account]);

        const section = element('div', 'account-folders');
        const compact = element('div', 'account-folders-summary');
        compact.append(icon('folder'));
        const summaryParts = [`${formatCount(folderCount)} ${plural(folderCount, 'folder')}`];
        if (storedTotal !== null) {
            summaryParts.push(`${formatCount(storedTotal)} stored`);
        }
        if (providerTotal !== null) {
            summaryParts.push(`${formatCount(providerTotal)} provider`);
        }
        const summaryText = element('span', 'account-folders-summary-text', summaryParts.join(' · '));
        summaryText.title = summaryParts.join(', ');
        compact.append(summaryText);
        if (differing.length > 0) {
            const differs = element(
                'span',
                'account-folders-differs',
                `${formatCount(differing.length)} ${plural(differing.length, 'folder')} with a different count`
            );
            differs.title = `The counts differ for ${differing.join(', ')}`;
            compact.append(differs);
        }

        const disclosure = element('details', 'account-folder-details');
        if (stateKey && state.openFolderDetails.has(stateKey)) {
            disclosure.open = true;
        }
        const summary = element('summary', 'account-folder-details-summary');
        summary.dataset.focusKey = `account-${id}-folder-details`;
        summary.append(element('span', '', 'Folder details'));
        disclosure.append(summary);

        const detailsBody = element('div', 'account-folder-details-body');
        if (rows.length > 0) {
            const list = element('div', 'folder-rows');
            list.append(createFolderHeader());
            list.append(...rows.map((folder) => createFolderRow(folder, pending)));
            detailsBody.append(list);
        } else {
            detailsBody.append(element('p', 'account-folder-empty', 'No folder counts are available yet.'));
        }
        disclosure.append(detailsBody);
        disclosure.addEventListener('toggle', () => {
            if (!disclosure.isConnected || !stateKey) {
                return;
            }
            if (disclosure.open) {
                state.openFolderDetails.add(stateKey);
            } else {
                state.openFolderDetails.delete(stateKey);
            }
        });

        section.append(compact, disclosure);
        return section;
    }

    function createAccountCard(account) {
        const id = String(account.id || '');
        const enabled = account.enabled === true;
        const accountState = String(account.state || 'unknown');
        const address = String(account.address || 'No email address');
        const displayName = String(account.displayName || address);
        const codeRequired = accountState.toLowerCase() === 'code required';
        const needsOperator = accountState.toLowerCase() === 'needs operator';
        const card = element('article', `account-card${enabled ? '' : ' is-disabled'}`);

        const header = element('div', 'account-header');
        const identity = element('div', 'account-identity');
        identity.append(element('span', 'account-avatar', accountInitials(account)));
        identity.firstElementChild.setAttribute('aria-hidden', 'true');

        const heading = element('div', 'account-heading');
        const nameLine = element('div', 'account-name-line');
        const name = element('h3', 'account-name', displayName);
        name.title = displayName;
        nameLine.append(name, element('span', 'provider-badge', providerName(account.providerId)));
        const addressNode = element('p', 'account-address', address);
        addressNode.title = address;
        heading.append(nameLine, addressNode);
        identity.append(heading);

        const badges = element('div', 'account-badges');
        badges.append(createStatusBadge(accountStateLabel(accountState), accountTone(account)));
        badges.append(createStatusBadge(enabled ? 'Enabled' : 'Disabled', enabled ? 'success' : 'unknown', false));
        if (account.paused === true) {
            badges.append(createStatusBadge('Paused', 'warning', false));
        }
        header.append(identity, badges);

        const body = element('div', 'account-body');
        const stats = element('div', 'account-stats');
        const lastSync = toDate(account.lastSyncUtc);
        const lastManualLogin = toDate(account.lastHumanLoginUtc);
        const messageStats = accountMessageStats(account);
        stats.append(
            createAccountStat(
                messageStats.label,
                messageStats.value === null ? 'N/A' : formatCount(messageStats.value),
                messageStats.title
            ),
            createAccountStat('Folders', formatCount(account.folders)),
            createAccountStat(
                'Last sync',
                lastSync ? formatRelativeTime(lastSync) : 'Never',
                lastSync ? formatDate(lastSync) : 'No sync recorded'
            ),
            createAccountStat(
                'Last Manual Login',
                lastManualLogin ? formatRelativeTime(lastManualLogin) : 'Never',
                lastManualLogin ? formatDate(lastManualLogin) : 'No manual login recorded'
            )
        );
        body.append(stats);

        const syncProgress = createAccountSyncProgress(account);
        if (syncProgress) {
            body.append(syncProgress);
        }
        const accountFolders = createAccountFolders(account);
        if (accountFolders) {
            body.append(accountFolders);
        }

        if (account.lastError) {
            const errorText = String(account.lastError);
            const errorRow = element('div', 'account-error');
            const errorCopy = element('span', 'error-copy', errorText);
            errorCopy.title = errorText;
            errorRow.append(icon('warning'), errorCopy);
            body.append(errorRow);
        }

        if (needsOperator) {
            // The provider session ended and the bridge does not sign in again by itself. Restarting
            // the sync service is the operator's way to let it sign in again with the stored password.
            const alert = element('div', 'account-alert');
            const alertCopy = element('div', 'account-alert-copy');
            alertCopy.append(
                element('strong', '', 'The provider session ended'),
                element('span', '', 'Restart the sync service to sign in again. It signs in on its own when the account password is stored.')
            );
            const restartButton = createButton({
                label: 'Sign in again',
                iconName: 'restart',
                className: 'button button-warning button-small',
                focusKey: `account-${id}-signin`,
                disabled: state.pending.has('service:restart'),
                busy: state.pending.has('service:restart'),
                title: 'Restart the sync service',
                onClick: () => performAction({
                    key: 'service:restart',
                    path: '/api/service/restart'
                })
            });
            alert.append(icon('warning'), alertCopy, restartButton);
            body.append(alert);
        }

        if (codeRequired) {
            const alert = element('div', 'account-alert');
            const alertCopy = element('div', 'account-alert-copy');
            alertCopy.append(
                element('strong', '', 'Two-factor authentication needed'),
                element('span', '', 'Enter the current verification code to finish connecting this account.')
            );
            const codeKey = `account:${id}:code`;
            const codeButton = createButton({
                label: 'Enter 2FA code',
                iconName: 'code',
                className: 'button button-warning button-small',
                focusKey: `account-${id}-code`,
                disabled: !id || state.pending.has(codeKey),
                busy: state.pending.has(codeKey),
                onClick: () => openCredentialDialog(account, 'code')
            });
            alert.append(icon('warning'), alertCopy, codeButton);
            body.append(alert);
        }

        const actions = element('div', 'account-actions');
        const syncKey = `account:${id}:sync`;
        const enabledKey = `account:${id}:${enabled ? 'disable' : 'enable'}`;
        const codeActionKey = `account:${id}:code`;
        actions.append(
            createButton({
                label: 'Sync now',
                iconName: 'sync',
                className: 'button button-primary-soft button-small',
                focusKey: `account-${id}-sync`,
                disabled: !id || state.pending.has(syncKey),
                busy: state.pending.has(syncKey),
                onClick: () => performAction({
                    key: syncKey,
                    path: `/api/v1/accounts/${encodeURIComponent(id)}/sync`
                })
            }),
            createButton({
                label: 'Folders',
                iconName: 'folder',
                focusKey: `account-${id}-folders`,
                disabled: !id,
                onClick: () => openFolderBrowser(account)
            }),
            createButton({
                label: 'Set password',
                iconName: 'key',
                focusKey: `account-${id}-password`,
                disabled: !id,
                title: 'Set a new local protocol password',
                onClick: () => openCredentialDialog(account, 'password')
            }),
            createButton({
                label: '2FA code',
                iconName: 'code',
                focusKey: `account-${id}-2fa`,
                disabled: !id || state.pending.has(codeActionKey),
                busy: state.pending.has(codeActionKey),
                title: 'Supply the verification code from the provider for a sign-in that is waiting for one',
                onClick: () => openCredentialDialog(account, 'code')
            }),
            createButton({
                label: 'Environment Variables',
                iconName: 'server',
                focusKey: `account-${id}-environment`,
                disabled: !id,
                title: 'Manage per-account environment variables such as the sign-in password',
                onClick: () => openEnvironmentDialog(account)
            }),
            createButton({
                label: enabled ? 'Disable' : 'Enable',
                iconName: enabled ? 'stop' : 'play',
                focusKey: `account-${id}-enabled`,
                disabled: !id || state.pending.has(enabledKey),
                busy: state.pending.has(enabledKey),
                onClick: () => performAction({
                    key: enabledKey,
                    path: `/api/v1/accounts/${encodeURIComponent(id)}/${enabled ? 'disable' : 'enable'}`
                })
            })
        );

        const removeButton = createButton({
            label: 'Remove',
            iconName: 'trash',
            className: 'button button-danger-ghost button-small remove-action',
            focusKey: `account-${id}-remove`,
            disabled: !id,
            onClick: () => openRemoveDialog(account)
        });
        actions.append(removeButton);
        body.append(actions);
        card.append(header, body);
        return card;
    }

    function renderAccounts() {
        if (!state.status) {
            refs.accountCount.textContent = '0';
            refs.accountsTabCount.hidden = true;
            refs.accountsList.replaceChildren(createLoadingState('Loading account details...'));
            return;
        }

        const accounts = Array.isArray(state.status.accounts) ? state.status.accounts : [];
        refs.accountCount.textContent = formatCount(accounts.length);
        refs.accountsTabCount.textContent = formatCount(accounts.length);
        refs.accountsTabCount.hidden = false;
        if (accounts.length === 0) {
            refs.accountsList.replaceChildren(createEmptyState(
                'users',
                'No accounts yet',
                'Add a mail.com account to start storing messages locally.',
                { label: 'Add your first account', iconName: 'plus', onClick: () => setAddAccountOpen(true) }
            ));
            return;
        }
        refs.accountsList.replaceChildren(...accounts.map(createAccountCard));
    }

    function createMessageItem(message, { showFolder = true } = {}) {
        const isRead = message.isRead === true;
        const item = element('article', `message-item${isRead ? '' : ' is-unread'}`);
        const header = element('div', 'message-header');
        const subjectText = String(message.subject || '(No subject)');
        const subject = element('h3', 'message-subject', subjectText);
        subject.title = subjectText;
        header.append(subject);

        const date = toDate(message.dateUtc);
        const dateNode = element('time', 'message-date', date ? formatDate(date, 'Unknown date') : 'Unknown date');
        if (date) {
            dateNode.dateTime = date.toISOString();
            dateNode.title = formatDate(date);
        }
        header.append(dateNode);

        const senderText = String(message.from || 'Unknown sender');
        const sender = element('p', 'message-sender', senderText);
        sender.title = senderText;

        const footer = element('div', 'message-footer');
        const meta = element('div', 'message-meta');
        if (showFolder) {
            meta.append(createMetaChip(String(message.folder || 'Unknown folder'), 'folder'));
        }
        meta.append(createMetaChip(formatBytes(message.sizeBytes), 'paperclip'));

        const flags = element('div', 'message-flags');
        const readStatus = element('span', `message-status${isRead ? '' : ' is-unread'}`);
        readStatus.append(icon(isRead ? 'check' : 'mail'), element('span', '', isRead ? 'Read' : 'Unread'));
        flags.append(readStatus);
        if (message.isFlagged === true) {
            const flagged = element('span', 'message-status is-flagged');
            flagged.append(icon('flag'), element('span', '', 'Flagged'));
            flags.append(flagged);
        }

        footer.append(meta, flags);
        item.append(header, sender, footer);
        return item;
    }

    function renderRecentMessages() {
        refs.recentMessages.setAttribute('aria-busy', String(!state.status));
        if (!state.status) {
            refs.recentCount.textContent = '0 messages';
            replaceContents(refs.recentMessages, createLoadingState('Loading recent messages...'));
            return;
        }

        const messages = Array.isArray(state.status.recentMessages) ? state.status.recentMessages : [];
        refs.recentCount.textContent = `${formatCount(messages.length)} ${plural(messages.length, 'message')}`;
        if (messages.length === 0) {
            replaceContents(refs.recentMessages, createEmptyState(
                'inbox',
                'No recent messages',
                'Messages will appear here after the first sync.'
            ));
            return;
        }
        replaceContents(refs.recentMessages, ...messages.map((message) => createMessageItem(message)));
    }

    function renderFolders() {
        if (!state.status) {
            refs.foldersCount.textContent = '0 folders';
            replaceContents(refs.foldersList, createLoadingState('Loading folders...'));
            return;
        }

        const accounts = Array.isArray(state.status.accounts) ? state.status.accounts : [];
        let folderCount = 0;
        const blocks = [];

        accounts.forEach((account) => {
            const details = Array.isArray(account.folderDetails) ? account.folderDetails : [];
            if (details.length === 0) {
                return;
            }

            folderCount += details.length;
            const pending = new Set(Array.isArray(account.pendingFolders) ? account.pendingFolders : []);
            const rows = details
                .filter((folder) => folder.isVirtual !== true)
                .map((folder) => createFolderRow(folder, pending));
            if (rows.length === 0) {
                return;
            }

            const block = element('div', 'folders-block');
            const heading = element('div', 'folders-block-heading');
            heading.append(element('strong', '', String(account.displayName || account.address || 'Account')));
            const differs = rows.filter((row) => row.dataset.differs === 'true').length;
            if (differs > 0) {
                heading.append(element('span', 'folders-differs', `${formatCount(differs)} ${plural(differs, 'folder')} with a different count`));
            }
            block.append(heading);
            const list = element('div', 'folder-rows');
            list.append(createFolderHeader());
            list.append(...rows);
            block.append(list);
            blocks.push(block);
        });

        refs.foldersCount.textContent = `${formatCount(folderCount)} ${plural(folderCount, 'folder')}`;
        if (blocks.length === 0) {
            replaceContents(refs.foldersList, createEmptyState(
                'folder',
                'No folders yet',
                'The folders of the mailbox appear here after the first sync.'
            ));
            return;
        }

        replaceContents(refs.foldersList, ...blocks);
    }

    function createFolderHeader() {
        const row = element('div', 'folder-row folder-row-header');
        row.append(element('div', 'folder-name', 'Folder'));
        row.append(element('div', 'folder-number', 'Stored here'));
        row.append(element('div', 'folder-number', 'Provider'));
        row.append(element('div', 'folder-status', 'Difference'));
        return row;
    }

    function createFolderRow(folder, pending) {
        const storedValue = folder.storedMessages === null || folder.storedMessages === undefined
            ? NaN
            : Number(folder.storedMessages);
        const stored = Number.isFinite(storedValue) ? storedValue : null;
        const providerTotal = isKnownNumber(folder.providerTotal) ? Number(folder.providerTotal) : null;
        const name = String(folder.name || 'Folder');
        const fullName = String(folder.fullName || name);
        const differs = stored !== null && providerTotal !== null && providerTotal !== stored;
        const fetching = pending instanceof Set && pending.has(fullName);

        const row = element('div', 'folder-row');
        row.dataset.differs = String(differs);
        row.dataset.fetching = String(fetching);

        const nameCell = element('div', 'folder-name', name);
        nameCell.title = name;
        row.append(nameCell);

        const storedCell = element('div', 'folder-number', stored === null ? 'N/A' : formatCount(stored));
        storedCell.title = 'Messages stored here';
        row.append(storedCell);

        const providerCell = element('div', 'folder-number', providerTotal === null ? 'unknown' : formatCount(providerTotal));
        providerCell.title = 'What the provider counts for this folder';
        row.append(providerCell);

        const statusCell = element('div', 'folder-status');
        if (fetching) {
            const badge = createStatusBadge('Still fetching', 'accent', false);
            badge.title = 'The synchronisation is still fetching this folder';
            statusCell.append(badge);
        } else if (differs) {
            const difference = providerTotal === null ? 0 : stored - providerTotal;
            const badge = createStatusBadge(
                difference > 0 ? `+${formatCount(difference)} here` : `-${formatCount(Math.abs(difference))} here`,
                difference > 0 ? 'warning' : 'unknown',
                false
            );
            badge.title = difference > 0
                ? 'The local archive holds more messages than the provider counts for this folder'
                : 'The provider counts more messages than are stored here';
            statusCell.append(badge);
        }
        row.append(statusCell);

        return row;
    }

    function createQueueItem(item) {
        const queueItem = element('article', 'queue-item');
        const header = element('div', 'queue-header');
        const subjectText = String(item.subject || '(No subject)');
        const subject = element('h3', 'queue-subject', subjectText);
        subject.title = subjectText;
        header.append(subject, createStatusBadge(String(item.state || 'Unknown'), queueTone(item.state)));

        const recipients = Array.isArray(item.to)
            ? item.to.map(String).filter(Boolean).join(', ')
            : String(item.to || 'No recipients');
        const recipientNode = element('p', 'queue-recipients', `To: ${recipients || 'No recipients'}`);
        recipientNode.title = recipients;

        const footer = element('div', 'queue-footer');
        const meta = element('div', 'queue-meta');
        const attempts = Number(item.attempts);
        meta.append(
            createMetaChip(`${formatCount(item.attempts)} ${plural(Number.isFinite(attempts) ? attempts : 0, 'attempt')}`, 'restart'),
            createMetaChip(`Created ${formatDate(item.createdUtc, 'unknown')}`, 'clock')
        );
        footer.append(meta);
        queueItem.append(header, recipientNode, footer);

        if (item.lastError) {
            const errorText = String(item.lastError);
            const errorNode = element('p', 'queue-error error-copy', errorText);
            errorNode.title = errorText;
            queueItem.append(errorNode);
        }
        return queueItem;
    }

    function renderQueue() {
        refs.outgoingQueue.setAttribute('aria-busy', String(!state.status));
        if (!state.status) {
            refs.queueCount.textContent = '0 queued';
            refs.mailTabCount.hidden = true;
            replaceContents(refs.outgoingQueue, createLoadingState('Loading outgoing queue...'));
            return;
        }

        const queue = Array.isArray(state.status.queue) ? state.status.queue : [];
        refs.queueCount.textContent = `${formatCount(queue.length)} queued`;
        refs.mailTabCount.hidden = queue.length === 0;
        if (queue.length > 0) {
            refs.mailTabCount.textContent = formatCount(queue.length);
            refs.mailTabCount.title = `${formatCount(queue.length)} ${plural(queue.length, 'message')} waiting in the outgoing queue`;
        }
        if (queue.length === 0) {
            replaceContents(refs.outgoingQueue, createEmptyState(
                'send',
                'Outgoing queue is clear',
                'New outgoing messages will appear here until they are delivered.'
            ));
            return;
        }
        replaceContents(refs.outgoingQueue, ...queue.map(createQueueItem));
    }

    function isBackupOperationRunning() {
        return Boolean(state.backups.operation && state.backups.operation.status === 'running');
    }

    function isStorageOperationRunning() {
        const migration = state.storage.data && state.storage.data.migration;
        return Boolean(migration && migration.status === 'running');
    }

    function isStorageBusy() {
        return isStorageOperationRunning()
            || state.storage.moveBusy === true
            || state.storage.cleanupBusy === true
            || state.storage.restarting === true;
    }

    function isBackupControlsBusy() {
        return isBackupOperationRunning()
            || isStorageMigrationBlockingBackups()
            || state.storage.restarting === true
            || state.backups.requesting === true
            || state.restoreBusy === true
            || state.removeBackupBusy === true;
    }

    function isStorageMigrationBlockingBackups() {
        return isStorageOperationRunning() || state.storage.moveBusy === true;
    }

    function isSettingsDirty() {
        const draft = state.settings.draft || {};
        const initial = state.settings.initial || {};
        return Object.keys(initial).some((key) => draft[key] !== initial[key]);
    }

    function updateSettingsTabIndicator() {
        const settings = state.settings.data;
        const pending = Boolean(settings && settings.pendingRestart === true);
        const storageBusy = isStorageOperationRunning() || state.storage.moveBusy === true || state.storage.cleanupBusy === true;
        refs.settingsTabDot.hidden = !(pending || storageBusy);
        refs.settingsTabDot.title = storageBusy
            ? 'A data directory operation is running'
            : pending
                ? 'The sync service needs a restart to apply saved settings'
                : '';
    }

    function syncBusyStates() {
        const serviceBusy = ['start', 'stop', 'restart'].some((action) => state.pending.has(`service:${action}`));
        const running = state.status && state.status.service && state.status.service.running === true;
        const noStatus = !state.status;
        const backupBusy = isBackupControlsBusy();
        const storageBusy = isStorageBusy();
        const migrationRunning = isStorageOperationRunning();

        refs.serviceStart.disabled = noStatus || running || serviceBusy || backupBusy || storageBusy;
        refs.serviceStop.disabled = noStatus || !running || serviceBusy || backupBusy || storageBusy;
        refs.serviceRestart.disabled = noStatus || serviceBusy || backupBusy || storageBusy;
        setBusy(refs.serviceStart, state.pending.has('service:start'));
        setBusy(refs.serviceStop, state.pending.has('service:stop'));
        setBusy(refs.serviceRestart, state.pending.has('service:restart'));
        refs.retryStatus.disabled = state.statusLoading || backupBusy || storageBusy;
        setBusy(refs.retryStatus, state.statusLoading);

        refs.backupCreate.disabled = backupBusy;
        refs.backupRefresh.disabled = backupBusy || state.backups.loading;
        refs.backupIncludeSecrets.disabled = backupBusy;
        refs.backupIncludeSettings.disabled = backupBusy;
        refs.backupFile.disabled = backupBusy;
        refs.backupUpload.disabled = backupBusy || !state.backupFile;
        setBusy(refs.backupCreate, state.backups.requesting);
        setBusy(refs.backupRefresh, state.backups.loading);
        refs.backupSecretsConfirm.disabled = backupBusy;
        setBusy(refs.backupSecretsConfirm, state.backups.requesting);
        refs.backupSecretsDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = state.backups.requesting === true;
        });
        refs.backupList.querySelectorAll('[data-backup-restore], [data-backup-remove]').forEach((button) => {
            button.disabled = backupBusy;
        });

        const settingsLoaded = Boolean(state.settings.data);
        const settingsDirty = isSettingsDirty();
        refs.settingsSave.disabled = !settingsLoaded || !settingsDirty || state.settings.saving || state.settings.loading || migrationRunning;
        refs.settingsSaveLabel.textContent = state.settings.saving ? 'Saving...' : 'Save settings';
        setBusy(refs.settingsSave, state.settings.saving);
        refs.settingsResetAll.disabled = !settingsLoaded || !settingsDirty || state.settings.saving || state.settings.loading || migrationRunning;
        refs.settingsRefresh.disabled = state.settings.loading || state.settings.saving || migrationRunning;
        setBusy(refs.settingsRefresh, state.settings.loading);
        refs.settingsRestartService.disabled = !settingsLoaded
            || state.settings.data.pendingRestart !== true
            || serviceBusy
            || backupBusy
            || storageBusy
            || state.pending.has('service:restart');
        setBusy(refs.settingsRestartService, state.pending.has('service:restart'));

        const previous = state.storage.data && state.storage.data.previousDataDirectory
            ? state.storage.data.previousDataDirectory
            : null;
        refs.storageRefresh.disabled = state.storage.loading || storageBusy || migrationRunning;
        setBusy(refs.storageRefresh, state.storage.loading);
        refs.storageMove.disabled = !state.storage.loaded
            || storageBusy
            || migrationRunning
            || backupBusy
            || state.storage.restarting === true;
        refs.storageRestartDashboard.disabled = state.storage.restarting === true || migrationRunning;
        refs.storageCleanup.disabled = !previous
            || previous.canDelete !== true
            || state.storage.cleanupBusy === true
            || storageBusy
            || backupBusy;
        setBusy(refs.storageCleanup, state.storage.cleanupBusy);
        refs.storageMoveConfirm.disabled = state.storage.moveBusy === true;
        setBusy(refs.storageMoveConfirm, state.storage.moveBusy);
        refs.storageMoveDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = state.storage.moveBusy === true;
        });
        refs.storageCleanupConfirm.disabled = state.storage.cleanupBusy === true;
        setBusy(refs.storageCleanupConfirm, state.storage.cleanupBusy);
        refs.storageCleanupDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = state.storage.cleanupBusy === true;
        });

        updateSettingsTabIndicator();

        refs.backupRemoveConfirm.disabled = state.removeBackupBusy;
        setBusy(refs.backupRemoveConfirm, state.removeBackupBusy);
        refs.backupRemoveDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = state.removeBackupBusy;
        });

        refs.restoreConfirm.disabled = state.restoreBusy;
        setBusy(refs.restoreConfirm, state.restoreBusy);
        refs.restoreDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = state.restoreBusy;
        });

        const environmentBusy = state.environment ? state.environment.busy === true : false;
        const environmentLoading = state.environment ? state.environment.loading === true : false;
        refs.environmentSave.disabled = !state.environment || environmentBusy || environmentLoading;
        refs.environmentName.disabled = !state.environment || environmentBusy;
        refs.environmentValue.disabled = !state.environment || environmentBusy;
        setBusy(refs.environmentSave, environmentBusy);
        refs.environmentDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = environmentBusy;
        });

        const addBusy = state.pending.has('accounts:add');
        refs.addAccountSubmit.disabled = addBusy;
        refs.addAccountCancel.disabled = addBusy;
        refs.addAccountToggle.disabled = addBusy;
        refs.accountAddress.disabled = addBusy;
        refs.accountDisplayName.disabled = addBusy;
        setBusy(refs.addAccountSubmit, addBusy);

        const credentialBusy = state.credential
            ? state.pending.has(`account:${state.credential.accountId}:${state.credential.mode}`)
            : false;
        refs.credentialSubmit.disabled = credentialBusy;
        refs.credentialInput.disabled = credentialBusy;
        refs.togglePassword.disabled = credentialBusy;
        refs.credentialDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = credentialBusy;
        });
        setBusy(refs.credentialSubmit, credentialBusy);

        const removeBusy = state.removeAccount
            ? state.pending.has(`account:${state.removeAccount.accountId}:remove`)
            : false;
        refs.removeConfirm.disabled = removeBusy;
        refs.removeDialog.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.disabled = removeBusy;
        });
        setBusy(refs.removeConfirm, removeBusy);
        syncLogControls();
    }

    async function loadStatus() {
        if (state.statusLoading || isBackupControlsBusy()) {
            return;
        }
        state.statusLoading = true;
        syncBusyStates();
        renderHeader();

        try {
            const { response, data } = await fetchJson(STATUS_URL);
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Status request failed with HTTP ${response.status}.`);
            }
            if (!data || typeof data !== 'object' || Array.isArray(data)) {
                throw new Error('Status request returned an invalid response.');
            }
            state.status = data;
            state.lastUpdated = new Date();
            state.connectionError = null;
        } catch (error) {
            state.connectionError = errorMessage(error);
        } finally {
            state.statusLoading = false;
            render();
        }
    }

    function notifyOperationCompleted(operation) {
        state.backups.statusError = null;
        state.backups.error = null;
        if (operation.status === 'succeeded') {
            showToast(
                operation.message || (operation.kind === 'restore' ? 'Restore completed.' : 'Backup completed.'),
                'success'
            );
            if (operation.kind === 'restore') {
                void loadSettings(true);
                void loadStorage();
                void loadBackups();
            }
        } else if (operation.status === 'failed') {
            showToast(operation.error || operation.message || 'The backup operation failed.', 'error');
        }
        void loadStatus();
    }

    function renderBackupOperation() {
        const operation = state.backups.operation;
        refs.backupsTabDot.hidden = !(operation && operation.status === 'running');
        if (!operation) {
            refs.backupOperation.hidden = true;
            refs.backupProgress.classList.remove('is-indeterminate');
            refs.backupProgressBar.style.width = '';
            refs.backupProgress.removeAttribute('aria-valuenow');
            return;
        }

        refs.backupOperation.hidden = false;
        const running = operation.status === 'running';
        const failed = operation.status === 'failed';
        const kindLabel = operation.kind === 'restore' ? 'Restore' : 'Backup';
        refs.backupOperationKind.textContent = running
            ? `${kindLabel} in progress`
            : failed
                ? `${kindLabel} failed`
                : `${kindLabel} complete`;
        refs.backupOperationStage.textContent = String(operation.stage || (running ? 'Working...' : failed ? 'Failed' : 'Finished'));

        const percentValue = Number(operation.percent);
        const percent = Number.isFinite(percentValue) ? Math.max(0, Math.min(100, Math.round(percentValue))) : 0;
        const hasTotals = (Number(operation.bytesTotal) > 0) || (Number(operation.filesTotal) > 0);
        const indeterminate = running && !hasTotals;
        refs.backupProgress.classList.toggle('is-indeterminate', indeterminate);
        refs.backupProgressBar.style.width = indeterminate ? '' : `${percent}%`;
        if (indeterminate) {
            refs.backupProgress.removeAttribute('aria-valuenow');
        } else {
            refs.backupProgress.setAttribute('aria-valuenow', String(percent));
        }
        refs.backupOperationPercent.textContent = indeterminate ? 'Working' : `${percent}%`;
        refs.backupOperationMessage.textContent = String(operation.message || '');

        const filesTotal = Number(operation.filesTotal);
        const filesDone = Number(operation.filesDone);
        refs.backupOperationFiles.textContent = Number.isFinite(filesTotal) && filesTotal > 0
            ? `${formatCount(filesDone)} / ${formatCount(filesTotal)} files`
            : '';
        const bytesTotal = Number(operation.bytesTotal);
        const bytesDone = Number(operation.bytesDone);
        refs.backupOperationBytes.textContent = Number.isFinite(bytesTotal) && bytesTotal > 0
            ? `${formatBytes(bytesDone)} / ${formatBytes(bytesTotal)}`
            : '';
        refs.backupRestoreNote.hidden = operation.kind !== 'restore' || !running;
    }

    function renderBackups() {
        refs.backupDirectory.textContent = state.backups.loaded
            ? (state.backups.directory || 'Backup folder unavailable')
            : 'Loading backup folder...';
        refs.backupDirectory.title = state.backups.directory || '';
        renderBackupOperation();

        const errorText = state.backups.error || state.backups.statusError || '';
        setInlineError(refs.backupError, errorText);

        const items = Array.isArray(state.backups.items) ? state.backups.items : [];
        refs.backupCount.textContent = `${formatCount(items.length)} ${plural(items.length, 'backup')}`;
        refs.backupsTabCount.hidden = !state.backups.loaded || Boolean(state.backups.listError);
        if (state.backups.loaded && !state.backups.listError) {
            refs.backupsTabCount.textContent = formatCount(items.length);
        }

        if (state.backups.listError) {
            refs.backupList.replaceChildren(createErrorState(
                'Could not load backups',
                state.backups.listError,
                () => void loadBackups()
            ));
            return;
        }

        if (!state.backups.loaded) {
            refs.backupList.replaceChildren(createLoadingState('Loading backups...'));
            return;
        }

        if (items.length === 0) {
            refs.backupList.replaceChildren(createEmptyState(
                'server',
                'No backups yet',
                'Create a backup to keep a portable copy of your mail, account settings and certificates.'
            ));
            return;
        }

        const busy = isBackupControlsBusy();
        const rows = items.map((item) => {
            const name = String(item.name || 'backup.zip');
            const row = element('article', 'backup-item');
            const main = element('div', 'backup-item-main');
            const nameNode = element('div', 'backup-name', name);
            nameNode.title = name;
            main.append(nameNode);

            const meta = element('div', 'backup-meta');
            meta.append(element('span', '', formatBytes(item.sizeBytes)));
            if (item.createdUtc) {
                meta.append(element('span', '', `Created ${formatDate(item.createdUtc, 'unknown')}`));
            } else if (item.lastWriteUtc) {
                meta.append(element('span', '', `Written ${formatDate(item.lastWriteUtc, 'unknown')}`));
            }
            if (item.applicationVersion) {
                meta.append(element('span', '', `MailBridge ${item.applicationVersion}`));
            }
            if (item.includesSecretsKey === true) {
                const secretsBadge = createStatusBadge('Includes secrets key', 'warning');
                secretsBadge.classList.add('backup-secrets-badge');
                secretsBadge.title = 'This archive contains the account secrets key and can decrypt stored environment variables.';
                meta.append(secretsBadge);
            }
            if (item.includesSettings === true) {
                const settingsBadge = createStatusBadge('Includes settings', 'accent');
                settingsBadge.title = 'This archive contains the dashboard settings file and restoring it replaces settings.json.';
                meta.append(settingsBadge);
            }
            main.append(meta);

            const counts = item.counts;
            if (counts && typeof counts === 'object') {
                const parts = [
                    `${formatCount(counts.messages)} messages`,
                    `${formatCount(counts.attachments)} attachments`,
                    `${formatCount(counts.folders)} folders`,
                    `${formatCount(counts.accounts)} accounts`,
                    `${formatCount(counts.blobFiles)} payload files (${formatBytes(counts.blobBytes)})`,
                    `${formatCount(counts.certificateFiles)} certificate files`
                ];
                if (Number(counts.outgoingMessages) > 0) {
                    parts.push(`${formatCount(counts.outgoingMessages)} queued`);
                }
                main.append(element('div', 'backup-counts', parts.join(' · ')));
            }

            if (item.error) {
                const errorNode = element('div', 'backup-item-error', `Cannot read manifest: ${item.error}`);
                main.append(errorNode);
            }

            const actions = element('div', 'backup-actions');
            const restoreButton = createButton({
                label: 'Restore',
                iconName: 'restart',
                className: 'button button-small',
                focusKey: `backup-${name}-restore`,
                disabled: busy,
                title: item.error ? 'This archive may not be valid' : `Restore ${name}`,
                onClick: () => openRestoreDialog({ kind: 'library', name })
            });
            restoreButton.dataset.backupRestore = name;

            const removeButton = createButton({
                label: 'Remove',
                iconName: 'trash',
                className: 'button button-danger-ghost button-small',
                focusKey: `backup-${name}-remove`,
                disabled: busy,
                title: `Remove ${name}`,
                onClick: () => openRemoveBackupDialog(item)
            });
            removeButton.dataset.backupRemove = name;
            actions.append(restoreButton, removeButton);
            row.append(main, actions);
            return row;
        });
        replaceContents(refs.backupList, ...rows);
    }

    async function loadBackups() {
        if (state.backups.loading) {
            return;
        }
        state.backups.loading = true;
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/backups');
            if (!response.ok) {
                const message = data && typeof data.error === 'string'
                    ? data.error
                    : responseMessage(data) || `Backup request failed with HTTP ${response.status}.`;
                throw new Error(message);
            }
            if (!data || typeof data !== 'object' || !Array.isArray(data.items)) {
                throw new Error('Backup request returned an invalid response.');
            }

            state.backups.directory = typeof data.directory === 'string' ? data.directory : '';
            state.backups.items = data.items;
            state.backups.loaded = true;
            state.backups.listError = null;

            const nextOperation = data.operation && typeof data.operation === 'object' ? data.operation : null;
            if (nextOperation && !state.backups.requesting) {
                const current = state.backups.operation;
                const currentStarted = current ? Date.parse(current.startedUtc) : NaN;
                const nextStarted = Date.parse(nextOperation.startedUtc);
                const accept = !current
                    || current.id === nextOperation.id
                    || !Number.isFinite(currentStarted)
                    || !Number.isFinite(nextStarted)
                    || nextStarted >= currentStarted;
                if (accept) {
                    const completed = current
                        && current.id === nextOperation.id
                        && current.status === 'running'
                        && nextOperation.status !== 'running';
                    state.backups.operation = nextOperation;
                    if (completed) {
                        notifyOperationCompleted(nextOperation);
                    }
                }
            } else if (!nextOperation
                && state.backups.operation
                && state.backups.operation.status === 'running'
                && !state.backups.requesting
                && state.restoreBusy !== true)
            {
                // The dashboard was restarted while the operation ran, so it is no longer tracked.
                state.backups.operation = null;
                state.backups.error = 'The backup operation was interrupted, probably because the dashboard restarted. Check the backup files and try again.';
                void loadStatus();
            }
        } catch (error) {
            state.backups.listError = errorMessage(error);
        } finally {
            state.backups.loading = false;
            renderBackups();
            syncBusyStates();
        }
    }

    async function pollBackupOperation() {
        const operation = state.backups.operation;
        if (!operation || operation.status !== 'running' || state.backups.polling) {
            return;
        }

        const operationId = operation.id;
        state.backups.polling = true;
        try {
            const { response, data } = await fetchJson('/api/v1/backups/status');
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Backup status request failed with HTTP ${response.status}.`);
            }
            const next = data && typeof data === 'object' && data.operation && typeof data.operation === 'object'
                ? data.operation
                : null;
            state.backups.statusError = null;
            if (!next) {
                // The dashboard restarted and no longer tracks the operation.
                state.backups.operation = null;
                state.backups.error = 'The backup operation was interrupted, probably because the dashboard restarted. Check the backup files and try again.';
                void loadStatus();
            } else if (next.id === operationId) {
                const completed = operation.status === 'running' && next.status !== 'running';
                state.backups.operation = next;
                if (completed) {
                    notifyOperationCompleted(next);
                    void loadBackups();
                }
            }
        } catch (error) {
            state.backups.statusError = `Backup status could not be refreshed: ${errorMessage(error)}`;
        } finally {
            state.backups.polling = false;
            renderBackups();
            syncBusyStates();
        }
    }

    async function startBackup(includeSecrets = false, includeSettings = false) {
        if (isBackupControlsBusy()) {
            return false;
        }
        state.backups.requesting = true;
        state.backups.error = null;
        state.backups.statusError = null;
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/backups', {
                method: 'POST',
                body: JSON.stringify({
                    includeSecrets: includeSecrets === true,
                    includeSettings: includeSettings === true
                })
            });
            if (data && typeof data === 'object' && data.operation && typeof data.operation === 'object') {
                state.backups.operation = data.operation;
            }
            if (response.ok && data && data.started === true) {
                state.backups.error = null;
                showToast(responseMessage(data) || 'Backup started.', 'success');
                void pollBackupOperation();
                return true;
            }
            const message = responseMessage(data) || `The backup could not be started (HTTP ${response.status}).`;
            if (!isBackupOperationRunning()) {
                state.backups.error = message;
            }
            showToast(message, 'error');
            return false;
        } catch (error) {
            const message = `The backup request could not reach MailBridge. ${errorMessage(error)}`;
            state.backups.error = message;
            showToast(message, 'error');
            return false;
        } finally {
            state.backups.requesting = false;
            renderBackups();
            syncBusyStates();
        }
    }

    function openBackupSecretsDialog() {
        if (isBackupControlsBusy()) {
            return;
        }
        setInlineError(refs.backupSecretsError, '');
        openDialog(refs.backupSecretsDialog);
        syncBusyStates();
    }

    async function handleBackupSecretsSubmit(event) {
        event.preventDefault();
        if (isBackupControlsBusy() || state.backups.requesting) {
            return;
        }
        setInlineError(refs.backupSecretsError, '');
        const started = await startBackup(true, refs.backupIncludeSettings.checked);
        if (started) {
            refs.backupIncludeSecrets.checked = false;
            refs.backupIncludeSettings.checked = false;
            refs.backupSecretsDialog.close();
        } else {
            setInlineError(refs.backupSecretsError, state.backups.error || 'The backup could not be started.');
        }
    }

    function clearSelectedBackupFile() {
        state.backupFile = null;
        refs.backupFile.value = '';
        refs.backupFileSelection.textContent = 'No zip file selected.';
        refs.backupFileSelection.title = '';
        syncBusyStates();
    }

    function handleBackupFileChange() {
        const file = refs.backupFile.files && refs.backupFile.files.length > 0
            ? refs.backupFile.files[0]
            : null;
        state.backupFile = file;
        if (file) {
            const text = `${file.name} (${formatBytes(file.size)})`;
            refs.backupFileSelection.textContent = text;
            refs.backupFileSelection.title = text;
        } else {
            refs.backupFileSelection.textContent = 'No zip file selected.';
            refs.backupFileSelection.title = '';
        }
        syncBusyStates();
    }

    function openRestoreDialog(target) {
        if (!target || isBackupControlsBusy()) {
            return;
        }
        state.restore = target;
        state.restoreBusy = false;
        refs.restoreTarget.textContent = target.kind === 'upload'
            ? `Uploaded file: ${target.name}`
            : `Archive: ${target.name}`;
        const selectedItem = target.kind === 'library' && Array.isArray(state.backups.items)
            ? state.backups.items.find((item) => item && item.name === target.name)
            : null;
        const includesSecretsKey = Boolean(selectedItem && selectedItem.includesSecretsKey === true);
        refs.restoreSecretsNote.hidden = !includesSecretsKey;
        refs.restoreSecretsNote.textContent = includesSecretsKey
            ? 'This backup includes the account secrets key. Restoring it will replace the local key and make stored environment variables from the backup readable again.'
            : '';
        const includesSettings = Boolean(selectedItem && selectedItem.includesSettings === true);
        refs.restoreSettingsNote.hidden = !includesSettings;
        refs.restoreSettingsNote.textContent = includesSettings
            ? 'This backup includes the dashboard settings file. Restoring it replaces the current settings.json; the previous file is moved to the pre-restore folder.'
            : '';
        setInlineError(refs.restoreError, '');
        refs.restoreDialog.showModal();
        syncBusyStates();
    }

    async function handleRestoreSubmit(event) {
        event.preventDefault();
        const target = state.restore;
        if (!target || state.restoreBusy) {
            return;
        }
        if (target.kind === 'upload' && !target.file) {
            setInlineError(refs.restoreError, 'Choose a zip file to restore.');
            return;
        }

        state.restoreBusy = true;
        setInlineError(refs.restoreError, '');
        syncBusyStates();
        try {
            let response;
            let data;
            if (target.kind === 'upload') {
                const form = new FormData();
                form.append('file', target.file, target.file.name);
                form.append('confirm', 'true');
                response = await fetch('/api/v1/backups/restore-upload', {
                    method: 'POST',
                    body: form,
                    cache: 'no-store',
                    headers: { Accept: 'application/json' }
                });
                data = await parseJsonResponse(response);
            } else {
                const result = await fetchJson(
                    `/api/v1/backups/${encodeURIComponent(target.name)}/restore`,
                    {
                        method: 'POST',
                        body: JSON.stringify({ confirm: true })
                    }
                );
                response = result.response;
                data = result.data;
            }

            if (data && typeof data === 'object' && data.operation && typeof data.operation === 'object') {
                state.backups.operation = data.operation;
            }
            if (response.ok && data && data.started === true) {
                state.backups.error = null;
                state.backups.statusError = null;
                if (target.kind === 'upload') {
                    clearSelectedBackupFile();
                }
                state.restoreBusy = false;
                refs.restoreDialog.close();
                showToast(
                    responseMessage(data) || (target.kind === 'upload' ? 'Restore started from the uploaded archive.' : 'Restore started.'),
                    'success'
                );
                void pollBackupOperation();
            } else {
                const message = responseMessage(data) || `The restore could not be started (HTTP ${response.status}).`;
                setInlineError(refs.restoreError, message);
                if (isBackupOperationRunning()) {
                    state.backups.error = null;
                }
            }
        } catch (error) {
            setInlineError(refs.restoreError, `The restore request could not reach MailBridge. ${errorMessage(error)}`);
        } finally {
            state.restoreBusy = false;
            renderBackups();
            syncBusyStates();
        }
    }

    function openRemoveBackupDialog(item) {
        if (!item || isBackupControlsBusy()) {
            return;
        }
        const name = String(item.name || '');
        if (!name) {
            return;
        }

        const includesSecretsKey = item.includesSecretsKey === true;
        state.removeBackup = { name, includesSecretsKey };
        state.removeBackupBusy = false;
        refs.backupRemoveTarget.textContent = `${name} (${formatBytes(item.sizeBytes)})`;
        refs.backupRemoveSecretsNote.hidden = !includesSecretsKey;
        refs.backupRemoveSecretsNote.textContent = includesSecretsKey
            ? 'This archive includes the account secrets key. Removing it discards that copy of the key, so stored environment variables can no longer be recovered from this archive.'
            : '';
        setInlineError(refs.backupRemoveError, '');
        openDialog(refs.backupRemoveDialog);
        syncBusyStates();
    }

    async function handleRemoveBackupSubmit(event) {
        event.preventDefault();
        const target = state.removeBackup;
        if (!target || state.removeBackupBusy) {
            return;
        }

        state.removeBackupBusy = true;
        setInlineError(refs.backupRemoveError, '');
        syncBusyStates();
        try {
            const { response, data } = await fetchJson(`/api/v1/backups/${encodeURIComponent(target.name)}`, {
                method: 'DELETE'
            });
            if (response.ok && data && data.removed === true) {
                state.backups.error = null;
                if (refs.backupRemoveDialog.open) {
                    refs.backupRemoveDialog.close();
                }
                showToast(responseMessage(data) || `Backup removed: ${target.name}.`, 'success');
                void loadBackups();
                return;
            }

            const message = responseMessage(data)
                || `The backup could not be removed (HTTP ${response.status}).`;
            setInlineError(refs.backupRemoveError, message);
            if (response.status === 404) {
                void loadBackups();
            }
        } catch (error) {
            setInlineError(refs.backupRemoveError, `The remove request could not reach MailBridge. ${errorMessage(error)}`);
        } finally {
            state.removeBackupBusy = false;
            syncBusyStates();
        }
    }

    function fieldInputValue(field, raw) {
        if (field.key === SMTP_SIZE_KEY) {
            const bytes = Number(raw);
            if (!Number.isFinite(bytes)) {
                return '';
            }
            return String(Math.round((bytes / BYTES_PER_MIB) * 100) / 100);
        }
        return raw === null || raw === undefined ? '' : String(raw);
    }

    function fieldInputToWire(field, inputValue) {
        if (field.key === SMTP_SIZE_KEY) {
            const mib = Number(inputValue);
            if (!Number.isFinite(mib)) {
                return String(inputValue ?? '').trim();
            }
            return String(Math.round(mib * BYTES_PER_MIB));
        }
        return String(inputValue ?? '').trim();
    }

    function fieldUnitLabel(field) {
        if (field.key === SMTP_SIZE_KEY) {
            return 'MiB';
        }
        return field.unit ? String(field.unit) : '';
    }

    function settingsSourceInfo(field) {
        switch (field.source) {
            case 'dashboard':
                return { label: 'Dashboard', tone: 'accent' };
            case 'appsettings':
                return { label: 'appsettings.json', tone: 'unknown' };
            case 'environment':
                return { label: 'Overridden by environment', tone: 'warning' };
            case 'commandline':
                return { label: 'Overridden by command line', tone: 'warning' };
            default:
                return { label: 'Default', tone: 'unknown' };
        }
    }

    function resetSettingsDrafts() {
        const fields = state.settings.data && Array.isArray(state.settings.data.fields) ? state.settings.data.fields : [];
        state.settings.initial = {};
        state.settings.draft = {};
        fields.forEach((field) => {
            const display = fieldInputValue(field, field.value);
            state.settings.initial[field.key] = display;
            state.settings.draft[field.key] = display;
        });
        state.settings.errors = {};
    }

    function settingsFieldError(field) {
        const errors = state.settings.errors || {};
        if (errors[field.key]) {
            return errors[field.key];
        }
        const issues = state.settings.data && Array.isArray(state.settings.data.issues) ? state.settings.data.issues : [];
        const issue = issues.find((item) => item && item.key === field.key);
        return issue ? String(issue.message || '') : '';
    }

    function updateSettingsDirtyState() {
        const fields = state.settings.data && Array.isArray(state.settings.data.fields) ? state.settings.data.fields : [];
        const draft = state.settings.draft || {};
        const initial = state.settings.initial || {};
        let dirtyCount = 0;
        fields.forEach((field) => {
            if (draft[field.key] !== initial[field.key]) {
                dirtyCount += 1;
            }
        });
        const migrationRunning = isStorageOperationRunning();
        refs.settingsDirtyNote.textContent = dirtyCount > 0
            ? `${formatCount(dirtyCount)} unsaved ${plural(dirtyCount, 'change')}`
            : '';
        refs.settingsSave.disabled = !state.settings.data
            || dirtyCount === 0
            || state.settings.saving
            || state.settings.loading
            || migrationRunning;
        refs.settingsSaveLabel.textContent = state.settings.saving ? 'Saving...' : 'Save settings';
        refs.settingsResetAll.disabled = !state.settings.data
            || dirtyCount === 0
            || state.settings.saving
            || state.settings.loading
            || migrationRunning;
        refs.settingsSections.querySelectorAll('[data-setting-reset]').forEach((button) => {
            const key = button.dataset.settingReset;
            const field = fields.find((item) => item.key === key);
            if (!field) {
                return;
            }
            const isDefault = (draft[key] ?? '') === fieldInputValue(field, field.defaultValue);
            button.disabled = field.readOnly === true || isDefault || state.settings.saving || state.settings.loading || migrationRunning;
        });
    }

    function renderSettings() {
        const data = state.settings.data;
        if (!data) {
            refs.settingsRestartBanner.hidden = true;
            setInlineError(refs.settingsIssues, '');
            setInlineError(refs.settingsError, state.settings.loadError || '');
            refs.settingsSections.replaceChildren(
                state.settings.loading
                    ? createLoadingState('Loading settings...')
                    : createErrorState('Could not load settings', state.settings.loadError || 'Settings are unavailable.', () => void loadSettings(true))
            );
            refs.settingsDirtyNote.textContent = '';
            updateSettingsTabIndicator();
            return;
        }

        const sourceText = refs.settingsSource.querySelector('span');
        if (sourceText) {
            sourceText.textContent = data.settingsFile || 'Settings file unavailable';
        }
        refs.settingsSource.title = data.settingsFile || '';

        const pendingRestart = data.pendingRestart === true;
        refs.settingsRestartBanner.hidden = !pendingRestart;
        refs.settingsRestartText.textContent = pendingRestart
            ? 'The sync service is still using the settings it started with. Restart it to apply the saved values.'
            : '';

        const issues = Array.isArray(data.issues) ? data.issues : [];
        const generalIssues = issues
            .filter((issue) => issue && !issue.key)
            .map((issue) => String(issue.message || ''))
            .filter(Boolean);
        setInlineError(refs.settingsIssues, generalIssues.join(' '));
        setInlineError(refs.settingsError, state.settings.error || '');

        const fields = Array.isArray(data.fields) ? data.fields : [];
        const sections = [];
        const order = [];
        const grouped = new Map();
        fields.forEach((field) => {
            const section = String(field.section || 'other');
            if (!grouped.has(section)) {
                grouped.set(section, []);
                order.push(section);
            }
            grouped.get(section).push(field);
        });

        order.forEach((section) => {
            const sectionElement = element('section', 'settings-section');
            const heading = element('h2', 'settings-section-title', SETTINGS_SECTION_TITLES[section] || section);
            sectionElement.append(heading);
            const list = element('div', 'settings-fields');
            grouped.get(section).forEach((field) => {
                list.append(createSettingsField(field));
            });
            sectionElement.append(list);
            sections.push(sectionElement);
        });

        if (sections.length === 0) {
            refs.settingsSections.replaceChildren(createEmptyState('server', 'No settings available', 'The instance has no editable settings.'));
        } else {
            refs.settingsSections.replaceChildren(...sections);
        }

        updateSettingsDirtyState();
        updateSettingsTabIndicator();
    }

    function createSettingsField(field) {
        const key = field.key;
        const inputId = `setting-${key.replace(/[^A-Za-z0-9]+/g, '-')}`;
        const wrapper = element('div', 'settings-field');
        wrapper.dataset.settingKey = key;

        const head = element('div', 'settings-field-head');
        const label = element('label', 'settings-label', field.label);
        label.htmlFor = inputId;
        head.append(label);
        const badges = element('div', 'settings-badges');
        const sourceInfo = settingsSourceInfo(field);
        badges.append(createStatusBadge(sourceInfo.label, sourceInfo.tone, false));
        if (field.restartRequired === true) {
            const restartBadge = createStatusBadge('Restart required', 'unknown', false);
            restartBadge.title = 'A change takes effect after the sync service restarts.';
            badges.append(restartBadge);
        }
        if (field.readOnly && field.overrideName) {
            const override = element('code', 'settings-override', field.overrideName);
            override.title = 'This value comes from the environment or command line and overrides the dashboard setting.';
            badges.append(override);
        }
        head.append(badges);
        wrapper.append(head);

        const currentValue = state.settings.draft[key] !== undefined
            ? state.settings.draft[key]
            : fieldInputValue(field, field.value);
        let control;
        if (field.kind === 'choice') {
            control = element('select', 'settings-control');
            const choices = Array.isArray(field.choices) ? field.choices : [];
            choices.forEach((choice) => {
                const option = element('option', '', String(choice));
                option.value = String(choice);
                control.append(option);
            });
            control.value = currentValue;
        } else {
            control = element('input', 'settings-control');
            control.type = field.kind === 'integer' ? 'number' : 'text';
            if (field.kind === 'integer') {
                if (key === SMTP_SIZE_KEY) {
                    control.min = '1';
                    control.max = '100';
                } else {
                    if (field.minimum !== null && field.minimum !== undefined) {
                        control.min = String(field.minimum);
                    }
                    if (field.maximum !== null && field.maximum !== undefined) {
                        control.max = String(field.maximum);
                    }
                }
                control.step = '1';
                control.inputMode = 'numeric';
            }
            if (field.readOnly) {
                control.readOnly = true;
            }
            control.value = currentValue;
        }
        control.id = inputId;
        control.disabled = field.readOnly === true;
        control.spellcheck = false;
        control.autocomplete = 'off';
        control.addEventListener(field.kind === 'choice' ? 'change' : 'input', () => {
            state.settings.draft[key] = control.value;
            if (state.settings.errors[key]) {
                delete state.settings.errors[key];
            }
            const errorNode = wrapper.querySelector('.settings-field-error');
            const remaining = settingsFieldError(field);
            if (errorNode) {
                errorNode.textContent = remaining;
                errorNode.hidden = !remaining;
            }
            updateSettingsDirtyState();
            syncBusyStates();
        });
        wrapper.append(control);

        const meta = element('div', 'settings-field-meta');
        const unit = fieldUnitLabel(field);
        let rangeText = '';
        if (field.kind === 'integer') {
            if (key === SMTP_SIZE_KEY) {
                rangeText = '1 to 100 MiB';
            } else if (field.minimum !== null && field.minimum !== undefined && field.maximum !== null && field.maximum !== undefined) {
                rangeText = `${formatCount(field.minimum)} to ${formatCount(field.maximum)}${field.unit ? ` ${field.unit}` : ''}`;
            }
        } else if (field.kind === 'choice' && Array.isArray(field.choices)) {
            rangeText = `Allowed: ${field.choices.join(', ')}`;
        }
        const hintParts = [];
        if (rangeText) {
            hintParts.push(rangeText);
        }
        if (field.hint) {
            hintParts.push(String(field.hint));
        }
        if (field.readOnly) {
            hintParts.push('Shown read-only because the environment or command line overrides it.');
        }
        if (unit && field.kind === 'integer') {
            hintParts.push(`Unit: ${unit}.`);
        }
        const range = element('span', 'settings-range', hintParts.join(' '));
        meta.append(range);

        const resetButton = element('button', 'button button-small settings-reset', 'Reset to default');
        resetButton.type = 'button';
        resetButton.dataset.settingReset = key;
        resetButton.title = `Reset to the default value (${fieldInputValue(field, field.defaultValue) || 'empty'}).`;
        resetButton.addEventListener('click', () => {
            if (field.readOnly || state.settings.saving) {
                return;
            }
            state.settings.draft[key] = fieldInputValue(field, field.defaultValue);
            if (state.settings.errors[key]) {
                delete state.settings.errors[key];
            }
            renderSettings();
            syncBusyStates();
        });
        meta.append(resetButton);
        wrapper.append(meta);

        const errorText = settingsFieldError(field);
        const errorNode = element('p', 'inline-error settings-field-error', errorText);
        errorNode.setAttribute('role', 'alert');
        errorNode.hidden = !errorText;
        wrapper.append(errorNode);
        return wrapper;
    }

    async function loadSettings(force = false) {
        if (state.settings.loading || state.settings.saving) {
            return;
        }
        if (!force && state.settings.loaded) {
            return;
        }
        state.settings.loading = true;
        state.settings.loadError = null;
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/settings');
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Settings request failed with HTTP ${response.status}.`);
            }
            if (!data || typeof data !== 'object' || !Array.isArray(data.fields)) {
                throw new Error('The settings response was not valid.');
            }
            state.settings.data = data;
            state.settings.loaded = true;
            state.settings.error = null;
            resetSettingsDrafts();
        } catch (error) {
            state.settings.loadError = errorMessage(error);
        } finally {
            state.settings.loading = false;
            renderSettings();
            syncBusyStates();
        }
    }

    async function handleSettingsSubmit(event) {
        event.preventDefault();
        if (state.settings.saving || state.settings.loading || !state.settings.data || isStorageOperationRunning()) {
            return;
        }
        const fields = Array.isArray(state.settings.data.fields) ? state.settings.data.fields : [];
        const values = {};
        const clientErrors = {};
        let hasError = false;
        fields.forEach((field) => {
            if (field.readOnly) {
                return;
            }
            const key = field.key;
            const draftValue = state.settings.draft[key];
            if (draftValue === state.settings.initial[key]) {
                return;
            }
            if (field.kind === 'integer') {
                if (draftValue === '' || draftValue === null || draftValue === undefined) {
                    clientErrors[key] = 'Enter a value.';
                    hasError = true;
                    return;
                }
                const wire = fieldInputToWire(field, draftValue);
                if (!/^-?\d+$/.test(wire.trim())) {
                    clientErrors[key] = 'Enter a whole number.';
                    hasError = true;
                    return;
                }
                values[key] = wire;
            } else if (field.kind === 'path') {
                const wire = String(draftValue ?? '').trim();
                values[key] = wire === '' ? null : wire;
            } else {
                values[key] = String(draftValue ?? '');
            }
        });
        if (hasError) {
            state.settings.errors = clientErrors;
            state.settings.error = 'Check the highlighted settings.';
            renderSettings();
            return;
        }
        if (Object.keys(values).length === 0) {
            return;
        }

        state.settings.saving = true;
        state.settings.error = null;
        state.settings.errors = {};
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/settings', {
                method: 'PUT',
                body: JSON.stringify({ values })
            });
            if (!response.ok || !data || data.succeeded !== true) {
                const mapped = {};
                if (data && Array.isArray(data.errors)) {
                    data.errors.forEach((item) => {
                        if (item && item.key) {
                            mapped[item.key] = String(item.message || '');
                        }
                    });
                }
                state.settings.errors = mapped;
                const message = responseMessage(data) || `The settings could not be saved (HTTP ${response.status}).`;
                state.settings.error = message;
                showToast(message, 'error');
                renderSettings();
                return;
            }
            if (data.settings && typeof data.settings === 'object') {
                state.settings.data = data.settings;
                state.settings.loaded = true;
            }
            state.settings.errors = {};
            state.settings.error = null;
            resetSettingsDrafts();
            showToast(responseMessage(data) || 'Settings saved.', 'success');
            renderSettings();
            void loadBackups();
            void loadStorage();
            void loadStatus();
        } catch (error) {
            const message = `The settings request could not reach MailBridge. ${errorMessage(error)}`;
            state.settings.error = message;
            showToast(message, 'error');
            renderSettings();
        } finally {
            state.settings.saving = false;
            updateSettingsDirtyState();
            syncBusyStates();
        }
    }

    async function handleSettingsRestartService() {
        if (state.pending.has('service:restart') || !state.settings.data || state.settings.data.pendingRestart !== true) {
            return;
        }
        const result = await performAction({
            key: 'service:restart',
            path: '/api/service/restart'
        });
        if (result.succeeded) {
            await loadSettings(true);
            await loadStorage();
        }
    }

    function createStorageRow(label, path, metaText, options = {}) {
        const row = element('div', 'storage-row');
        const copy = element('div', 'storage-row-copy');
        const name = element('span', 'storage-row-label', label);
        const pathNode = element('code', 'storage-path', path || 'Not configured');
        pathNode.title = path || '';
        copy.append(name, pathNode);
        row.append(copy);
        const side = element('div', 'storage-row-side');
        if (metaText) {
            side.append(element('span', 'storage-meta', metaText));
        }
        if (options.badge) {
            const badge = createStatusBadge(options.badge, options.badgeTone || 'warning', false);
            if (options.badgeTitle) {
                badge.title = options.badgeTitle;
            }
            side.append(badge);
        }
        if (options.error) {
            const errorNode = element('span', 'inline-error storage-row-error', options.error);
            side.append(errorNode);
        }
        row.append(side);
        return row;
    }

    function renderStorage() {
        const data = state.storage.data;
        const errorText = state.storage.error || state.storage.loadError || '';
        if (!data) {
            setInlineError(refs.storageError, errorText);
            if (state.storage.loading) {
                refs.storagePaths.replaceChildren(createLoadingState('Loading storage...'));
            } else if (errorText) {
                refs.storagePaths.replaceChildren(createErrorState('Could not load storage', errorText, () => void loadStorage(true)));
            } else {
                refs.storagePaths.replaceChildren(createLoadingState('Loading storage...'));
            }
            refs.storageMigration.hidden = true;
            refs.storagePreviousCard.hidden = true;
            updateSettingsTabIndicator();
            return;
        }

        setInlineError(refs.storageError, state.storage.error || '');
        const rows = [];
        const sourceLabel = DATA_DIRECTORY_SOURCE_LABELS[data.dataDirectorySource] || String(data.dataDirectorySource || 'unknown');
        rows.push(createStorageRow('Data directory', data.dataDirectory, `Chosen by ${sourceLabel}`));
        if (data.settingsPath) {
            rows.push(createStorageRow('Settings file', data.settingsPath, ''));
        }

        const database = data.database || {};
        rows.push(createStorageRow(
            'Database',
            database.path,
            formatBytes(database.sizeBytes),
            database.movedByMigration === false
                ? { badge: 'Not moved by migration', badgeTitle: 'This path is configured outside the data directory and stays where it is.' }
                : {}
        ));

        const messages = data.messages || {};
        rows.push(createStorageRow(
            'Messages',
            messages.path,
            `${formatCount(messages.fileCount)} files, ${formatBytes(messages.sizeBytes)}`,
            messages.movedByMigration === false
                ? { badge: 'Not moved by migration', badgeTitle: 'This path is configured outside the data directory and stays where it is.' }
                : {}
        ));

        const profiles = data.profiles || {};
        rows.push(createStorageRow(
            'Browser profiles',
            profiles.path,
            `${formatCount(profiles.fileCount)} files, ${formatBytes(profiles.sizeBytes)}`,
            profiles.movedByMigration === false
                ? { badge: 'Not moved by migration', badgeTitle: 'This path is configured outside the data directory and stays where it is.' }
                : {}
        ));

        const certificates = data.certificates || {};
        rows.push(createStorageRow(
            'Certificates',
            certificates.path,
            certificates.fileCount > 0 ? `${formatCount(certificates.fileCount)} files, ${formatBytes(certificates.sizeBytes)}` : 'Not created yet'
        ));

        const secrets = data.secrets || {};
        rows.push(createStorageRow('Account secrets key', secrets.path, secrets.present === true ? 'Present' : 'Not created yet'));

        const logs = data.logs || {};
        rows.push(createStorageRow('Log folder', logs.directory, ''));
        rows.push(createStorageRow('Log file', logs.filePath, formatBytes(logs.sizeBytes)));

        const backups = data.backups || {};
        rows.push(createStorageRow(
            'Backups',
            backups.path,
            `${formatCount(backups.archiveCount)} ${plural(Number(backups.archiveCount) || 0, 'archive')}, ${formatBytes(backups.sizeBytes)}`,
            { error: backups.error || '' }
        ));
        refs.storagePaths.replaceChildren(...rows);

        renderStorageMigration(data);
        renderStoragePrevious(data);
        updateSettingsTabIndicator();
    }

    function renderStorageMigration(data) {
        const operation = data.migration;
        if (!operation) {
            refs.storageMigration.hidden = true;
            refs.storageMigrationRestart.hidden = true;
            return;
        }

        refs.storageMigration.hidden = false;
        const running = operation.status === 'running';
        const failed = operation.status === 'failed';
        refs.storageMigrationKind.textContent = running
            ? 'Data directory move in progress'
            : failed
                ? 'Data directory move failed'
                : 'Data directory move complete';
        refs.storageMigrationStage.textContent = String(operation.stage || (running ? 'Working...' : failed ? 'Failed' : 'Finished'));

        const percentValue = Number(operation.percent);
        const percent = Number.isFinite(percentValue) ? Math.max(0, Math.min(100, Math.round(percentValue))) : 0;
        const hasTotals = (Number(operation.bytesTotal) > 0) || (Number(operation.filesTotal) > 0);
        const indeterminate = running && !hasTotals;
        refs.storageProgress.classList.toggle('is-indeterminate', indeterminate);
        refs.storageProgressBar.style.width = indeterminate ? '' : `${percent}%`;
        if (indeterminate) {
            refs.storageProgress.removeAttribute('aria-valuenow');
        } else {
            refs.storageProgress.setAttribute('aria-valuenow', String(percent));
        }
        refs.storageMigrationPercent.textContent = indeterminate ? 'Working' : `${percent}%`;
        refs.storageOperationMessage.textContent = String(operation.message || operation.error || '');

        const filesTotal = Number(operation.filesTotal);
        const filesDone = Number(operation.filesDone);
        refs.storageOperationFiles.textContent = Number.isFinite(filesTotal) && filesTotal > 0
            ? `${formatCount(filesDone)} / ${formatCount(filesTotal)} files`
            : '';
        const bytesTotal = Number(operation.bytesTotal);
        const bytesDone = Number(operation.bytesDone);
        refs.storageOperationBytes.textContent = Number.isFinite(bytesTotal) && bytesTotal > 0
            ? `${formatBytes(bytesDone)} / ${formatBytes(bytesTotal)}`
            : '';

        const succeeded = operation.status === 'succeeded';
        const canRestart = succeeded && operation.canRestartDashboard === true;
        refs.storageMigrationRestart.hidden = !succeeded;
        if (succeeded) {
            refs.storageMigrationRestartNote.textContent = canRestart
                ? 'Restart the dashboard to start using the new data directory. The sync service starts again automatically.'
                : 'The dashboard is running as a service or without an interactive session. Restart the dashboard service with your service manager to start using the new data directory.';
            refs.storageRestartDashboard.hidden = !canRestart;
            refs.storageRestartDashboard.disabled = state.storage.restarting === true || !canRestart;
            if (state.storage.restarting) {
                refs.storageMigrationRestartNote.textContent = 'The dashboard is restarting. Waiting for it to answer...';
            }
        } else {
            refs.storageRestartDashboard.hidden = true;
        }
    }

    function renderStoragePrevious(data) {
        const previous = data.previousDataDirectory;
        if (!previous) {
            refs.storagePreviousCard.hidden = true;
            refs.storageCleanup.hidden = true;
            return;
        }

        refs.storagePreviousCard.hidden = false;
        refs.storageCleanup.hidden = false;
        refs.storagePreviousPath.textContent = previous.path;
        refs.storagePreviousPath.title = previous.path || '';
        if (previous.exists === true) {
            let summary = `${formatCount(previous.fileCount)} files, ${formatBytes(previous.sizeBytes)}.`;
            if (Number(previous.backupArchiveCount) > 0) {
                summary += ` Includes ${formatCount(previous.backupArchiveCount)} ${plural(Number(previous.backupArchiveCount), 'backup archive')} in backups/; deleting removes them too.`;
            }
            refs.storagePreviousSummary.textContent = summary;
            const items = Array.isArray(previous.topLevelItems) ? previous.topLevelItems : [];
            if (items.length > 0) {
                const more = Number(previous.moreTopLevelItems) > 0 ? `, and ${formatCount(previous.moreTopLevelItems)} more` : '';
                refs.storagePreviousItems.textContent = `Top level: ${items.join(', ')}${more}`;
            } else {
                refs.storagePreviousItems.textContent = '';
            }
        } else {
            refs.storagePreviousSummary.textContent = 'The folder no longer exists on disk. Clearing the record removes the pointer entry.';
            refs.storagePreviousItems.textContent = '';
        }
        setInlineError(refs.storagePreviousBlocked, previous.blockedReason || '');
        refs.storageCleanupLabel.textContent = previous.exists === true ? 'Delete previous data directory' : 'Clear record';
        refs.storageCleanup.dataset.previousExists = previous.exists === true ? 'true' : 'false';
    }

    function handleMigrationTransitions(previous, next) {
        const previousOperation = previous && previous.migration ? previous.migration : null;
        const nextOperation = next && next.migration ? next.migration : null;
        const completed = previousOperation
            && previousOperation.id
            && nextOperation
            && nextOperation.id === previousOperation.id
            && previousOperation.status === 'running'
            && nextOperation.status !== 'running';
        if (!completed) {
            return;
        }
        if (nextOperation.status === 'succeeded') {
            showToast(nextOperation.message || 'The data directory was copied and verified.', 'success');
            void loadSettings(true);
        } else if (nextOperation.status === 'failed') {
            showToast(nextOperation.error || nextOperation.message || 'The data directory move failed.', 'error');
            void loadStatus();
        }
    }

    async function loadStorage(force = true) {
        if (state.storage.loading) {
            return;
        }
        if (!force && state.storage.loaded) {
            return;
        }
        state.storage.loading = true;
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/storage');
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Storage request failed with HTTP ${response.status}.`);
            }
            if (!data || typeof data !== 'object' || Array.isArray(data)) {
                throw new Error('The storage response was not valid.');
            }
            const previous = state.storage.data;
            state.storage.data = data;
            state.storage.loaded = true;
            state.storage.loadError = null;
            handleMigrationTransitions(previous, data);
        } catch (error) {
            state.storage.loadError = errorMessage(error);
        } finally {
            state.storage.loading = false;
            renderStorage();
            syncBusyStates();
        }
    }

    function openStorageMoveDialog() {
        if (isStorageBusy() || isStorageOperationRunning() || isBackupControlsBusy()) {
            return;
        }
        const data = state.storage.data;
        const backups = data && data.backups ? data.backups : null;
        const inside = Boolean(backups && backups.insideDataDirectory === true && !backups.error);
        refs.storageMoveTarget.value = '';
        refs.storageMoveIncludeBackups.checked = false;
        refs.storageMoveIncludeBackups.disabled = !inside;
        if (backups && backups.error) {
            refs.storageMoveBackupsNote.textContent = `The backup folder is not valid: ${backups.error}`;
        } else if (inside) {
            refs.storageMoveBackupsNote.textContent = `Also copy ${backups.path} (${formatCount(backups.archiveCount)} ${plural(Number(backups.archiveCount) || 0, 'archive')}, ${formatBytes(backups.sizeBytes)}) to the new location. Leave unticked to keep those backups in the old folder.`;
        } else if (backups) {
            refs.storageMoveBackupsNote.textContent = `The backup folder ${backups.path} is outside the data directory and stays where it is.`;
        } else {
            refs.storageMoveBackupsNote.textContent = 'The backup folder is not known yet.';
        }
        setInlineError(refs.storageMoveError, '');
        openDialog(refs.storageMoveDialog);
        refs.storageMoveTarget.focus();
        syncBusyStates();
    }

    async function handleStorageMoveSubmit(event) {
        event.preventDefault();
        if (state.storage.moveBusy) {
            return;
        }
        const target = refs.storageMoveTarget.value.trim();
        if (!target) {
            setInlineError(refs.storageMoveError, 'Enter a destination folder.');
            refs.storageMoveTarget.focus();
            return;
        }
        state.storage.moveBusy = true;
        setInlineError(refs.storageMoveError, '');
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/storage/migrate', {
                method: 'POST',
                body: JSON.stringify({
                    targetDirectory: target,
                    includeBackups: refs.storageMoveIncludeBackups.checked === true
                })
            });
            if (response.ok && data && data.started === true) {
                if (state.storage.data) {
                    state.storage.data.migration = data.operation && typeof data.operation === 'object' ? data.operation : null;
                }
                refs.storageMoveDialog.close();
                showToast(responseMessage(data) || 'The data directory move started.', 'success');
                renderStorage();
            } else {
                setInlineError(refs.storageMoveError, responseMessage(data) || `The move could not be started (HTTP ${response.status}).`);
            }
        } catch (error) {
            setInlineError(refs.storageMoveError, `The move request could not reach MailBridge. ${errorMessage(error)}`);
        } finally {
            state.storage.moveBusy = false;
            syncBusyStates();
        }
    }

    function openStorageCleanupDialog() {
        const previous = state.storage.data && state.storage.data.previousDataDirectory
            ? state.storage.data.previousDataDirectory
            : null;
        if (!previous || previous.canDelete !== true || state.storage.cleanupBusy || isStorageOperationRunning()) {
            return;
        }
        state.storage.cleanup = previous;
        refs.storageCleanupPath.textContent = previous.path;
        refs.storageCleanupSummary.textContent = previous.exists === true
            ? `${formatCount(previous.fileCount)} files, ${formatBytes(previous.sizeBytes)}${Number(previous.backupArchiveCount) > 0 ? `, including ${formatCount(previous.backupArchiveCount)} ${plural(Number(previous.backupArchiveCount), 'backup archive')} in backups/` : ''}. Deleting removes all of it.`
            : 'The folder no longer exists on disk. This clears the recorded previous directory.';
        setInlineError(refs.storageCleanupError, '');
        openDialog(refs.storageCleanupDialog);
        syncBusyStates();
    }

    async function handleStorageCleanupSubmit(event) {
        event.preventDefault();
        if (state.storage.cleanupBusy) {
            return;
        }
        state.storage.cleanupBusy = true;
        setInlineError(refs.storageCleanupError, '');
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/storage/cleanup-previous', {
                method: 'POST',
                body: JSON.stringify({ confirm: true })
            });
            if (response.ok && data && data.succeeded === true) {
                if (refs.storageCleanupDialog.open) {
                    refs.storageCleanupDialog.close();
                }
                state.storage.cleanup = null;
                showToast(responseMessage(data) || 'The previous data directory was deleted.', 'success');
                await loadStorage();
            } else {
                setInlineError(refs.storageCleanupError, responseMessage(data) || `The folder could not be deleted (HTTP ${response.status}).`);
            }
        } catch (error) {
            setInlineError(refs.storageCleanupError, `The delete request could not reach MailBridge. ${errorMessage(error)}`);
        } finally {
            state.storage.cleanupBusy = false;
            syncBusyStates();
        }
    }

    async function requestDashboardRestart() {
        if (state.storage.restarting || isStorageOperationRunning()) {
            return;
        }
        state.storage.restarting = true;
        syncBusyStates();
        try {
            const { response, data } = await fetchJson('/api/v1/storage/restart-dashboard', { method: 'POST' });
            if (!response.ok || !data || data.succeeded !== true) {
                const message = responseMessage(data) || `The dashboard could not be restarted (HTTP ${response.status}).`;
                showToast(message, 'error');
                state.storage.restarting = false;
                syncBusyStates();
                return;
            }
            showToast(responseMessage(data) || 'The dashboard is restarting.', 'success');
            renderStorage();
            await waitForDashboardRestart();
        } catch (error) {
            showToast(`The restart request could not reach MailBridge. ${errorMessage(error)}`, 'error');
            state.storage.restarting = false;
            syncBusyStates();
        }
    }

    async function waitForDashboardRestart() {
        let answered = false;
        for (let attempt = 0; attempt < 45; attempt += 1) {
            await new Promise((resolve) => window.setTimeout(resolve, 1000));
            try {
                const response = await fetch('/api/v1/storage', { cache: 'no-store', headers: { Accept: 'application/json' } });
                if (response.ok) {
                    answered = true;
                    break;
                }
            } catch {
                // The old process stopped and the new one is starting.
            }
        }
        state.storage.restarting = false;
        if (answered) {
            state.status = null;
            state.connectionError = null;
            state.settings.loaded = false;
            state.storage.loaded = false;
            showToast('The dashboard restarted on the new data directory.', 'success');
            await loadSettings(true);
            await loadStorage();
            await loadBackups();
            await loadStatus();
        } else {
            showToast('The dashboard did not answer after the restart. Check that it is running, then refresh the page.', 'error');
            syncBusyStates();
        }
    }

    function renderEnvironment() {
        const environment = state.environment;
        if (!environment) {
            refs.environmentCount.textContent = '0 variables';
            refs.environmentList.replaceChildren();
            refs.environmentAccount.textContent = '';
            setInlineError(refs.environmentError, '');
            return;
        }

        refs.environmentAccount.textContent = environment.address;
        refs.environmentCount.textContent = `${formatCount(environment.entries.length)} ${plural(environment.entries.length, 'variable')}`;
        setInlineError(refs.environmentError, environment.error || '');

        if (environment.loading && environment.entries.length === 0) {
            refs.environmentList.replaceChildren(createLoadingState('Loading environment variables...'));
            return;
        }

        if (environment.entries.length === 0) {
            refs.environmentList.replaceChildren(createEmptyState(
                'key',
                'No variables saved',
                'Add MAILBRIDGE_PROBE_PASSWORD so the browser can fill the mail.com password during sign-in.'
            ));
            return;
        }

        const busy = environment.busy === true || environment.loading === true;
        const rows = environment.entries.map((entry) => {
            const name = String(entry.name || '');
            const readable = entry.readable === true;
            const row = element('div', 'environment-row');
            const main = element('div', 'environment-variable-main');
            const nameLine = element('div', 'environment-name-line');
            const stateBadge = createStatusBadge(readable ? 'Saved' : 'Needs re-entry', readable ? 'success' : 'warning');
            stateBadge.title = readable
                ? 'The value is stored encrypted and readable by this instance'
                : 'The value was encrypted by another MailBridge instance and must be entered again';
            nameLine.append(element('span', 'environment-name', name), stateBadge);
            const updatedText = `Updated ${formatDate(entry.updatedUtc, 'unknown')}`;
            const updated = element('div', 'environment-updated', updatedText);
            updated.title = updatedText;
            main.append(nameLine, updated);

            const actions = element('div', 'environment-actions');
            if (!readable) {
                actions.append(createButton({
                    label: 'Re-enter',
                    iconName: 'key',
                    className: 'button button-small',
                    disabled: busy,
                    onClick: () => {
                        refs.environmentName.value = name;
                        refs.environmentValue.value = '';
                        refs.environmentValue.focus();
                    }
                }));
            }
            actions.append(createButton({
                label: 'Remove',
                iconName: 'trash',
                className: 'button button-danger-ghost button-small',
                disabled: busy,
                onClick: () => removeEnvironmentVariable(name)
            }));
            row.append(main, actions);
            return row;
        });
        refs.environmentList.replaceChildren(...rows);
    }

    function openEnvironmentDialog(account) {
        const accountId = String(account.id || '');
        if (!accountId) {
            return;
        }
        state.environmentRequest += 1;
        state.environment = {
            accountId,
            address: String(account.address || account.displayName || 'Account'),
            entries: [],
            loaded: false,
            loading: true,
            busy: false,
            error: null
        };
        refs.environmentForm.reset();
        refs.environmentName.value = '';
        refs.environmentValue.value = '';
        renderEnvironment();
        refs.environmentDialog.showModal();
        syncBusyStates();
        void loadEnvironment();
    }

    async function loadEnvironment() {
        const environment = state.environment;
        if (!environment) {
            return;
        }
        const requestId = ++state.environmentRequest;
        environment.loading = true;
        environment.error = null;
        renderEnvironment();
        syncBusyStates();
        try {
            const { response, data } = await fetchJson(`/api/v1/accounts/${encodeURIComponent(environment.accountId)}/environment`);
            if (requestId !== state.environmentRequest || state.environment !== environment) {
                return;
            }
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Environment request failed with HTTP ${response.status}.`);
            }
            if (!Array.isArray(data)) {
                throw new Error('The environment response was not valid.');
            }
            environment.entries = data;
            environment.loaded = true;
            environment.error = null;
        } catch (error) {
            if (requestId !== state.environmentRequest || state.environment !== environment) {
                return;
            }
            environment.loaded = false;
            environment.error = errorMessage(error);
        } finally {
            if (requestId === state.environmentRequest && state.environment === environment) {
                environment.loading = false;
                renderEnvironment();
                syncBusyStates();
            }
        }
    }

    async function handleEnvironmentSubmit(event) {
        event.preventDefault();
        const environment = state.environment;
        if (!environment || environment.busy || environment.loading) {
            return;
        }

        const nameWasBlank = refs.environmentName.value.trim() === '';
        if (nameWasBlank && environment.loaded !== true) {
            environment.error = 'The saved variables could not be loaded, so enter a variable name to continue.';
            renderEnvironment();
            refs.environmentName.focus();
            return;
        }
        const resolvedName = environmentUtils.resolveEnvironmentVariableName(
            refs.environmentName.value,
            environment.entries
        );
        if (resolvedName.defaultExists) {
            environment.error = 'Enter a variable name. MAILBRIDGE_PROBE_PASSWORD is already saved and its value was not changed.';
            renderEnvironment();
            refs.environmentName.focus();
            return;
        }
        const name = resolvedName.name;
        const value = refs.environmentValue.value;
        if (!ENVIRONMENT_NAME_PATTERN.test(name)) {
            environment.error = 'Use letters, digits and underscores for the variable name, starting with a letter or underscore.';
            renderEnvironment();
            refs.environmentName.focus();
            return;
        }
        if (!value) {
            environment.error = 'Enter a value for the environment variable.';
            renderEnvironment();
            refs.environmentValue.focus();
            return;
        }

        environment.busy = true;
        environment.error = null;
        renderEnvironment();
        syncBusyStates();
        try {
            const { response, data } = await fetchJson(
                `/api/v1/accounts/${encodeURIComponent(environment.accountId)}/environment/${encodeURIComponent(name)}`,
                {
                    method: 'PUT',
                    body: JSON.stringify({ value })
                }
            );
            const succeeded = response.ok && data && data.succeeded === true;
            if (!succeeded) {
                throw new Error(responseMessage(data) || `The variable could not be saved (HTTP ${response.status}).`);
            }
            refs.environmentValue.value = '';
            refs.environmentName.value = '';
            showToast(responseMessage(data) || 'The environment variable was saved.', 'success');
            environment.busy = false;
            await loadEnvironment();
        } catch (error) {
            if (state.environment === environment) {
                environment.error = errorMessage(error);
            }
        } finally {
            if (state.environment === environment) {
                environment.busy = false;
                renderEnvironment();
                syncBusyStates();
            }
        }
    }

    async function removeEnvironmentVariable(name) {
        const environment = state.environment;
        if (!environment || environment.busy || environment.loading) {
            return;
        }

        environment.busy = true;
        environment.error = null;
        renderEnvironment();
        syncBusyStates();
        try {
            const { response, data } = await fetchJson(
                `/api/v1/accounts/${encodeURIComponent(environment.accountId)}/environment/${encodeURIComponent(name)}`,
                { method: 'DELETE' }
            );
            const succeeded = response.ok && data && data.succeeded === true;
            if (!succeeded) {
                throw new Error(responseMessage(data) || `The variable could not be removed (HTTP ${response.status}).`);
            }
            showToast(responseMessage(data) || 'The environment variable was removed.', 'success');
            environment.busy = false;
            await loadEnvironment();
        } catch (error) {
            if (state.environment === environment) {
                environment.error = errorMessage(error);
            }
        } finally {
            if (state.environment === environment) {
                environment.busy = false;
                renderEnvironment();
                syncBusyStates();
            }
        }
    }

    async function performAction({ key, path, method = 'POST', body }) {
        if (state.pending.has(key)) {
            return { succeeded: false, message: 'This action is already in progress.' };
        }

        state.pending.add(key);
        render();
        let outcome;

        try {
            const { response, data } = await fetchJson(path, {
                method,
                body: body === undefined ? undefined : JSON.stringify(body)
            });
            const succeeded = response.ok && data && data.succeeded === true;
            const message = responseMessage(data) || (succeeded
                ? 'Action completed successfully.'
                : `The action could not be completed (HTTP ${response.status}).`);
            outcome = { succeeded: Boolean(succeeded), message };
            showToast(message, succeeded ? 'success' : 'error');
        } catch (error) {
            const message = 'The action could not reach MailBridge. Check the local dashboard and try again.';
            state.connectionError = errorMessage(error);
            outcome = { succeeded: false, message };
            showToast(message, 'error');
        } finally {
            state.pending.delete(key);
            render();
        }

        if (outcome.succeeded && key.startsWith('service:') && state.settings.loaded && !isSettingsDirty()) {
            void loadSettings(true);
        }

        await loadStatus();
        return outcome;
    }

    function showToast(message, tone = 'success') {
        while (refs.toastRegion.children.length >= 4) {
            refs.toastRegion.firstElementChild.remove();
        }

        const toast = element('div', `toast toast-${tone}`);
        toast.setAttribute('role', tone === 'error' ? 'alert' : 'status');
        const text = String(message || 'Action completed.');
        const textNode = element('span', 'toast-message', text);
        textNode.title = text;
        const closeButton = element('button', 'icon-button');
        closeButton.type = 'button';
        closeButton.setAttribute('aria-label', 'Dismiss notification');
        closeButton.append(icon('close'));
        toast.append(icon(tone === 'error' ? 'warning' : 'check'), textNode, closeButton);
        refs.toastRegion.append(toast);

        let removed = false;
        const dismiss = () => {
            if (removed) {
                return;
            }
            removed = true;
            window.clearTimeout(timeoutId);
            toast.classList.add('is-leaving');
            window.setTimeout(() => toast.remove(), 160);
        };
        const timeoutId = window.setTimeout(dismiss, tone === 'error' ? 9000 : 6000);
        closeButton.addEventListener('click', dismiss);
    }

    function setAddAccountOpen(open, focus = true) {
        refs.addAccountPanel.hidden = !open;
        refs.addAccountToggle.setAttribute('aria-expanded', String(open));
        setInlineError(refs.addAccountError, '');
        if (open && focus) {
            refs.accountAddress.focus();
        }
    }

    async function handleAddAccount(event) {
        event.preventDefault();
        if (state.pending.has('accounts:add')) {
            return;
        }

        const result = await performAction({
            key: 'accounts:add',
            path: '/api/v1/accounts',
            body: {
                address: refs.accountAddress.value.trim(),
                displayName: refs.accountDisplayName.value.trim(),
                providerId: 'mailcom'
            }
        });

        if (result.succeeded) {
            refs.addAccountForm.reset();
            setAddAccountOpen(false, false);
            refs.addAccountToggle.focus();
        } else {
            setInlineError(refs.addAccountError, result.message);
        }
    }

    function openCredentialDialog(account, mode) {
        const accountId = String(account.id || '');
        if (!accountId) {
            return;
        }
        state.credential = {
            accountId,
            mode,
            address: String(account.address || account.displayName || 'Account'),
            provider: providerName(account.providerId)
        };

        setInlineError(refs.credentialError, '');
        refs.credentialInput.value = '';
        refs.credentialInput.type = mode === 'password' ? 'password' : 'text';
        refs.credentialAccount.textContent = state.credential.address;
        refs.togglePassword.hidden = mode !== 'password';
        refs.togglePassword.setAttribute('aria-pressed', 'false');
        refs.togglePasswordLabel.textContent = 'Show';

        if (mode === 'password') {
            refs.credentialTitle.textContent = 'Set local password';
            refs.credentialDescription.textContent = 'Enter the local protocol password Thunderbird should use for this account.';
            refs.credentialLabel.textContent = 'New local protocol password';
            refs.credentialHint.textContent = 'Use this password when configuring the account in your mail client.';
            refs.credentialSubmitLabel.textContent = 'Save password';
            refs.credentialInput.autocomplete = 'new-password';
            refs.credentialInput.removeAttribute('inputmode');
        } else {
            refs.credentialTitle.textContent = 'Enter 2FA code';
            refs.credentialDescription.textContent = `Enter the current verification code from ${state.credential.provider} to finish connecting this account.`;
            refs.credentialLabel.textContent = 'Verification code';
            refs.credentialHint.textContent = 'The code is typed into the provider sign-in page and is never stored. A sign-in has to be waiting for it.';
            refs.credentialSubmitLabel.textContent = 'Submit code';
            refs.credentialInput.autocomplete = 'one-time-code';
            refs.credentialInput.inputMode = 'numeric';
        }

        openDialog(refs.credentialDialog);
        syncBusyStates();
        window.requestAnimationFrame(() => refs.credentialInput.focus());
    }

    async function handleCredentialSubmit(event) {
        event.preventDefault();
        if (!state.credential) {
            return;
        }

        const { accountId, mode } = state.credential;
        const value = mode === 'code'
            ? refs.credentialInput.value.trim()
            : refs.credentialInput.value;
        if (!value) {
            setInlineError(refs.credentialError, mode === 'code'
                ? 'Enter the verification code.'
                : 'Enter a local protocol password.');
            return;
        }

        const result = await performAction({
            key: `account:${accountId}:${mode}`,
            path: `/api/v1/accounts/${encodeURIComponent(accountId)}/${mode}`,
            body: mode === 'code' ? { code: value } : { password: value }
        });

        if (result.succeeded) {
            refs.credentialDialog.close();
        } else {
            setInlineError(refs.credentialError, result.message);
        }
    }

    function openRemoveDialog(account) {
        const accountId = String(account.id || '');
        if (!accountId) {
            return;
        }
        state.removeAccount = {
            accountId,
            address: String(account.address || account.displayName || 'This account')
        };
        refs.removeAddress.textContent = state.removeAccount.address;
        setInlineError(refs.removeError, '');
        openDialog(refs.removeDialog);
        syncBusyStates();
    }

    async function handleRemoveAccount(event) {
        event.preventDefault();
        if (!state.removeAccount) {
            return;
        }
        const accountId = state.removeAccount.accountId;
        const result = await performAction({
            key: `account:${accountId}:remove`,
            path: `/api/v1/accounts/${encodeURIComponent(accountId)}`,
            method: 'DELETE'
        });

        if (result.succeeded) {
            refs.removeDialog.close();
        } else {
            setInlineError(refs.removeError, result.message);
        }
    }

    function openDialog(dialog) {
        if (!dialog.open) {
            dialog.showModal();
        }
    }

    function dialogIsBusy(dialog) {
        if (dialog === refs.credentialDialog && state.credential) {
            return state.pending.has(`account:${state.credential.accountId}:${state.credential.mode}`);
        }
        if (dialog === refs.removeDialog && state.removeAccount) {
            return state.pending.has(`account:${state.removeAccount.accountId}:remove`);
        }
        if (dialog === refs.restoreDialog) {
            return state.restoreBusy === true;
        }
        if (dialog === refs.backupSecretsDialog) {
            return state.backups.requesting === true;
        }
        if (dialog === refs.backupRemoveDialog) {
            return state.removeBackupBusy === true;
        }
        if (dialog === refs.environmentDialog) {
            return state.environment !== null && state.environment.busy === true;
        }
        if (dialog === refs.storageMoveDialog) {
            return state.storage.moveBusy === true;
        }
        if (dialog === refs.storageCleanupDialog) {
            return state.storage.cleanupBusy === true;
        }
        return false;
    }

    function openFolderBrowser(account) {
        if (!account.id) {
            return;
        }
        state.folderBrowser = {
            account: {
                id: String(account.id),
                address: String(account.address || account.displayName || 'Account'),
                displayName: String(account.displayName || account.address || 'Account')
            },
            folders: [],
            selectedFolderId: null,
            messages: []
        };
        refs.foldersTitle.textContent = `Folders for ${state.folderBrowser.account.displayName}`;
        refs.foldersSubtitle.textContent = state.folderBrowser.account.address;
        refs.folderList.replaceChildren();
        refs.folderMessagesList.replaceChildren();
        openDialog(refs.foldersDialog);
        void loadFolders();
    }

    async function loadFolders() {
        if (!state.folderBrowser) {
            return;
        }
        const browser = state.folderBrowser;
        const requestId = ++state.folderRequest;
        state.folderMessageRequest += 1;
        browser.selectedFolderId = null;
        browser.messages = [];
        refs.folderList.replaceChildren(createLoadingState('Loading folders...'));
        refs.folderMessagesTitle.textContent = 'Select a folder';
        refs.folderMessagesSubtitle.textContent = 'Choose a folder to see its stored messages.';
        refs.folderMessagesList.replaceChildren(createEmptyState(
            'folder',
            'No folder selected',
            'Your stored messages will appear here.'
        ));

        try {
            const { response, data } = await fetchJson(`/api/v1/accounts/${encodeURIComponent(browser.account.id)}/folders`);
            if (requestId !== state.folderRequest || state.folderBrowser !== browser) {
                return;
            }
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Folder request failed with HTTP ${response.status}.`);
            }
            if (!Array.isArray(data)) {
                throw new Error('The folder response was not valid.');
            }

            browser.folders = data;
            renderFolderList();
            if (data.length > 0) {
                await loadFolderMessages(data[0]);
            } else {
                refs.folderMessagesList.replaceChildren(createEmptyState(
                    'inbox',
                    'No messages to show',
                    'This account does not have any folders yet.'
                ));
            }
        } catch (error) {
            if (requestId !== state.folderRequest || state.folderBrowser !== browser) {
                return;
            }
            refs.folderList.replaceChildren(createErrorState(
                'Could not load folders',
                errorMessage(error),
                () => loadFolders()
            ));
            refs.folderMessagesList.replaceChildren(createEmptyState(
                'folder',
                'No folder selected',
                'Try loading the folder list again.'
            ));
        }
    }

    function renderFolderList() {
        const browser = state.folderBrowser;
        if (!browser) {
            return;
        }
        if (browser.folders.length === 0) {
            refs.folderList.replaceChildren(createEmptyState(
                'folder',
                'No folders found',
                'Folders appear after the account has synced.'
            ));
            return;
        }

        const buttons = browser.folders.map((folder) => {
            const name = String(folder.name || folder.fullName || 'Unnamed folder');
            const fullName = String(folder.fullName || name);
            const details = [String(folder.type || 'Folder')];
            if (folder.pop3Include === true) {
                details.push('POP3 included');
            }
            if (isKnownNumber(folder.totalMessages)) {
                const unread = isKnownNumber(folder.unreadMessages)
                    ? ` (${formatCount(folder.unreadMessages)} unread)`
                    : '';
                details.push(`${formatCount(folder.totalMessages)} ${plural(folder.totalMessages, 'message')}${unread}`);
            } else if (isKnownNumber(folder.unreadMessages)) {
                details.push(`${formatCount(folder.unreadMessages)} unread`);
            }
            const button = element('button', 'folder-button');
            button.type = 'button';
            button.title = `${fullName}\n${details.join(' · ')}`;
            button.setAttribute('aria-pressed', String(String(folder.id) === String(browser.selectedFolderId)));
            const copy = element('span', 'folder-button-copy');
            copy.append(element('span', 'folder-name', name), element('span', 'folder-detail', details.join(' · ')));
            button.append(icon('folder'), copy, icon('chevron', 'icon folder-chevron'));
            button.addEventListener('click', () => void loadFolderMessages(folder));
            return button;
        });
        refs.folderList.replaceChildren(...buttons);
    }

    async function loadFolderMessages(folder) {
        const browser = state.folderBrowser;
        if (!browser || !folder.id) {
            return;
        }
        const requestId = ++state.folderMessageRequest;
        const folderId = String(folder.id);
        const folderName = String(folder.name || folder.fullName || 'Folder');
        const fullName = String(folder.fullName || folderName);
        browser.selectedFolderId = folderId;
        browser.messages = [];
        renderFolderList();
        refs.folderMessagesTitle.textContent = folderName;
        refs.folderMessagesSubtitle.textContent = `${fullName} · Loading up to 50 messages`;
        refs.folderMessagesList.replaceChildren(createLoadingState(`Loading messages from ${folderName}...`));

        try {
            const { response, data } = await fetchJson(`/api/v1/folders/${encodeURIComponent(folderId)}/messages?limit=50`);
            if (requestId !== state.folderMessageRequest || state.folderBrowser !== browser) {
                return;
            }
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Message request failed with HTTP ${response.status}.`);
            }
            if (!Array.isArray(data)) {
                throw new Error('The message response was not valid.');
            }

            browser.messages = data;
            refs.folderMessagesTitle.textContent = `${folderName} · ${formatCount(data.length)} ${plural(data.length, 'message')}`;
            refs.folderMessagesSubtitle.textContent = `${fullName} · Showing up to 50 messages`;
            if (data.length === 0) {
                refs.folderMessagesList.replaceChildren(createEmptyState(
                    'inbox',
                    'This folder is empty',
                    'Messages stored in this folder will appear here.'
                ));
            } else {
                refs.folderMessagesList.replaceChildren(...data.map((message) => createMessageItem(message, { showFolder: false })));
            }
        } catch (error) {
            if (requestId !== state.folderMessageRequest || state.folderBrowser !== browser) {
                return;
            }
            refs.folderMessagesTitle.textContent = folderName;
            refs.folderMessagesSubtitle.textContent = fullName;
            refs.folderMessagesList.replaceChildren(createErrorState(
                'Could not load messages',
                errorMessage(error),
                () => loadFolderMessages(folder)
            ));
        }
    }

    function isLogNearBottom() {
        if (state.activeTab !== 'logs' || refs.panelLogs.hidden) {
            return false;
        }
        const output = refs.logOutput;
        return output.scrollHeight - output.clientHeight - output.scrollTop <= LOG_FOLLOW_THRESHOLD_PX;
    }

    function limitLogLines(value) {
        const text = typeof value === 'string' ? value : '';
        const hasTrailingNewline = /\r?\n$/.test(text);
        const lines = text.split(/\r?\n/);
        if (hasTrailingNewline) {
            lines.pop();
        }
        return lines.length > LOG_LINE_LIMIT
            ? `${lines.slice(-LOG_LINE_LIMIT).join('\n')}${hasTrailingNewline ? '\n' : ''}`
            : text;
    }

    function updateLogFollowIndicator() {
        const paused = state.logs.paused;
        const missing = state.logs.data && state.logs.data.missing === true;
        const following = !paused && !missing && (state.logs.follow || isLogNearBottom());

        refs.logFollowStatus.classList.toggle('is-paused', paused);
        refs.logFollowStatus.classList.toggle('is-following', following);
        if (paused) {
            refs.logFollowStatus.textContent = 'Paused';
            refs.logFollowStatus.title = 'Automatic log updates are paused';
        } else if (missing) {
            refs.logFollowStatus.textContent = 'No log file';
            refs.logFollowStatus.title = 'Waiting for MailBridge to create the log file';
        } else if (following) {
            refs.logFollowStatus.textContent = 'Following';
            refs.logFollowStatus.title = 'New log entries will scroll into view';
        } else {
            refs.logFollowStatus.textContent = 'Scroll to bottom to follow';
            refs.logFollowStatus.title = 'Your reading position is preserved while viewing older log entries';
        }
    }

    function syncLogControls() {
        const openBusy = state.pending.has('logs:open');
        refs.logRefresh.disabled = state.logs.loading;
        refs.logOpen.disabled = openBusy;
        refs.logPause.setAttribute('aria-pressed', String(state.logs.paused));
        refs.logPause.title = state.logs.paused
            ? 'Resume automatic log updates'
            : 'Pause automatic log updates';
        refs.logPauseLabel.textContent = state.logs.paused ? 'Resume' : 'Pause';
        refs.logPause.querySelector('use').setAttribute('href', state.logs.paused ? '#icon-play' : '#icon-pause');
        refs.logOutput.setAttribute('aria-busy', String(state.logs.loading && !state.logs.data));
        setBusy(refs.logRefresh, state.logs.loading);
        setBusy(refs.logOpen, openBusy);
        updateLogFollowIndicator();
    }

    function createLogLineNodes(text) {
        const fragment = document.createDocumentFragment();
        const hasTrailingNewline = /\r?\n$/.test(text);
        const lines = text.split(/\r?\n/);
        if (hasTrailingNewline) {
            lines.pop();
        }
        lines.forEach((line, index) => {
            const level = logLineLevel(line);
            if (level === 'DEBUG' || level === 'WARNING' || level === 'ERROR' || level === 'CRITICAL') {
                const span = element('span', `log-line log-line-${level.toLowerCase()}`, line);
                fragment.append(span);
            } else {
                fragment.append(document.createTextNode(line));
            }
            if (index < lines.length - 1 || hasTrailingNewline) {
                fragment.append(document.createTextNode('\n'));
            }
        });
        return fragment;
    }

    function logLineLevel(line) {
        const match = /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[\d+:\d+\] \[([A-Z]+)\] /.exec(line);
        return match ? match[1] : '';
    }

    function renderLogs() {
        const data = state.logs.data;
        const shouldFollow = state.logs.follow || isLogNearBottom();
        const missing = data !== null && data.missing === true;
        let nextText = state.logs.error ? 'Logs unavailable.' : 'Loading logs...';
        let placeholder = true;

        if (state.logs.error) {
            const guidance = state.logs.paused
                ? 'Use Refresh to try again.'
                : 'Retrying every 2 seconds.';
            refs.logError.textContent = `Could not load logs: ${state.logs.error} ${guidance}`;
            refs.logError.title = state.logs.error;
            refs.logError.hidden = false;
        } else {
            refs.logError.textContent = '';
            refs.logError.title = '';
            refs.logError.hidden = true;
        }

        const path = data && data.path ? data.path : 'Log path unavailable';
        refs.logFilePath.textContent = path;
        refs.logFilePath.title = path;
        refs.logFileSize.textContent = !data
            ? ''
            : missing
                ? 'Not created yet'
                : isKnownNumber(data.sizeBytes)
                    ? formatBytes(data.sizeBytes)
                    : '';

        if (data && !missing) {
            const tail = limitLogLines(data.lines);
            nextText = tail || 'Log file is empty.';
            placeholder = !tail;
        } else if (missing) {
            nextText = '';
        }

        refs.logMissing.hidden = !missing;
        refs.logOutput.hidden = missing;
        refs.logOutput.classList.toggle('is-empty', placeholder);
        const contentChanged = refs.logOutput.textContent !== nextText;
        if (contentChanged) {
            if (placeholder) {
                refs.logOutput.textContent = nextText;
            } else {
                refs.logOutput.replaceChildren(createLogLineNodes(nextText));
            }
        }

        if (missing) {
            state.logs.follow = true;
        } else if (contentChanged && shouldFollow) {
            refs.logOutput.scrollTop = refs.logOutput.scrollHeight;
            state.logs.follow = true;
        } else if (!shouldFollow) {
            state.logs.follow = false;
        }
        updateLogFollowIndicator();
    }

    async function loadLogs({ manual = false } = {}) {
        if (state.logs.loading || document.hidden || (state.logs.paused && !manual)) {
            return;
        }

        state.logs.loading = true;
        syncLogControls();
        try {
            const { response, data } = await fetchJson(LOGS_URL);
            if (!response.ok) {
                throw new Error(responseMessage(data) || `Log request failed with HTTP ${response.status}.`);
            }
            if (!data || typeof data !== 'object' || Array.isArray(data)) {
                throw new Error('Log request returned an invalid response.');
            }

            state.logs.data = {
                path: typeof data.path === 'string' ? data.path : '',
                sizeBytes: data.sizeBytes,
                missing: data.missing === true,
                lines: typeof data.lines === 'string' ? data.lines : ''
            };
            state.logs.error = null;
        } catch (error) {
            state.logs.error = errorMessage(error);
        } finally {
            state.logs.loading = false;
            renderLogs();
            syncLogControls();
        }
    }

    function bindEvents() {
        syncTopbarOffset();
        window.addEventListener('resize', syncTopbarOffset, { passive: true });
        if (typeof ResizeObserver === 'function') {
            const topbar = document.querySelector('.topbar');
            if (topbar) {
                new ResizeObserver(syncTopbarOffset).observe(topbar);
            }
        }

        TAB_CONFIG.forEach((item) => {
            refs[item.buttonRef].addEventListener('click', () => activateTab(item.name));
        });
        refs.tabBar.addEventListener('keydown', (event) => {
            const target = event.target;
            if (!(target instanceof Element)) {
                return;
            }
            const button = target.closest('[role="tab"]');
            if (!button || !refs.tabBar.contains(button)) {
                return;
            }
            const currentIndex = TAB_CONFIG.findIndex((item) => refs[item.buttonRef] === button);
            if (currentIndex < 0) {
                return;
            }
            let nextIndex;
            if (event.key === 'ArrowRight') {
                nextIndex = (currentIndex + 1) % TAB_CONFIG.length;
            } else if (event.key === 'ArrowLeft') {
                nextIndex = (currentIndex - 1 + TAB_CONFIG.length) % TAB_CONFIG.length;
            } else if (event.key === 'Home') {
                nextIndex = 0;
            } else if (event.key === 'End') {
                nextIndex = TAB_CONFIG.length - 1;
            } else {
                return;
            }
            event.preventDefault();
            activateTab(TAB_CONFIG[nextIndex].name, { focus: true });
        });
        window.addEventListener('hashchange', () => {
            activateTab(tabNameFromLocation(), { updateLocation: false });
        });

        refs.serviceStart.addEventListener('click', () => void performAction({
            key: 'service:start',
            path: '/api/service/start'
        }));
        refs.serviceStop.addEventListener('click', () => void performAction({
            key: 'service:stop',
            path: '/api/service/stop'
        }));
        refs.serviceRestart.addEventListener('click', () => void performAction({
            key: 'service:restart',
            path: '/api/service/restart'
        }));
        refs.retryStatus.addEventListener('click', () => void loadStatus());

        refs.logPause.addEventListener('click', () => {
            state.logs.paused = !state.logs.paused;
            renderLogs();
            syncLogControls();
            if (!state.logs.paused) {
                void loadLogs({ manual: true });
            }
        });
        refs.logRefresh.addEventListener('click', () => void loadLogs({ manual: true }));
        refs.logOpen.addEventListener('click', () => void performAction({
            key: 'logs:open',
            path: '/api/v1/logs/open'
        }));
        refs.logOutput.addEventListener('scroll', () => {
            state.logs.follow = isLogNearBottom();
            updateLogFollowIndicator();
        });
        document.addEventListener('visibilitychange', () => {
            if (!document.hidden && !state.logs.paused) {
                void loadLogs();
            }
        });

        refs.addAccountToggle.addEventListener('click', () => {
            setAddAccountOpen(refs.addAccountPanel.hidden);
        });
        refs.addAccountCancel.addEventListener('click', () => {
            refs.addAccountForm.reset();
            setAddAccountOpen(false, false);
            refs.addAccountToggle.focus();
        });
        refs.addAccountForm.addEventListener('submit', (event) => void handleAddAccount(event));
        refs.credentialForm.addEventListener('submit', (event) => void handleCredentialSubmit(event));
        refs.removeForm.addEventListener('submit', (event) => void handleRemoveAccount(event));

        refs.backupCreate.addEventListener('click', () => {
            if (isBackupControlsBusy()) {
                return;
            }
            if (refs.backupIncludeSecrets.checked) {
                openBackupSecretsDialog();
            } else {
                void startBackup(false, refs.backupIncludeSettings.checked).then((started) => {
                    if (started) {
                        refs.backupIncludeSecrets.checked = false;
                        refs.backupIncludeSettings.checked = false;
                    }
                });
            }
        });
        refs.backupRefresh.addEventListener('click', () => void loadBackups());
        refs.backupSecretsForm.addEventListener('submit', (event) => void handleBackupSecretsSubmit(event));
        refs.backupFile.addEventListener('change', handleBackupFileChange);
        refs.backupUpload.addEventListener('click', () => {
            if (state.backupFile && !isBackupControlsBusy()) {
                openRestoreDialog({ kind: 'upload', file: state.backupFile, name: state.backupFile.name });
            }
        });
        refs.restoreForm.addEventListener('submit', (event) => void handleRestoreSubmit(event));
        refs.backupRemoveForm.addEventListener('submit', (event) => void handleRemoveBackupSubmit(event));
        refs.environmentForm.addEventListener('submit', (event) => void handleEnvironmentSubmit(event));

        refs.settingsForm.addEventListener('submit', (event) => void handleSettingsSubmit(event));
        refs.settingsRefresh.addEventListener('click', () => void loadSettings(true));
        refs.settingsResetAll.addEventListener('click', () => {
            if (state.settings.saving) {
                return;
            }
            resetSettingsDrafts();
            state.settings.error = null;
            renderSettings();
            syncBusyStates();
        });
        refs.settingsRestartService.addEventListener('click', () => void handleSettingsRestartService());

        refs.storageRefresh.addEventListener('click', () => void loadStorage());
        refs.storageMove.addEventListener('click', () => openStorageMoveDialog());
        refs.storageMoveForm.addEventListener('submit', (event) => void handleStorageMoveSubmit(event));
        refs.storageCleanup.addEventListener('click', () => openStorageCleanupDialog());
        refs.storageCleanupForm.addEventListener('submit', (event) => void handleStorageCleanupSubmit(event));
        refs.storageRestartDashboard.addEventListener('click', () => void requestDashboardRestart());

        refs.togglePassword.addEventListener('click', () => {
            const showPassword = refs.credentialInput.type === 'password';
            refs.credentialInput.type = showPassword ? 'text' : 'password';
            refs.togglePasswordLabel.textContent = showPassword ? 'Hide' : 'Show';
            refs.togglePassword.setAttribute('aria-pressed', String(showPassword));
            refs.credentialInput.focus();
        });

        document.querySelectorAll('[data-close-dialog]').forEach((button) => {
            button.addEventListener('click', () => {
                const dialog = button.closest('dialog');
                if (dialog && !dialogIsBusy(dialog)) {
                    dialog.close();
                }
            });
        });

        document.querySelectorAll('dialog').forEach((dialog) => {
            dialog.addEventListener('cancel', (event) => {
                if (dialogIsBusy(dialog)) {
                    event.preventDefault();
                }
            });
            dialog.addEventListener('click', (event) => {
                if (event.target === dialog && !dialogIsBusy(dialog)) {
                    dialog.close();
                }
            });
        });

        refs.credentialDialog.addEventListener('close', () => {
            refs.credentialInput.value = '';
            state.credential = null;
            setInlineError(refs.credentialError, '');
        });
        refs.removeDialog.addEventListener('close', () => {
            state.removeAccount = null;
            setInlineError(refs.removeError, '');
        });
        refs.restoreDialog.addEventListener('close', () => {
            state.restore = null;
            state.restoreBusy = false;
            setInlineError(refs.restoreError, '');
            refs.restoreSecretsNote.hidden = true;
            refs.restoreSecretsNote.textContent = '';
            refs.restoreSettingsNote.hidden = true;
            refs.restoreSettingsNote.textContent = '';
            syncBusyStates();
        });
        refs.backupSecretsDialog.addEventListener('close', () => {
            setInlineError(refs.backupSecretsError, '');
            syncBusyStates();
        });
        refs.backupRemoveDialog.addEventListener('close', () => {
            state.removeBackup = null;
            state.removeBackupBusy = false;
            refs.backupRemoveTarget.textContent = '';
            refs.backupRemoveSecretsNote.hidden = true;
            refs.backupRemoveSecretsNote.textContent = '';
            setInlineError(refs.backupRemoveError, '');
            syncBusyStates();
        });
        refs.environmentDialog.addEventListener('close', () => {
            state.environmentRequest += 1;
            state.environment = null;
            refs.environmentForm.reset();
            refs.environmentName.value = '';
            refs.environmentValue.value = '';
            renderEnvironment();
            syncBusyStates();
        });
        refs.foldersDialog.addEventListener('close', () => {
            state.folderRequest += 1;
            state.folderMessageRequest += 1;
            state.folderBrowser = null;
        });
        refs.storageMoveDialog.addEventListener('close', () => {
            setInlineError(refs.storageMoveError, '');
            syncBusyStates();
        });
        refs.storageCleanupDialog.addEventListener('close', () => {
            state.storage.cleanup = null;
            setInlineError(refs.storageCleanupError, '');
            syncBusyStates();
        });
    }

    function cacheRefs() {
        const ids = [
            'version-label', 'dashboard-uptime', 'service-pill', 'service-status-text',
            'service-detail', 'service-start', 'service-stop', 'service-restart',
            'connection-banner', 'connection-message', 'retry-status', 'last-updated',
            'total-messages', 'total-messages-label', 'stored-messages-note', 'total-attachments', 'total-folders', 'total-queued',
            'total-accounts', 'queued-summary-card', 'queue-summary-note',
            'account-summary-note', 'listeners-list', 'account-count', 'accounts-list',
            'add-account-toggle', 'add-account-panel', 'add-account-form',
            'account-address', 'account-display-name', 'add-account-error',
            'add-account-submit', 'add-account-cancel', 'recent-count', 'recent-messages',
            'queue-count', 'outgoing-queue', 'folders-count', 'folders-list',
            'log-follow-status', 'log-pause',
            'log-pause-label', 'log-refresh', 'log-open', 'log-file-path', 'log-file-size',
            'log-error', 'log-missing', 'log-output', 'toast-region', 'credential-dialog',
            'credential-form', 'credential-title', 'credential-description',
            'credential-account', 'credential-label', 'credential-input', 'credential-hint',
            'credential-error', 'credential-submit', 'credential-submit-label',
            'toggle-password', 'toggle-password-label', 'remove-dialog', 'remove-form',
            'remove-address', 'remove-error', 'remove-confirm', 'folders-dialog',
            'folders-title', 'folders-subtitle', 'folder-list', 'folder-messages-title',
            'folder-messages-subtitle', 'folder-messages-list',
            'backup-create', 'backup-refresh', 'backup-include-secrets', 'backup-directory',
            'backup-operation', 'backup-operation-kind', 'backup-operation-stage',
            'backup-operation-percent', 'backup-progress', 'backup-progress-bar',
            'backup-operation-message', 'backup-operation-files', 'backup-operation-bytes',
            'backup-restore-note', 'backup-error', 'backup-count', 'backup-list', 'backup-file',
            'backup-file-selection', 'backup-upload', 'backup-secrets-dialog',
            'backup-secrets-form', 'backup-secrets-error', 'backup-secrets-confirm',
            'restore-dialog', 'restore-form', 'restore-title', 'restore-target',
            'restore-secrets-note', 'restore-error', 'restore-confirm',
            'environment-dialog', 'environment-account', 'environment-error',
            'environment-count', 'environment-list', 'environment-form', 'environment-name',
            'environment-value', 'environment-save',,
            'dashboard-tablist', 'tab-overview', 'panel-overview', 'tab-accounts',
            'panel-accounts', 'accounts-tab-count', 'tab-mail', 'panel-mail',
            'mail-tab-count', 'tab-backups', 'panel-backups', 'backups-tab-count',
            'backups-tab-dot', 'tab-logs', 'panel-logs',
            'backup-remove-dialog', 'backup-remove-form', 'backup-remove-target',
            'backup-remove-secrets-note', 'backup-remove-error', 'backup-remove-confirm',
            'backup-include-settings', 'restore-settings-note', 'tab-settings', 'panel-settings',
            'settings-tab-dot', 'settings-source', 'settings-restart-banner', 'settings-restart-text',
            'settings-restart-service', 'settings-issues', 'settings-error', 'settings-form',
            'settings-sections', 'settings-dirty-note', 'settings-refresh', 'settings-reset-all',
            'settings-save', 'settings-save-label', 'storage-refresh', 'storage-move', 'storage-error',
            'storage-paths', 'storage-migration', 'storage-migration-kind', 'storage-migration-stage',
            'storage-migration-percent', 'storage-progress', 'storage-progress-bar',
            'storage-operation-message', 'storage-operation-files', 'storage-operation-bytes',
            'storage-migration-restart', 'storage-migration-restart-note', 'storage-restart-dashboard',
            'storage-previous-card', 'storage-previous-path', 'storage-previous-summary',
            'storage-previous-items', 'storage-previous-blocked', 'storage-cleanup', 'storage-cleanup-label',
            'storage-move-dialog', 'storage-move-form', 'storage-move-target',
            'storage-move-include-backups', 'storage-move-backups-note', 'storage-move-error',
            'storage-move-confirm', 'storage-cleanup-dialog', 'storage-cleanup-form',
            'storage-cleanup-path', 'storage-cleanup-summary', 'storage-cleanup-error',
            'storage-cleanup-confirm'
        ];
        const refNames = {
            versionLabel: 'version-label',
            dashboardUptime: 'dashboard-uptime',
            servicePill: 'service-pill',
            serviceStatusText: 'service-status-text',
            serviceDetail: 'service-detail',
            serviceStart: 'service-start',
            serviceStop: 'service-stop',
            serviceRestart: 'service-restart',
            connectionBanner: 'connection-banner',
            connectionMessage: 'connection-message',
            retryStatus: 'retry-status',
            lastUpdated: 'last-updated',
            totalMessages: 'total-messages',
            totalMessagesLabel: 'total-messages-label',
            storedMessagesNote: 'stored-messages-note',
            totalAttachments: 'total-attachments',
            totalFolders: 'total-folders',
            totalQueued: 'total-queued',
            totalAccounts: 'total-accounts',
            queuedSummaryCard: 'queued-summary-card',
            queueSummaryNote: 'queue-summary-note',
            accountSummaryNote: 'account-summary-note',
            listenersList: 'listeners-list',
            accountCount: 'account-count',
            accountsList: 'accounts-list',
            addAccountToggle: 'add-account-toggle',
            addAccountPanel: 'add-account-panel',
            addAccountForm: 'add-account-form',
            accountAddress: 'account-address',
            accountDisplayName: 'account-display-name',
            addAccountError: 'add-account-error',
            addAccountSubmit: 'add-account-submit',
            addAccountCancel: 'add-account-cancel',
            recentCount: 'recent-count',
            recentMessages: 'recent-messages',
            queueCount: 'queue-count',
            outgoingQueue: 'outgoing-queue',
            foldersCount: 'folders-count',
            foldersList: 'folders-list',
            logFollowStatus: 'log-follow-status',
            logPause: 'log-pause',
            logPauseLabel: 'log-pause-label',
            logRefresh: 'log-refresh',
            logOpen: 'log-open',
            logFilePath: 'log-file-path',
            logFileSize: 'log-file-size',
            logError: 'log-error',
            logMissing: 'log-missing',
            logOutput: 'log-output',
            toastRegion: 'toast-region',
            credentialDialog: 'credential-dialog',
            credentialForm: 'credential-form',
            credentialTitle: 'credential-title',
            credentialDescription: 'credential-description',
            credentialAccount: 'credential-account',
            credentialLabel: 'credential-label',
            credentialInput: 'credential-input',
            credentialHint: 'credential-hint',
            credentialError: 'credential-error',
            credentialSubmit: 'credential-submit',
            credentialSubmitLabel: 'credential-submit-label',
            togglePassword: 'toggle-password',
            togglePasswordLabel: 'toggle-password-label',
            removeDialog: 'remove-dialog',
            removeForm: 'remove-form',
            removeAddress: 'remove-address',
            removeError: 'remove-error',
            removeConfirm: 'remove-confirm',
            foldersDialog: 'folders-dialog',
            foldersTitle: 'folders-title',
            foldersSubtitle: 'folders-subtitle',
            folderList: 'folder-list',
            folderMessagesTitle: 'folder-messages-title',
            folderMessagesSubtitle: 'folder-messages-subtitle',
            folderMessagesList: 'folder-messages-list',
            backupCreate: 'backup-create',
            backupRefresh: 'backup-refresh',
            backupIncludeSecrets: 'backup-include-secrets',
            backupDirectory: 'backup-directory',
            backupOperation: 'backup-operation',
            backupOperationKind: 'backup-operation-kind',
            backupOperationStage: 'backup-operation-stage',
            backupOperationPercent: 'backup-operation-percent',
            backupProgress: 'backup-progress',
            backupProgressBar: 'backup-progress-bar',
            backupOperationMessage: 'backup-operation-message',
            backupOperationFiles: 'backup-operation-files',
            backupOperationBytes: 'backup-operation-bytes',
            backupRestoreNote: 'backup-restore-note',
            backupError: 'backup-error',
            backupCount: 'backup-count',
            backupList: 'backup-list',
            backupFile: 'backup-file',
            backupFileSelection: 'backup-file-selection',
            backupUpload: 'backup-upload',
            backupSecretsDialog: 'backup-secrets-dialog',
            backupSecretsForm: 'backup-secrets-form',
            backupSecretsError: 'backup-secrets-error',
            backupSecretsConfirm: 'backup-secrets-confirm',
            restoreDialog: 'restore-dialog',
            restoreForm: 'restore-form',
            restoreTitle: 'restore-title',
            restoreTarget: 'restore-target',
            restoreSecretsNote: 'restore-secrets-note',
            restoreError: 'restore-error',
            restoreConfirm: 'restore-confirm',
            environmentDialog: 'environment-dialog',
            environmentAccount: 'environment-account',
            environmentError: 'environment-error',
            environmentCount: 'environment-count',
            environmentList: 'environment-list',
            environmentForm: 'environment-form',
            environmentName: 'environment-name',
            environmentValue: 'environment-value',
            environmentSave: 'environment-save',
            tabBar: 'dashboard-tablist',
            tabOverview: 'tab-overview',
            panelOverview: 'panel-overview',
            tabAccounts: 'tab-accounts',
            panelAccounts: 'panel-accounts',
            accountsTabCount: 'accounts-tab-count',
            tabMail: 'tab-mail',
            panelMail: 'panel-mail',
            mailTabCount: 'mail-tab-count',
            tabBackups: 'tab-backups',
            panelBackups: 'panel-backups',
            backupsTabCount: 'backups-tab-count',
            backupsTabDot: 'backups-tab-dot',
            tabLogs: 'tab-logs',
            panelLogs: 'panel-logs',
            backupRemoveDialog: 'backup-remove-dialog',
            backupRemoveForm: 'backup-remove-form',
            backupRemoveTarget: 'backup-remove-target',
            backupRemoveSecretsNote: 'backup-remove-secrets-note',
            backupRemoveError: 'backup-remove-error',
            backupRemoveConfirm: 'backup-remove-confirm',
            backupIncludeSettings: 'backup-include-settings',
            restoreSettingsNote: 'restore-settings-note',
            tabSettings: 'tab-settings',
            panelSettings: 'panel-settings',
            settingsTabDot: 'settings-tab-dot',
            settingsSource: 'settings-source',
            settingsRestartBanner: 'settings-restart-banner',
            settingsRestartText: 'settings-restart-text',
            settingsRestartService: 'settings-restart-service',
            settingsIssues: 'settings-issues',
            settingsError: 'settings-error',
            settingsForm: 'settings-form',
            settingsSections: 'settings-sections',
            settingsDirtyNote: 'settings-dirty-note',
            settingsRefresh: 'settings-refresh',
            settingsResetAll: 'settings-reset-all',
            settingsSave: 'settings-save',
            settingsSaveLabel: 'settings-save-label',
            storageRefresh: 'storage-refresh',
            storageMove: 'storage-move',
            storageError: 'storage-error',
            storagePaths: 'storage-paths',
            storageMigration: 'storage-migration',
            storageMigrationKind: 'storage-migration-kind',
            storageMigrationStage: 'storage-migration-stage',
            storageMigrationPercent: 'storage-migration-percent',
            storageProgress: 'storage-progress',
            storageProgressBar: 'storage-progress-bar',
            storageOperationMessage: 'storage-operation-message',
            storageOperationFiles: 'storage-operation-files',
            storageOperationBytes: 'storage-operation-bytes',
            storageMigrationRestart: 'storage-migration-restart',
            storageMigrationRestartNote: 'storage-migration-restart-note',
            storageRestartDashboard: 'storage-restart-dashboard',
            storagePreviousCard: 'storage-previous-card',
            storagePreviousPath: 'storage-previous-path',
            storagePreviousSummary: 'storage-previous-summary',
            storagePreviousItems: 'storage-previous-items',
            storagePreviousBlocked: 'storage-previous-blocked',
            storageCleanup: 'storage-cleanup',
            storageCleanupLabel: 'storage-cleanup-label',
            storageMoveDialog: 'storage-move-dialog',
            storageMoveForm: 'storage-move-form',
            storageMoveTarget: 'storage-move-target',
            storageMoveIncludeBackups: 'storage-move-include-backups',
            storageMoveBackupsNote: 'storage-move-backups-note',
            storageMoveError: 'storage-move-error',
            storageMoveConfirm: 'storage-move-confirm',
            storageCleanupDialog: 'storage-cleanup-dialog',
            storageCleanupForm: 'storage-cleanup-form',
            storageCleanupPath: 'storage-cleanup-path',
            storageCleanupSummary: 'storage-cleanup-summary',
            storageCleanupError: 'storage-cleanup-error',
            storageCleanupConfirm: 'storage-cleanup-confirm'
        };

        ids.forEach((id) => {
            if (!byId(id)) {
                throw new Error(`Required dashboard element is missing: ${id}`);
            }
        });
        Object.entries(refNames).forEach(([name, id]) => {
            refs[name] = byId(id);
        });
    }

    async function initialize() {
        await loadBackups();
        await loadSettings();
        await loadStorage();
        if (!isBackupControlsBusy()) {
            await loadStatus();
        }
    }

    function init() {
        cacheRefs();
        initializeTabs();
        bindEvents();
        render();
        renderLogs();
        renderBackups();
        renderEnvironment();
        void initialize();
        void loadLogs({ manual: true });
        window.setInterval(() => void loadStatus(), POLL_INTERVAL_MS);
        window.setInterval(() => void loadLogs(), LOG_POLL_INTERVAL_MS);
        window.setInterval(() => void pollBackupOperation(), BACKUP_POLL_INTERVAL_MS);
        window.setInterval(() => {
            if (!document.hidden && isStorageOperationRunning()) {
                void loadStorage();
            }
        }, BACKUP_POLL_INTERVAL_MS);
        window.setInterval(() => {
            if (!isBackupControlsBusy() && !document.hidden) {
                void loadBackups();
            }
        }, BACKUP_LIST_POLL_INTERVAL_MS);
    }

    init();
})();
