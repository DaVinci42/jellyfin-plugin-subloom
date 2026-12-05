(function () {
    'use strict';

    if (window.__subLoomUiInitialized) {
        return;
    }
    window.__subLoomUiInitialized = true;

    const CONTAINER_ID = 'subloom-detail-controls';
    const STYLE_ID = 'subloom-ui-styles';
    const SUPPORTED_TYPES = new Set(['Movie', 'Series', 'Season', 'Episode']);

    const STRINGS = {
        zh: {
            rowLabel: '双语',
            checking: '检查中...',
            unavailable: '状态不可用',
            off: '关闭',
            starting: '正在启动...',
            startFailed: '启动失败',
            refreshing: '正在重新生成...',
            refreshFailed: '重新生成失败',
            deleting: '正在删除...',
            deleteFailed: '删除失败',
            cancel: '取消',
            generateSingle: '生成双语字幕',
            generateBatch: (scope, supported, total) => supported < total
                ? `生成${scope}双语字幕 (${supported}/${total} 集可用)`
                : `生成${scope}双语字幕 (${total} 集)`,
            continueBatch: '继续生成',
            generateWrite: '写入字幕',
            regenerate: '重新生成',
            retry: '重试',
            del: '删除',
            generating: (pct, ratio) => `生成中 ${pct}%${ratio}`,
            readySingle: '已生成',
            readyBatch: (done, total) => `已生成 (${done}/${total})`,
            partialBatch: (done, total) => `已完成 ${done}/${total}`,
            cachedNotSaved: '有缓存未落盘',
            failed: (msg) => msg ? `失败：${msg}` : '生成失败',
            unsupportedBitmap: (detail) => detail ? `暂不支持（仅含 ${detail} 图形字幕）` : '暂不支持（仅含图形字幕）',
            unsupportedTargetOnly: '无需生成（仅含目标语言字幕）',
            unsupportedNone: '无可用文本源字幕',
            scopeSeries: '全剧',
            scopeSeason: '本季',
            scopeItem: '当前影片',
            confirmRefresh: (scope) => `确定使用当前模型重新生成${scope}的双语字幕？`,
            confirmDelete: (scope) => `确定删除${scope}的 SubLoom 缓存与 *.subloom.srt 外挂字幕？`
        },
        en: {
            rowLabel: 'Bilingual',
            checking: 'Checking...',
            unavailable: 'Status unavailable',
            off: 'Off',
            starting: 'Starting...',
            startFailed: 'Start failed',
            refreshing: 'Regenerating...',
            refreshFailed: 'Regenerate failed',
            deleting: 'Deleting...',
            deleteFailed: 'Delete failed',
            cancel: 'Cancel',
            generateSingle: 'Generate bilingual SRT',
            generateBatch: (scope, supported, total) => supported < total
                ? `Generate ${scope} (${supported}/${total} supported)`
                : `Generate ${scope} (${total} ep)`,
            continueBatch: 'Resume',
            generateWrite: 'Save SRT',
            regenerate: 'Regenerate',
            retry: 'Retry',
            del: 'Delete',
            generating: (pct, ratio) => `Generating ${pct}%${ratio}`,
            readySingle: 'Ready',
            readyBatch: (done, total) => `Ready (${done}/${total})`,
            partialBatch: (done, total) => `Completed ${done}/${total}`,
            cachedNotSaved: 'Cached',
            failed: (msg) => msg ? `Failed: ${msg}` : 'Generation failed',
            unsupportedBitmap: (detail) => detail ? `Unsupported (${detail} image subtitles only)` : 'Unsupported (image subtitles only)',
            unsupportedTargetOnly: 'Target-language subtitles only',
            unsupportedNone: 'No text source subtitles',
            scopeSeries: 'series',
            scopeSeason: 'season',
            scopeItem: 'this item',
            confirmRefresh: (scope) => `Re-translate bilingual subtitles for ${scope} with the current LLM model?`,
            confirmDelete: (scope) => `Delete SubLoom cache and *.subloom.srt files for ${scope}?`
        }
    };

    function getStrings() {
        const docLang = (document.documentElement && document.documentElement.lang) || '';
        const navLang = (navigator && navigator.language) || '';
        const subtitleLabel = document.querySelector('.selectSubtitlesContainer .selectLabel');
        const labelText = subtitleLabel ? subtitleLabel.textContent : '';
        const isZh = /^zh\b/i.test(docLang) || /^zh\b/i.test(navLang) || /[\u4e00-\u9fff]/.test(labelText);
        return isZh ? STRINGS.zh : STRINGS.en;
    }

    let pollTimer = null;
    let currentRenderedId = null;
    let cachedAdminUserId = null;
    let cachedIsAdmin = false;
    let mounting = false;

    function ensureStyles() {
        if (document.getElementById(STYLE_ID)) {
            return;
        }
        const style = document.createElement('style');
        style.id = STYLE_ID;
        style.textContent = `
            #${CONTAINER_ID} {
                margin: 1.25em 0 1.4em;
                padding: 0.9em 0 0.7em;
                width: 100%;
                box-sizing: border-box;
                border-top: 1px solid var(--jf-palette-divider, hsla(0, 0%, 100%, 0.12));
                display: flex;
                flex-wrap: wrap;
                align-items: center;
                justify-content: space-between;
                gap: 0.6em 1.25em;
                font-size: 0.92em;
                position: relative;
            }
            #${CONTAINER_ID} .subloom-left {
                display: inline-flex;
                flex-wrap: wrap;
                align-items: center;
                gap: 0.5em;
            }
            #${CONTAINER_ID} .subloom-brand {
                font-weight: 500;
                letter-spacing: 0.02em;
                color: var(--jf-palette-text-primary, #fff);
            }
            #${CONTAINER_ID} .subloom-model {
                color: var(--jf-palette-text-secondary, hsla(0, 0%, 100%, 0.7));
                opacity: 0.68;
                font-size: 0.9em;
            }
            #${CONTAINER_ID} .subloom-inline {
                display: inline-flex;
                flex-wrap: wrap;
                align-items: center;
                gap: 0.55em;
                line-height: 1.4;
            }
            #${CONTAINER_ID} .subloom-status-text {
                color: var(--jf-palette-text-secondary, hsla(0, 0%, 100%, 0.7));
            }
            #${CONTAINER_ID} .subloom-status-text.muted {
                opacity: 0.72;
            }
            #${CONTAINER_ID} .subloom-status-text.error {
                color: var(--jf-palette-error-light, #d15353);
            }
            #${CONTAINER_ID} .subloom-sep {
                color: var(--jf-palette-divider, hsla(0, 0%, 100%, 0.2));
                user-select: none;
            }
            #${CONTAINER_ID} .subloom-link {
                appearance: none;
                background: none;
                border: none;
                padding: 0;
                margin: 0;
                font: inherit;
                color: var(--jf-palette-primary-main, #00a4dc);
                cursor: pointer;
                text-decoration: none;
            }
            #${CONTAINER_ID} .subloom-link:hover:not(:disabled) {
                text-decoration: underline;
            }
            #${CONTAINER_ID} .subloom-link.muted {
                color: var(--jf-palette-text-primary, #fff);
                opacity: 0.82;
            }
            #${CONTAINER_ID} .subloom-link.danger {
                color: var(--jf-palette-error-light, #d15353);
            }
            #${CONTAINER_ID} .subloom-link:disabled {
                opacity: 0.4;
                cursor: default;
            }
            #${CONTAINER_ID} .subloom-progress-track {
                position: absolute;
                left: 0;
                right: 0;
                bottom: 0;
                height: 2px;
                background: var(--jf-palette-divider, hsla(0, 0%, 100%, 0.08));
                overflow: hidden;
                opacity: 0;
                transition: opacity 0.2s ease;
            }
            #${CONTAINER_ID} .subloom-progress-track.visible {
                opacity: 1;
            }
            #${CONTAINER_ID} .subloom-progress-fill {
                height: 100%;
                width: 0%;
                background: var(--jf-palette-primary-main, #00a4dc);
                transition: width 0.35s ease;
            }
        `;
        document.head.appendChild(style);
    }

    function getApiClient() {
        return window.ApiClient || null;
    }

    async function checkIsAdmin() {
        const client = getApiClient();
        if (!client || typeof client.getCurrentUser !== 'function') {
            return false;
        }

        const userId = typeof client.getCurrentUserId === 'function' ? client.getCurrentUserId() : null;
        if (!userId) {
            return false;
        }

        if (cachedAdminUserId === userId) {
            return cachedIsAdmin;
        }

        try {
            const user = await client.getCurrentUser();
            const isAdmin = !!(user && user.Policy && user.Policy.IsAdministrator);
            cachedAdminUserId = userId;
            cachedIsAdmin = isAdmin;
            return isAdmin;
        } catch (err) {
            return false;
        }
    }

    function parseDetailsItemId() {
        const hash = window.location.hash || '';
        const queryIdx = hash.indexOf('?');
        if (queryIdx < 0) {
            return null;
        }
        if (!hash.slice(0, queryIdx).toLowerCase().includes('details')) {
            return null;
        }
        const params = new URLSearchParams(hash.slice(queryIdx + 1));
        return params.get('id');
    }

    function stopPolling() {
        if (pollTimer !== null) {
            clearInterval(pollTimer);
            pollTimer = null;
        }
    }

    function apiRequest(method, relativePath) {
        const client = getApiClient();
        return client.ajax({
            type: method,
            url: client.getUrl(relativePath),
            dataType: 'json'
        });
    }

    function getActivePageRoot() {
        return document.querySelector('.itemDetailPage:not(.hide)')
            || document.querySelector('.page:not(.hide)')
            || document;
    }

    async function reloadSubtitleDropdown(itemId) {
        const client = getApiClient();
        const page = getActivePageRoot();
        const select = page.querySelector('.selectSubtitles');
        if (!client || !select) {
            return;
        }

        try {
            const t = getStrings();
            const item = await client.getItem(client.getCurrentUserId(), itemId);
            const streams = (item && item.MediaStreams) || [];
            const subStreams = streams.filter(function (s) { return s.Type === 'Subtitle'; });
            const previousVal = select.value;
            const existingOff = select.querySelector('option[value="-1"]');
            const offLabel = (existingOff && existingOff.textContent) || t.off;

            select.innerHTML = '';
            const offOpt = document.createElement('option');
            offOpt.value = '-1';
            offOpt.textContent = offLabel;
            select.appendChild(offOpt);

            var subloomOptionValue = null;
            subStreams.forEach(function (s) {
                const opt = document.createElement('option');
                opt.value = String(s.Index);
                opt.textContent = s.DisplayTitle || s.Title || s.Language || ('Subtitle ' + s.Index);
                if (s.IsExternal && String(s.Title || '').toLowerCase() === 'subloom') {
                    subloomOptionValue = opt.value;
                }
                if (String(s.Index) === previousVal) {
                    opt.selected = true;
                }
                select.appendChild(opt);
            });

            if (subloomOptionValue !== null) {
                select.value = subloomOptionValue;
                select.dispatchEvent(new Event('change', { bubbles: true }));
            }
        } catch (err) {
            // Non-fatal
        }
    }

    function makeLink(text, className, onClick) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = className ? 'subloom-link ' + className : 'subloom-link';
        btn.textContent = text;
        btn.addEventListener('click', onClick);
        return btn;
    }

    function makeSep() {
        const sep = document.createElement('span');
        sep.className = 'subloom-sep';
        sep.textContent = '·';
        return sep;
    }

    function makeStatusSpan(text) {
        const span = document.createElement('span');
        span.className = 'subloom-status-text';
        span.textContent = text;
        return span;
    }

    function formatUnsupportedText(t, status) {
        if (status.UnsupportedReason === 'bitmap_only') {
            return t.unsupportedBitmap(status.UnsupportedDetail);
        }
        if (status.UnsupportedReason === 'target_only') {
            return t.unsupportedTargetOnly;
        }
        return t.unsupportedNone;
    }

    function truncateMessage(msg, maxLen) {
        if (!msg) {
            return '';
        }
        const trimmed = String(msg).trim();
        return trimmed.length > maxLen ? trimmed.slice(0, maxLen - 1) + '…' : trimmed;
    }

    function renderActions(ui, itemId, itemType, status) {
        const t = getStrings();
        ui.actionsHost.innerHTML = '';
        ui.statusEl.className = 'subloom-status-text';
        ui.statusEl.title = '';

        const isBatch = itemType === 'Season' || itemType === 'Series';
        const scopeLabel = itemType === 'Series'
            ? t.scopeSeries
            : itemType === 'Season'
                ? t.scopeSeason
                : t.scopeItem;

        if (!status) {
            ui.statusEl.textContent = t.unavailable;
            ui.modelEl.textContent = '';
            ui.progressTrack.classList.remove('visible');
            return;
        }

        ui.modelEl.textContent = status.ModelName ? status.ModelName : '';

        const total = status.TotalItems || 1;
        const supported = typeof status.SupportedItems === 'number' ? status.SupportedItems : total;
        const effectiveTotal = supported > 0 ? supported : total;
        const completed = status.CompletedItems || 0;
        const sidecars = status.SidecarFiles || 0;
        const failed = status.FailedItems || 0;
        const busy = (status.ActiveItems || 0) > 0;
        const hasAny = completed > 0 || sidecars > 0;
        const allReady = completed > 0 && completed >= effectiveTotal && sidecars >= effectiveTotal;
        const pct = Math.max(0, Math.min(100, Math.round(status.Percentage || 0)));

        if (busy || (isBatch && hasAny && !allReady)) {
            ui.progressTrack.classList.add('visible');
            ui.progressFill.style.width = `${pct}%`;
        } else {
            ui.progressTrack.classList.remove('visible');
            ui.progressFill.style.width = '0%';
        }

        const runGenerate = async function () {
            renderTransient(ui, t.starting);
            try {
                await apiRequest('POST', `SubLoom/Items/${encodeURIComponent(itemId)}/Generate`);
                await pollStatus(itemId, itemType, ui, true);
            } catch (err) {
                renderTransient(ui, t.startFailed, true);
            }
        };

        const runRefresh = async function () {
            if (!window.confirm(t.confirmRefresh(scopeLabel))) {
                return;
            }
            renderTransient(ui, t.refreshing);
            try {
                await apiRequest('POST', `SubLoom/Items/${encodeURIComponent(itemId)}/Refresh`);
                await pollStatus(itemId, itemType, ui, true);
            } catch (err) {
                renderTransient(ui, t.refreshFailed, true);
            }
        };

        const runDelete = async function () {
            if (!window.confirm(t.confirmDelete(scopeLabel))) {
                return;
            }
            renderTransient(ui, t.deleting);
            try {
                await apiRequest('DELETE', `SubLoom/Items/${encodeURIComponent(itemId)}`);
                stopPolling();
                await pollStatus(itemId, itemType, ui, false);
                if (!isBatch) {
                    await reloadSubtitleDropdown(itemId);
                }
            } catch (err) {
                renderTransient(ui, t.deleteFailed, true);
            }
        };

        if (busy) {
            const ratio = isBatch ? ` (${completed}/${effectiveTotal})` : '';
            ui.statusEl.textContent = t.generating(pct, ratio);
            ui.actionsHost.appendChild(makeLink(t.cancel, 'danger', runDelete));
            return;
        }

        if (allReady) {
            ui.statusEl.textContent = isBatch ? t.readyBatch(completed, effectiveTotal) : t.readySingle;
            if (supported > 0) {
                ui.actionsHost.appendChild(makeLink(t.regenerate, 'muted', runRefresh));
                ui.actionsHost.appendChild(makeSep());
            }
            ui.actionsHost.appendChild(makeLink(t.del, 'danger', runDelete));
            return;
        }

        if (hasAny) {
            ui.statusEl.textContent = isBatch ? t.partialBatch(completed, effectiveTotal) : t.cachedNotSaved;
            if (supported > 0) {
                ui.actionsHost.appendChild(makeLink(isBatch ? t.continueBatch : t.generateWrite, '', runGenerate));
                ui.actionsHost.appendChild(makeSep());
                ui.actionsHost.appendChild(makeLink(t.regenerate, 'muted', runRefresh));
                ui.actionsHost.appendChild(makeSep());
            }
            ui.actionsHost.appendChild(makeLink(t.del, 'danger', runDelete));
            return;
        }

        if (status.Stage === 'Failed' || failed > 0) {
            const fullMsg = status.Message || '';
            ui.statusEl.className = 'subloom-status-text error';
            ui.statusEl.textContent = t.failed(truncateMessage(fullMsg, 72));
            ui.statusEl.title = fullMsg;
            if (supported > 0) {
                ui.actionsHost.appendChild(makeLink(t.retry, '', runGenerate));
            }
            return;
        }

        if (supported === 0 || status.Stage === 'Unsupported') {
            ui.statusEl.className = 'subloom-status-text muted';
            ui.statusEl.textContent = formatUnsupportedText(t, status);
            return;
        }

        ui.statusEl.textContent = '';
        ui.actionsHost.appendChild(makeLink(isBatch ? t.generateBatch(scopeLabel, supported, total) : t.generateSingle, '', runGenerate));
    }

    function renderTransient(ui, text, isError) {
        ui.statusEl.className = isError ? 'subloom-status-text error' : 'subloom-status-text';
        ui.statusEl.title = '';
        ui.statusEl.textContent = text;
        ui.actionsHost.innerHTML = '';
    }

    async function pollStatus(itemId, itemType, ui, wasBusy) {
        try {
            const status = await apiRequest('GET', `SubLoom/Items/${encodeURIComponent(itemId)}/Status`);
            renderActions(ui, itemId, itemType, status);
            const busy = !!(status && status.ActiveItems > 0);

            if (busy && pollTimer === null) {
                pollTimer = setInterval(function () {
                    if (parseDetailsItemId() !== itemId) {
                        stopPolling();
                        return;
                    }
                    pollStatus(itemId, itemType, ui, true);
                }, 3000);
            } else if (!busy) {
                stopPolling();
                if (wasBusy && (itemType === 'Episode' || itemType === 'Movie')) {
                    await reloadSubtitleDropdown(itemId);
                }
            }
        } catch (err) {
            renderActions(ui, itemId, itemType, null);
            stopPolling();
        }
    }

    async function mountForCurrentPage() {
        if (mounting) {
            return;
        }

        const itemId = parseDetailsItemId();
        if (!itemId) {
            stopPolling();
            currentRenderedId = null;
            return;
        }

        const page = getActivePageRoot();
        const existing = page.querySelector('#' + CONTAINER_ID);
        if (existing && currentRenderedId === itemId) {
            return;
        }

        mounting = true;
        try {
            const isAdmin = await checkIsAdmin();
            if (!isAdmin) {
                return;
            }

            const client = getApiClient();
            if (!client) {
                return;
            }

            let item;
            try {
                item = await client.getItem(client.getCurrentUserId(), itemId);
            } catch (err) {
                return;
            }

            if (!item || !SUPPORTED_TYPES.has(item.Type)) {
                return;
            }

            const activePage = getActivePageRoot();
            const anchor = activePage.querySelector('.itemDetailsGroup')
                || activePage.querySelector('.detailSectionContent')
                || activePage.querySelector('.detailPagePrimaryContent');

            if (!anchor) {
                return;
            }

            ensureStyles();

            const stale = activePage.querySelector('#' + CONTAINER_ID);
            if (stale) {
                stale.remove();
            }

            stopPolling();
            currentRenderedId = itemId;

            const t = getStrings();
            const box = document.createElement('section');
            box.id = CONTAINER_ID;

            const left = document.createElement('div');
            left.className = 'subloom-left';

            const brand = document.createElement('span');
            brand.className = 'subloom-brand';
            brand.textContent = 'SubLoom';

            const statusEl = document.createElement('span');
            statusEl.className = 'subloom-status-text';
            statusEl.textContent = t.checking;

            const modelEl = document.createElement('span');
            modelEl.className = 'subloom-model';

            left.appendChild(brand);
            left.appendChild(statusEl);
            left.appendChild(modelEl);

            const actionsHost = document.createElement('div');
            actionsHost.className = 'subloom-inline';

            const progressTrack = document.createElement('div');
            progressTrack.className = 'subloom-progress-track';
            const progressFill = document.createElement('div');
            progressFill.className = 'subloom-progress-fill';
            progressTrack.appendChild(progressFill);

            box.appendChild(left);
            box.appendChild(actionsHost);
            box.appendChild(progressTrack);
            if (anchor.classList.contains('detailPagePrimaryContent')) {
                anchor.appendChild(box);
            } else {
                anchor.insertAdjacentElement('afterend', box);
            }

            const ui = { statusEl, modelEl, actionsHost, progressTrack, progressFill };
            await pollStatus(itemId, item.Type, ui, false);
        } finally {
            mounting = false;
        }
    }

    let scheduled = false;
    function scheduleMount() {
        if (scheduled) {
            return;
        }
        scheduled = true;
        setTimeout(function () {
            scheduled = false;
            mountForCurrentPage();
        }, 250);
    }

    window.addEventListener('hashchange', function () {
        currentRenderedId = null;
        stopPolling();
        scheduleMount();
    });

    document.addEventListener('viewshow', scheduleMount);

    const observer = new MutationObserver(scheduleMount);
    if (document.body) {
        observer.observe(document.body, { childList: true, subtree: true });
    }
    scheduleMount();
})();
