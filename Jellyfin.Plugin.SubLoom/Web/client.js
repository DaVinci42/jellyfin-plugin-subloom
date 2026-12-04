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
            generateBatch: (scope, total) => `生成${scope}双语字幕 (${total} 集)`,
            continueBatch: '继续生成',
            generateWrite: '写入字幕',
            regenerate: '重新生成',
            del: '删除',
            generating: (pct, ratio) => `生成中 ${pct}%${ratio}`,
            readySingle: '已生成',
            readyBatch: (done, total) => `已生成 (${done}/${total})`,
            partialBatch: (done, total) => `已完成 ${done}/${total}`,
            cachedNotSaved: '有缓存未落盘',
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
            generateBatch: (scope, total) => `Generate ${scope} (${total} ep)`,
            continueBatch: 'Resume',
            generateWrite: 'Save SRT',
            regenerate: 'Regenerate',
            del: 'Delete',
            generating: (pct, ratio) => `Generating ${pct}%${ratio}`,
            readySingle: 'Ready',
            readyBatch: (done, total) => `Ready (${done}/${total})`,
            partialBatch: (done, total) => `Completed ${done}/${total}`,
            cachedNotSaved: 'Cached',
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
            #${CONTAINER_ID}.subloom-track-row {
                display: flex;
                align-items: center;
            }
            #${CONTAINER_ID}.subloom-section-row {
                display: flex;
                align-items: center;
                gap: 0.6em;
                margin: 0.7em 0 0.2em;
                font-size: 92%;
            }
            #${CONTAINER_ID} .subloom-inline {
                display: inline-flex;
                flex-wrap: wrap;
                align-items: center;
                gap: 0.45em;
                min-height: 2em;
                line-height: 1.4;
            }
            #${CONTAINER_ID} .subloom-status-text {
                color: rgba(255, 255, 255, 0.72);
            }
            #${CONTAINER_ID} .subloom-sep {
                color: rgba(255, 255, 255, 0.28);
                user-select: none;
            }
            #${CONTAINER_ID} .subloom-link {
                appearance: none;
                background: none;
                border: none;
                padding: 0;
                margin: 0;
                font: inherit;
                color: #00a4dc;
                cursor: pointer;
                text-decoration: none;
            }
            #${CONTAINER_ID} .subloom-link:hover:not(:disabled) {
                text-decoration: underline;
            }
            #${CONTAINER_ID} .subloom-link.muted {
                color: rgba(255, 255, 255, 0.78);
            }
            #${CONTAINER_ID} .subloom-link.danger {
                color: rgba(248, 113, 113, 0.88);
            }
            #${CONTAINER_ID} .subloom-link:disabled {
                opacity: 0.4;
                cursor: default;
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

    function renderActions(container, itemId, itemType, status) {
        const t = getStrings();
        container.innerHTML = '';

        const isBatch = itemType === 'Season' || itemType === 'Series';
        const scopeLabel = itemType === 'Series'
            ? t.scopeSeries
            : itemType === 'Season'
                ? t.scopeSeason
                : t.scopeItem;

        if (!status) {
            container.appendChild(makeStatusSpan(t.unavailable));
            return;
        }

        const total = status.TotalItems || 1;
        const completed = status.CompletedItems || 0;
        const sidecars = status.SidecarFiles || 0;
        const busy = (status.ActiveItems || 0) > 0;
        const hasAny = completed > 0 || sidecars > 0;
        const allReady = completed >= total && sidecars >= total;

        const runGenerate = async function () {
            renderTransient(container, t.starting);
            try {
                await apiRequest('POST', `SubLoom/Items/${encodeURIComponent(itemId)}/Generate`);
                await pollStatus(itemId, itemType, container, true);
            } catch (err) {
                renderTransient(container, t.startFailed);
            }
        };

        const runRefresh = async function () {
            if (!window.confirm(t.confirmRefresh(scopeLabel))) {
                return;
            }
            renderTransient(container, t.refreshing);
            try {
                await apiRequest('POST', `SubLoom/Items/${encodeURIComponent(itemId)}/Refresh`);
                await pollStatus(itemId, itemType, container, true);
            } catch (err) {
                renderTransient(container, t.refreshFailed);
            }
        };

        const runDelete = async function () {
            if (!window.confirm(t.confirmDelete(scopeLabel))) {
                return;
            }
            renderTransient(container, t.deleting);
            try {
                await apiRequest('DELETE', `SubLoom/Items/${encodeURIComponent(itemId)}`);
                stopPolling();
                await pollStatus(itemId, itemType, container, false);
                if (!isBatch) {
                    await reloadSubtitleDropdown(itemId);
                }
            } catch (err) {
                renderTransient(container, t.deleteFailed);
            }
        };

        if (busy) {
            const pct = Math.round(status.Percentage || 0);
            const ratio = isBatch ? ` (${completed}/${total})` : '';
            container.appendChild(makeStatusSpan(t.generating(pct, ratio)));
            container.appendChild(makeSep());
            container.appendChild(makeLink(t.cancel, 'danger', runDelete));
            return;
        }

        if (allReady) {
            container.appendChild(makeStatusSpan(isBatch ? t.readyBatch(completed, total) : t.readySingle));
            container.appendChild(makeSep());
            container.appendChild(makeLink(t.regenerate, 'muted', runRefresh));
            container.appendChild(makeSep());
            container.appendChild(makeLink(t.del, 'danger', runDelete));
            return;
        }

        if (hasAny) {
            const label = isBatch ? t.partialBatch(completed, total) : t.cachedNotSaved;
            container.appendChild(makeStatusSpan(label));
            container.appendChild(makeSep());
            container.appendChild(makeLink(isBatch ? t.continueBatch : t.generateWrite, '', runGenerate));
            container.appendChild(makeSep());
            container.appendChild(makeLink(t.regenerate, 'muted', runRefresh));
            container.appendChild(makeSep());
            container.appendChild(makeLink(t.del, 'danger', runDelete));
            return;
        }

        container.appendChild(makeLink(isBatch ? t.generateBatch(scopeLabel, total) : t.generateSingle, '', runGenerate));
    }

    function renderTransient(container, text) {
        container.innerHTML = '';
        container.appendChild(makeStatusSpan(text));
    }

    async function pollStatus(itemId, itemType, container, wasBusy) {
        try {
            const status = await apiRequest('GET', `SubLoom/Items/${encodeURIComponent(itemId)}/Status`);
            renderActions(container, itemId, itemType, status);
            const busy = !!(status && status.ActiveItems > 0);

            if (busy && pollTimer === null) {
                pollTimer = setInterval(function () {
                    if (parseDetailsItemId() !== itemId) {
                        stopPolling();
                        return;
                    }
                    pollStatus(itemId, itemType, container, true);
                }, 3000);
            } else if (!busy) {
                stopPolling();
                if (wasBusy && (itemType === 'Episode' || itemType === 'Movie')) {
                    await reloadSubtitleDropdown(itemId);
                }
            }
        } catch (err) {
            renderActions(container, itemId, itemType, null);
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
            const trackForm = (item.Type === 'Episode' || item.Type === 'Movie')
                ? activePage.querySelector('form.trackSelections')
                : null;
            const detailSectionContent = activePage.querySelector('.detailSectionContent');
            const detailButtons = activePage.querySelector('.mainDetailButtons');

            if (!trackForm && !detailSectionContent && !detailButtons) {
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
            const actionsHost = document.createElement('div');
            actionsHost.className = 'subloom-inline';
            renderTransient(actionsHost, t.checking);

            if (trackForm) {
                const row = document.createElement('div');
                row.id = CONTAINER_ID;
                row.className = 'selectContainer trackSelectionFieldContainer flex-shrink-zero subloom-track-row';

                const label = document.createElement('label');
                label.className = 'selectLabel';
                label.textContent = t.rowLabel;

                row.appendChild(label);
                row.appendChild(actionsHost);
                trackForm.appendChild(row);
            } else {
                const row = document.createElement('div');
                row.id = CONTAINER_ID;
                row.className = 'subloom-section-row';

                const label = document.createElement('span');
                label.className = 'subloom-status-text';
                label.textContent = 'SubLoom';

                row.appendChild(label);
                row.appendChild(makeSep());
                row.appendChild(actionsHost);

                if (detailSectionContent) {
                    detailSectionContent.insertAdjacentElement('afterbegin', row);
                } else if (detailButtons) {
                    detailButtons.insertAdjacentElement('afterend', row);
                }
            }

            await pollStatus(itemId, item.Type, actionsHost, false);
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
