(() => {
    'use strict';

    const STATUS_URL = '/api/v1/status';
    const LOGS_URL = '/api/v1/logs?lines=200';
    const POLL_INTERVAL_MS = 3000;
    const LOG_POLL_INTERVAL_MS = 2000;
    const LOG_LINE_LIMIT = 200;
    const LOG_FOLLOW_THRESHOLD_PX = 30;

    const state = {
        status: null,
        lastUpdated: null,
        connectionError: null,
        statusLoading: false,
        pending: new Set(),
        credential: null,
        removeAccount: null,
        folderBrowser: null,
        folderRequest: 0,
        folderMessageRequest: 0,
        logs: {
            data: null,
            error: null,
            loading: false,
            paused: false,
            follow: true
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
        const text = await response.text();
        let data = null;

        if (text) {
            try {
                data = JSON.parse(text);
            } catch {
                data = { message: text };
            }
        }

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

        let storedMessagesNote = 'Waiting for status';
        if (status && isKnownNumber(totals.providerTotal)) {
            storedMessagesNote = `of ${formatCount(totals.providerTotal)}`;
            if (isKnownNumber(totals.remainingToSync)) {
                storedMessagesNote += ` · ${formatCount(totals.remainingToSync)} left`;
            }
        } else if (status && isKnownNumber(totals.storedMessages) && totals.storedMessages === 0) {
            storedMessagesNote = 'Nothing stored yet';
        } else if (status) {
            storedMessagesNote = 'Across local folders';
        }
        refs.storedMessagesNote.textContent = storedMessagesNote;
        refs.storedMessagesNote.title = storedMessagesNote;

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

    function accountMessageStats(account) {
        const details = [];
        const hasInboxTotal = isKnownNumber(account.inboxTotal);
        const hasProviderTotal = isKnownNumber(account.providerTotal);

        if (hasInboxTotal) {
            details.push(`of ${formatCount(account.inboxTotal)} in INBOX`);
        }
        if (hasProviderTotal && (!hasInboxTotal || account.providerTotal !== account.inboxTotal)) {
            details.push(hasInboxTotal
                ? `Provider total: ${formatCount(account.providerTotal)} across folders`
                : `of ${formatCount(account.providerTotal)} across folders`);
        }
        if (isKnownNumber(account.remainingToSync)) {
            details.push(`${formatCount(account.remainingToSync)} left to sync`);
        }

        return {
            details,
            title: details.length > 0
                ? details.join('. ')
                : 'Provider message counts have not been reported yet'
        };
    }

    function createAccountCard(account) {
        const id = String(account.id || '');
        const enabled = account.enabled === true;
        const accountState = String(account.state || 'unknown');
        const address = String(account.address || 'No email address');
        const displayName = String(account.displayName || address);
        const codeRequired = accountState.toLowerCase() === 'code required';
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
                'Messages',
                formatCount(account.messagesStored),
                messageStats.title,
                messageStats.details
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

        if (account.lastError) {
            const errorText = String(account.lastError);
            const errorRow = element('div', 'account-error');
            const errorCopy = element('span', 'error-copy', errorText);
            errorCopy.title = errorText;
            errorRow.append(icon('warning'), errorCopy);
            body.append(errorRow);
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
            refs.accountsList.replaceChildren(createLoadingState('Loading account details...'));
            return;
        }

        const accounts = Array.isArray(state.status.accounts) ? state.status.accounts : [];
        refs.accountCount.textContent = formatCount(accounts.length);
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
            replaceContents(refs.outgoingQueue, createLoadingState('Loading outgoing queue...'));
            return;
        }

        const queue = Array.isArray(state.status.queue) ? state.status.queue : [];
        refs.queueCount.textContent = `${formatCount(queue.length)} queued`;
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

    function syncBusyStates() {
        const serviceBusy = ['start', 'stop', 'restart'].some((action) => state.pending.has(`service:${action}`));
        const running = state.status && state.status.service && state.status.service.running === true;
        const noStatus = !state.status;

        refs.serviceStart.disabled = noStatus || running || serviceBusy;
        refs.serviceStop.disabled = noStatus || !running || serviceBusy;
        refs.serviceRestart.disabled = noStatus || serviceBusy;
        setBusy(refs.serviceStart, state.pending.has('service:start'));
        setBusy(refs.serviceStop, state.pending.has('service:stop'));
        setBusy(refs.serviceRestart, state.pending.has('service:restart'));
        refs.retryStatus.disabled = state.statusLoading;
        setBusy(refs.retryStatus, state.statusLoading);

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
        if (state.statusLoading) {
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
            refs.credentialHint.textContent = 'The code is used once to continue sign-in.';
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
            refs.logOutput.textContent = nextText;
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
        refs.foldersDialog.addEventListener('close', () => {
            state.folderRequest += 1;
            state.folderMessageRequest += 1;
            state.folderBrowser = null;
        });
    }

    function cacheRefs() {
        const ids = [
            'version-label', 'dashboard-uptime', 'service-pill', 'service-status-text',
            'service-detail', 'service-start', 'service-stop', 'service-restart',
            'connection-banner', 'connection-message', 'retry-status', 'last-updated',
            'total-messages', 'stored-messages-note', 'total-attachments', 'total-folders', 'total-queued',
            'total-accounts', 'queued-summary-card', 'queue-summary-note',
            'account-summary-note', 'listeners-list', 'account-count', 'accounts-list',
            'add-account-toggle', 'add-account-panel', 'add-account-form',
            'account-address', 'account-display-name', 'add-account-error',
            'add-account-submit', 'add-account-cancel', 'recent-count', 'recent-messages',
            'queue-count', 'outgoing-queue', 'log-follow-status', 'log-pause',
            'log-pause-label', 'log-refresh', 'log-open', 'log-file-path', 'log-file-size',
            'log-error', 'log-missing', 'log-output', 'toast-region', 'credential-dialog',
            'credential-form', 'credential-title', 'credential-description',
            'credential-account', 'credential-label', 'credential-input', 'credential-hint',
            'credential-error', 'credential-submit', 'credential-submit-label',
            'toggle-password', 'toggle-password-label', 'remove-dialog', 'remove-form',
            'remove-address', 'remove-error', 'remove-confirm', 'folders-dialog',
            'folders-title', 'folders-subtitle', 'folder-list', 'folder-messages-title',
            'folder-messages-subtitle', 'folder-messages-list'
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
            folderMessagesList: 'folder-messages-list'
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

    function init() {
        cacheRefs();
        bindEvents();
        render();
        renderLogs();
        void loadStatus();
        void loadLogs({ manual: true });
        window.setInterval(() => void loadStatus(), POLL_INTERVAL_MS);
        window.setInterval(() => void loadLogs(), LOG_POLL_INTERVAL_MS);
    }

    init();
})();
