(function () {
    'use strict';

    if (window.__subLoomUiInitialized) {
        return;
    }
    window.__subLoomUiInitialized = true;

    const CONTAINER_ID = 'subloom-detail-controls';
    const SUPPORTED_TYPES = new Set(['Movie', 'Season', 'Episode']);
    let pollTimer = null;
    let currentRenderedId = null;
    let cachedAdminUserId = null;
    let cachedIsAdmin = false;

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

    function formatStatusBadge(status) {
        if (!status) {
            return 'SubLoom · Unavailable';
        }
        const scope = status.TotalItems > 1 ? ` (${status.CompletedItems}/${status.TotalItems})` : '';
        if (status.ActiveItems > 0) {
            return `SubLoom · ${status.Stage} ${Math.round(status.Percentage)}%${scope}`;
        }
        if (status.Stage === 'Ready') {
            return `SubLoom · Ready${scope} [${status.ModelName}]`;
        }
        if (status.Stage === 'Partial') {
            return `SubLoom · Partial${scope} [${status.ModelName}]`;
        }
        return `SubLoom · Idle [${status.ModelName}]`;
    }

    function createButton(label, title, onClick) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'raised emby-button';
        btn.title = title;
        btn.style.cssText = 'padding:0.45em 0.9em; font-size:0.85em; min-width:auto; margin:0;';
        btn.textContent = label;
        btn.addEventListener('click', onClick);
        return btn;
    }

    async function refreshStatusInto(itemId, badgeEl, buttons) {
        try {
            const status = await apiRequest('GET', `SubLoom/Items/${encodeURIComponent(itemId)}/Status`);
            badgeEl.textContent = formatStatusBadge(status);
            const busy = status && status.ActiveItems > 0;
            buttons.generate.disabled = busy;
            buttons.refresh.disabled = busy;
            if (busy && pollTimer === null) {
                pollTimer = setInterval(function () {
                    if (parseDetailsItemId() !== itemId) {
                        stopPolling();
                        return;
                    }
                    refreshStatusInto(itemId, badgeEl, buttons);
                }, 3000);
            } else if (!busy) {
                stopPolling();
            }
        } catch (err) {
            badgeEl.textContent = 'SubLoom · Status unavailable';
            stopPolling();
        }
    }

    function findAnchorContainer() {
        return document.querySelector('.itemDetailPage:not(.hide) .mainDetailButtons')
            || document.querySelector('.page:not(.hide) .mainDetailButtons')
            || document.querySelector('.detailPagePrimaryContent .mainDetailButtons')
            || document.querySelector('.mainDetailButtons');
    }

    let mounting = false;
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

        const anchor = findAnchorContainer();
        if (!anchor) {
            return;
        }

        const existing = anchor.parentElement && anchor.parentElement.querySelector('#' + CONTAINER_ID);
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

            const latestAnchor = findAnchorContainer();
            if (!latestAnchor || !latestAnchor.parentElement) {
                return;
            }

            const stale = latestAnchor.parentElement.querySelector('#' + CONTAINER_ID);
            if (stale) {
                stale.remove();
            }

            stopPolling();
            currentRenderedId = itemId;

            const bar = document.createElement('div');
            bar.id = CONTAINER_ID;
            bar.style.cssText = 'display:flex; flex-wrap:wrap; align-items:center; gap:0.55em; margin-top:0.85em; padding:0.5em 0.75em; border-radius:6px; background:rgba(255,255,255,0.08); width:fit-content;';

            const badge = document.createElement('span');
            badge.style.cssText = 'font-size:0.85em; opacity:0.9; margin-right:0.35em;';
            badge.textContent = 'SubLoom · Checking...';

            const buttons = {};
            buttons.generate = createButton('Generate', 'Generate bilingual SRT subtitles via SubLoom', async function () {
                badge.textContent = 'SubLoom · Starting...';
                buttons.generate.disabled = true;
                try {
                    await apiRequest('POST', `SubLoom/Items/${encodeURIComponent(itemId)}/Generate`);
                    await refreshStatusInto(itemId, badge, buttons);
                } catch (err) {
                    badge.textContent = 'SubLoom · Generate failed';
                    buttons.generate.disabled = false;
                }
            });

            buttons.refresh = createButton('Refresh', 'Force re-translate with the current LLM model', async function () {
                if (!window.confirm('Re-translate subtitles with the current LLM model and overwrite existing SubLoom SRT?')) {
                    return;
                }
                badge.textContent = 'SubLoom · Refreshing...';
                buttons.refresh.disabled = true;
                try {
                    await apiRequest('POST', `SubLoom/Items/${encodeURIComponent(itemId)}/Refresh`);
                    await refreshStatusInto(itemId, badge, buttons);
                } catch (err) {
                    badge.textContent = 'SubLoom · Refresh failed';
                    buttons.refresh.disabled = false;
                }
            });

            buttons.del = createButton('Delete', 'Cancel running jobs and delete SubLoom cache & generated SRT files', async function () {
                if (!window.confirm('Delete SubLoom cached translations and generated *.subloom.srt files for this item?')) {
                    return;
                }
                badge.textContent = 'SubLoom · Deleting...';
                try {
                    const res = await apiRequest('DELETE', `SubLoom/Items/${encodeURIComponent(itemId)}`);
                    stopPolling();
                    badge.textContent = `SubLoom · Deleted (${res.DeletedFiles || 0} file, ${res.DeletedCacheJobs || 0} cache)`;
                    buttons.generate.disabled = false;
                    buttons.refresh.disabled = false;
                } catch (err) {
                    badge.textContent = 'SubLoom · Delete failed';
                }
            });

            bar.appendChild(badge);
            bar.appendChild(buttons.generate);
            bar.appendChild(buttons.refresh);
            bar.appendChild(buttons.del);

            latestAnchor.insertAdjacentElement('afterend', bar);
            await refreshStatusInto(itemId, badge, buttons);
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
