/* Kaeo LLM Proxy dashboard. jQuery + AJAX only — no frameworks, no build step, no postbacks.
   Every interaction is a JSON call to the /api surface; polling is plain setInterval. */
(function ($) {
    'use strict';

    // ------------------------------------------------------------------ utilities
    var THEME_STORAGE = 'kaeo.dashboard.theme';

    // The log views and the dashboard's heartbeat section default to manual refresh; the chosen
    // interval is remembered per view so a reload of the page keeps the cadence the user picked.
    var REFRESH_STORAGE = {
        requests: 'kaeo.dashboard.refresh.requests',
        syslog: 'kaeo.dashboard.refresh.syslog',
        heartbeat: 'kaeo.dashboard.refresh.heartbeat'
    };

    function readRefreshSeconds(key) {
        try {
            var value = parseInt(localStorage.getItem(key), 10);
            return isFinite(value) && value > 0 ? value : 0;
        } catch (e) { return 0; }
    }

    function writeRefreshSeconds(key, seconds) {
        try { localStorage.setItem(key, String(seconds)); } catch (e) { /* ignore */ }
    }

    function esc(value) {
        if (value === null || value === undefined) return '';
        return String(value)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    function fmt(n) {
        if (n === null || n === undefined) return '—';
        return Number(n).toLocaleString();
    }

    // Cached prompt tokens are a subset of the prompt tokens, so the hit rate is their ratio.
    // Models/upstreams that never report caching leave both at 0 — show a dash rather than 0%,
    // which would read as "caching is on but never hits".
    function cacheHit(cached, prompt) {
        if (!prompt) return '—';
        return (Math.max(0, Number(cached) || 0) / Number(prompt) * 100).toFixed(1) + '%';
    }

    function getPath(obj, path) {
        // Schema fields that carry no value (notes, read-only status lines) have no path at all;
        // reading one is undefined, not an error.
        if (!path) return undefined;
        return path.split('.').reduce(function (o, k) { return o == null ? undefined : o[k]; }, obj);
    }

    function setPath(obj, path, value) {
        if (!path) return;
        var parts = path.split('.');
        var cur = obj;
        for (var i = 0; i < parts.length - 1; i++) {
            if (cur[parts[i]] == null || typeof cur[parts[i]] !== 'object') cur[parts[i]] = {};
            cur = cur[parts[i]];
        }
        cur[parts[parts.length - 1]] = value;
    }

    function prettyJson(text) {
        if (!text) return '';
        try { return JSON.stringify(JSON.parse(text), null, 2); } catch (e) { return text; }
    }

    // ------------------------------------------------------------------ sortable tables
    // A column descriptor is { key, label, type: 'num'|'text'|'date'|'bool', get(row),
    // defaultDir?, num?, cls? }. The caller keeps the live { key, dir } in its own variable so a
    // poll re-render preserves the user's choice, and re-renders its body from sortRows() when the
    // header is clicked. A null key means "server order" (no sort), which is how a table whose
    // default is not a single-column sort (Traffic's source order, the Models scoped order) keeps
    // today's layout until the user clicks.
    function sortComparator(col) {
        return function (a, b) {
            var av = col.get(a), bv = col.get(b);
            var an = av === null || av === undefined || av === '';
            var bn = bv === null || bv === undefined || bv === '';
            if (an && bn) return 0;
            if (an) return 1;   // empties sort last in both directions
            if (bn) return -1;
            if (col.type === 'num') return Number(av) - Number(bv);
            if (col.type === 'date') return Date.parse(av) - Date.parse(bv);
            if (col.type === 'bool') return (av ? 1 : 0) - (bv ? 1 : 0);
            return String(av).localeCompare(String(bv), undefined, { sensitivity: 'base' });
        };
    }

    function sortRows(rows, columns, state) {
        var list = rows.slice();
        if (!state || !state.key) return list;
        var col = null;
        columns.forEach(function (c) { if (c.key === state.key) col = c; });
        if (!col) return list;
        var cmp = sortComparator(col);
        var dir = state.dir === 'asc' ? 1 : -1;
        return list.sort(function (a, b) { return cmp(a, b) * dir; });
    }

    // Builds a clickable header row into $tr. Clicking a header sets state = { key, dir } (first
    // click uses the column's defaultDir, a second click on the same column flips it) and calls
    // onChange() to re-render the body. A caret marks the active column.
    function renderSortableHead($tr, columns, state, onChange) {
        $tr.empty();
        columns.forEach(function (col) {
            var $th = $('<th>').attr('data-key', col.key).text(col.label);
            if (col.num) $th.addClass('num');
            if (col.cls) $th.addClass(col.cls);
            // A column with no key is a plain, non-sortable header (the expand caret, the Share bar).
            if (!col.key) { $tr.append($th); return; }
            $th.addClass('sortable');
            if (state && state.key === col.key) {
                $th.addClass(state.dir === 'asc' ? 'sort-asc' : 'sort-desc');
                $th.append($('<span class="sort-caret">').text(state.dir === 'asc' ? ' \u25b2' : ' \u25bc'));
            }
            $th.on('click', function () {
                if (state.key === col.key) state.dir = state.dir === 'asc' ? 'desc' : 'asc';
                else { state.key = col.key; state.dir = col.defaultDir || 'asc'; }
                onChange();
            });
            $tr.append($th);
        });
    }

    // ------------------------------------------------------------------ toasts
    function toast(message, isError) {
        var $t = $('<div class="toast">').toggleClass('error', !!isError).text(message);
        $('#toasts').append($t);
        setTimeout(function () { $t.fadeOut(300, function () { $t.remove(); }); }, isError ? 8000 : 4000);
    }

    // ------------------------------------------------------------------ modal
    var modalOpen = false;
    var modalOnClose = null;
    // Dialogs opened from inside another dialog (the Profile dialog's API-key flows do this) push
    // the dialog underneath onto this stack instead of destroying it. Detaching rather than emptying
    // keeps typed inputs and bound handlers alive, so closing the top dialog reveals the one below
    // exactly as the user left it.
    var modalLayers = [];

    function openModal(title, $body, buttons, wide, onClose) {
        if (modalOpen) {
            modalLayers.push({
                title: $('#modal-title').text(),
                $body: $('#modal-body').contents().detach(),
                $buttons: $('#modal-buttons').children().detach(),
                wide: $('#modal').hasClass('wide'),
                onClose: modalOnClose
            });
        }
        $('#modal-title').text(title);
        $('#modal-body').empty().append($body);
        $('#modal-error').addClass('hidden').text('');
        var $btns = $('#modal-buttons').empty();
        (buttons || []).forEach(function (b) {
            var $btn = $('<button type="button">').addClass(b.cls || '').text(b.label);
            $btn.on('click', function () {
                if (b.onClick) b.onClick();
                else closeModal();
            });
            $btns.append($btn);
        });
        $('#modal').toggleClass('wide', !!wide);
        $('#modal-backdrop').removeClass('hidden');
        modalOpen = true;
        modalOnClose = onClose || null;
        $('#modal-body').find('input,select,textarea').first().trigger('focus');
    }

    function closeModal() {
        var closing = modalOnClose;
        modalOnClose = null;
        var layer = modalLayers.pop();
        if (layer) {
            // Reveal the dialog underneath rather than dismissing the whole stack. Its onClose is
            // deliberately not run yet - that dialog is still open.
            $('#modal-title').text(layer.title);
            $('#modal-body').empty().append(layer.$body);
            $('#modal-buttons').empty().append(layer.$buttons);
            $('#modal-error').addClass('hidden').text('');
            $('#modal').toggleClass('wide', layer.wide);
            modalOpen = true;
            modalOnClose = layer.onClose;
            if (closing) closing();
            $('#modal-body').find('input,select,textarea').first().trigger('focus');
            return;
        }
        $('#modal-backdrop').addClass('hidden');
        $('#modal-body').empty();
        modalOpen = false;
        // Runs for every close path (button, ×, backdrop, Escape) so callers can undo side effects
        // such as the selected-row highlight.
        if (closing) closing();
    }

    function modalError(message) {
        $('#modal-error').removeClass('hidden').text(message);
    }

    function confirmDialog(title, message, onConfirm, confirmLabel) {
        openModal(title, $('<p>').text(message), [
            { label: 'Cancel' },
            { label: confirmLabel || 'Delete', cls: 'danger', onClick: function () { closeModal(); onConfirm(); } }
        ]);
    }

    // ------------------------------------------------------------------ right-click context menu
    // Shared by the Models and Credentials tables. Reuses the kebab-menu panel styling; items are
    // {label, checked?, action} or {separator:true}. An item with sub:true expands an inline
    // sub-list in place and its action receives the sub container to fill.
    var $ctxMenu = null;

    function hideContextMenu() {
        if (!$ctxMenu) return;
        $ctxMenu.remove();
        $ctxMenu = null;
        $(document).off('click.ctxmenu keydown.ctxmenu');
        $(window).off('resize.ctxmenu');
        document.removeEventListener('scroll', hideContextMenu, true);
    }

    function showContextMenu(event, items) {
        hideContextMenu();
        var $menu = $('<div class="kebab-menu" role="menu">');
        items.forEach(function (item) {
            if (item.separator) { $menu.append($('<div class="kebab-sep">')); return; }
            var $item = $('<button type="button" role="menuitem">')
                .append($('<span class="ctx-check">').text(item.checked ? '\u2713' : ''))
                .append(document.createTextNode(item.label));
            $item.on('click', function (ev) {
                ev.stopPropagation();
                if (item.sub) {
                    var $existing = $menu.find('> .ctx-sub');
                    if ($existing.length) { $existing.remove(); return; }
                    var $sub = $('<div class="ctx-sub">');
                    $item.after($sub);
                    item.action($sub);
                    // The sub-list grows the panel; keep it on screen after it does.
                    var height = $menu.outerHeight();
                    if (event.clientY + height > window.innerHeight - 8)
                        $menu.css('top', Math.max(8, window.innerHeight - height - 8) + 'px');
                    return;
                }
                hideContextMenu();
                item.action();
            });
            $menu.append($item);
        });
        $('body').append($menu);
        var width = $menu.outerWidth();
        var height = $menu.outerHeight();
        var left = Math.max(8, Math.min(event.clientX, window.innerWidth - width - 8));
        var top = Math.max(8, Math.min(event.clientY, window.innerHeight - height - 8));
        $menu.css({ left: left + 'px', top: top + 'px' });
        $ctxMenu = $menu;
        // Deferred so the event that opened the menu cannot close it again immediately.
        setTimeout(function () {
            $(document).on('click.ctxmenu', hideContextMenu);
            $(document).on('keydown.ctxmenu', function (e) { if (e.key === 'Escape') hideContextMenu(); });
            $(window).on('resize.ctxmenu', hideContextMenu);
            // Capture: the tables scroll inside .table-wrap, not the window.
            document.addEventListener('scroll', hideContextMenu, true);
        }, 0);
    }

    // One tab-separated line per row so a paste into a spreadsheet keeps columns, mirroring the
    // Windows grids' Copy command. Only visible cell text is copied.
    function copyTableRow($row, message) {
        var text = $.map($row.children('td'), function (td) { return $(td).text(); }).join('\t');
        function fallback() {
            var $tmp = $('<textarea>').val(text).appendTo('body').trigger('select');
            try { document.execCommand('copy'); toast(message); }
            catch (e) { toast('Copy failed - select the text and copy manually.', true); }
            $tmp.remove();
        }
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(function () { toast(message); }, fallback);
        } else {
            fallback();
        }
    }

    // ------------------------------------------------------------------ API helper
    function apiError(xhr) {
        var message = 'Request failed (' + xhr.status + ' ' + xhr.statusText + ')';
        try {
            var parsed = JSON.parse(xhr.responseText);
            if (parsed && parsed.error) message = parsed.error;
        } catch (e) { /* non-JSON error body */ }
        var err = new Error(message);
        err.status = xhr.status;
        return err;
    }

    function api(method, path, body, opts) {
        opts = opts || {};
        return new Promise(function (resolve, reject) {
            $.ajax({
                url: path,
                method: method,
                contentType: 'application/json; charset=utf-8',
                data: body === undefined ? undefined : JSON.stringify(body),
                dataType: 'text' // several endpoints return an empty 200 body
            }).then(function (text) {
                var parsed = null;
                if (text) {
                    try { parsed = JSON.parse(text); } catch (e) { parsed = text; }
                }
                resolve(parsed);
            }, function (xhr) {
                if (xhr.status === 401) {
                    // Session expired or revoked — the whole GUI lives behind the login page.
                    window.location.replace('/login.html');
                    reject(apiError(xhr));
                    return;
                }
                var err = apiError(xhr);
                if (!opts.silent) toast(err.message, true);
                reject(err);
            });
        });
    }

    function setConn(state) {
        var $c = $('#conn-state');
        $c.removeClass('ok err warn');
        if (state === 'ok') $c.addClass('ok').text('connected');
        else if (state === 'key') $c.addClass('warn').text('sign-in required');
        else if (state === 'signedin') $c.addClass('warn').text('signed in');
        else $c.addClass('err').text('offline');
    }

    // ------------------------------------------------------------------ theme
    function applyTheme(mode) {
        if (mode === 'light' || mode === 'dark') document.documentElement.setAttribute('data-theme', mode);
        else document.documentElement.removeAttribute('data-theme');
        $('#btn-theme').text(mode.charAt(0).toUpperCase() + mode.slice(1));
    }

    function cycleTheme() {
        var current = 'auto';
        try { current = localStorage.getItem(THEME_STORAGE) || 'auto'; } catch (e) { /* ignore */ }
        var next = current === 'auto' ? 'light' : current === 'light' ? 'dark' : 'auto';
        try { localStorage.setItem(THEME_STORAGE, next); } catch (e) { /* ignore */ }
        applyTheme(next);
    }

    // ------------------------------------------------------------------ tabs
    var activeTab = 'dashboard';

    /** Most recent /api/status payload, or null before the first successful read. */
    var lastStatus = null;
    var capabilities = { Admin: true };
    var currentIdentity = null;
    // Which API documents this instance publishes, from /api/auth/me. Refreshed after a settings
    // save because the two toggles live on the Settings tab.
    var explorers = {};
    var loaders = {};

    // Mirrors OllamaProxyHandler.RedactedBodyText. A stored body starting with this text means
    // capture ran and the model mapping masked the payload, not that nothing was logged.
    var BODY_REDACTION_MARKER = '[REDACTED BY MODEL LOG REDACTION SETTINGS]';

    // Tabs are gated by capability, not by a single role: a user may hold several roles at once and
    // the server decides what the union allows. The list is ordered as the nav shows it.
    var TAB_CAPABILITY = {
        dashboard: 'ViewDashboard',
        requests: 'ViewLogs',
        syslog: 'Admin',
        usage: 'ViewUsage',
        models: ['ManageModels', 'ViewModels', 'ViewOwnModels'],
        flows: ['ManageModels', 'ViewModels', 'ViewOwnModels'],
        'stored-prompts': 'ManageSettings',
        credentials: 'ManageSettings',
        users: 'ManageUsers',
        settings: 'ManageSettings',
        mcp: 'ViewDashboard',
        testconsole: 'TestConsole',
        // Help is always reachable; its own topics are filtered by capability instead.
        help: null
    };

    function can(capability) { return !!capabilities[capability]; }

    // A tab may list several acceptable capabilities; holding any one of them shows the tab.
    function canAny(needed) {
        if (!needed) return true;
        if (typeof needed === 'string') return can(needed);
        return needed.some(can);
    }

    // A row's detail opens for Admins, and for any other role only when the row is the caller's own.
    // A role without the browse capability only ever sees its own rows in the list, so every row it
    // is shown is openable regardless of the id match; the browse roles see the full list and open
    // only their own. The server enforces the same rule, this just keeps non-owned rows from looking
    // clickable.
    function myUserId() { return currentIdentity && currentIdentity.userId; }
    function rowOpenable(userId, browseCap) {
        if (can('Admin')) return true;
        if (!can(browseCap)) return true;
        var me = myUserId();
        return me != null && userId != null && userId === me;
    }

        // Mirrors DashboardRoles.All on the server. /api/auth/roles replaces this at boot; the copy is
            // only a fallback so the user editor still renders if that call fails.
            var DASHBOARD_ROLES = [
                { key: 'admin', label: 'Admin', description: 'Everything, including all models and MCP tools.' },
                { key: 'readOnly', label: 'Read Only', description: 'View request logs and usage.' },
                { key: 'modelsReadOnly', label: 'Models Read Only', description: 'Read Only plus the Models tab in read-only form, listing every model.' },
                { key: 'ownModelsReadOnly', label: 'Own Models Read Only', description: 'Read Only plus the Models tab in read-only form, limited to the models granted to this user.' },
                { key: 'usageReadOnly', label: 'Usage Read Only', description: 'The Usage tab on its own, counted from this user\u2019s own traffic only.' },
                { key: 'usageAllReadOnly', label: 'Usage Read-All', description: 'The Usage tab counted across every user, including the Usage by user breakdown.' },
                { key: 'dashboardReadOnly', label: 'Dashboard Read Only', description: 'View the dashboard and status.' },
                { key: 'dashboardReadWrite', label: 'Dashboard Read-Write', description: 'View the dashboard and use the start/stop/restart controls.' },
                { key: 'userAdmin', label: 'User Admin', description: 'Read Only plus add, update and remove users and permissions.' },
                { key: 'modelAdmin', label: 'Model Admin', description: 'Read Only plus add, update and remove models.' },
                { key: 'testConsole', label: 'Test Console', description: 'Use the Test Console with the models this user can access.' },
                { key: 'registrationReadOnly', label: 'Registration Read Only', description: 'The model registration API in read-only form, for a service account API key. No dashboard tabs.' },
                { key: 'registrationReadWrite', label: 'Registration Read-Write', description: 'Registration Read Only plus registering, updating and removing models by API key. No dashboard tabs.' },
                { key: 'requestsReadOnly', label: 'Requests Read-Only', description: 'See the full Requests and Live Streams lists, but open detail only for your own rows.' },
                { key: 'selfServiceTokens', label: 'Self-Service Tokens', description: 'Mint, renew, and revoke their own time-limited API keys from the Profile dialog.' }
            ];

    function setIdentity(identity) {
        currentIdentity = identity || null;
        capabilities = {};
        ((currentIdentity && currentIdentity.capabilities) || []).forEach(function (name) { capabilities[name] = true; });
        explorers = (currentIdentity && currentIdentity.explorers) || {};
        applyDashboardRole();
        var loginRequired = !currentIdentity || currentIdentity.loginRequired !== false;
        $('#btn-signin').toggle(loginRequired)
            .text(currentIdentity && currentIdentity.username ? 'Sign out' : 'Sign in')
            .attr('title', currentIdentity && currentIdentity.username ? 'Signed in as ' + currentIdentity.username : 'Sign in to the dashboard');

        // Connection state comes from /api/status, which needs Dashboard Read Only. Without that role
        // the pill says so instead of sitting on a placeholder forever.
        $('#conn-state').attr('title', can('ViewDashboard')
            ? 'API connection state'
            : 'Signed in. Connection state needs the Dashboard Read Only role.');
        if (!can('ViewDashboard')) setConn('signedin');
    }

    function refreshIdentity() {
        return api('GET', '/api/auth/me', undefined, { silent: true })
            .then(setIdentity)
            .catch(function () { /* keep the identity already on screen */ });
    }

    function applyDashboardRole() {
        applyLogSourceRole();

        var allowed = [];
        $('#tabs a').each(function () {
            var $a = $(this);
            var needed = TAB_CAPABILITY[$a.attr('data-tab')];
            var visible = canAny(needed);
            $a.toggle(visible);
            if (visible) allowed.push($a.attr('data-tab'));
        });

        // Profile needs no capability, but it does need a "me": with dashboard login off there is no
        // signed-in user, so the dialog would have nothing to show. It is a dialog rather than a tab,
        // so it stays out of the allowed-tab list; a self-service-only account lands on Help and
        // opens the dialog from the top bar.
        var profileVisible = !!currentIdentity && currentIdentity.loginRequired !== false && currentIdentity.userId != null;
        $('#btn-profile').toggleClass('hidden', !profileVisible);

        $('#topbar').toggleClass('read-only', !can('DashboardControl'));

        // Model writes belong to the Model Admin; the read-only model roles see the table alone.
        $('#btn-add-mapping, #btn-remove-mapping, #btn-duplicate-mapping, #btn-configure-mapping, ' +
            '#btn-toggle-mapping, #btn-discover-models, #btn-add-flow').toggle(can('ManageModels'));

        // The heartbeat interval is a settings write and the counter reset is a control action, so
        // each stays hidden unless the caller's roles carry the matching capability.
        $('#heartbeat-interval-wrap').toggle(can('ManageSettings'));
        $('#btn-reset-heartbeats').toggle(can('DashboardControl'));

        if (allowed.length && allowed.indexOf(activeTab) < 0) {
            var next = allowed.indexOf('requests') >= 0 ? 'requests' : allowed[0];
            location.hash = '#' + next;
            activateTab(next);
        }
    }

    function activateTab(name) {
        if (!canAny(TAB_CAPABILITY[name])) {
            name = can('ViewLogs') ? 'requests' : 'dashboard';
        }
        if (!loaders[name]) name = 'dashboard';
        activeTab = name;
        $('#tabs a').removeClass('active').filter('[data-tab="' + name + '"]').addClass('active');
        $('.tab').removeClass('active');
        $('#tab-' + name).addClass('active');
        loaders[name]();
        // The alert bar spans every tab, so a switch re-reads it instead of leaving a stale (or
        // not yet fetched) banner until the next poll tick.
        refreshAlerts();
    }

    // ------------------------------------------------------------------ dashboard tab
    function pill(running, labelOn, labelOff) {
        return $('<span class="pill">').addClass(running ? 'ok' : '').text(running ? labelOn : labelOff);
    }

    function kv(k, v) {
        return $('<div class="kv">').append($('<span class="k">').text(k)).append($('<span class="v">').text(v));
    }

    // Database files span orders of magnitude — a fresh store is a few kilobytes, a busy one is
    // gigabytes — so a fixed MB suffix would read as 0.0 MB or 12345.6 MB. Show the largest unit
    // that still leaves a whole number in front of the decimal.
    function formatBytes(bytes) {
        var n = Number(bytes) || 0;
        var units = ['B', 'KB', 'MB', 'GB', 'TB'];
        var unit = 0;
        while (n >= 1024 && unit < units.length - 1) { n /= 1024; unit++; }
        return (unit === 0 ? String(n) : n.toFixed(1)) + ' ' + units[unit];
    }

    // The proxy and the MCP server listen on their own ports, so their explorers need absolute
    // URLs. A wildcard listen address means every interface; the host this page was reached on is
    // the one that will answer, so it is used instead.
    function listenHost(address) {
        var host = (address || '').trim();
        if (!host || host === '0.0.0.0' || host === '::' || host === '[::]' || host === '*') {
            host = location.hostname || 'localhost';
        }
        if (host.indexOf(':') >= 0 && host.charAt(0) !== '[') host = '[' + host + ']';
        return host;
    }

    function explorerUrl(explorer, path) {
        if (!explorer || !explorer.listenPort) return '';
        return 'http://' + listenHost(explorer.listenAddress) + ':' + explorer.listenPort + (path || '');
    }

    function explorerLink(href, text, live) {
        if (!href) return $();
        if (live) {
            return $('<a>').attr('href', href).attr('target', '_blank').attr('rel', 'noopener noreferrer').text(text);
        }
        return $('<span class="explorer-off">').text(text + ' (server stopped)');
    }

    // A Help link either names a fixed href or one of the published API documents, in which case
    // it renders only while that document is actually being served.
    function helpLinkHref(link) {
        if (!link.explorer) return link.href || null;
        var explorer = explorers[link.explorer] || {};
        if (!explorer.enabled) return null;
        if (link.explorer === 'registration') return explorer.path || null;
        return explorerUrl(explorer, link.path || '') || null;
    }

    function refreshDashboard() {
        Promise.all([
            api('GET', '/api/status', undefined, { silent: true }),
            api('GET', '/api/stats', undefined, { silent: true }),
            // The Traffic table is database-backed (last 12 hours) so it stays correct across
            // restarts; a transient read failure must not take the status cards down with it.
            api('GET', '/api/traffic', undefined, { silent: true }).catch(function () { return null; })
        ])
            .then(function (results) {
                setConn('ok');
                renderStatus(results[0]);
                renderStats(results[1]);
                renderTraffic(results[2]);
            })
            .catch(function (err) {
                // 401 = no session; 403 = signed in but the role cannot read status, which is not
                // the same thing as the proxy being unreachable.
                setConn(err.status === 401 ? 'key' : err.status === 403 ? 'signedin' : 'err');
            });
    }

    // ------------------------------------------------------------------ alert bar
    // A full-width strip under the top bar reporting anything the /api/status "alerts" node lists:
    // an MCP server that failed to start, a proxy listener that refused to bind, or an enabled
    // module that would not load. It lives outside the tab area so it is visible on every tab.
    // Dismissals are remembered for the session and keyed by the message text, so a failure stays
    // hidden until it turns into a different failure.
    var ALERT_DISMISS_STORAGE = 'kaeo.alertBar.dismissed';

    function dismissedAlerts() {
        try { return JSON.parse(sessionStorage.getItem(ALERT_DISMISS_STORAGE) || '{}') || {}; } catch (e) { return {}; }
    }

    function rememberAlertDismissed(key) {
        var map = dismissedAlerts();
        map[key] = 1;
        try { sessionStorage.setItem(ALERT_DISMISS_STORAGE, JSON.stringify(map)); } catch (e) { /* private mode */ }
    }

    // Cheap fingerprint so a new error message produces a new key and reappears on the bar.
    function alertFingerprint(text) {
        var hash = 0;
        for (var i = 0; i < text.length; i++) hash = ((hash << 5) - hash + text.charCodeAt(i)) | 0;
        return hash.toString(36);
    }

    function renderAlertBar(alerts) {
        var $bar = $('#alert-bar').empty();
        var list = Array.isArray(alerts) ? alerts : [];
        var dismissed = dismissedAlerts();
        var shown = 0;

        list.forEach(function (item) {
            if (!item || !item.title) return;
            var detail = item.detail || '';
            var key = (item.id || item.title) + ':' + alertFingerprint(detail);
            if (dismissed[key]) return;
            shown++;

            var $row = $('<div class="alert-row">');
            $row.append($('<span class="alert-icon">').text('!'));
            $row.append($('<span class="alert-title">').text(item.title));

            var lines = detail ? detail.split(/\r?\n/) : [];
            if (lines.length) $row.append($('<span class="alert-detail">').text(lines[0]));
            if (lines.length > 1) {
                // The stored module error is a headline plus the raw exception; only the tail is
                // collapsible so the bar itself stays a single readable line.
                var $details = $('<details>');
                $('<summary>').text('full error').appendTo($details);
                $('<pre>').text(lines.slice(1).join('\n').trim()).appendTo($details);
                $row.append($details);
            }

            $('<button type="button" class="alert-close">')
                .text('\u00d7')
                .attr('title', 'Dismiss until this changes')
                .on('click', function () {
                    rememberAlertDismissed(key);
                    $row.remove();
                    if (!$bar.children().length) $bar.addClass('hidden');
                })
                .appendTo($row);

            $bar.append($row);
        });

        $bar.toggleClass('hidden', shown === 0);
    }

    function refreshAlerts() {
        api('GET', '/api/status', undefined, { silent: true })
            .then(function (s) { renderAlertBar(s && s.alerts); })
            .catch(function () { /* the connection pill already reports an unreachable proxy */ });
    }

    function renderStatus(s) {
        // The Help tab's Build card reads from here, so switching to Help does not need its own
        // round-trip when the dashboard has already polled recently.
        lastStatus = s;
        if (activeTab === 'help') renderHelpBuild();

        // The dashboard poll is the freshest source of failures, so it drives the page-wide bar too.
        renderAlertBar(s.alerts);

        // The status payload repeats the API-document state so a toggle flipped in the Windows app
        // reaches this page on the next poll instead of needing a reload.
        if (s.explorers) explorers = s.explorers;

        var $cards = $('#status-cards').empty();

        var $proxy = $('<div class="card">').append($('<h3>').text('Proxy ').append(pill(s.proxy.isRunning, 'running', 'stopped')))
            .append(kv('Listen', s.proxy.listenAddress + ':' + s.proxy.listenPort))
            .append(kv('Version', s.version || '—'));
        var $proxyActions = $('<div class="actions">');
        $('<button type="button" class="primary">').text('Start').prop('disabled', s.proxy.isRunning)
            .on('click', function () { api('POST', '/api/proxy/start').then(refreshDashboard); }).appendTo($proxyActions);
        $('<button type="button" class="danger">').text('Stop').prop('disabled', !s.proxy.isRunning)
            .on('click', function () { api('POST', '/api/proxy/stop').then(refreshDashboard); }).appendTo($proxyActions);
        $('<button type="button">').text('Restart').prop('disabled', !s.proxy.isRunning)
            .on('click', function () { api('POST', '/api/proxy/restart').then(refreshDashboard); }).appendTo($proxyActions);
        if (s.proxy.error) $proxy.append($('<p class="card-error">').text(s.proxy.error));
        var proxyExplorer = explorers.proxy || {};
        if (proxyExplorer.enabled) {
            $proxy.append($('<p class="card-links">')
                .append(explorerLink(explorerUrl(proxyExplorer, proxyExplorer.scalarPath), 'API explorer', s.proxy.isRunning))
                .append(explorerLink(explorerUrl(proxyExplorer, proxyExplorer.specPath), 'OpenAPI spec', s.proxy.isRunning)));
        }
        if (can('DashboardControl')) $proxy.append($proxyActions);
        $cards.append($proxy);

        var $mcp = $('<div class="card">').append($('<h3>').text('MCP server ').append(pill(s.mcp.isRunning, 'running', 'stopped')))
            .append(kv('Status', s.mcp.status || '—'))
            .append(kv('Endpoint', s.mcp.endpointUrl || '—'));
        // A wildcard bind reports a localhost endpoint URL, so show the address it really bound to.
        if (s.mcp.listenAddress) $mcp.append(kv('Listen', s.mcp.listenAddress + ':' + (s.mcp.listenPort || '—')));
        // A refused bind leaves the server stopped with the reason only in Status; repeat it as an
        // error so it is not mistaken for "just disabled".
        if (!s.mcp.isRunning && /^failed/i.test(s.mcp.status || '')) $mcp.append($('<p class="card-error">').text(s.mcp.status));
        var $mcpActions = $('<div class="actions">');
        $('<button type="button" class="primary">').text('Start').prop('disabled', s.mcp.isRunning)
            .on('click', function () { api('POST', '/api/mcp/start').then(refreshDashboard); }).appendTo($mcpActions);
        $('<button type="button" class="danger">').text('Stop').prop('disabled', !s.mcp.isRunning)
            .on('click', function () { api('POST', '/api/mcp/stop').then(refreshDashboard); }).appendTo($mcpActions);
        // Restart stays enabled while stopped: a failed bind leaves the server not running, and
        // retrying the bind is exactly what a stopped-but-enabled server needs.
        $('<button type="button">').text('Restart')
            .on('click', function () { api('POST', '/api/mcp/restart').then(refreshDashboard); }).appendTo($mcpActions);
        var mcpExplorer = explorers.mcp || {};
        if (mcpExplorer.enabled) {
            $mcp.append($('<p class="card-links">')
                .append(explorerLink(explorerUrl(mcpExplorer, mcpExplorer.scalarPath), 'API explorer', s.mcp.isRunning))
                .append(explorerLink(explorerUrl(mcpExplorer, mcpExplorer.specPath), 'OpenAPI spec', s.mcp.isRunning)));
        }
        if (can('DashboardControl')) $mcp.append($mcpActions);
        $cards.append($mcp);

        // The dashboard owns this listener, so Stop and Restart take this page down with them.
        var web = s.dashboard || {};
        var $web = $('<div class="card">').append($('<h3>').text('Web server ').append(pill(web.isRunning, 'running', 'stopped')))
            .append(kv('Status', web.status || '—'))
            .append(kv('URL', web.url || '—'))
            .append(kv('Listen', (web.listenAddress || 'localhost') + ':' + (web.listenPort || '—')))
            .append(kv('Certificate', web.certificateCredentialName || '—'));
        var $webActions = $('<div class="actions">');
        $('<button type="button" class="primary">').text('Start').prop('disabled', web.isRunning || !web.canControl)
            .on('click', function () { api('POST', '/api/webdashboard/start').then(refreshDashboard); }).appendTo($webActions);
        $('<button type="button" class="danger">').text('Stop').prop('disabled', !web.isRunning)
            .on('click', function () {
                if (!window.confirm('Stop the web server? This page will stop responding and must be restarted from the Windows app or the headless console.')) return;
                api('POST', '/api/webdashboard/stop')
                    .then(function () { toast('Web server stopping…'); })
                    .catch(function () { /* the listener drops before the reply is read */ });
            }).appendTo($webActions);
        $('<button type="button">').text('Restart').prop('disabled', !web.isRunning || !web.canControl)
            .on('click', function () {
                api('POST', '/api/webdashboard/restart')
                    .then(function () { toast('Web server restarting…'); })
                    .catch(function () { /* the listener drops before the reply is read */ });
            }).appendTo($webActions);
        if (can('DashboardControl')) $web.append($webActions);
        if (web.error) $web.append($('<p class="card-error">').text(web.error));
        $cards.append($web);

        // The registration document is served by this dashboard, so its link is a plain relative
        // path. It is only reported for roles that can read it.
        var registration = explorers.registration || {};
        if (registration.enabled) {
            $cards.append($('<div class="card">').append($('<h3>').text('Registration API'))
                .append(kv('Document', registration.path))
                .append($('<p class="card-links">').append(explorerLink(registration.path, 'OpenAPI document', true)))
                .append($('<p class="muted">').text('Service-account keys drive /api/mappings from a script. Switch the document off on the Settings tab.')));
        }

        var perf = s.performance || {};
        var $perf = $('<div class="card">').append($('<h3>').text('Performance'))
            .append(kv('CPU', (perf.cpuPercent || 0).toFixed(1) + ' %'))
            .append(kv('Memory', (perf.memoryMb || 0).toFixed(1) + ' MB'))
            .append(kv('GC gen2', fmt(perf.gen2Collections)))
            .append(kv('Large object heap', (perf.lohMb || 0).toFixed(1) + ' MB'));

        // Storage is the SQLite file set on disk: the database itself, the write-ahead log holding
        // rows not yet checkpointed back in, and the small shared-memory index over that log. The
        // WAL comes and goes with checkpoints, so a zero there is normal, not a missing file.
        var storage = perf.storage || {};
        if (storage.isInMemory) {
            $perf.append(kv('Database storage', 'in-memory (no files)'));
        } else if (storage.databaseBytes !== undefined) {
            $perf.append(kv('Database file', formatBytes(storage.databaseBytes)))
                .append(kv('Write-ahead log', formatBytes(storage.walBytes)))
                .append(kv('Shared memory', formatBytes(storage.sharedMemoryBytes)))
                .append(kv('Total on disk', formatBytes(storage.totalBytes)));
        }
        $cards.append($perf);

        var enabled = (s.modules || []).filter(function (m) { return m.isEnabled; }).length;
        var running = (s.modules || []).filter(function (m) { return m.isRunning; }).length;
        $cards.append($('<div class="card">').append($('<h3>').text('Modules'))
            .append(kv('Registered', (s.modules || []).length))
            .append(kv('Enabled', enabled))
            .append(kv('Running', running)));

        $cards.append($('<div class="card">').append($('<h3>').text('Dashboard'))
            .append(kv('Auth mode', s.dashboard.authMode))
            .append(kv('Scheme', s.dashboard.scheme))
            .append(kv('Database', s.databasePath || '—')));
        if (s.databaseDegraded) {
            $cards.append($('<p class="card-error">')
                .text('The database could not be opened, so this instance is running against a private in-memory store. Changes will not survive a restart.'));
        }
    }

    // "Recent traffic" card: live request counts over the last 30 s / 1 min / 5 min per source.
    // These come from the in-memory statistics (counted since this instance started), which is
    // exactly the right scope for a "right now" card.
    function renderStats(stats) {
        // The card lives inside the status-card grid so it takes one column like its siblings
        // instead of a full-width band. renderStatus empties the grid on every refresh, so the
        // card is (re)created here and appended after the status cards.
        $('#recent-traffic').remove();
        var $card = $('<div id="recent-traffic" class="card recent-traffic">');
        $('#status-cards').append($card);
        $card.append($('<h3>').text('Recent traffic'));
        var recent = (stats && stats.recent) || {};
        var sources = [['proxy', 'Proxy'], ['mcp', 'MCP'], ['web', 'Web/API'], ['nonProxied', 'Non-proxied']];
        var $table = $('<table class="recent-table">').append($('<thead>').append($('<tr>')
            .append('<th>Source</th><th class="num">Last 30 s</th><th class="num">Last 1 min</th><th class="num">Last 5 min</th>')));
        var $tbody = $('<tbody>');
        sources.forEach(function (pair) {
            var r = recent[pair[0]] || {};
            $tbody.append($('<tr>')
                .append($('<td>').text(pair[1]))
                .append($('<td class="num">').text(fmt(r.last30Seconds)))
                .append($('<td class="num">').text(fmt(r.lastMinute)))
                .append($('<td class="num">').text(fmt(r.last5Minutes))));
        });
        $card.append($table.append($tbody));
        $card.append($('<p class="muted">').text('Counted since this instance started; older history is in the Traffic table below.'));
    }

    // Wide Traffic table: per-source totals for the last 12 hours, read from the database so the
    // numbers survive restarts and are not limited to the in-memory log window. req/s is
    // deliberately absent — a rate over a 12-hour window says nothing; the Recent traffic card
    // covers live rates.
    var TRAFFIC_SOURCES = { proxy: 'Proxy', mcp: 'MCP', nonProxied: 'Non-proxied', web: 'Web/API' };
    // Default key null keeps today's fixed source order (Proxy/MCP/Non-proxied/Web) until a header
    // is clicked; numeric columns default to descending on first click.
    var trafficSort = { key: null, dir: 'desc' };
    var TRAFFIC_COLUMNS = [
        { key: 'source', label: 'Source', type: 'text', get: function (r) { return TRAFFIC_SOURCES[r.source] || r.source; } },
        { key: 'requests', label: 'Requests', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.requests || 0; } },
        { key: 'errors', label: 'Errors', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.errors || 0; } },
        { key: 'errorPct', label: 'Error %', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return (r.requests || 0) > 0 ? (r.errors || 0) / r.requests : 0; } },
        { key: 'promptTokens', label: 'Prompt tokens', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.promptTokens || 0; } },
        { key: 'completionTokens', label: 'Completion tokens', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.completionTokens || 0; } },
        { key: 'totalTokens', label: 'Total tokens', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.totalTokens || 0; } },
        { key: 'avgMs', label: 'Avg ms', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.averageDurationMs || 0; } },
        { key: 'avgPps', label: 'Avg P tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.averagePromptTokensPerSecond || 0; } },
        { key: 'avgCps', label: 'Avg C tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.averageCompletionTokensPerSecond || 0; } }
    ];

    function renderTraffic(traffic) {
        var $wrap = $('#stats-tables').empty();
        if (!traffic) {
            $wrap.append($('<p class="muted">').text('Traffic history is unavailable right now.'));
            return;
        }
        var $table = $('<table class="traffic-table">');
        var $head = $('<thead>').append($('<tr>'));
        renderSortableHead($head.children('tr'), TRAFFIC_COLUMNS, trafficSort, function () { renderTraffic(traffic); });
        var $tbody = $('<tbody>');
        sortRows(traffic.sources || [], TRAFFIC_COLUMNS, trafficSort).forEach(function (row) {
            var requests = row.requests || 0;
            var errors = row.errors || 0;
            $tbody.append($('<tr>')
                .append($('<td>').text(TRAFFIC_SOURCES[row.source] || row.source))
                .append($('<td class="num">').text(fmt(requests)))
                .append($('<td class="num">').text(fmt(errors)))
                .append($('<td class="num">').text(requests > 0 ? (100 * errors / requests).toFixed(1) : '0.0'))
                .append($('<td class="num">').text(fmt(row.promptTokens)))
                .append($('<td class="num">').text(fmt(row.completionTokens)))
                .append($('<td class="num">').text(fmt(row.totalTokens)))
                .append($('<td class="num">').text((row.averageDurationMs || 0).toFixed(0)))
                .append($('<td class="num">').text((row.averagePromptTokensPerSecond || 0).toFixed(1)))
                .append($('<td class="num">').text((row.averageCompletionTokensPerSecond || 0).toFixed(1))));
        });
        $wrap.append($('<div class="table-wrap">').append($table.append($head).append($tbody)));
    }

    // ------------------------------------------------------------------ heartbeat section
    // The dashboard's Heartbeats block mirrors the Windows Heartbeats tab: per-model liveness
    // pings and SSE keep-alive counters, the ping interval, and the auto-discovery status line.
    // It has its own Update button and auto-update cadence, independent of the 3-second status
    // poll, because the counters only move when a probe or a keep-alive frame runs.
    function loadHeartbeats() {
        return api('GET', '/api/heartbeat', undefined, { silent: true })
            .then(renderHeartbeats)
            .catch(function () { /* the connection pill already reports a dead API */ });
    }

    function fmtHeartbeatTime(value) {
        if (!value) return '—';
        var d = new Date(value);
        return isNaN(d.getTime()) ? '—' : d.toLocaleString();
    }

    // Default sorts match the old heartbeatSortDesc (newest ping / keep-alive first).
    var heartbeatPingSort = { key: 'lastPingUtc', dir: 'desc' };
    var heartbeatKaSort = { key: 'lastKeepAliveUtc', dir: 'desc' };
    var HEARTBEAT_PING_COLUMNS = [
        { key: 'model', label: 'Model', type: 'text', get: function (r) { return r.model; } },
        { key: 'pingEnabled', label: 'Enabled', type: 'bool', get: function (r) { return r.pingEnabled; } },
        { key: 'lastStatus', label: 'Last status', type: 'text', get: function (r) { return r.lastStatus; } },
        { key: 'pings', label: 'Pings', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.pings || 0; } },
        { key: 'pingFailures', label: 'Failures', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.pingFailures || 0; } },
        { key: 'lastPingUtc', label: 'Last ping', type: 'date', defaultDir: 'desc', get: function (r) { return r.lastPingUtc; } },
        { key: 'lastError', label: 'Last error', type: 'text', get: function (r) { return r.lastError; } }
    ];
    var HEARTBEAT_KA_COLUMNS = [
        { key: 'model', label: 'Model', type: 'text', get: function (r) { return r.model; } },
        { key: 'keepAliveEnabled', label: 'Enabled', type: 'bool', get: function (r) { return r.keepAliveEnabled; } },
        { key: 'keepAlivesSent', label: 'Keep-alives sent', type: 'num', num: true, defaultDir: 'desc', get: function (r) { return r.keepAlivesSent || 0; } },
        { key: 'lastKeepAliveUtc', label: 'Last keep-alive', type: 'date', defaultDir: 'desc', get: function (r) { return r.lastKeepAliveUtc; } }
    ];

    function renderHeartbeats(data) {
        data = data || {};

        // The interval box is an input, so auto-update must not clobber a half-typed value.
        var $interval = $('#heartbeat-interval-input');
        if (document.activeElement !== $interval[0]) {
            $interval.val(data.heartbeatIntervalSeconds)
                .attr('min', data.minIntervalSeconds || 5)
                .attr('max', data.maxIntervalSeconds || 3600);
        }

        var discovery = data.discovery || {};
        var statusText;
        if (!discovery.enabled) {
            statusText = 'Auto-discovery is off.';
        } else if (!discovery.lastScanUtc) {
            statusText = 'Auto-discovery has not scanned yet.';
        } else {
            statusText = 'Last scan ' + new Date(discovery.lastScanUtc).toLocaleString() + ': ' +
                describeDiscovery(discovery.lastResult) + '.';
        }
        $('#heartbeat-discovery-status').text(statusText).attr('title',
            discovery.lastResult && discovery.lastResult.messages ? discovery.lastResult.messages.join('\n') : '');

        var rows = data.rows || [];
        var $wrap = $('#heartbeat-grids').empty();

        // Heartbeat pings grid — "is the model up?"
        var $pings = $('<table>');
        var $pingsHead = $('<thead>').append($('<tr>'));
        renderSortableHead($pingsHead.children('tr'), HEARTBEAT_PING_COLUMNS, heartbeatPingSort, function () { renderHeartbeats(data); });
        var $pingsBody = $('<tbody>');
        sortRows(rows, HEARTBEAT_PING_COLUMNS, heartbeatPingSort).forEach(function (row) {
            // Mirrors the Windows colouring: a model that has only ever failed is the one that
            // needs attention, so it gets the error colour; a disabled model stays greyed out.
            var failing = row.pingFailures > 0 && !row.pings;
            $pingsBody.append($('<tr>')
                .toggleClass('muted-row', !row.pingEnabled)
                .toggleClass('error-row', !!failing)
                .append($('<td>').text(row.model))
                .append($('<td>').text(row.pingEnabled ? 'Yes' : 'No'))
                .append($('<td>').text(row.lastStatus || '—'))
                .append($('<td class="num">').text(fmt(row.pings)))
                .append($('<td class="num">').text(fmt(row.pingFailures)))
                .append($('<td>').text(fmtHeartbeatTime(row.lastPingUtc)))
                .append($('<td class="truncate">').attr('title', row.lastError || '').text(row.lastError || '—')));
        });
        $wrap.append($('<h3>').text('Heartbeat pings (is the model up?)'))
            .append($('<div class="table-wrap table-scroll">').append($pings.append($pingsHead).append($pingsBody)));

        // SSE keep-alive grid — frames sent to hold streaming chat sessions open.
        var $ka = $('<table>');
        var $kaHead = $('<thead>').append($('<tr>'));
        renderSortableHead($kaHead.children('tr'), HEARTBEAT_KA_COLUMNS, heartbeatKaSort, function () { renderHeartbeats(data); });
        var $kaBody = $('<tbody>');
        sortRows(rows, HEARTBEAT_KA_COLUMNS, heartbeatKaSort).forEach(function (row) {
            $kaBody.append($('<tr>')
                .toggleClass('muted-row', !row.keepAliveEnabled)
                .append($('<td>').text(row.model))
                .append($('<td>').text(row.keepAliveEnabled ? 'Yes' : 'No'))
                .append($('<td class="num">').text(fmt(row.keepAlivesSent)))
                .append($('<td>').text(fmtHeartbeatTime(row.lastKeepAliveUtc))));
        });
        $wrap.append($('<h3>').text('SSE keep-alives (streaming sessions held open)'))
            .append($('<div class="table-wrap table-scroll">').append($ka.append($kaHead).append($kaBody)));

        if (!rows.length) {
            $wrap.append($('<p class="muted">').text('No models are configured yet, so there is nothing to heartbeat.'));
        }
    }

    function saveHeartbeatInterval() {
        var input = document.getElementById('heartbeat-interval-input');
        var value = parseInt(input.value, 10);
        var min = parseInt(input.min, 10) || 5;
        var max = parseInt(input.max, 10) || 3600;
        if (!isFinite(value) || value < min || value > max) {
            toast('Heartbeat interval must be a number between ' + min + ' and ' + max + ' seconds.', true);
            return;
        }
        api('PUT', '/api/settings', { heartbeatIntervalSeconds: value }).then(function () {
            toast('Heartbeat interval saved.');
            loadHeartbeats();
        }).catch(function () { /* api() already surfaced the error */ });
    }

    // The heartbeat section loads once when the tab is activated; after that its own auto-update
    // dropdown (or the Update button) drives further refreshes.
    loaders.dashboard = function () {
        refreshDashboard();
        loadHeartbeats();
    };

    // ------------------------------------------------------------------ requests tab
    // The table is a window into the server-side log, not a copy of it. Pages come from the
    // database through a keyset cursor as the user scrolls down (continuous scroll into history),
    // new entries arrive through the insertion-sequence poll, every filter is evaluated on the
    // server, and only the visible slice of rows is ever in the DOM (virtual rendering) — so
    // thousands of loaded rows stay fast and searches reach the full retention window.
    var LOG_PAGE_SIZE = 200;        // rows per database page
    var MAX_LOG_ENTRIES = 10000;    // cap on rows held client-side before the oldest are dropped
    var LOG_OVERSCAN = 12;          // extra rows rendered above and below the viewport
    var LOG_ROW_HEIGHT = 31;        // px; re-measured from a real row after the first render

    // Opaque per-source poll cursor from the server: an insertion sequence, not a timestamp, so
    // a request that finishes late is still delivered even though it started earlier than rows
    // already on screen.
    var logCursors = { proxy: 0, mcp: 0, web: 0, nonproxied: 0 };
    var logLoaded = { proxy: false, mcp: false, web: false, nonproxied: false };
    var logEntries = [];            // loaded rows, newest first
    var logEntryKeys = new Set();   // dedupe keys matching logEntries
    var logBeforeCursor = null;     // PageCursor of the oldest loaded database row
    var logEndReached = false;      // a short page arrived: no older rows match
    var logRenderFirst = -1;        // entry-index slice currently in the DOM
    var logRenderLast = -1;
    var renderedLogSource = null;
    var logGeneration = 0;
    var logsPaused = false;
    var logBusy = false;
    var STATUS_NAMES = ['Success', 'Error', 'Cancelled'];

    function currentSource() { return $('#log-source').val(); }

    // Non-Admin sessions only see their own proxy requests; MCP/non-proxied traffic is not
    // attributed to API-key users, so those sources stay Admin-only.
    function applyLogSourceRole() {
        var $source = $('#log-source');
        var keep = $source.val() || 'proxy';
        $source.empty();
        [['proxy', 'Proxy'], ['mcp', 'MCP'], ['web', 'Web'], ['nonproxied', 'Non-proxied']].forEach(function (s) {
            if (!can('Admin') && s[0] !== 'proxy') return;
            $source.append($('<option>').val(s[0]).text(s[1]));
        });
        $source.val(keep);
        if (!$source.val()) $source.val('proxy');
    }

    function entryTicks(e) {
        if (e._ticks === undefined) e._ticks = new Date(e.timestamp).getTime();
        return e._ticks;
    }

    function entryKey(e) { return entryTicks(e) + '|' + (e.requestId || ''); }

    function logScrollWrap() { return document.querySelector('#log-table').closest('.table-wrap'); }

    // The filter controls map 1:1 onto /api/logs query parameters. The server applies them to
    // database pages and live poll deltas alike, so a filtered view keeps updating without the
    // client ever holding rows the filter excludes.
    function logFilterQuery() {
        var q = '';
        [['model', '#log-model'], ['search', '#log-search'], ['status', '#log-status'],
         ['client', '#log-client'], ['from', '#log-from'], ['to', '#log-to']].forEach(function (pair) {
            var value = ($(pair[1]).val() || '').trim();
            if (value) q += '&' + pair[0] + '=' + encodeURIComponent(value);
        });
        return q;
    }

    function hasLogFilters() { return logFilterQuery() !== ''; }

    function resetLogsView() {
        var source = currentSource();
        renderedLogSource = source;
        logGeneration++;
        logCursors[source] = 0;
        logLoaded[source] = false;
        logEntries = [];
        logEntryKeys = new Set();
        logBeforeCursor = null;
        logEndReached = false;
        logRenderFirst = logRenderLast = -1;
        $('#log-table tbody').empty();
        var wrap = logScrollWrap();
        if (wrap) wrap.scrollTop = 0;
        updateLogCount();
        fetchLogs('initial');
    }

    function loadRequestsView() {
        var source = currentSource();
        if (renderedLogSource !== source) resetLogsView();
        else fetchLogs(logLoaded[source] ? 'poll' : 'initial');
        loadStreams();
    }

    function updateLogCount() {
        var text = logEntries.length + (logEntries.length === 1 ? ' row' : ' rows');
        if (hasLogFilters()) text += ' (filtered)';
        if (logEntries.length && !logEndReached) text += ' \u00b7 scroll down for older';
        $('#log-count').text(text);
    }

    // mode: 'initial' (newest database page + poll cursor), 'poll' (in-memory delta since that
    // cursor), 'older' (next database page below the oldest loaded row, via its keyset cursor).
    function fetchLogs(mode) {
        if (logBusy) return;
        logBusy = true;
        var source = currentSource();
        var generation = logGeneration;
        var url = '/api/logs?source=' + encodeURIComponent(source) + logFilterQuery();
        if (mode === 'poll') url += '&limit=200&after=' + logCursors[source];
        else if (mode === 'older') url += '&limit=' + LOG_PAGE_SIZE + '&before=' + encodeURIComponent(logBeforeCursor || '');
        else url += '&limit=' + LOG_PAGE_SIZE;
        api('GET', url, undefined, { silent: true })
            .then(function (data) {
                if (generation !== logGeneration || source !== currentSource()) return;
                // 0 is a valid cursor on an instance that has not logged anything yet, so test the
                // type rather than the truthiness of the value. 'older' pages also carry a
                // nextAfter, but adopting it would skip entries the poll has not delivered yet.
                if (mode !== 'older' && typeof data.nextAfter === 'number') logCursors[source] = data.nextAfter;
                var entries = data.entries || [];
                if (mode === 'poll') {
                    mergePolledEntries(entries);
                } else {
                    appendPageEntries(entries);
                    if (mode === 'initial') {
                        logLoaded[source] = true;
                        var wrap = logScrollWrap();
                        if (wrap) wrap.scrollTop = 0;
                    }
                    // A short page means the database has no older matching rows.
                    if (entries.length < LOG_PAGE_SIZE) logEndReached = true;
                    reanchorBeforeCursor();
                    renderLogWindow(true);
                }
                updateLogCount();
            })
            .catch(function () { /* transient poll failure — next tick retries */ })
            .then(function () {
                logBusy = false;
                var activeSource = currentSource();
                if (activeTab === 'requests' && !logLoaded[activeSource]
                    && (source !== activeSource || generation !== logGeneration))
                    fetchLogs('initial');
            });
    }

    function appendPageEntries(entries) {
        var added = 0;
        entries.forEach(function (e) {
            var key = entryKey(e);
            if (logEntryKeys.has(key)) return;
            logEntryKeys.add(key);
            logEntries.push(e);
            added++;
        });
        if (added) sortLogEntries();
        return added;
    }

    // Newest first by timestamp, then request id — the server's own page ordering, applied to the
    // merged array so polled entries (timestamps are request START times and can sort below rows
    // loaded earlier) land in the right place instead of scrambling the sequence.
    function sortLogEntries() {
        logEntries.sort(function (a, b) {
            var diff = entryTicks(b) - entryTicks(a);
            if (diff !== 0) return diff;
            var left = a.requestId || '', right = b.requestId || '';
            return left < right ? 1 : left > right ? -1 : 0;
        });
    }

    function mergePolledEntries(entries) {
        var fresh = [];
        entries.forEach(function (e) {
            var key = entryKey(e);
            if (!logEntryKeys.has(key)) { logEntryKeys.add(key); fresh.push(e); }
        });
        if (!fresh.length) return;

        // Pin the viewport to the row currently at its top so new arrivals do not slide the table
        // out from under a reader who scrolled away; at the very top the view follows the newest
        // row instead, which is what watching live traffic means.
        var wrap = logScrollWrap();
        var anchorKey = null;
        if (wrap && wrap.scrollTop > LOG_ROW_HEIGHT / 2) {
            var anchor = logEntries[Math.floor(wrap.scrollTop / LOG_ROW_HEIGHT)];
            if (anchor) anchorKey = entryKey(anchor);
        }

        logEntries = logEntries.concat(fresh);
        sortLogEntries();
        trimLogEntries();

        if (wrap && anchorKey) {
            for (var i = 0; i < logEntries.length; i++) {
                if (entryKey(logEntries[i]) === anchorKey) { wrap.scrollTop = i * LOG_ROW_HEIGHT; break; }
            }
        }
        renderLogWindow(true);
    }

    function trimLogEntries() {
        if (logEntries.length <= MAX_LOG_ENTRIES) return;
        var removed = logEntries.splice(MAX_LOG_ENTRIES);
        removed.forEach(function (e) { logEntryKeys.delete(entryKey(e)); });
        reanchorBeforeCursor();
    }

    // The page cursor must stay tied to the oldest loaded database row. Polled entries carry no
    // cursor (they did not come from a page) and trimming can drop the row the cursor belonged
    // to, so re-derive it from the tail of the array after every mutation.
    function reanchorBeforeCursor() {
        for (var i = logEntries.length - 1; i >= 0; i--) {
            if (logEntries[i].pageCursor) {
                logBeforeCursor = logEntries[i].pageCursor;
                return;
            }
        }
        logBeforeCursor = null;
        // No paged row is left to continue from; scrolling resumes after the next reload.
        logEndReached = true;
    }

    // Renders only the slice of logEntries around the viewport, with spacer rows standing in for
    // the rest so the scrollbar keeps its proportions. Every data row is exactly one line tall
    // (nowrap cells, fixed padding), which is what makes the index math exact.
    function renderLogWindow(force) {
        var $tbody = $('#log-table tbody');
        if (!logEntries.length) {
            logRenderFirst = logRenderLast = -1;
            $tbody.empty().append($('<tr>').append($('<td colspan="13" class="muted">')
                .text(hasLogFilters() ? 'No requests match the filters.' : 'No requests logged yet.')));
            return;
        }
        var wrap = logScrollWrap();
        var scrollTop = wrap ? wrap.scrollTop : 0;
        var viewHeight = wrap ? wrap.clientHeight : 600;
        var first = Math.max(0, Math.floor(scrollTop / LOG_ROW_HEIGHT) - LOG_OVERSCAN);
        var last = Math.min(logEntries.length, Math.ceil((scrollTop + viewHeight) / LOG_ROW_HEIGHT) + LOG_OVERSCAN);
        if (!force && first === logRenderFirst && last === logRenderLast) return;
        logRenderFirst = first;
        logRenderLast = last;

        var frag = document.createDocumentFragment();
        if (first > 0) frag.appendChild(logSpacerRow(first * LOG_ROW_HEIGHT));
        for (var i = first; i < last; i++) frag.appendChild(logRow(logEntries[i]));
        if (last < logEntries.length) frag.appendChild(logSpacerRow((logEntries.length - last) * LOG_ROW_HEIGHT));
        $tbody.empty().append(frag);
        measureLogRowHeight();
    }

    function logSpacerRow(heightPx) {
        var tr = document.createElement('tr');
        tr.className = 'log-spacer';
        var td = document.createElement('td');
        td.colSpan = 13;
        td.style.height = heightPx + 'px';
        tr.appendChild(td);
        return tr;
    }

    // Browser zoom or font settings can change the row height; re-measure so the slice math stays
    // exact and invalidate the rendered window — the next render (scroll, poll, page) picks it up.
    function measureLogRowHeight() {
        var row = document.querySelector('#log-table tbody tr:not(.log-spacer)');
        if (row && row.offsetHeight > 0 && Math.abs(row.offsetHeight - LOG_ROW_HEIGHT) >= 1) {
            LOG_ROW_HEIGHT = row.offsetHeight;
            logRenderFirst = logRenderLast = -1;
        }
    }

    function maybeLoadOlderLogs() {
        var wrap = logScrollWrap();
        if (!wrap || logBusy || logEndReached || !logBeforeCursor) return;
        if (!logLoaded[currentSource()]) return;
        // Start the next page two viewports before the end so it lands before the reader hits it.
        if (wrap.scrollTop + wrap.clientHeight >= wrap.scrollHeight - wrap.clientHeight * 2)
            fetchLogs('older');
    }

    function logRow(e) {
        var statusName = STATUS_NAMES[e.status] || String(e.status);
        var timestamp = new Date(e.timestamp);
        var dateText = (timestamp.getMonth() + 1) + '/' + String(timestamp.getDate()).padStart(2, '0');
        var clientTag = e.clientTag || '';
        var $row = $('<tr>')
            .append($('<td>').text(dateText))
            .append($('<td>').text(timestamp.toLocaleTimeString()))
            .append($('<td>').text(e.requestor || ''))
            // Client column: first 16 characters inline, the full tag on hover.
            .append($('<td class="truncate log-client">').text(clientTag || '—').attr('title', clientTag))
            .append($('<td>').text(e.method))
            .append($('<td>').text(e.ollamaPath))
            .append($('<td class="truncate log-model">').text(e.model || '—').attr('title', e.model || ''))
            .append($('<td>').append($('<span class="pill">')
                .addClass(e.status === 0 ? 'ok' : e.status === 1 ? 'err' : 'warn')
                .text(e.statusCode + ' ' + statusName)))
            .append($('<td class="num">').text((e.durationMs || 0).toFixed(0)))
            .append($('<td class="num">').text(fmt(e.promptTokens)))
            .append($('<td class="num">').text(fmt(e.completionTokens)))
            .append($('<td class="num">').text(fmtPromptSpeed(e.promptTokensPerSecond)))
            .append($('<td class="num">').text((e.completionTokensPerSecond || 0).toFixed(1)));
        if (rowOpenable(e.userId, 'BrowseLogs')) {
            $row.on('click', function () { logDetail(e); });
        } else {
            $row.addClass('no-detail').attr('title', 'Open details for your own requests only.');
        }
        return $row[0];
    }

    function logDetail(e) {
        // List rows are summaries; bodies/headers live in the store and load on demand.
        openModal('Request detail', $('<p class="muted">').text('Loading full entry\u2026'), [{ label: 'Close' }], true);
        var url = '/api/logs/detail?source=' + encodeURIComponent(currentSource()) + '&timestamp=' + encodeURIComponent(e.timestamp);
        api('GET', url, undefined, { silent: true })
            // Persisted entries carry no requestId, so validate on a field every full entry has.
            .then(function (full) { renderLogDetail(full && full.timestamp ? full : e); })
            .catch(function () { renderLogDetail(e); });
    }

    function renderLogDetail(e) {
        var $body = $('<div>');
        var $grid = $('<div class="field-grid">');
        [
            ['Request ID', e.requestId], ['Time', new Date(e.timestamp).toLocaleString()],
            ['Method', e.method], ['Path', e.ollamaPath], ['Upstream path', e.upstreamPath],
            ['Model', e.model], ['Original model', e.originalModel],
            ['Status', e.statusCode + ' ' + (STATUS_NAMES[e.status] || e.status)],
            ['Duration', (e.durationMs || 0).toFixed(1) + ' ms'], ['Streaming', e.streaming ? 'yes' : 'no'],
            ['Prompt tokens', fmt(e.promptTokens)], ['Completion tokens', fmt(e.completionTokens)],
            ['Cached prompt', fmt(e.cachedPromptTokens)], ['Reasoning tokens', fmt(e.reasoningTokens)],
            ['Prompt tok/s', fmtPromptSpeed(e.promptTokensPerSecond, 2)],
            ['Completion tok/s', (e.completionTokensPerSecond || 0).toFixed(2)],
            ['Stop reason', e.stopReason],
            ['Request bytes', fmt(e.requestBytes)], ['Response bytes', e.responseBytes < 0 ? 'unknown' : fmt(e.responseBytes)],
            ['Client', e.clientAddress], ['Client app', e.clientTag], ['User agent', e.userAgent]
        ].forEach(function (pair) {
            if (pair[1] === null || pair[1] === undefined || pair[1] === '') return;
            $grid.append($('<div class="field">').append($('<label>').text(pair[0])).append($('<div>').text(pair[1])));
        });
        $body.append($grid);

        if (e.errorMessage) $body.append($('<h4>').text('Error')).append($('<pre>').text(e.errorMessage));
        // Not only overrides: the same summary carries transformation notes (system-message merge,
        // dropped undeclared tool calls), so the heading names the whole audit trail.
        if (e.debugSummary) $body.append($('<h4>').text('Proxy notes')).append($('<pre>').text(e.debugSummary));

        [
            ['Request body', e.requestBody], ['Upstream request body', e.upstreamRequestBody],
            ['Response body', e.responseBody], ['Upstream response body', e.upstreamResponseBody],
            ['Request headers', e.requestHeaders], ['Response headers', e.responseHeaders]
        ].forEach(function (pair) {
            if (!pair[1]) return;
            var $details = $('<details>').append($('<summary>').text(pair[0]));
            $details.append($('<pre>').text(pair[0].indexOf('headers') >= 0 ? pair[1] : prettyJson(pair[1])));
            $body.append($details);
        });

        // An entry with no bodies looks like a capture failure. Name the switches that control it
        // so the answer is in the dialog instead of in the settings tab.
        if (![e.requestBody, e.upstreamRequestBody, e.responseBody, e.upstreamResponseBody]
            .some(function (v) { return !!v; })) {
            $body.append($('<p class="muted">').text(
                'No request or response body was stored for this entry. Bodies are only captured while ' +
                '\u201cCollect request details\u201d and \u201cCollect response details\u201d are enabled on the ' +
                'Settings tab (\u201cDebug mode\u201d also captures the raw upstream response).'));
        } else if ([e.requestBody, e.upstreamRequestBody, e.responseBody, e.upstreamResponseBody]
            .some(function (v) { return typeof v === 'string' && v.indexOf(BODY_REDACTION_MARKER) === 0; })) {
            // Capture being on is not the same as bodies being readable: whole-body redaction is a
            // per-mapping switch, and every mapping shipped with it on until it became opt-in. A user
            // who turns capture on and then sees only the marker reasonably concludes that nothing was
            // captured at all, so say what happened and where to change it.
            $body.append($('<p class="banner warn">').text(
                'Capture is working: this model\u2019s mapping has whole-body redaction switched on, so the ' +
                'stored bodies are replaced with \u201c' + BODY_REDACTION_MARKER + '\u201d. Untick \u201cRedact captured ' +
                'request bodies\u201d / \u201cRedact captured response bodies\u201d on the model\u2019s Edit mapping ' +
                'dialog to store them in full. Credentials and known sensitive JSON fields stay masked either way.'));
        }

        $('#modal-body').empty().append($body);
    }

    loaders.requests = loadRequestsView;

        // ------------------------------------------------------------------ live streams
        var streamCache = [];
        var streamsBusy = false;
        var selectedStreamId = null;

        function streamStateClass(state) {
            return state === 'Streaming' ? 'ok' : state === 'Waiting' ? 'warn' : '';
        }

        function loadStreams() {
            if (streamsBusy) return;
            streamsBusy = true;
            api('GET', '/api/streams', undefined, { silent: true })
                .then(function (data) {
                    var live = (data && data.live) || [];
                    var history = (data && data.history) || [];
                    streamCache = live.concat(history);
                    renderStreams(live.length, history.length);
                })
                .catch(function () { /* transient poll failure — next tick retries */ })
                .then(function () { streamsBusy = false; });
        }

        function renderStreams(liveCount, historyCount) {
            var $tbody = $('#stream-table tbody').empty();
            $('#stream-count').text(streamCache.length
                ? liveCount + ' live, ' + historyCount + ' recent'
                : 'none');
            if (!streamCache.length) {
                $tbody.append($('<tr>').append($('<td colspan="10" class="muted">')
                    .text('No streams in flight and none finished in the last 15 minutes.')));
                return;
            }
            streamCache.forEach(function (s) {
                var openable = rowOpenable(s.userId, 'BrowseStreams');
                $tbody.append($('<tr>')
                    .attr('data-id', s.requestId)
                    .attr('data-openable', openable ? '1' : '0')
                    .toggleClass('selected', s.requestId === selectedStreamId)
                    .toggleClass('no-detail', !openable)
                    .attr('title', openable ? '' : 'Open details for your own streams only.')
                    .append($('<td>').append($('<span class="pill">').addClass(streamStateClass(s.state)).text(s.state)))
                    .append($('<td>').text(new Date(s.startedUtc).toLocaleTimeString()))
                    .append($('<td>').text(s.requestor || ''))
                    .append($('<td>').text(s.kind))
                    .append($('<td>').text(s.method))
                    .append($('<td>').text(s.path))
                    .append($('<td>').text(s.model || '\u2014'))
                    .append($('<td class="num">').text(fmt(s.upstreamBytes)))
                    .append($('<td class="num">').text(fmt(s.clientBytes)))
                    .append($('<td class="num">').text(fmt(s.frameCount))));
            });
        }

        // The list omits the captured tails (up to 64 KB per stream); they load in the dialog on row click.
        function openStreamDetail(id) {
            selectedStreamId = id;
            $('#stream-table tbody tr[data-id]').each(function () {
                $(this).toggleClass('selected', $(this).attr('data-id') === id);
            });

            var stream = null;
            for (var i = 0; i < streamCache.length; i++) if (streamCache[i].requestId === id) { stream = streamCache[i]; break; }

            var $raw = $('<pre>').text('Loading\u2026');
            var $forwarded = $('<pre>').text('Loading\u2026');
            var $body = $('<div class="stream-panes">')
                .append($('<div>').append($('<h4>').text('Raw upstream tail')).append($raw))
                .append($('<div>').append($('<h4>').text('Forwarded to client')).append($forwarded));
            if (stream) {
                $body.prepend($('<p class="muted">').text(
                    stream.kind + ' \u00b7 ' + stream.method + ' ' + stream.path + ' \u00b7 ' + (stream.model || 'no model')));
            }

            openModal('Stream detail', $body, [{ label: 'Close' }], true, function () {
                // Clear the highlight however the dialog was dismissed, then repaint the rows.
                selectedStreamId = null;
                $('#stream-table tbody tr[data-id]').removeClass('selected');
            });

            api('GET', '/api/streams/detail?id=' + encodeURIComponent(id), undefined, { silent: true })
                .then(function (s) {
                    $raw.text(s.rawUpstreamText || '(no upstream bytes captured yet)');
                    $forwarded.text(s.forwardedText || '(nothing forwarded to the client yet)');
                })
                .catch(function (err) {
                    $raw.text('');
                    $forwarded.text('');
                    modalError(err.message);
                });
        }

        // ------------------------------------------------------------------ sys log tab
        var SYSLOG_LEVELS = ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal'];
        var SYSLOG_MAX_ROWS = 1000;
        var syslogBusy = false;

        function selectedSyslogLevels() {
            return $('#syslog-levels input:checked').map(function () { return this.value; }).get();
        }

        function loadSyslog() {
            if (syslogBusy) return;
            var levels = selectedSyslogLevels();
            if (!levels.length) {
                $('#syslog-table tbody').empty();
                $('#syslog-count').text('0 rows');
                $('#syslog-health').text('No levels selected — tick at least one level to load entries.');
                return;
            }
            syslogBusy = true;
            var url = '/api/syslog?limit=' + SYSLOG_MAX_ROWS
                + '&hideHeartbeats=' + ($('#syslog-hide-heartbeats').prop('checked') ? 'true' : 'false');
            // Sending every level would be the same as no filter; only narrow when the user narrowed.
            if (levels.length < SYSLOG_LEVELS.length) url += '&level=' + encodeURIComponent(levels.join(','));
            var search = $.trim($('#syslog-search').val() || '');
            if (search) url += '&search=' + encodeURIComponent(search);

            api('GET', url, undefined, { silent: true })
                .then(function (data) {
                    var entries = (data && data.entries) || [];
                    var $body = $('#syslog-table tbody').empty();
                    entries.forEach(function (e) { $body.append(syslogRow(e)); });
                    $('#syslog-count').text(entries.length + (entries.length === 1 ? ' row' : ' rows'));
                    $('#syslog-health').text(data && data.dbHealthy === false
                        ? 'The database sink is offline, so new entries are going to the fallback log file and will not appear here.'
                        : '');
                })
                .catch(function (err) { $('#syslog-health').text(err.message); })
                .then(function () { syslogBusy = false; });
        }

        function syslogRow(e) {
            var $row = $('<tr>')
                .append($('<td>').text(new Date(e.timestamp).toLocaleTimeString()))
                .append($('<td>').append($('<span class="pill syslog-level">')
                    .addClass((e.level || '').toLowerCase()).text(e.level)))
                .append($('<td class="msg">').text(e.message))
                .append($('<td class="muted">').text(shortSource(e.sourceContext)));
            $row.on('click', function () { syslogDetail(e); });
            return $row;
        }

        function shortSource(context) {
            if (!context) return '';
            var parts = String(context).split('.');
            return parts[parts.length - 1];
        }

        function syslogDetail(e) {
            var $body = $('<div>');
            var $grid = $('<div class="field-grid">');
            [
                ['Time', new Date(e.timestamp).toLocaleString()],
                ['Level', e.level],
                ['Source', e.sourceContext],
                ['Heartbeat', e.isHeartbeat ? 'yes' : 'no']
            ].forEach(function (pair) {
                if (!pair[1]) return;
                $grid.append($('<div class="field">').append($('<label>').text(pair[0])).append($('<div>').text(pair[1])));
            });
            $body.append($grid).append($('<h4>').text('Message')).append($('<pre>').text(e.message || ''));
            if (e.exception) $body.append($('<h4>').text('Exception')).append($('<pre>').text(e.exception));
            openModal('Log entry', $body, [{ label: 'Close' }], true);
        }

        loaders.syslog = loadSyslog;

        // ------------------------------------------------------------------ models tab
    var UPSTREAM_TYPES = [[1, 'OpenAI'], [2, 'Ollama'], [3, 'Anthropic'], [0, 'LlamaCpp (legacy)']];
    var UPSTREAM_MODEL_MAX_CHARS = 48;

    function upstreamTypeName(value) {
        for (var i = 0; i < UPSTREAM_TYPES.length; i++) if (UPSTREAM_TYPES[i][0] === value) return UPSTREAM_TYPES[i][1];
        return String(value);
    }

    function truncateText(text, max) {
        var value = text === null || text === undefined ? '' : String(text);
        return value.length <= max ? value : value.slice(0, max - 1) + '\u2026';
    }

    // The grid is a projection of the last /api/mappings response; toolbar actions and the
    // row click/double-click handlers all resolve the mapping by Id from this cache.
    var mappingCache = [];
    var selectedMappingId = null;

    function findMapping(id) {
        if (id === null || id === undefined) return null;
        for (var i = 0; i < mappingCache.length; i++) if (mappingCache[i].id === id) return mappingCache[i];
        return null;
    }

    function mappingName(m) {
        return m && m.OllamaName ? m.OllamaName : 'mapping ' + (m ? m.id : '');
    }

    function updateMappingButtons() {
        $('#btn-remove-mapping, #btn-duplicate-mapping, #btn-configure-mapping, #btn-toggle-mapping')
            .prop('disabled', !findMapping(selectedMappingId));
    }

    function selectMapping(id) {
        selectedMappingId = findMapping(id) ? id : null;
        $('#mapping-table tbody tr[data-id]').each(function () {
            $(this).toggleClass('selected', Number($(this).attr('data-id')) === selectedMappingId);
        });
        updateMappingButtons();
    }

    // Default key null keeps today's server (scoped) order until a header is clicked. mappingFilter
    // is a case-insensitive substring matched against every displayed column value.
    var mappingSort = { key: null, dir: 'asc' };
    var mappingFilter = '';
    var MAPPING_COLUMNS = [
        { key: 'isEnabled', label: 'Enabled', type: 'bool', get: function (m) { return m.isEnabled; } },
        { key: 'proxyName', label: 'Proxy name', type: 'text', get: function (m) { return m.OllamaName; } },
        { key: 'upstreamModel', label: 'Upstream model', type: 'text', get: function (m) { return m.LlamaCppName; } },
        { key: 'instructionSet', label: 'Stored prompt', type: 'text', get: function (m) { return m.storedPromptName; } },
        { key: 'type', label: 'Type', type: 'text', get: function (m) { return upstreamTypeName(m.upstreamType); } },
        { key: 'credential', label: 'Credential', type: 'text', get: function (m) { return m.credentialName; } },
        { key: 'hidden', label: 'Hidden', type: 'bool', get: function (m) { return m.hidden; } },
        { key: 'auto', label: 'Auto', type: 'text', get: function (m) { return m.autoManaged ? (m.autoDisabledUtc ? 'off' : 'yes') : ''; } }
    ];

    // The text a filter row-match runs against: every column's displayed value, lower-cased.
    function mappingSearchText(m) {
        return [
            m.isEnabled ? 'yes' : 'no',
            m.OllamaName || '', m.LlamaCppName || '', m.storedPromptName || '',
            upstreamTypeName(m.upstreamType), m.credentialName || '',
            m.hidden ? 'yes' : 'no',
            m.autoManaged ? (m.autoDisabledUtc ? 'off' : 'yes') : ''
        ].join(' \u0001 ').toLowerCase();
    }

    // The dashboard serializer emits camelCase while UI code reads mapping fields in PascalCase;
    // bridge the two at the cache boundary instead of aliasing at every read site.
    function adaptMapping(m) {
        if (!m) return m;
        var aliases = {
            OllamaName: 'ollamaName', LlamaCppName: 'llamaCppName', ProxyName: 'proxyName',
            UpstreamUrl: 'upstreamUrl', ModelName: 'modelName', FlowId: 'flowId',
            StoredPromptName: 'storedPromptName', Enabled: 'enabled', Hidden: 'hidden',
            AutoManaged: 'autoManaged'
        };
        for (var pascal in aliases) {
            var camel = aliases[pascal];
            if (m[pascal] === undefined && m[camel] !== undefined) m[pascal] = m[camel];
        }
        return m;
    }

    function loadMappings() {
        api('GET', '/api/mappings').then(function (list) {
            mappingCache = (list || []).map(adaptMapping);
            if (!findMapping(selectedMappingId)) selectedMappingId = null;
            renderMappingRows();
        });
        loadDiscoveryStatus();
    }

    // Applies the filter and sort to mappingCache and rebuilds the grid. Also re-renders the header
    // so the active sort caret stays correct; called on load, filter input, and header clicks.
    function renderMappingRows() {
        var $table = $('#mapping-table');
        renderSortableHead($table.find('thead tr'), MAPPING_COLUMNS, mappingSort, renderMappingRows);

        var q = mappingFilter.trim().toLowerCase();
        var rows = sortRows(
            mappingCache.filter(function (m) { return !q || mappingSearchText(m).indexOf(q) >= 0; }),
            MAPPING_COLUMNS, mappingSort);

        var $tbody = $table.find('tbody').empty();
        if (!rows.length) {
            $tbody.append($('<tr>').append($('<td colspan="8" class="muted">')
                .text(mappingCache.length ? 'No models match the filter.' : 'No model mappings yet.')));
            updateMappingButtons();
            return;
        }
        rows.forEach(function (m) {
            var model = m.LlamaCppName || '';
            var $auto = $('<td>');
            if (m.autoManaged) {
                // The title carries why discovery turned it off, which is otherwise invisible.
                $auto.append($('<span class="pill">')
                    .addClass(m.autoDisabledUtc ? 'warn' : 'ok')
                    .attr('title', m.autoDisabledReason || 'Watched by model auto-management.')
                    .text(m.autoDisabledUtc ? 'off' : 'yes'));
            } else {
                $auto.text('\u2014');
            }
            $tbody.append($('<tr>')
                .attr('data-id', m.id)
                .toggleClass('selected', m.id === selectedMappingId)
                .append($('<td>').append($('<span class="pill">').addClass(m.isEnabled ? 'ok' : '').text(m.isEnabled ? 'yes' : 'no')))
                .append($('<td class="truncate">').attr('title', m.OllamaName || '').text(truncateText(m.OllamaName, UPSTREAM_MODEL_MAX_CHARS)))
                .append($('<td class="truncate">').attr('title', model).text(truncateText(model, UPSTREAM_MODEL_MAX_CHARS)))
                .append($('<td>').text(m.storedPromptName || '\u2014'))
                .append($('<td>').text(upstreamTypeName(m.upstreamType)))
                .append($('<td>').text(m.credentialName || '\u2014'))
                .append($('<td>').text(m.hidden ? 'yes' : 'no'))
                .append($auto));
        });
        updateMappingButtons();
    }

    function describeDiscovery(result) {
        if (!result) return '';
        var parts = [];
        if (result.disabled) parts.push(result.disabled + ' disabled');
        if (result.backUpstream) parts.push(result.backUpstream + ' back upstream, left off');
        if (result.failedSources) parts.push(result.failedSources + ' unreachable');
        return parts.length ? parts.join(', ') : 'no changes';
    }

    function loadDiscoveryStatus() {
        api('GET', '/api/mappings/discovery', undefined, { silent: true }).then(function (d) {
            var text;
            if (!d || !d.enabled) {
                text = 'Auto-management is off.';
            } else if (!d.lastScanUtc) {
                text = 'Model watch every ' + d.intervalSeconds + 's; no scan yet.';
            } else {
                text = 'Last scan ' + new Date(d.lastScanUtc).toLocaleTimeString() +
                    ': ' + describeDiscovery(d.lastResult) + '.';
            }
            $('#discovery-status').text(text).attr('title',
                d && d.lastResult && d.lastResult.messages ? d.lastResult.messages.join('\n') : '');
        }).catch(function () { /* the status line is informational only */ });
    }

    function discoverModelsNow() {
        var $btn = $('#btn-discover-models').prop('disabled', true);
        api('POST', '/api/mappings/discover', {}).then(function (result) {
            var summary = describeDiscovery(result);
            toast('Model scan: ' + summary + '.');
            if (result && result.messages && result.messages.length) {
                var $body = $('<div>');
                $body.append($('<p>').text('Scanned ' + result.sources + ' upstream(s): ' + summary + '.'));
                $body.append($('<pre>').text(result.messages.join('\n')));
                openModal('Model scan', $body, [{ label: 'Close' }], true);
            }
            loadMappings();
        }).catch(function (err) {
            toast('Model scan failed: ' + err.message, true);
        }).then(function () {
            $btn.prop('disabled', false);
        });
    }

    function configureSelectedMapping() {
        var m = findMapping(selectedMappingId);
        if (m) mappingDialog(m);
    }

    function removeSelectedMapping() {
        var m = findMapping(selectedMappingId);
        if (!m) return;
        confirmDialog('Delete model', 'Delete model "' + mappingName(m) + '"? This cannot be undone.', function () {
            api('DELETE', '/api/mappings/' + m.id).then(function () {
                selectedMappingId = null;
                toast('Model deleted.');
                loadMappings();
            });
        });
    }

    function toggleSelectedMapping() {
        var m = findMapping(selectedMappingId);
        if (!m) return;
        var updated = JSON.parse(JSON.stringify(m));
        updated.isEnabled = !updated.isEnabled;
        api('PUT', '/api/mappings/' + m.id, updated).then(function () {
            toast(updated.isEnabled ? 'Model enabled.' : 'Model disabled.');
            loadMappings();
        });
    }

    // Mirrors the Windows app: "name - Copy", then "name - Copy 2", and so on.
    function uniqueProxyName(baseName) {
        var base = baseName || 'Model';
        var used = {};
        mappingCache.forEach(function (m) { used[String(m.OllamaName || '').toLowerCase()] = true; });
        var candidate = base + ' - Copy';
        if (!used[candidate.toLowerCase()]) return candidate;
        for (var n = 2; ; n++) {
            candidate = base + ' - Copy ' + n;
            if (!used[candidate.toLowerCase()]) return candidate;
        }
    }

    function duplicateSelectedMapping() {
        var source = findMapping(selectedMappingId);
        if (!source) return;
        var copy = JSON.parse(JSON.stringify(source));
        delete copy.id; // the POST endpoint assigns the next Id
        copy.OllamaName = uniqueProxyName(source.OllamaName);
        api('POST', '/api/mappings', copy).then(function (created) {
            selectedMappingId = created && created.id ? created.id : null;
            toast('Model duplicated.');
            loadMappings();
        });
    }

    // ── Decision flow editor ─────────────────────────────────────────────────
    // Flows are step graphs stored on the mapping (Flow). The editor renders one card per step
    // with a connector between cards, so the pipeline reads top-to-bottom; every card can be
    // reordered, duplicated, disabled, and carries its own retry budget. "Duplicate flow" copies
    // the whole graph onto a new mapping name.
    var FLOW_KINDS = [
        ['CodeSearch', 'Code search (MCP code_search)'],
        ['Rerank', 'Rerank + confidence gate'],
        ['Decide', 'Decide (binary verdict)'],
        ['Generate', 'Generate (stream/buffer)'],
        ['Verify', 'Verify (quality audit)'],
        ['Switch', 'Switch (multi-way branch)'],
        ['Subflow', 'Subflow (nested loop body)']
    ];
    var FLOW_PRESETS = [['route', 'ROUTE_FAST / ROUTE_STRONG'], ['sufficient', 'SUFFICIENT / EXPAND'], ['verify', 'PASS / FAIL'], ['score', '0-100 score']];
    var FLOW_FAIL_ACTIONS = [['Stop', 'Stop flow'], ['Retry', 'Retry up to limit'], ['Escalate', 'Escalate to strong']];

    function flowModelOptions(selectedId) {
        var $sel = $('<select>');
        $sel.append($('<option>').val('').text('(none)'));
        mappingCache.forEach(function (m) {
            $sel.append($('<option>').val(m.id).text(mappingName(m) + ' (' + (m.LlamaCppName || m.OllamaName) + ')'));
        });
        $sel.val(selectedId == null ? '' : String(selectedId));
        return $sel;
    }

    function flowStepCard(step, count, move, remove, duplicate) {
        var $card = $('<div class="flow-step">');
        var $head = $('<div class="flow-step-head">');
        var $enabled = $('<input type="checkbox">').prop('checked', step.Enabled !== false)
            .on('change', function () { step.Enabled = this.checked; });
        var $kind = $('<select>');
        FLOW_KINDS.forEach(function (k) { $kind.append($('<option>').val(k[0]).text(k[1])); });
        $kind.val(step.Kind).on('change', function () { step.Kind = this.value; rerender(); });
        var $label = $('<input type="text" placeholder="Label">').val(step.Label || '')
            .on('input', function () { step.Label = this.value; });
        $head.append($enabled).append($kind).append($label)
            .append($('<div class="flow-step-actions">')
                .append($('<button type="button" title="Move up">↑</button>').on('click', function () { move(-1); }).prop('disabled', count <= 1 || step.__index === 0))
                .append($('<button type="button" title="Move down">↓</button>').on('click', function () { move(1); }))
                .append($('<button type="button" title="Duplicate step">⧉</button>').on('click', duplicate))
                .append($('<button type="button" title="Remove step">✕</button>').on('click', remove)));
        $card.append($head);

        var $body = $('<div class="flow-step-body">');
        if (step.Kind === 'CodeSearch') {
            $body.append($('<label>Top K').append($('<input type="number" min="1" max="100">').val(step.TopK || 30)
                .on('input', function () { step.TopK = Number(this.value) || 30; })));
        } else if (step.Kind === 'Rerank') {
            $body.append($('<label>Threshold 0–1').append($('<input type="number" step="0.05" min="0" max="1">').val(step.Threshold)
                .on('input', function () { step.Threshold = Number(this.value) || 0; })));
        } else if (step.Kind === 'Decide' || step.Kind === 'Verify') {
            var $preset = $('<select>');
            FLOW_PRESETS.forEach(function (p) { $preset.append($('<option>').val(p[0]).text(p[1])); });
            $preset.val(step.Preset || 'route').on('change', function () { step.Preset = this.value; });
            $body.append($('<label>Preset').append($preset));
            $body.append($('<label>Custom system prompt (overrides preset)').append(
                $('<textarea rows="2">').val(step.SystemPrompt || '').on('input', function () { step.SystemPrompt = this.value || null; })));
        } else if (step.Kind === 'Generate') {
            var $slot = $('<select>');
            $slot.append($('<option>').val('fast').text('fast model'));
            $slot.append($('<option>').val('strong').text('strong model'));
            $slot.val(step.ModelSlot || 'fast').on('change', function () { step.ModelSlot = this.value; });
            $body.append($('<label>Model slot').append($slot));
            var $genModel = flowModelOptions(step.ModelId).on('change', function () { step.ModelId = this.value === '' ? null : Number(this.value); });
            $body.append($('<label>Explicit model (overrides slot)').append($genModel));
        } else if (step.Kind === 'Switch') {
            var $choices = $('<div class="flow-choices">');
            function renderChoices() {
                $choices.empty();
                (step.Choices || []).forEach(function (c, ci) {
                    var $row = $('<div class="flow-choice">');
                    $row.append($('<input type="text" placeholder="Decision value">').val(c.Label)
                        .on('input', function () { c.Label = this.value; }));
                    $row.append(flowModelOptions(c.ModelId).on('change', function () { c.ModelId = this.value === '' ? null : Number(this.value); }));
                    var $slotSel = $('<select><option value="">slot</option><option value="fast">fast</option><option value="strong">strong</option></select>');
                    $slotSel.val(c.Slot || '').on('change', function () { c.Slot = this.value || null; });
                    $row.append($slotSel);
                    $row.append($('<button type="button" title="Remove choice">✕</button>').on('click', function () { step.Choices.splice(ci, 1); renderChoices(); }));
                    $choices.append($row);
                });
            }
            renderChoices();
            $body.append($('<div class="flow-choices-wrap">').append($('<label>Choices (decision value → model)</label>').append($choices)
                .append($('<button type="button">+ choice</button>').on('click', function () { (step.Choices = step.Choices || []).push({ Label: '', ModelId: null, Slot: null }); renderChoices(); })));
        } else if (step.Kind === 'Subflow') {
            var $sub = $('<select>');
            $sub.append($('<option>').val('').text('(none)'));
            flowCache.forEach(function (f) { $sub.append($('<option>').val(f.id).text(f.name)); });
            $sub.val(step.SubflowId == null ? '' : String(step.SubflowId)).on('change', function () { step.SubflowId = this.value === '' ? null : Number(this.value); });
            $body.append($('<label>Subflow').append($sub));
        }
        if ((step.Kind === 'Verify' || step.Kind === 'Subflow') && (step.Preset || 'verify') === 'score') {
            $body.append($('<label>Score floor 0-100').append($('<input type="number" min="0" max="100">').val(step.ScoreThreshold != null ? step.ScoreThreshold : 70)
                .on('input', function () { step.ScoreThreshold = this.value === '' ? null : Number(this.value); })));
        }
        $body.append($('<label>Retry limit').append($('<input type="number" min="0" max="10">').val(step.MaxRetries || 0)
            .on('input', function () { step.MaxRetries = Number(this.value) || 0; })));
        var $fail = $('<select>');
        FLOW_FAIL_ACTIONS.forEach(function (a) { $fail.append($('<option>').val(a[0]).text(a[1])); });
        $fail.val(step.OnFail || 'Stop').on('change', function () { step.OnFail = this.value; });
        $body.append($('<label>On fail').append($fail));
        $body.append($('<div class="flow-loop-note">').text(
            'Loop budget: up to ' + (step.MaxRetries || 0) + ' retry' + ((step.MaxRetries || 0) === 1 ? '' : 's') +
            ' on this step; the whole run is additionally capped by Settings → Decision flows → Max total retries. On fail: ' + (step.OnFail || 'Stop') + '.'));
        if ((step.MaxRetries || 0) > 0) {
            $body.append($('<label>Retry stored prompts (stored prompt names, one per retry; blank = generic fix prompt)')
                .append($('<input type="text">').val((step.RetryStoredPrompts || []).join(', '))
                    .on('input', function () {
                        step.RetryStoredPrompts = String(this.value).split(',').map(function (s) { return s.trim(); }).filter(function (s) { return s; });
                    })));
            $body.append($('<label>Retry model slots (fast/strong per retry; blank = step slot)')
                .append($('<input type="text">').val((step.RetryModelSlots || []).join(', '))
                    .on('input', function () {
                        step.RetryModelSlots = String(this.value).split(',').map(function (s) { return s.trim().toLowerCase(); })
                            .filter(function (s) { return s === 'fast' || s === 'strong'; });
                    })));
        }
        $card.append($body);
        return $card;
    }

    var flowCache = [];
    var selectedFlowId = null;

    function loadFlows() {
        return api('GET', '/api/flows').then(function (flows) {
            flowCache = flows || [];
            renderFlows();
        });
    }

    function renderFlows() {
        var $tbody = $('#flow-table tbody').empty();
        flowCache.forEach(function (f) {
            // The dashboard serializer is camelCase, so the wire fields are name/definition/…
            var def = f.definition || {};
            var $row = $('<tr>').toggleClass('selected', f.id === selectedFlowId)
                .on('click', function () {
                    // Toggle selection in place: rebuilding the tbody here would replace the row
                    // between the two clicks of a double-click, so the browser never fires dblclick.
                    selectedFlowId = f.id;
                    $row.addClass('selected').siblings().removeClass('selected');
                    $row.find('input').prop('checked', true);
                    $row.siblings().find('input').prop('checked', false);
                    $('#btn-remove-flow, #btn-duplicate-flow, #btn-edit-flow').prop('disabled', false);
                });
            $row.append($('<td>').append($('<input type="radio" name="flow-select">').prop('checked', f.id === selectedFlowId)));
            $row.append($('<td>').text(f.name));
            $row.append($('<td>').text(def.steps ? def.steps.length : 0));
            $row.append($('<td>').text(def.fastModelId ? (findMapping(def.fastModelId) || {}).OllamaName || def.fastModelId : '—'));
            $row.append($('<td>').text(def.strongModelId ? (findMapping(def.strongModelId) || {}).OllamaName || def.strongModelId : '—'));
            $tbody.append($row);
        });
        var has = selectedFlowId != null;
        $('#btn-remove-flow, #btn-duplicate-flow, #btn-edit-flow').prop('disabled', !has);
    }

    function openFlowEditor(existing) {
        var flow = existing && existing.definition
            ? JSON.parse(JSON.stringify(existing.definition))
            : { FastModelId: null, StrongModelId: null, Steps: [] };
        if (!flow.Steps) flow.Steps = [];
        var $name = $('<input type="text">').val(existing ? existing.name : '');
        var $fast = flowModelOptions(flow.FastModelId).on('change', function () { flow.FastModelId = this.value === '' ? null : Number(this.value); });
        var $strong = flowModelOptions(flow.StrongModelId).on('change', function () { flow.StrongModelId = this.value === '' ? null : Number(this.value); });
        var selectedStepId = null;

        function newStep(kind) {
            return {
                Id: 's' + Date.now().toString(36) + Math.random().toString(36).slice(2, 7),
                Kind: kind, Enabled: true, Label: '', TopK: 30, Threshold: 0.45,
                Preset: 'route', ModelSlot: 'fast', MaxRetries: 0, OnFail: 'Stop'
            };
        }

        // Selection is shared between the canvas and the step bar: clicking either side highlights
        // the matching item on the other and scrolls the bar to it.
        function selectStep(id) {
            selectedStepId = id;
            $canvasHost.find('.flow-node').each(function () {
                this.classList.toggle('selected', this.getAttribute('data-step-id') === id);
            });
            $steps.children().each(function () {
                this.classList.toggle('selected', this.getAttribute('data-step-id') === id);
            });
            var el = $steps.children('[data-step-id="' + id + '"]')[0];
            if (el) el.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
            var node = $canvasHost.find('.flow-node[data-step-id="' + id + '"]')[0];
            if (node && node.scrollIntoView) node.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'smooth' });
        }

        var $steps = $('<div class="flow-steps">');
        function renderSteps() {
            $steps.empty();
            flow.Steps.forEach(function (step, i) {
                step.__index = i;
                if (!step.Id) step.Id = 's' + i + Math.random().toString(36).slice(2, 7);
                $steps.append($('<div class="flow-step-wrap" data-step-id="' + step.Id + '">')
                    .on('click', function () { selectStep(step.Id); })
                    .append(flowStepCard(step, flow.Steps.length,
                        function (dir) {
                            var j = i + dir;
                            if (j < 0 || j >= flow.Steps.length) return;
                            var tmp = flow.Steps[i]; flow.Steps[i] = flow.Steps[j]; flow.Steps[j] = tmp;
                            renderSteps(); refreshCanvas();
                        },
                        function () { flow.Steps.splice(i, 1); renderSteps(); refreshCanvas(); },
                        function () {
                            var copy = JSON.parse(JSON.stringify(step));
                            copy.Id = 's' + Date.now().toString(36) + Math.random().toString(36).slice(2, 7);
                            flow.Steps.splice(i + 1, 0, copy);
                            renderSteps(); refreshCanvas();
                        })));
            });
            if (selectedStepId) selectStep(selectedStepId);
        }
        renderSteps();

        function refreshCanvas() {
            renderFlowCanvas(flow, $canvasHost, selectStep, flowSimIndex, selectedStepId, function () { renderSteps(); refreshCanvas(); });
        }
        flowCanvasRefresh = refreshCanvas;

        // Node toolbar: each chip is drag-and-droppable onto the canvas (drop position becomes the
        // node position) and also click-to-append for keyboard/quick use.
        var $toolbar = $('<div class="flow-toolbar">');
        FLOW_KINDS.forEach(function (k) {
            $toolbar.append($('<button type="button" class="flow-chip" draggable="true">')
                .css('background', FLOW_KIND_FILL[k[0]])
                .text('+ ' + k[1].split(' (')[0])
                .on('dragstart', function (ev) { ev.originalEvent.dataTransfer.setData('text/flow-kind', k[0]); })
                .on('click', function () {
                    var st = newStep(k[0]);
                    flow.Steps.push(st);
                    selectedStepId = st.Id;
                    renderSteps(); refreshCanvas();
                }));
        });
        $toolbar.append($('<span class="flow-toolbar-hint">').text('Drag a chip onto the canvas to place it, or click to append.'));
        $toolbar.append($('<button type="button" class="flow-sim-btn">▶ Simulate</button>').on('click', function () { openFlowSimulation(flow); }));

        var $canvasHost = $('<div class="flow-canvas-host">')
            .on('dragover', function (ev) { ev.originalEvent.preventDefault(); })
            .on('drop', function (ev) {
                var e = ev.originalEvent;
                e.preventDefault();
                var kind = e.dataTransfer.getData('text/flow-kind');
                if (!kind) return;
                var svg = $canvasHost.find('svg')[0];
                var rect = svg ? svg.getBoundingClientRect() : $canvasHost[0].getBoundingClientRect();
                var st = newStep(kind);
                st.__x = Math.max(0, e.clientX - rect.left - 40 - FLOW_NODE_W / 2);
                st.__y = Math.max(0, e.clientY - rect.top - (24 + flow.Steps.length * (FLOW_NODE_H + FLOW_NODE_GAP)) - FLOW_NODE_H / 2);
                flow.Steps.push(st);
                selectedStepId = st.Id;
                renderSteps(); refreshCanvas();
            });

        var $body = $('<div class="flow-editor">')
            .append($('<p class="muted">').text('Build the flow on the canvas: drag nodes from the toolbar, drag to arrange, click to select. The step bar on the right is the text-based view of the same graph — reorder, disable, duplicate, and set retries there. Verdict steps call the global decision model; code search calls the Code Vector Store MCP tool. Simulate walks the graph without calling any model.'))
            .append($('<div class="flow-models">')
                .append($('<div class="flow-field"><span>Flow name</span>').append($name))
                .append($('<div class="flow-field"><span>Fast model</span>').append($fast))
                .append($('<div class="flow-field"><span>Strong model</span>').append($strong)))
            .append($toolbar)
            .append($('<div class="flow-editor-layout">')
                .append($canvasHost)
                .append($('<aside class="flow-sidebar">')
                    .append($('<div class="flow-sidebar-head">').text('Step-by-step'))
                    .append($steps)));

        var actions = [{ label: 'Save', cls: 'primary', onClick: function () {
            var payload = { Name: $name.val().trim(), Definition: flow };
            var request = existing
                ? api('PUT', '/api/flows/' + existing.id, payload)
                : api('POST', '/api/flows', payload);
            request.then(function (saved) {
                toast('Flow saved.');
                closeModal();
                selectedFlowId = saved && saved.id ? saved.id : selectedFlowId;
                loadFlows();
            });
        } }];
        if (existing) {
            actions.push({ label: 'Duplicate', onClick: function () {
                api('POST', '/api/flows/' + existing.id + '/duplicate').then(function () {
                    toast('Flow duplicated.');
                    closeModal();
                    loadFlows();
                });
            } });
        }
        actions.push({ label: 'Close' });
        openModal(existing ? 'Edit flow — ' + existing.name : 'New flow', $body, actions, true);
    }

    // ── Flow canvas: graph view + lightweight simulation ─────────────────────
    // The canvas renders the same step list as an SVG graph: one node per step, arrows for the
    // execution order, and a curved loop edge with the retry counter wherever a step declares a
    // retry budget. Nodes drag freely; a click opens that step's editor. Simulate walks the graph
    // in the browser without touching any model — verdict steps pause for your input and the loop
    // counters follow the runner's rules (per-step limit AND the global cap).
    var FLOW_NODE_W = 230, FLOW_NODE_H = 58, FLOW_NODE_GAP = 46, FLOW_SIM_GLOBAL_CAP_DEFAULT = 3;
    var FLOW_KIND_FILL = { CodeSearch: '#dbeafe', Rerank: '#ede9fe', Decide: '#fef3c7', Generate: '#dcfce7', Verify: '#ffe4e6' };
    var flowSimIndex = -1;
    var flowCanvasRefresh = null;

    function flowNodeMeta(st) {
        var parts = [];
        if (st.Kind === 'CodeSearch') parts.push('topK ' + (st.TopK || 30));
        if (st.Kind === 'Rerank') parts.push('score ≥ ' + (st.Threshold != null ? st.Threshold : 0.45));
        if (st.Kind === 'Decide' || st.Kind === 'Verify') parts.push(st.Preset || 'route');
        if (st.Kind === 'Generate') parts.push(st.ModelSlot === 'strong' ? 'strong slot' : 'fast slot');
        if (st.Kind === 'Switch') parts.push((st.Choices || []).length + ' choices');
        if (st.Kind === 'Subflow') parts.push('subflow #' + (st.SubflowId || '?'));
        if ((st.MaxRetries || 0) > 0) parts.push('↻≤' + st.MaxRetries + ' ' + (st.OnFail || 'Stop'));
        return parts.join(' · ');
    }

    function renderFlowCanvas(flow, host, onEdit, simIndex, selectedId, onChange) {
        host.empty();
        var steps = flow.Steps || [];
        if (!steps.length) {
            host.append($('<p class="muted" style="padding:12px">').text('No steps yet — add some in the Steps view.'));
            return;
        }
        var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        svg.setAttribute('width', '660');
        svg.setAttribute('height', String(40 + steps.length * (FLOW_NODE_H + FLOW_NODE_GAP)));
        var defs = document.createElementNS('http://www.w3.org/2000/svg', 'defs');
        defs.innerHTML = '<marker id="flow-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M 0 0 L 10 5 L 0 10 z" fill="context-stroke"/></marker>';
        svg.appendChild(defs);

        function pos(i) {
            var st = steps[i];
            return { x: 40 + (st.__x || 0), y: 24 + i * (FLOW_NODE_H + FLOW_NODE_GAP) + (st.__y || 0) };
        }
        function el(name, attrs, text) {
            var n = document.createElementNS('http://www.w3.org/2000/svg', name);
            for (var k in attrs) n.setAttribute(k, attrs[k]);
            if (text != null) n.textContent = text;
            return n;
        }

        // Edges first so nodes paint on top.
        for (var i = 0; i < steps.length - 1; i++) {
            var a = pos(i), b = pos(i + 1);
            svg.appendChild(el('line', {
                x1: a.x + FLOW_NODE_W / 2, y1: a.y + FLOW_NODE_H,
                x2: b.x + FLOW_NODE_W / 2, y2: b.y - 2,
                'class': 'flow-edge', 'marker-end': 'url(#flow-arrow)',
                opacity: steps[i].Enabled === false || steps[i + 1].Enabled === false ? 0.35 : 1
            }));
        }
        // Loop edges: one per step with a retry budget, curving out the right side and back into
        // the node top, labelled with the counter limit.
        steps.forEach(function (st, idx) {
            if ((st.MaxRetries || 0) <= 0) return;
            var p = pos(idx);
            var x = p.x + FLOW_NODE_W, y = p.y;
            svg.appendChild(el('path', {
                d: 'M ' + x + ' ' + (y + FLOW_NODE_H / 2) +
                   ' C ' + (x + 52) + ' ' + (y + FLOW_NODE_H / 2) + ', ' + (x + 52) + ' ' + (y - 20) + ', ' + (x + FLOW_NODE_W / 2) + ' ' + (y - 20) +
                   ' L ' + (x + FLOW_NODE_W / 2 + 6) + ' ' + (y - 20),
                'class': 'flow-edge', 'marker-end': 'url(#flow-arrow)', 'stroke-dasharray': '4 3'
            }));
            svg.appendChild(el('text', { x: x + 8, y: y - 26, 'class': 'flow-edge-label' },
                '↻ retry ≤' + st.MaxRetries + (st.OnFail && st.OnFail !== 'Stop' ? ' then ' + st.OnFail : ' then stop')));
        });

        // Explicit links drawn from the ports: exit→entry is the Next successor, error→entry is
        // the ErrorTargetId jump. Clicking a link removes it.
        steps.forEach(function (st, idx) {
            function drawLink(targetId, cls, color) {
                var tIdx = -1;
                for (var t = 0; t < steps.length; t++) if (steps[t].Id === targetId) { tIdx = t; break; }
                if (tIdx < 0) return;
                var from = pos(idx), to = pos(tIdx);
                var x1 = from.x + FLOW_NODE_W / 2, y1 = from.y + FLOW_NODE_H;
                if (cls === 'err') { x1 = from.x + FLOW_NODE_W; y1 = from.y + FLOW_NODE_H / 2; }
                var x2 = to.x + FLOW_NODE_W / 2, y2 = to.y;
                var mid = (y1 + y2) / 2;
                var d = 'M ' + x1 + ' ' + y1 + ' C ' + x1 + ' ' + mid + ', ' + x2 + ' ' + mid + ', ' + x2 + ' ' + (y2 - 2);
                svg.appendChild(el('path', { d: d, 'class': 'flow-edge ' + cls, 'marker-end': 'url(#flow-arrow)', stroke: color || null }));
                var hit = el('path', { d: d, 'class': 'flow-edge-hit' });
                hit.appendChild(el('title', {}, 'Click to disconnect'));
                hit.addEventListener('click', function () {
                    if (cls === 'err') st.ErrorTargetId = null; else st.Next = null;
                    if (onChange) onChange();
                });
                svg.appendChild(hit);
            }
            if (st.Next) drawLink(st.Next, 'next');
            if (st.ErrorTargetId) drawLink(st.ErrorTargetId, 'err', '#d33');
        });

        steps.forEach(function (st, idx) {
            var p = pos(idx);
            var g = el('g', {
                'class': 'flow-node' + (simIndex === idx ? ' sim-current' : simIndex > idx ? ' sim-done' : '') + (selectedId && st.Id === selectedId ? ' selected' : ''),
                'data-step-id': st.Id || '',
                transform: 'translate(' + p.x + ',' + p.y + ')'
            });
            g.appendChild(el('rect', { width: FLOW_NODE_W, height: FLOW_NODE_H, rx: 8, fill: FLOW_KIND_FILL[st.Kind] || '#eee', stroke: st.Enabled === false ? '#bbb' : '#555', 'stroke-dasharray': st.Enabled === false ? '4 3' : null, opacity: st.Enabled === false ? 0.55 : 1 }));
            g.appendChild(el('text', { x: 10, y: 22, 'class': 'flow-node-title' }, (idx + 1) + '. ' + st.Kind + (st.Label ? ' — ' + st.Label : '')));
            g.appendChild(el('text', { x: 10, y: 42, 'class': 'flow-node-meta' }, flowNodeMeta(st)));

            // Ports: entry (top) and exit (bottom) on every node, plus an error exit on the
            // verdict nodes. Dragging from exit/error onto another node wires the link.
            function addPort(cx, cy, cls) {
                var c = el('circle', { cx: cx, cy: cy, r: 6, 'class': 'flow-port ' + cls });
                g.appendChild(c);
                return c;
            }
            addPort(FLOW_NODE_W / 2, 0, 'flow-port-entry');
            function startConnect(fromKind, sx, sy) {
                var temp = el('line', { 'class': 'flow-edge flow-edge-temp' });
                svg.appendChild(temp);
                function mv(e2) {
                    var r = svg.getBoundingClientRect();
                    temp.setAttribute('x1', sx); temp.setAttribute('y1', sy);
                    temp.setAttribute('x2', e2.clientX - r.left); temp.setAttribute('y2', e2.clientY - r.top);
                }
                function up(e2) {
                    window.removeEventListener('pointermove', mv);
                    window.removeEventListener('pointerup', up);
                    var t = document.elementFromPoint(e2.clientX, e2.clientY);
                    var target = t && t.closest ? t.closest('.flow-node') : null;
                    if (target) {
                        var tid = target.getAttribute('data-step-id');
                        if (fromKind === 'exit') st.Next = tid; else st.ErrorTargetId = tid;
                        if (onChange) onChange();
                    }
                    temp.remove();
                }
                window.addEventListener('pointermove', mv);
                window.addEventListener('pointerup', up);
            }
            var exitPort = addPort(FLOW_NODE_W / 2, FLOW_NODE_H, 'flow-port-exit');
            exitPort.addEventListener('pointerdown', function (ev) {
                ev.stopPropagation(); ev.preventDefault();
                startConnect('exit', FLOW_NODE_W / 2, FLOW_NODE_H);
            });
            if (st.Kind === 'Decide' || st.Kind === 'Verify' || st.Kind === 'Subflow') {
                var errPort = addPort(FLOW_NODE_W, FLOW_NODE_H / 2, 'flow-port-error');
                errPort.addEventListener('pointerdown', function (ev) {
                    ev.stopPropagation(); ev.preventDefault();
                    startConnect('err', FLOW_NODE_W, FLOW_NODE_H / 2);
                });
            }

            var dragged = false;
            g.addEventListener('pointerdown', function (ev) {
                dragged = false;
                var sx = ev.clientX, sy = ev.clientY, ox = st.__x || 0, oy = st.__y || 0;
                g.classList.add('dragging');
                function move(e2) {
                    st.__x = ox + (e2.clientX - sx); st.__y = oy + (e2.clientY - sy);
                    dragged = true;
                    g.setAttribute('transform', 'translate(' + (40 + st.__x) + ',' + (24 + idx * (FLOW_NODE_H + FLOW_NODE_GAP) + st.__y) + ')');
                }
                function up() {
                    window.removeEventListener('pointermove', move);
                    window.removeEventListener('pointerup', up);
                    g.classList.remove('dragging');
                    if (dragged) renderFlowCanvas(flow, host, onEdit, simIndex, selectedId);
                    else if (onEdit) onEdit(st.Id);
                }
                window.addEventListener('pointermove', move);
                window.addEventListener('pointerup', up);
                ev.preventDefault();
            });
            svg.appendChild(g);
        });
        host.append(svg);
    }

    function openFlowSimulation(flow) {
        var $log = $('<div class="flow-sim-log">');
        var $verdict = $('<div class="flow-sim-controls">');
        var $cap = $('<input type="number" min="0" max="20" style="width:60px">').val(FLOW_SIM_GLOBAL_CAP_DEFAULT);
        function line(s) { $log.append(document.createTextNode(s + '\n')); $log[0].scrollTop = $log[0].scrollHeight; }
        function highlight(i) { flowSimIndex = i; if (flowCanvasRefresh) flowCanvasRefresh(); }
        function ask(buttons, done) {
            $verdict.empty();
            buttons.forEach(function (b) {
                $verdict.append($('<button type="button">').text(b).on('click', function () { $verdict.empty(); done(b); }));
            });
        }
        function run() {
            $log.empty(); $verdict.empty();
            var slot = 'fast', chunks = 0, totalRetries = 0;
            var steps = (flow.Steps || []).filter(function (s) { return s.Enabled !== false; });
            var i = 0;
            function next() {
                if (i >= steps.length) { line('— simulation complete —'); highlight(-1); return; }
                var st = steps[i];
                highlight(i);
                line('▸ ' + (i + 1) + '. ' + st.Kind + (st.Label ? ' (' + st.Label + ')' : ''));
                if (st.Kind === 'CodeSearch') { chunks = st.TopK || 30; line('   search=' + chunks + ';'); i++; next(); }
                else if (st.Kind === 'Rerank') { var kept = Math.max(0, Math.round(chunks * 0.6)); line('   gate1=' + kept + '/' + chunks + ';'); chunks = kept; i++; next(); }
                else if (st.Kind === 'Decide') {
                    ask(['ROUTE_FAST', 'ROUTE_STRONG'], function (v) {
                        var strong = v.indexOf('STRONG') >= 0 || v.indexOf('EXPAND') >= 0;
                        slot = strong ? 'strong' : 'fast';
                        line('   gate2=' + v + ' → ' + slot + ';'); i++; next();
                    });
                }
                else if (st.Kind === 'Generate') { line('   gen=' + slot + ' (draft buffered);'); i++; next(); }
                else if (st.Kind === 'Verify') {
                    ask(['PASS', 'FAIL'], function (v) {
                        line('   gate3=' + v + ';');
                        if (v !== 'PASS') {
                            var attempts = 0;
                            (function loop() {
                                var cap = $cap.val() | 0;
                                if (attempts < (st.MaxRetries || 0) && totalRetries < cap) {
                                    attempts++; totalRetries++;
                                    var rs = st.RetryModelSlots && attempts - 1 < st.RetryModelSlots.length ? st.RetryModelSlots[attempts - 1] : slot;
                                    line('   retry' + attempts + '=' + rs + ' (step counter ' + attempts + '/' + (st.MaxRetries || 0) + ', global ' + totalRetries + '/' + cap + ');');
                                    setTimeout(loop, 120);
                                } else { i++; next(); }
                            })();
                        } else { i++; next(); }
                    });
                }
                else { i++; next(); }
            }
            next();
        }
        var $controls = $('<div class="flow-sim-controls">')
            .append($('<span>').text('Global retry cap:')).append($cap)
            .append($('<button type="button" class="primary">Restart</button>').on('click', run));
        openModal('Simulate flow — ' + (flow.Name || 'untitled'),
            $('<div style="display:flex;flex-direction:column;gap:8px">')
                .append($('<p class="muted">').text('Walks the graph without calling any model. Verdict steps pause for your input; loop counters follow the runner: per-step limit AND the global cap. The canvas (if open) highlights the path.'))
                .append($controls).append($log).append($verdict),
            [{ label: 'Close' }], true);
        run();
    }

    // A focused change to one mapping: the PATCH endpoint overlays only the fields sent, so a
    // toggle cannot clobber a concurrent edit the way a full PUT resubmitting stale fields would.
    function patchMapping(m, fields, doneMessage) {
        return api('PATCH', '/api/mappings/' + m.id, fields).then(function () {
            if (doneMessage) toast(doneMessage);
            loadMappings();
        });
    }

    function toggleMappingAutoManaged(m) {
        // Mirrors the Windows grid: an operator toggle outranks discovery's bookkeeping, so stale
        // "missing" / "disabled by discovery" markers are dropped along with the flag.
        var turningOn = !m.autoManaged;
        patchMapping(m, {
            autoManaged: turningOn,
            autoMissingSinceUtc: null,
            autoDisabledUtc: null,
            autoDisabledReason: null
        }, turningOn ? 'Auto-management enabled for this model.' : 'Auto-management disabled for this model.');
    }

    // Right-click menu for a model row, mirroring the Windows Models grid menu: the Enabled,
    // Hidden, and Auto-Managed toggles, the instruction-set picker, and a copy of the row.
    // Right-clicking selects the row first, so every command operates on the row under the cursor.
    function openMappingContextMenu(event, m, $row) {
        if (!m) return;
        var items = [];
        if (can('ManageModels')) {
            items.push({ label: 'Enabled', checked: m.isEnabled, action: function () {
                patchMapping(m, { isEnabled: !m.isEnabled }, m.isEnabled ? 'Model disabled.' : 'Model enabled.');
            } });
            items.push({ label: 'Hidden', checked: m.hidden, action: function () {
                patchMapping(m, { hidden: !m.hidden }, m.hidden ? 'Model shown in listings.' : 'Model hidden from listings.');
            } });
            items.push({ label: 'Auto-Managed', checked: m.autoManaged, action: function () { toggleMappingAutoManaged(m); } });
            items.push({ label: 'Instruction Set', sub: true, action: function ($sub) { fillStoredPromptSubmenu($sub, m); } });
            items.push({ separator: true });
        }
        items.push({ label: 'Copy', action: function () { copyTableRow($row, 'Model row copied to clipboard.'); } });
        showContextMenu(event, items);
    }

    // Fetched when the sub-list is expanded so the picker never shows a stale set list; the
    // check marks mirror the Windows submenu, including its case-insensitive name compare.
    function fillStoredPromptSubmenu($sub, m) {
        $sub.text('Loading\u2026');
        api('GET', '/api/stored-prompts', undefined, { silent: true }).then(function (list) {
            $sub.empty();
            var current = String(m.storedPromptName || '').toLowerCase();
            var none = $('<button type="button" role="menuitem">')
                .append($('<span class="ctx-check">').text(current ? '' : '\u2713'))
                .append(document.createTextNode('(None)'));
            none.on('click', function (ev) {
                ev.stopPropagation();
                hideContextMenu();
                patchMapping(m, { storedPromptName: null }, 'Instruction set removed from the model.');
            });
            $sub.append(none);
            (list || []).filter(function (s) { return s.name; })
                .sort(function (a, b) { return a.name.toLowerCase() < b.name.toLowerCase() ? -1 : 1; })
                .forEach(function (s) {
                    var checked = current === s.name.toLowerCase();
                    var $item = $('<button type="button" role="menuitem">')
                        .append($('<span class="ctx-check">').text(checked ? '\u2713' : ''))
                        .append(document.createTextNode(s.name));
                    $item.on('click', function (ev) {
                        ev.stopPropagation();
                        hideContextMenu();
                        patchMapping(m, { storedPromptName: s.name }, 'Instruction set "' + s.name + '" applied to the model.');
                    });
                    $sub.append($item);
                });
        }).catch(function () { $sub.text('Could not load stored prompts.'); });
    }

    // Enum shapes as the API serializes them (numbers), mirroring the Windows editor's combos.
    var SAMPLING_PRIORITIES = [[0, 'Client app wins'], [1, 'Proxy value wins'], [2, 'Omit (provider default)']];
    var THINKING_MODES = [
        [0, 'Leave inline'],
        [1, 'Extract <think> tags to reasoning_content'],
        [2, 'Strip thinking from output'],
        [3, 'Qwen [Thinking]/[Answer] markers']
    ];
    var AUTO_COMPACT_PATH_OPTIONS = [
        [0, 'None'],
        [1, 'Ollama /api/chat'],
        [2, 'OpenAI /v1/chat/completions'],
        [3, 'Both Ollama and OpenAI'],
        [4, 'All proxy-handled paths']
    ];
    var REASONING_EFFORT_FORMATS = [
        [1, 'Legacy reasoning_effort'],
        [2, 'Modern reasoning object'],
        [4, 'Qwen Cloud extra_body'],
        [8, 'chat_template_kwargs']
    ];

    function mappingDialog(existing) {
        // Read-only model roles get the table but not the editor.
        if (!can('ManageModels')) return;
        var base = existing ? JSON.parse(JSON.stringify(existing)) : {};
        var $body = $('<div class="mapping-dialog">');

        // The modal is wider than the Windows dialog, so fields flow in a two-column grid inside
        // named sections instead of one long single column.
        function section(title) {
            var $grid = $('<div class="field-grid cols-2">');
            $body.append($('<fieldset class="group">').append($('<legend>').text(title)).append($grid));
            return $grid;
        }
        function field($grid, label, $input, hint) {
            var $f = $('<div class="field">').append($('<label>').text(label)).append($input);
            if (hint) $f.append($('<span class="hint">').text(hint));
            $grid.append($f);
            return $input;
        }
        function boolField($grid, label, value, dflt, hint) {
            var checked = value === undefined || value === null ? !!dflt : !!value;
            return field($grid, label, $('<input type="checkbox">').prop('checked', checked), hint);
        }
        function selectField($grid, label, options, value, dflt, hint) {
            var $sel = $('<select>');
            options.forEach(function (pair) { $('<option>').val(pair[0]).text(pair[1]).appendTo($sel); });
            $sel.val(String(value === undefined || value === null ? dflt : value));
            return field($grid, label, $sel, hint);
        }
        function numField($grid, label, value, dflt, attrs, hint) {
            var $input = $('<input type="number">').val(value === undefined || value === null ? dflt : value);
            if (attrs) $input.attr(attrs);
            return field($grid, label, $input, hint);
        }
        function listToText(list) { return (list || []).join(', '); }
        function textToList(text) {
            return String(text || '').split(',').map(function (s) { return s.trim(); }).filter(function (s) { return s; });
        }

        // ── Identity and routing ──
        var $identity = section('Identity and routing');
        // Entry type first: a Flow-backed mapping is listed and called like a model but runs a
        // step graph, so the modal shows the flow picker only for that type.
        var $entryType = selectField($identity, 'Entry type', [['model', 'Model (single upstream)'], ['flow', 'Flow (step graph)']],
            base.modelType === 'Decision' ? 'flow' : 'model', 'model',
            'Flows appear in the model list like any model and run their graph when called.');
        var $proxyName = field($identity, 'Proxy name (client-facing)', $('<input type="text">').val(base.OllamaName || ''), 'The name clients use, e.g. "llama3". Auto-management tracks the upstream model name, not this one.');
        var $modelName = field($identity, 'Upstream model name', $('<input type="text" list="upstream-model-names">').val(base.LlamaCppName || ''), 'The model requested from the upstream server. This is what auto-management sees and updates against.');
        var $url = field($identity, 'Upstream URL', $('<input type="text" list="upstream-urls">').val(base.upstreamUrl || ''), 'e.g. http://192.168.1.10:8080. Suggestions are the URLs other already-registered models point at.');
        var $type = selectField($identity, 'Upstream type', UPSTREAM_TYPES, base.upstreamType, 1);
        var MODEL_TYPES = [['Llm', 'LLM (chat)'], ['Embedding', 'Embedding'], ['Decision', 'Decision flow'], ['Image', 'Image gen'], ['Video', 'Video gen'], ['Vision', 'Vision']];
        var $modelType = selectField($identity, 'Model type', MODEL_TYPES, base.modelType, 'Llm',
            'What kind of upstream this is. Decision runs the named flow picked below.');
        var $flow = $('<select>');
        function fillFlowOptions() {
            $flow.empty().append($('<option>').val('').text('(none)'));
            flowCache.forEach(function (f) { $flow.append($('<option>').val(f.id).text(f.name)); });
            $flow.val(base.flowId == null ? '' : String(base.flowId));
        }
        fillFlowOptions();
        if (!flowCache.length) api('GET', '/api/flows').then(function (flows) { flowCache = flows || []; fillFlowOptions(); });
        var $flowField = $flow.closest('.field');
        function applyEntryType() {
            var isFlow = $entryType.val() === 'flow';
            $flowField.toggle(isFlow);
            if (isFlow) $modelType.val('Decision');
        }
        $entryType.on('change', applyEntryType);
        applyEntryType();
        field($identity, 'Decision flow', $flow, 'Named flow graph this mapping runs when it is a Flow entry.');
        var $credential = field($identity, 'Credential name', $('<input type="text" list="credential-names">').val(base.credentialName || ''), 'Optional stored credential used as the bearer key.');
        var $timeout = numField($identity, 'Upstream timeout (seconds)', base.upstreamTimeoutSeconds, 300, { min: 1 });
        var $connectRetries = numField($identity, 'Connect retries', base.upstreamConnectRetries, 2, { min: 0, max: 5 }, 'Extra attempts when the upstream refuses the connection (server restarting). 0 disables.');
        var $connectBackoff = numField($identity, 'Connect retry backoff (ms)', base.upstreamConnectRetryBackoffMs, 1000, { min: 100 }, 'Base delay between connect retries; doubles each attempt (1s, 2s, 4s...).');

        // Fetch models / Model info, mirroring the Windows dialog buttons. Both probe the upstream
        // through the API so the credential's secret never reaches the browser.
        var $probeRow = $('<div class="field span-2">').append($('<label>').text('Upstream probes'));
        var $probeActions = $('<div class="actions">');
        var $fetchBtn = $('<button type="button">').text('Fetch models').on('click', fetchUpstreamModels);
        var $infoBtn = $('<button type="button">').text('Model info').on('click', fetchModelInfo);
        $probeActions.append($fetchBtn).append($infoBtn);
        $probeRow.append($probeActions).append($('<span class="hint">')
            .text('Fetch models fills the model-name suggestions; Model info shows the upstream metadata JSON. Both use the URL and credential above.'));
        $identity.append($probeRow);
        // Fetched models are also shown as clickable chips. The model-name datalist filters its
        // options by whatever text is already in the input, so a name left over from a previous
        // edit can hide the entire fetched list and make "Fetch models" look broken; the chips keep
        // every fetched model visible and one click away regardless of what is typed.
        var $fetchedModels = $('<div class="field span-2 fetched-models hidden">')
            .append($('<label>').text('Fetched from upstream — click to use'));
        var $fetchedChips = $('<div class="chips">');
        $fetchedModels.append($fetchedChips);
        $identity.append($fetchedModels);
        var $modelInfo = $('<details class="span-2 model-info">').append($('<summary>').text('Model info (last fetch)')).append($('<pre>'));
        $identity.append($('<div class="field span-2">').append($modelInfo));

        // ── Availability ──
        var $availability = section('Availability');
        var $enabled = boolField($availability, 'Enabled', base.isEnabled, true);
        var $hidden = boolField($availability, 'Hidden from model lists', base.hidden, false, 'Hidden models are not listed to clients asking for /api/tags or /v1/models.');
        var $autoManaged = boolField($availability, 'Auto-managed by upstream', base.autoManaged, false,
            'Takes this model out of service once it has been absent from its upstream, or unreachable, for the grace period. Models are only ever registered through the API or this editor — the watcher never adds models and never switches one back on; saving here clears any watcher-applied disable.');
        if (base.autoDisabledReason) {
            $availability.append($('<p class="hint span-2">').text('Auto-management disabled this model: ' + base.autoDisabledReason));
        }

        // ── Request shaping ──
        var $shaping = section('Request shaping');
        // A dropdown with an explicit "None" entry (like the Windows dialog) instead of a blank
        // text box, so "no instruction set" reads as a deliberate choice rather than a GUI fail.
        var $instructionSet = selectField($shaping, 'Stored prompt', [['', 'None']], base.storedPromptName, '', 'Optional named stored prompt prepended to this model\'s requests.');

        // Capability table mirroring the Windows dialog: Auto-Detect / Set Defaults / Add /
        // Remove over a small Capability + Enabled grid, instead of a comma-separated text box.
        var CAPABILITY_TOKENS = ['text', 'chat', 'reasoning', 'vision', 'audio', 'function_calling', 'embeddings', 'code', 'image_generation'];
        var CAPABILITY_DEFAULTS = ['text', 'chat', 'function_calling'];
        var CAP_STATUS_DEFAULT = 'Auto-Detect from the model, Add a known capability from the dropdown, or type a custom one. Tick Enabled to advertise it.';

        var $capField = $('<div class="field span-2">').append($('<label>').text('Capabilities'));
        var $capStatus = $('<span class="hint cap-status">').text(CAP_STATUS_DEFAULT);
        var $capDetectBtn = $('<button type="button">').text('Auto-Detect');
        var $capDefaultsBtn = $('<button type="button">').text('Set Defaults');
        var $capAddBtn = $('<button type="button">').text('Add');
        var $capRemoveBtn = $('<button type="button">').text('Remove');
        var $capToolbar = $('<div class="cap-toolbar">').append($capDetectBtn).append($capDefaultsBtn).append($capAddBtn).append($capRemoveBtn).append($capStatus);
        var $capTable = $('<table class="cap-table"><thead><tr><th>Capability</th><th class="cap-enabled-col">Enabled</th></tr></thead><tbody></tbody></table>');
        var $capBody = $capTable.find('tbody');
        $capField.append($capToolbar).append($capTable)
            .append($('<span class="hint">').text('Capability tokens advertised for this model. Only ticked rows are saved.'));
        $shaping.append($capField);

        function setCapStatus(text, isError) {
            $capStatus.text(text || CAP_STATUS_DEFAULT).toggleClass('error', !!isError);
        }
        function capAddRow(token, enabled) {
            var $input = $('<input type="text" list="capability-tokens">').val(token || '');
            var $cb = $('<input type="checkbox">').prop('checked', enabled !== false);
            var $row = $('<tr>').append($('<td>').append($input)).append($('<td class="cap-enabled-col">').append($cb));
            $row.on('click', function () {
                $capBody.children('tr').removeClass('selected');
                $row.addClass('selected');
            });
            $capBody.append($row);
            return $row;
        }
        function capSetRows(tokens) {
            $capBody.empty();
            (tokens || []).forEach(function (t) { capAddRow(t, true); });
        }
        function capCollect() {
            var tokens = [];
            $capBody.children('tr').each(function () {
                var $row = $(this);
                if (!$row.find('input[type="checkbox"]').prop('checked')) return;
                var token = $row.find('input[type="text"]').val().trim();
                if (token) tokens.push(token);
            });
            return tokens;
        }
        // Mirrors ModelCapabilities.Normalize: known tokens first in canonical order (canonical
        // casing), then custom tokens in row order, deduped case-insensitively.
        function capNormalize(tokens) {
            var seen = {};
            var ordered = [];
            CAPABILITY_TOKENS.forEach(function (canonical) {
                var key = canonical.toLowerCase();
                tokens.forEach(function (t) {
                    if (!seen[key] && t.toLowerCase() === key) { seen[key] = true; ordered.push(canonical); }
                });
            });
            tokens.forEach(function (t) {
                var key = t.toLowerCase();
                if (!seen[key]) { seen[key] = true; ordered.push(t); }
            });
            return ordered;
        }

        $capDetectBtn.on('click', function () {
            if (!$url.val().trim()) { modalError('Upstream URL is required to auto-detect capabilities.'); return; }
            if (!$modelName.val().trim()) { modalError('Select a model first — use "Fetch models" to list what the upstream serves, or type the model name.'); return; }
            $capDetectBtn.prop('disabled', true);
            setCapStatus('Detecting capabilities…');
            api('POST', '/api/mappings/detect-capabilities', probeBody($modelName.val().trim()))
                .then(function (res) {
                    capSetRows(res.capabilities || []);
                    setCapStatus(res.summary || '');
                })
                .catch(function (err) { setCapStatus('Error: ' + err.message, true); })
                .then(function () { $capDetectBtn.prop('disabled', false); });
        });
        $capDefaultsBtn.on('click', function () {
            capSetRows(CAPABILITY_DEFAULTS);
            setCapStatus('Set defaults: ' + CAPABILITY_DEFAULTS.join(', ') + '.');
        });
        $capAddBtn.on('click', function () { capAddRow('', true); });
        $capRemoveBtn.on('click', function () {
            var $selected = $capBody.children('tr.selected');
            if ($selected.length) $selected.remove();
            else $capBody.children('tr').last().remove();
        });

        (base.capabilities || []).forEach(function (t) { capAddRow(t, true); });
        var $enableApiTranslation = boolField($shaping, 'Enable API translation', base.enableApiTranslation, true, 'Translate between client wire formats (OpenAI ↔ Ollama ↔ Anthropic) and the upstream.');
        var $forwardClientAuthorization = boolField($shaping, 'Forward client authorization', base.forwardClientAuthorization, false, 'Relay the caller\'s own Authorization header upstream. A stored credential on this mapping still wins; check this to chain an upstream (e.g. another proxy) that authenticates the caller\'s own key.');
        var $enableCopilotCompatibility = boolField($shaping, 'Copilot compatibility', base.enableCopilotCompatibility, true, 'Apply GitHub Copilot-specific request compatibility fixes.');
        var $enableIncludeUsage = boolField($shaping, 'Inject include_usage', base.enableIncludeUsage, false, 'Add stream_options.include_usage:true to the upstream request so it reports real token counts. The global setting on the Settings tab enables this for every model.');

        // ── Thinking and reasoning ──
        var $thinking = section('Thinking and reasoning');
        var $enableThinkingCompatibility = boolField($thinking, 'Thinking compatibility', base.enableThinkingCompatibility, true, 'Advertise thinking/reasoning support in stub responses.');
        var $thinkingMode = selectField($thinking, 'Thinking mode', THINKING_MODES, base.thinkingMode, 0, 'How upstream reasoning text is transformed before it reaches the client.');
        var $reasoningEffortPriority = selectField($thinking, 'Reasoning effort priority', SAMPLING_PRIORITIES, base.reasoningEffortPriority, 0);
        var $reasoningEffortValues = field($thinking, 'Allowed effort values (comma-separated)', $('<input type="text">').val(listToText(base.reasoningEffortValues)), 'Values this model supports, in priority order (highest first). Client values outside the list are clamped to the nearest allowed value.');
        // The selected value is editable — the datalist offers the allowed values as suggestions, so a
        // stored value not in the list survives. Mirrors the Windows combo's editable DropDown style.
        var $effortSuggest = $('<datalist>').attr('id', 'reasoning-effort-suggestions');
        var $reasoningEffort = field($thinking, 'Selected effort value',
            $('<input type="text" list="reasoning-effort-suggestions">').val(base.reasoningEffort || ''),
            'The reasoning_effort sent upstream when priority is "Proxy value wins". Leave empty to send nothing.');
        $reasoningEffort.after($effortSuggest);
        function populateEffortSuggestions() {
            var seen = {};
            $effortSuggest.empty();
            textToList($reasoningEffortValues.val()).forEach(function (v) {
                var k = v.toLowerCase();
                if (seen[k]) return;
                seen[k] = true;
                $('<option>').val(v).appendTo($effortSuggest);
            });
        }
        populateEffortSuggestions();
        $reasoningEffortValues.on('input', populateEffortSuggestions);
        var formatValue = base.reasoningEffortFormat === undefined || base.reasoningEffortFormat === null ? 1 : base.reasoningEffortFormat;
        var $formatBox = $('<div class="check-row">');
        var $formatChecks = REASONING_EFFORT_FORMATS.map(function (pair) {
            var $cb = $('<input type="checkbox">').val(pair[0]).prop('checked', !!(formatValue & pair[0]));
            $formatBox.append($('<label>').append($cb).append($('<span>').text(pair[1])));
            return $cb;
        });
        field($thinking, 'Reasoning effort wire formats', $formatBox, 'How an injected effort value is written into the upstream request; providers disagree on the shape.');
        // Only "Proxy value wins" injects an effort value, so the values box, the selected value, and
        // the wire formats are editable only then (matching the Windows dialog).
        function updateReasoningEffortStates() {
            var enabled = $reasoningEffortPriority.val() === '1';
            $reasoningEffortValues.prop('disabled', !enabled);
            $reasoningEffort.prop('disabled', !enabled);
            $formatChecks.forEach(function ($cb) { $cb.prop('disabled', !enabled); });
        }
        $reasoningEffortPriority.on('change', updateReasoningEffortStates);
        updateReasoningEffortStates();

        // ── Sampling ──
        var $sampling = section('Sampling');
        var $temperature = numField($sampling, 'Temperature', base.temperature, 0.7, { step: '0.05', min: 0 });
        var $temperaturePriority = selectField($sampling, 'Temperature priority', SAMPLING_PRIORITIES, base.temperaturePriority, 0);
        var $repeatPenalty = numField($sampling, 'Repeat penalty', base.repeatPenalty, 1.0, { step: '0.05', min: 0 });
        var $repeatPenaltyPriority = selectField($sampling, 'Repeat penalty priority', SAMPLING_PRIORITIES, base.repeatPenaltyPriority, 0);

        // ── Anthropic upstream ──
        var $anthropic = section('Anthropic upstream');
        var $anthropicMaxTokens = numField($anthropic, 'Max tokens', base.anthropicMaxTokens, 4096, { min: 1 }, 'Anthropic requires max_tokens on every request; this is the value sent when the client omits it.');
        var $anthropicApiVersion = field($anthropic, 'API version', $('<input type="text">').val(base.anthropicApiVersion === undefined ? '2023-06-01' : (base.anthropicApiVersion || '')), 'anthropic-version header sent to the upstream.');

        // ── Context and compaction ──
        var $context = section('Context and compaction');
        var $contextWindow = numField($context, 'Context window (tokens)', base.contextWindowTokens, 0, { min: 0 }, '0 uses the default (131072). Fetch models / Model info can fill this from the upstream.');
        var $overflowPercent = numField($context, 'Proactive overflow (%)', base.proactiveOverflowPercent, 0, { min: 0, max: 100 }, 'Percent of the context window that triggers proactive compaction. 0 disables the percent trigger.');
        var $overflowTokens = numField($context, 'Proactive overflow (tokens)', base.proactiveOverflowTokens, 0, { min: 0 }, 'Absolute headroom that triggers proactive compaction. 0 disables the token trigger.');
        var $autoCompactPaths = selectField($context, 'Auto-compact paths', AUTO_COMPACT_PATH_OPTIONS, base.autoCompactPaths, 0, 'Which request paths participate in automatic context compaction.');
        var $redirectManualCompaction = boolField($context, 'Redirect manual compaction', base.redirectManualCompaction, false, 'Route client-requested compaction through the proxy\'s own summarizer.');
        var $summarize = $('<select>').append($('<option>').val('').text('(none)'));
        mappingCache.forEach(function (m) {
            if (existing && m.id === existing.id) return;
            $('<option>').val(m.id).text(m.OllamaName || ('#' + m.id)).appendTo($summarize);
        });
        if (base.contextSummarizeModelId) $summarize.val(String(base.contextSummarizeModelId));
        field($context, 'Compaction summarizer model', $summarize, 'Model used to summarize context when compaction runs.');

        // ── Streaming and health ──
        var $streaming = section('Streaming and health');
        var $sseKeepAlive = boolField($streaming, 'SSE keep-alive', base.enableSseKeepAlive, true, 'Send keep-alive comments on streaming responses so idle proxies do not drop them.');
        var $heartbeats = boolField($streaming, 'Liveness heartbeats', base.enableHeartbeats, true, 'Periodically probe the upstream so auto-management knows when it goes away.');

        // ── Privacy ──
        var $privacy = section('Privacy');
        var $redactRequest = boolField($privacy, 'Redact request bodies', base.redactRequestBodies, true);
        var $redactResponse = boolField($privacy, 'Redact response bodies', base.redactResponseBodies, true);
        var $redactFields = boolField($privacy, 'Redact sensitive JSON fields', base.redactSensitiveJsonFields, true, 'Strip keys like authorization and api_key from captured bodies.');

        var $advanced = $('<textarea rows="12">').val(JSON.stringify(base, null, 2));
        $body.append($('<details>').append($('<summary>').text('All settings (JSON) — advanced fields preserved on save')).append($advanced));
        $body.append($('<datalist id="credential-names">'));
        $body.append($('<datalist id="upstream-model-names">'));
        // The Windows dialog offers the URLs already used by the other mappings. Same idea here: a
        // second model on the same server is the common case, and typing an IP again invites a typo.
        var $upstreamUrlList = $('<datalist id="upstream-urls">');
        var seenUrls = {};
        mappingCache.forEach(function (m) {
            if (existing && m.id === existing.id) return;
            var u = m.upstreamUrl;
            if (!u || seenUrls[u]) return;
            seenUrls[u] = true;
            $('<option>').val(u).appendTo($upstreamUrlList);
        });
        $body.append($upstreamUrlList);
        var $capTokenList = $('<datalist id="capability-tokens">');
        CAPABILITY_TOKENS.forEach(function (t) { $('<option>').val(t).appendTo($capTokenList); });
        $body.append($capTokenList);
        api('GET', '/api/credentials', undefined, { silent: true }).then(function (creds) {
            (creds || []).forEach(function (c) { $('<option>').val(c.name).appendTo('#credential-names'); });
        }).catch(function () { /* datalist is a convenience only */ });
        api('GET', '/api/settings', undefined, { silent: true }).then(function (settings) {
            ((settings && settings.storedPrompts) || []).forEach(function (set) {
                var exists = $instructionSet.children('option').filter(function () { return this.value === set.name; }).length > 0;
                if (!exists) $('<option>').val(set.name).text(set.name).appendTo($instructionSet);
            });
            // Re-apply the stored name now that the options exist. A name that is no longer in
            // the settings falls back to None, exactly like the Windows dialog's dropdown.
            $instructionSet.val(base.storedPromptName || '');
        }).catch(function () { /* the dropdown keeps just None */ });

        function probeBody(modelId) {
            return {
                upstreamUrl: $url.val().trim(),
                credentialName: $credential.val().trim() || null,
                modelId: modelId || null
            };
        }

        function applyContextWindow(contextWindow) {
            // Same convenience as the Windows dialog: only fill a window the operator left blank.
            if (contextWindow && !(parseInt($contextWindow.val(), 10) > 0)) $contextWindow.val(contextWindow);
        }

        function fetchUpstreamModels() {
            if (!$url.val().trim()) { modalError('Upstream URL is required to fetch models.'); return; }
            $fetchBtn.prop('disabled', true);
            api('POST', '/api/mappings/fetch-models', probeBody())
                .then(function (res) {
                    var models = (res && res.models) || [];
                    if (!models.length) {
                        modalError('Upstream returned no models (HTTP ' + ((res && res.statusCode) || '?') + ')' +
                            ((res && res.errorMessage) ? ': ' + res.errorMessage : '') + '.');
                        return;
                    }
                    var $list = $('#upstream-model-names').empty();
                    models.forEach(function (m) { $('<option>').val(m).appendTo($list); });
                    // Mirror the Windows dialog: keep the typed name when the upstream serves it,
                    // otherwise select the first fetched model so "Model info" works right away.
                    var current = $modelName.val().trim();
                    if (!current || models.indexOf(current) === -1) $modelName.val(models[0]);
                    // Show the fetched list as clickable chips (the datalist alone is filtered by
                    // the input's current text, which can hide every option).
                    $fetchedChips.empty();
                    models.forEach(function (m) {
                        $('<button type="button" class="chip">').text(m).on('click', function () {
                            $modelName.val(m);
                        }).appendTo($fetchedChips);
                    });
                    $fetchedModels.removeClass('hidden');
                    applyContextWindow(res.contextWindow);
                    toast(models.length + ' model' + (models.length === 1 ? '' : 's') + ' fetched — click one below the buttons or pick from the model-name suggestions.');
                })
                .catch(function (err) { modalError(err.message); })
                .then(function () { $fetchBtn.prop('disabled', false); });
        }

        function fetchModelInfo() {
            if (!$url.val().trim()) { modalError('Upstream URL is required.'); return; }
            if (!$modelName.val().trim()) { modalError('Select a model first — use "Fetch models" to list what the upstream serves, or type the model name.'); return; }
            $infoBtn.prop('disabled', true);
            api('POST', '/api/mappings/model-info', probeBody($modelName.val().trim()))
                .then(function (res) {
                    var text = prettyJson(res.body);
                    // An empty body with no status means the probe never reached the upstream
                    // (unreachable host or timeout); say so instead of showing a bare "HTTP 0".
                    if (!text && !res.statusCode) text = 'Upstream unreachable or timed out — check the URL and that the server is running.';
                    $modelInfo.find('pre').text(text + '\n\nHTTP ' + res.statusCode);
                    $modelInfo.prop('open', true);
                    applyContextWindow(res.contextWindow);
                })
                .catch(function (err) { modalError(err.message); })
                .then(function () { $infoBtn.prop('disabled', false); });
        }

        function intOr($input, dflt) {
            var n = parseInt($input.val(), 10);
            return isNaN(n) ? dflt : n;
        }
        function floatOr($input, dflt) {
            var n = parseFloat($input.val());
            return isNaN(n) ? dflt : n;
        }

        function save() {
            var merged;
            try { merged = JSON.parse($advanced.val() || '{}'); }
            catch (e) { modalError('Advanced JSON is invalid: ' + e.message); return; }
            if (!merged || typeof merged !== 'object' || Array.isArray(merged)) { modalError('Advanced JSON must be an object.'); return; }

            merged.OllamaName = $proxyName.val().trim();
            merged.LlamaCppName = $modelName.val().trim();
            merged.upstreamUrl = $url.val().trim();
            merged.upstreamType = parseInt($type.val(), 10);
            merged.credentialName = $credential.val().trim() || null;
            merged.upstreamTimeoutSeconds = intOr($timeout, 300);
            merged.upstreamConnectRetries = intOr($connectRetries, 2);
            merged.upstreamConnectRetryBackoffMs = intOr($connectBackoff, 1000);
            merged.isEnabled = $enabled.prop('checked');
            merged.hidden = $hidden.prop('checked');
            merged.autoManaged = $autoManaged.prop('checked');

            merged.storedPromptName = $instructionSet.val() || null;
            merged.modelType = $modelType.val();
            merged.flowId = $flow.val() === '' ? null : parseInt($flow.val(), 10);
            merged.capabilities = capNormalize(capCollect());
            merged.enableApiTranslation = $enableApiTranslation.prop('checked');
            merged.forwardClientAuthorization = $forwardClientAuthorization.prop('checked');
            merged.enableCopilotCompatibility = $enableCopilotCompatibility.prop('checked');
            merged.enableIncludeUsage = $enableIncludeUsage.prop('checked');

            merged.enableThinkingCompatibility = $enableThinkingCompatibility.prop('checked');
            merged.thinkingMode = parseInt($thinkingMode.val(), 10);
            merged.reasoningEffort = $reasoningEffort.val().trim() || null;
            merged.reasoningEffortPriority = parseInt($reasoningEffortPriority.val(), 10);
            merged.reasoningEffortValues = textToList($reasoningEffortValues.val());
            merged.reasoningEffortFormat = $formatChecks.reduce(function (acc, $cb) {
                return $cb.prop('checked') ? acc | parseInt($cb.val(), 10) : acc;
            }, 0);

            merged.temperature = floatOr($temperature, 0.7);
            merged.temperaturePriority = parseInt($temperaturePriority.val(), 10);
            merged.repeatPenalty = floatOr($repeatPenalty, 1.0);
            merged.repeatPenaltyPriority = parseInt($repeatPenaltyPriority.val(), 10);

            merged.anthropicMaxTokens = intOr($anthropicMaxTokens, 4096);
            merged.anthropicApiVersion = $anthropicApiVersion.val().trim() || '2023-06-01';

            merged.contextWindowTokens = intOr($contextWindow, 0);
            merged.proactiveOverflowPercent = intOr($overflowPercent, 0);
            merged.proactiveOverflowTokens = intOr($overflowTokens, 0);
            merged.autoCompactPaths = parseInt($autoCompactPaths.val(), 10);
            merged.redirectManualCompaction = $redirectManualCompaction.prop('checked');
            var summarizeId = $summarize.val();
            if (summarizeId) {
                merged.contextSummarizeModelId = parseInt(summarizeId, 10);
                var summarizeMapping = findMapping(merged.contextSummarizeModelId);
                merged.contextSummarizeModelName = summarizeMapping ? summarizeMapping.OllamaName : null;
            } else {
                merged.contextSummarizeModelId = null;
                merged.contextSummarizeModelName = null;
            }

            merged.enableSseKeepAlive = $sseKeepAlive.prop('checked');
            merged.enableHeartbeats = $heartbeats.prop('checked');
            merged.redactRequestBodies = $redactRequest.prop('checked');
            merged.redactResponseBodies = $redactResponse.prop('checked');
            merged.redactSensitiveJsonFields = $redactFields.prop('checked');

            if (!merged.OllamaName) { modalError('Proxy name is required.'); return; }
            if (!merged.LlamaCppName) { modalError('Upstream model name is required.'); return; }
            if (!merged.upstreamUrl) { modalError('Upstream URL is required.'); return; }

            var request = existing
                ? api('PUT', '/api/mappings/' + existing.id, merged)
                : api('POST', '/api/mappings', merged);
            request.then(function () {
                closeModal();
                toast(existing ? 'Model updated.' : 'Model added.');
                loadMappings();
            }).catch(function (err) { modalError(err.message); });
        }

        openModal(existing ? 'Edit model' : 'Add model', $body, [
            { label: 'Cancel' },
            { label: 'Save', cls: 'primary', onClick: save }
        ], true);
    }

    loaders.models = loadMappings;
    loaders.flows = loadFlows;

    // ------------------------------------------------------------------ credentials tab
    var credentialCache = [];

    function findCredential(name) {
        for (var i = 0; i < credentialCache.length; i++) if (credentialCache[i].name === name) return credentialCache[i];
        return null;
    }

    function loadCredentials() {
        api('GET', '/api/credentials').then(function (list) {
            credentialCache = list || [];
            var $tbody = $('#credential-table tbody').empty();
            if (!credentialCache.length) {
                $tbody.append($('<tr>').append($('<td colspan="5" class="muted">').text('No credentials stored.')));
                return;
            }
            credentialCache.forEach(function (c) {
                var $edit = $('<button type="button">').text('Edit').on('click', function () { credentialDialog(c); });
                var $del = $('<button type="button" class="danger">').text('Delete').on('click', function () {
                    confirmDialog('Delete credential', 'Delete credential "' + c.name + '"? Mappings referencing it will lose authentication.', function () {
                        api('DELETE', '/api/credentials/' + encodeURIComponent(c.name)).then(function () { toast('Credential deleted.'); loadCredentials(); });
                    });
                });
                $tbody.append($('<tr>')
                    .attr('data-name', c.name)
                    .append($('<td>').text(c.name))
                    .append($('<td>').text(c.description || '—'))
                    .append($('<td>').text(c.username || '—'))
                    .append($('<td>').append($('<span class="pill">').addClass(c.hasSecretMaterial ? 'ok' : '').text(c.hasSecretMaterial ? 'yes' : 'no')))
                    .append($('<td>').append($edit).append(' ').append($del)));
            });
        });
    }

    // `existing` comes from the credentials list, which never returns secret material: the secret,
    // private key, and certificate start blank and are only sent when the operator types a
    // replacement. A blank field leaves the stored value untouched (the API treats null as "keep").
    // Admins can pull the stored material back through the audited reveal endpoint.
    function credentialDialog(existing) {
        var $body = $('<div>');
        function field(label, $input, hint) {
            var $f = $('<div class="field">').append($('<label>').text(label)).append($input);
            if (hint) $f.append($('<span class="hint">').text(hint));
            $body.append($f);
            return $input;
        }
        var editing = !!existing;
        var $name = field('Name', $('<input type="text">').val(editing ? existing.name : ''),
            editing ? 'The name identifies the credential and cannot be changed here.' : 'Saving with an existing name replaces that credential.');
        if (editing) $name.prop('readonly', true);
        var $description = field('Description', $('<input type="text">').val(editing ? (existing.description || '') : ''));
        var $username = field('Username', $('<input type="text">').val(editing ? (existing.username || '') : ''));
        var $secret = $('<input type="password" autocomplete="new-password">');
        var $secretReveal = window.KaeoSecrets.attachSecretToggle($secret, 'Secret / API key');
        $body.append($('<div class="field">')
            .append($('<label>').text('Secret / API key'))
            .append($secretReveal)
            .append($('<span class="hint">').text(
                editing ? 'Leave blank to keep the stored value.' + (can('Admin') ? ' Use Reveal to load and unmask it.' : '') : 'Write-only: never returned by the list API.')));
        var $privateKey = field('Private key (PEM, optional)', $('<textarea rows="4">'),
            editing ? 'Leave blank to keep the stored key.' : null);
        var $certificate = field('Certificate (PFX as base64 or PEM, optional)', $('<textarea rows="4">'),
            editing ? 'Leave blank to keep the stored certificate; paste a new one to replace it (used for the HTTPS dashboard).' : 'Used for the HTTPS dashboard when selected in Settings.');

        // Import mirrors the Windows dialog: PEM/text files land as-is, binary files (PFX, DER)
        // are base64-encoded, and files that are already base64 text are not double-encoded.
        function attachImport($input) {
            var $file = $('<input type="file" class="hidden">');
            var $btn = $('<button type="button">').text('Import file…').on('click', function () { $file.trigger('click'); });
            $file.on('change', function () {
                var picked = this.files && this.files[0];
                if (!picked) return;
                var reader = new FileReader();
                reader.onload = function () {
                    var text = null;
                    try { text = new TextDecoder('utf-8', { fatal: true }).decode(reader.result); } catch (e) { /* binary */ }
                    if (text === null) {
                        var bytes = new Uint8Array(reader.result);
                        var binary = '';
                        for (var i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]);
                        $input.val(btoa(binary));
                    } else {
                        $input.val(text.trim());
                    }
                    toast('Imported ' + picked.name + '.');
                };
                reader.onerror = function () { modalError('Could not read ' + picked.name + '.'); };
                reader.readAsArrayBuffer(picked);
                $file.val('');
            });
            $input.closest('.field').append($('<div class="actions">').append($btn).append($file));
        }
        attachImport($secret);
        attachImport($privateKey);
        attachImport($certificate);

        if (editing && can('Admin')) {
            var $revealBtn = $('<button type="button">').text('Reveal stored secret').on('click', function () {
                $revealBtn.prop('disabled', true);
                api('GET', '/api/credentials/' + encodeURIComponent(existing.name) + '/reveal')
                    .then(function (res) {
                        if (res.secret) $secret.val(res.secret);
                        if (res.privateKey) $privateKey.val(res.privateKey);
                        if (res.certificate) $certificate.val(res.certificate);
                        $secretReveal.setRevealed(true);
                        toast('Stored secret material loaded.');
                    })
                    .catch(function (err) { modalError(err.message); })
                    .then(function () { $revealBtn.prop('disabled', false); });
            });
            $body.append($('<div class="field">')
                .append($('<label>').text('Stored secret material'))
                .append($('<div class="actions">').append($revealBtn))
                .append($('<span class="hint">').text('Reveal loads the stored secret, private key, and certificate from the server. Admin only; the reveal is audited in the log. The eye in the field above unmasks it without another round trip.')));
        }

        function save() {
            var name = $name.val().trim();
            if (!name) { modalError('Credential name is required.'); return; }
            api('POST', '/api/credentials', {
                name: name,
                description: $description.val().trim() || null,
                username: $username.val().trim() || null,
                secret: $secret.val() || null,
                privateKey: $privateKey.val().trim() || null,
                certificate: $certificate.val().trim() || null
            }).then(function () {
                closeModal();
                toast('Credential saved.');
                loadCredentials();
            }).catch(function (err) { modalError(err.message); });
        }

        openModal(editing ? 'Edit credential' : 'Add credential', $body, [
            { label: 'Cancel' },
            { label: 'Save', cls: 'primary', onClick: save }
        ]);
    }

    loaders.credentials = loadCredentials;

    // Right-click menu for a credential row, mirroring the Windows Credentials list menu: the same
    // Edit command the double-click and button use, plus a copy of the visible row text (secrets
    // are never displayed, so Copy cannot leak them).
    function openCredentialContextMenu(event, c, $row) {
        if (!c) return;
        showContextMenu(event, [
            { label: 'Edit', action: function () { credentialDialog(c); } },
            { separator: true },
            { label: 'Copy', action: function () { copyTableRow($row, 'Credential row copied to clipboard.'); } }
        ]);
    }

    // ------------------------------------------------------------------ stored prompts tab
    function loadStoredPrompts() {
        api('GET', '/api/stored-prompts').then(function (list) {
            var $tbody = $('#stored-prompt-table tbody').empty();
            if (!list.length) {
                $tbody.append($('<tr>').append($('<td colspan="3" class="muted">').text('No stored prompts configured.')));
                return;
            }
            list.forEach(function (s) {
                var $preview = $('<button type="button">').text('Preview').on('click', function () {
                    openModal('Instruction set: ' + s.name,
                        $('<div class="field">')
                            .append($('<label>').text('Prompt'))
                            .append($('<pre class="tc-response">').text(s.prompt || '(empty)')),
                        [{ label: 'Close' }], true);
                });
                var $edit = $('<button type="button">').text('Edit').on('click', function () { instructionDialog(s); });
                var $del = $('<button type="button" class="danger">').text('Delete').on('click', function () {
                    confirmDialog('Delete stored prompt',
                        'Delete stored prompt "' + s.name + '"? Models referencing it will lose the stored prompt.',
                        function () {
                            api('DELETE', '/api/stored-prompts/' + encodeURIComponent(s.name)).then(function (res) {
                                toast('Instruction set deleted.' + (res && res.clearedMappings ? ' Cleared from ' + res.clearedMappings + ' model(s).' : ''));
                                loadStoredPrompts();
                            });
                        });
                });
                $tbody.append($('<tr>')
                    // The name clips at ~42 characters and the description wraps to at most two
                    // lines (see #stored-prompt-table in app.css); the title attributes carry the
                    // full text on hover so nothing is unreachable, and the table never grows a
                    // horizontal scrollbar because of long text.
                    .append($('<td class="cell-name">').attr('title', s.name).text(s.name))
                    .append($('<td class="cell-desc">').attr('title', s.description || '')
                        .append($('<div class="clamp-2">').text(s.description || '\u2014')))
                    .append($('<td>').append($preview).append(' ').append($edit).append(' ').append($del)));
            });
        });
    }

    // Mirrors the Windows StoredPromptDialog: name and prompt are required, description is
    // optional, and renaming a set follows every model that referenced the old name (the server
    // rewrites those references, so the Models tab shows the new name on its next load).
    function instructionDialog(existing) {
        var $body = $('<div>');
        function field(label, $input, hint) {
            var $f = $('<div class="field">').append($('<label>').text(label)).append($input);
            if (hint) $f.append($('<span class="hint">').text(hint));
            $body.append($f);
            return $input;
        }
        var editing = !!existing;
        var $name = field('Name', $('<input type="text">').val(editing ? existing.name : ''),
            editing ? 'Renaming updates every model that references this set.' : null);
        var $description = field('Description', $('<input type="text">').val(editing ? (existing.description || '') : ''));
        var $prompt = field('Prompt', $('<textarea rows="12" spellcheck="false">').val(editing ? existing.prompt : ''));

        function save() {
            var name = $name.val().trim();
            if (!name) { modalError('Name is required.'); return; }
            var prompt = $prompt.val().trim();
            if (!prompt) { modalError('Prompt text is required.'); return; }
            var payload = {
                name: name,
                description: $description.val().trim() || null,
                prompt: prompt
            };
            var request = editing
                ? api('PUT', '/api/stored-prompts/' + encodeURIComponent(existing.name), payload)
                : api('POST', '/api/stored-prompts', payload);
            request.then(function () {
                closeModal();
                toast(editing ? 'Instruction set updated.' : 'Instruction set added.');
                loadStoredPrompts();
            }).catch(function (err) { modalError(err.message); });
        }

        openModal(editing ? 'Edit stored prompt' : 'Add stored prompt', $body, [
            { label: 'Cancel' },
            { label: 'Save', cls: 'primary', onClick: save }
        ], true);
    }

    loaders.prompt = loadStoredPrompts;

    // ------------------------------------------------------------------ modules (rendered inside the MCP tab)
    function loadModules() {
        api('GET', '/api/modules').then(function (list) {
            var $cards = $('#module-cards').empty();
            if (!list.length) {
                $cards.append($('<p class="muted">').text('No modules registered.'));
                return;
            }
            list.forEach(function (m) {
                var $card = $('<div class="card">')
                    .append($('<h3>').text(m.name + ' ')
                        .append(stateBadge(m))
                        .append(' ')
                        .append(signatureBadge(m)));
                $card.append(kv('Module ID', m.moduleId))
                    .append(kv('Version', m.version))
                    .append(kv('Enabled', m.isEnabled ? 'yes' : 'no'))
                    .append(kv('Registered', m.registeredUtc ? new Date(m.registeredUtc).toLocaleString() : '—'));
                // Where the module's extracted copy lives — beside the host database on the data
                // volume in a container, so it survives container recreation with the rest of /data.
                if (m.assemblyPath) $card.append(kv('Location', m.assemblyPath));
                if (m.signatureState === 'Signed' && m.signerKeyId) $card.append(kv('Signer key', m.signerKeyId));
                if (m.lastError) $card.append($('<div class="banner error">').text(m.lastError));

                var $actions = $('<div class="actions">');
                $('<button type="button">').text(m.isEnabled ? 'Disable' : 'Enable').on('click', function () {
                    api('POST', '/api/modules/' + m.id + '/toggle', { enabled: !m.isEnabled })
                        .then(function () { toast('Module ' + (m.isEnabled ? 'disabled' : 'enabled') + '.'); loadModules(); });
                }).appendTo($actions);
                // A module's settings page is part of the module. Installing a module makes it
                // viewable and configurable; Enable is what turns it on for use. The server answers
                // schema/config for a disabled module from a transient instance of its assembly.
                if (m.hasSettings) {
                    $('<button type="button">').text('Configure').on('click', function () { moduleConfigDialog(m); }).appendTo($actions);
                }
                $('<button type="button" class="danger">').text('Remove').on('click', function () {
                    confirmDialog('Remove module',
                        'Remove "' + m.name + '"? It is stopped, uninstalled and its extracted copy deleted. '
                        + 'The original package or seed folder is left untouched.',
                        function () { removeModule(m); }, 'Remove');
                }).appendTo($actions);
                $card.append($actions);
                $cards.append($card);
            });
        });
    }

    // The folder the proxy scans, as currently configured. Shown next to the Scan button so the
    // operator knows what a scan will cover without opening the Settings tab.
    function loadModuleDirectory() {
        api('GET', '/api/settings', undefined, { silent: true }).then(function (s) {
            var dir = s && s.moduleDirectory;
            $('#module-scan-status').text(dir ? 'Folder: ' + dir : 'No Modules folder configured.');
        });
    }

    function scanModuleFolder() {
        var $status = $('#module-scan-status').text('Scanning…');
        var $button = $('#btn-scan-modules').prop('disabled', true);
        function done() { $button.prop('disabled', false); }
        api('POST', '/api/modules/scan', {}).then(function (r) {
            done();
            $status.text('Scanned ' + r.directory + ': ' + r.imported + ' imported, ' +
                (r.found - r.imported) + ' already registered' +
                (r.failed ? ', ' + r.failed + ' failed (' + (r.errors || []).join(' ') + ')' : '') + '.');
            loadModules();
        }, function (xhr) {
            done();
            $status.text('');
            toast(xhr && xhr.message, true);
        });
    }

    // Uninstall: the server stops, unloads, deregisters and deletes the extracted copy. When the
    // module was seeded from the configured Modules folder the source file survives there, and the
    // seeder would re-import it — the endpoint says so, and we pass that straight through.
    function removeModule(m) {
        api('DELETE', '/api/modules/' + m.id).then(function (r) {
            toast('Module ' + m.name + ' removed.');
            if (r && r.reseedWarning) toast(r.reseedWarning, true);
            loadModules();
        });
    }

    // 'running' only for a module that reports a live engine; a loaded module that is not runnable
    // is simply loaded. Anything else means the assembly is not in memory at all.
    function stateBadge(m) {
        if (!m.isLoaded) return $('<span class="pill">').text(m.isEnabled ? 'not loaded' : 'disabled');
        return $('<span class="pill">').addClass(m.isRunning ? 'ok' : '').text(m.isRunning ? 'running' : 'loaded');
    }

    function signatureBadge(m) {
        var state = m.signatureState || 'Unsigned';
        var cls = state === 'Signed' ? 'ok' : (state === 'Invalid' ? 'err' : 'warn');
        var label = state === 'Signed' ? 'signed' : (state === 'Invalid' ? 'invalid signature' : 'unsigned');
        return $('<span class="pill">').addClass(cls).text(label);
    }

    function uploadModulePackage(file) {
        var form = new FormData();
        form.append('package', file, file.name);
        toast('Uploading ' + file.name + '…');
        $.ajax({
            url: '/api/modules/upload',
            method: 'POST',
            data: form,
            processData: false,
            contentType: false,
            dataType: 'text'
        }).then(function (text) {
            var result = null;
            try { result = JSON.parse(text); } catch (e) { /* empty body */ }
            toast('Module ' + ((result && result.name) || file.name) + ' imported (' +
                ((result && result.signatureState) || 'Unsigned') + ').');
            loadModules();
        }, function (xhr) {
            if (xhr.status === 401) { window.location.replace('/login.html'); return; }
            toast(apiError(xhr).message, true);
        });
    }

    // A module's Configure page. When the module describes a schema it is rendered through the same
    // FORM machinery as the app's own Settings tab, so controls, wording and save behaviour match
    // everywhere. A loaded module that has not described a schema yet falls back to the JSON editor
    // rather than showing nothing, which keeps older and third-party modules configurable. A module
    // that is not loaded has no settings document at all, so it gets no page — the host must not
    // present configuration for a module that was never installed into it.
    function moduleConfigDialog(m) {
        api('GET', '/api/modules/' + m.id + '/config/schema', undefined, { silent: true })
            .then(function (schema) { moduleSchemaDialog(m, schema); })
            .catch(function (err) {
                if (err.status === 501) { moduleJsonDialog(m); return; }
                toast(err.message, true);
            });
    }

    // The option lists a schema's pickers need. Only what the schema actually references is fetched,
    // so a module with no credential fields costs nothing extra.
    function schemaKinds(schema) {
        var kinds = {};
        function walk(field) {
            kinds[field.kind] = true;
            (field.itemFields || []).forEach(walk);
        }
        (schema.groups || []).forEach(function (g) { (g.fields || []).forEach(walk); });
        return kinds;
    }

    function schemaChoices(schema) {
        var kinds = schemaKinds(schema);
        var choices = { credential: [], model: [], listenAddress: [], storedPrompts: [] };
        var jobs = [];
        if (kinds.credential) {
            jobs.push(api('GET', '/api/credentials', undefined, { silent: true }).then(function (l) {
                choices.credential = (l || []).map(function (c) { return c.name; });
            }).catch(function () { }));
        }
        if (kinds.model) {
            jobs.push(api('GET', '/api/models', undefined, { silent: true }).then(function (l) {
                choices.model = (l || []).map(function (x) { return x.publicName || x.name; });
            }).catch(function () { }));
        }
        if (kinds.listenAddress) {
            jobs.push(api('GET', '/api/settings', undefined, { silent: true }).then(function (v) {
                choices.listenAddress = getPath(v, 'listenAddressChoices') || [];
            }).catch(function () { }));
        }
        return Promise.all(jobs).then(function () { return choices; });
    }

    function moduleSchemaDialog(m, schema) {
        // The form edits the module's settings document, which the module itself reads and validates.
        // Choices for credential/model/address pickers come from the host, not the module.
        Promise.all([
            api('GET', '/api/modules/' + m.id + '/config', undefined, { silent: true }),
            schemaChoices(schema)
        ]).then(function (results) {
            var config = results[0];
            if (typeof config === 'string') { try { config = JSON.parse(config); } catch (e) { config = {}; } }

            var ctx = {
                notice: schema.notice,
                choices: results[1],
                actions: schema.actions || [],
                // A per-row operation button (install this browser, remove this channel) posts its
                // action with just that row's key. A settings change reopens the dialog so derived
                // rows — installed browsers, say — come back current.
                runAction: function (actionId, recordKey) {
                    return api('POST', '/api/modules/' + m.id + '/config/action',
                        { action: actionId, recordKey: recordKey })
                        .then(function (result) {
                            toast(result.message || (result.ok ? 'Done.' : 'Failed.'), !result.ok);
                            if (result.settingsChanged) moduleConfigDialog(m);
                            return result;
                        })
                        .catch(function (err) { toast(err.message, true); throw err; });
                },
                refresh: function (kind) {
                    if (kind === 'credential') return api('GET', '/api/credentials', undefined, { silent: true })
                        .then(function (l) { return (l || []).map(function (c) { return c.name; }); });
                    if (kind === 'model') return api('GET', '/api/models', undefined, { silent: true })
                        .then(function (l) { return (l || []).map(function (x) { return x.publicName || x.name; }); });
                    return null;
                }
            };

            var form = FORM.build(schema.groups || [], config || {}, ctx);
            var $body = $('<div>').append(form.$el);
            var barActions = (schema.actions || []).filter(function (a) { return !a.inlineRecords; });
            if (barActions.length) $body.append(actionBar(m, schema, form));

            function save() {
                api('PUT', '/api/modules/' + m.id + '/config', form.read())
                    .then(function () { closeModal(); toast('Module settings saved.'); loadModules(); })
                    .catch(function (err) { modalError(err.message); });
            }

            openModal('Configure ' + m.name, $body, [
                { label: 'Cancel' },
                { label: 'Save', cls: 'primary', onClick: save }
            ], true);
        }).catch(function (err) {
            toast(err.message, true);
        });
    }

    // Operation buttons (test a connection, sync a repository, start an engine). An action bound to a
    // record list gets a picker of that list's current entries, so the same bar works for every
    // module. Actions that allow several records get a tick-list instead of a dropdown, and an
    // action that asks for text gets an input pre-filled with whatever default the module offered.
    function actionBar(m, schema, form) {
        var $bar = $('<fieldset class="group">').append($('<legend>').text('Operations'));
        var $grid = $('<div class="field-grid">');

        // Which field names a record in the list this action is bound to.
        function labelPathFor(listPath) {
            var found = null;
            (schema.groups || []).forEach(function (g) {
                (g.fields || []).forEach(function (f) { if (f.path === listPath) found = f.itemLabelPath; });
            });
            return found;
        }

        // The current entries of a record list, keyed by the field the schema labels them with.
        function recordKeys(listPath) {
            var keyPath = labelPathFor(listPath);
            var seen = [];
            (getPath(form.values(), listPath) || []).forEach(function (item) {
                var key = keyPath ? getPath(item, keyPath) : item;
                var text = (key === undefined || key === null || key === '') ? '(unnamed)' : String(key);
                if (seen.indexOf(text) < 0) seen.push(text);
            });
            return seen;
        }

        // A tick-list of the record list. Rebuilding the box would drop focus mid-click, so it is
        // only rebuilt when the entries actually changed; ticks are carried over by key.
        function checklist(a) {
            var $tools = $('<div class="checklist-tools">');
            var $box = $('<div class="checklist">');
            var keys = [];

            function fill() {
                var next = recordKeys(a.recordListPath);
                if (next.length === keys.length && next.every(function (k, i) { return k === keys[i]; })) return;
                var ticked = {};
                $box.find('input:checked').each(function () { ticked[this.value] = true; });
                keys = next;
                $box.empty();
                keys.forEach(function (key) {
                    var $cb = $('<input type="checkbox">').val(key);
                    if (ticked[key]) $cb.prop('checked', true);
                    $box.append($('<label class="checklist-item">').append($cb).append($('<span>').text(key)));
                });
                if (!keys.length) $box.append($('<span class="muted">').text('(nothing in the list yet)'));
                $tools.prop('hidden', !keys.length);
            }

            function tickAll(on) { $box.find('input[type="checkbox"]').prop('checked', on); }

            $tools.append(
                $('<button type="button" class="small">').text('Select all')
                    .on('click', function () { fill(); tickAll(true); }),
                $('<button type="button" class="small">').text('Clear')
                    .on('click', function () { tickAll(false); }));

            // Refilled when focus returns, so entries added after the dialog opened are offered.
            $box.on('focusin', fill);
            fill();

            return {
                $el: $('<div>').append($tools, $box),
                refill: fill,
                values: function () {
                    var out = [];
                    $box.find('input[type="checkbox"]:checked').each(function () { out.push(this.value); });
                    return out;
                }
            };
        }

        (schema.actions || []).forEach(function (a) {
            // Inline actions are drawn beside the rows of their record list instead.
            if (a.inlineRecords) return;
            var $field = $('<div class="field">').append($('<label>').text(a.label));
            if (a.hint) $field.append($('<span class="hint">').text(a.hint));

            var multi = !!(a.recordListPath && a.allowMultipleRecords);
            var $select = null;
            var $list = null;
            if (multi) {
                $list = checklist(a);
                $field.append($list.$el);
            } else if (a.recordListPath) {
                $select = $('<select>');
                // Refilled on focus so entries added to the list after the dialog opened are offered.
                function fill() {
                    $select.empty().append($('<option>').val('').text('(choose)'));
                    recordKeys(a.recordListPath).forEach(function (key) {
                        $select.append($('<option>').val(key).text(key));
                    });
                }
                $select.on('focus', fill);
                fill();
                $field.append($select);
            }

            var $prompt = null;
            if (a.prompt) {
                $prompt = $('<input type="text">').attr('placeholder', a.defaultInput || '');
                if (a.defaultInput) $prompt.val(a.defaultInput);
                $field.append($('<span class="hint">').text(a.prompt), $prompt);
            }

            var $btn = $('<button type="button" class="small">').text(a.label);
            $btn.on('click', function () {
                if (a.confirm && !window.confirm(a.confirm)) return;
                var payload = { action: a.id };
                if (multi) {
                    $list.refill();
                    var keys = $list.values();
                    if (!keys.length) { toast('Tick at least one entry to run this on.', true); return; }
                    payload.recordKeys = keys;
                } else {
                    payload.recordKey = $select ? ($select.val() || null) : null;
                    if (a.recordListPath && !payload.recordKey) { toast('Choose which entry to run this on.', true); return; }
                }
                if ($prompt) payload.parameter = $prompt.val();
                $btn.prop('disabled', true).text('Running…');
                api('POST', '/api/modules/' + m.id + '/config/action', payload)
                    .then(function (result) {
                        $btn.prop('disabled', false).text(a.label);
                        toast(result.message || (result.ok ? 'Done.' : 'Failed.'), !result.ok);
                        if (result.settingsChanged) moduleConfigDialog(m);
                    })
                    .catch(function (err) {
                        $btn.prop('disabled', false).text(a.label);
                        toast(err.message, true);
                    });
            });
            $field.append($btn);
            $grid.append($field);
        });

        return $bar.append($grid);
    }

    function moduleJsonDialog(m) {
        api('GET', '/api/modules/' + m.id + '/config', undefined, { silent: true })
            .then(function (config) {
                var $body = $('<div>')
                    .append($('<p class="muted">').text('This module has not described its settings, so they are edited as JSON. Invalid JSON or values are rejected by the module.'))
                    .append($('<textarea rows="16">').val(typeof config === 'string' ? config : JSON.stringify(config, null, 2)));
                var $editor = $body.find('textarea');

                function save() {
                    var parsed;
                    try { parsed = JSON.parse($editor.val()); }
                    catch (e) { modalError('Invalid JSON: ' + e.message); return; }
                    api('PUT', '/api/modules/' + m.id + '/config', parsed)
                        .then(function () { closeModal(); toast('Module settings saved.'); })
                        .catch(function (err) { modalError(err.message); });
                }

                openModal('Configure ' + m.name, $body, [
                    { label: 'Cancel' },
                    { label: 'Save', cls: 'primary', onClick: save }
                ], true);
            })
            .catch(function (err) {
                if (err.status === 501) toast('This module does not expose JSON settings yet.', false);
                else toast(err.message, true);
            });
    }

    // ------------------------------------------------------------------ users tab

        // Every per-row action lives behind a single 3-dot button so a card stays readable no matter
        // how many keys it holds. The popup is a single shared element, positioned against the button
        // that opened it, so nothing is clipped by the card's overflow.
        var $kebabMenu = null;

        function closeKebabMenu() {
            if (!$kebabMenu) return;
            $($kebabMenu.data('owner')).attr('aria-expanded', 'false');
            $kebabMenu.remove();
            $kebabMenu = null;
        }

        function kebabButton(items) {
            var $btn = $('<button type="button" class="kebab" aria-haspopup="menu" aria-label="More options">')
                .append('<span></span><span></span><span></span>');
            $btn.on('click', function (e) {
                e.stopPropagation();
                var reopen = !($kebabMenu && $kebabMenu.data('owner') === $btn[0]);
                closeKebabMenu();
                if (!reopen) return;

                var $menu = $('<div class="kebab-menu" role="menu">');
                items.forEach(function (item) {
                    if (item.separator) { $menu.append($('<div class="kebab-sep">')); return; }
                    $('<button type="button" role="menuitem">')
                        .addClass(item.danger ? 'danger' : '')
                        .text(item.label)
                        .on('click', function (ev) {
                            ev.stopPropagation();
                            closeKebabMenu();
                            item.action();
                        })
                        .appendTo($menu);
                });

                $('body').append($menu);
                var rect = $btn[0].getBoundingClientRect();
                var width = $menu.outerWidth();
                var height = $menu.outerHeight();
                var left = Math.max(8, Math.min(rect.right - width, window.innerWidth - width - 8));
                var top = rect.bottom + 4;
                if (top + height > window.innerHeight - 8) top = Math.max(8, rect.top - height - 4);
                $menu.css({ left: left + 'px', top: top + 'px' }).data('owner', $btn[0]);
                $btn.attr('aria-expanded', 'true');
                $kebabMenu = $menu;
            });
            return $btn;
        }

        $(document).on('click', function () { closeKebabMenu(); });
        $(document).on('keydown', function (e) { if (e.key === 'Escape') closeKebabMenu(); });
        $(window).on('resize scroll', function () { closeKebabMenu(); });

        function roleLabel(key) {
            var definition = DASHBOARD_ROLES.filter(function (r) { return r.key === key; })[0];
            return definition ? definition.label : key;
        }

        // Roles are pills rather than one comma-joined string: a card is only 280px wide, and a
        // multi-role value used to break mid-word ("Test Co / nsole").
        function rolesRow(user) {
            var $value = $('<span class="v role-list">');
            var roles = (user.dashboardRoles || []).slice();
            if (!roles.length && user.dashboardRole) roles = [user.dashboardRole];
            if (!user.dashboardLoginEnabled) {
                $value.text('—');
            } else if (!roles.length) {
                $value.text('No dashboard access');
            } else {
                roles.forEach(function (key) { $value.append($('<span class="role-pill">').text(roleLabel(key))); });
            }
            return $('<div class="kv">').append($('<span class="k">').text('Roles')).append($value);
        }

        function grantSummary(user) {
                if ((user.dashboardRoles || []).indexOf('admin') >= 0) return 'Admin: all models + MCP';
                var models = user.allowedModels || [];
                var modules = user.allowedMcpModules || [];
                var mcp = user.mcpAccess
                    ? (modules.length ? 'allowed (' + modules.length + ' module' + (modules.length === 1 ? '' : 's') + ')' : 'allowed (all modules)')
                    : 'denied';
                return (models.length ? models.join(', ') : 'no models') + ' · MCP ' + mcp;
            }

        function loadUsers() {
            api('GET', '/api/users').then(function (list) {
                var $cards = $('#user-cards').empty();
                if (!list.length) {
                    $cards.append($('<p class="muted">').text('No users yet. Add a user, then create an API key for them.'));
                    return;
                }
                list.forEach(function (u) {
                    var $card = $('<div class="card">');
                    var $title = $('<h3>')
                        .append($('<span class="card-title">').text(u.name + ' '))
                        .append($('<span class="pill">').addClass(u.isEnabled ? 'ok' : '').text(u.isEnabled ? 'enabled' : 'disabled'))
                        .append($('<span class="card-kebab">').append(kebabButton([
                            { label: 'Create API key', action: function () { keyDialog(u, null); } },
                            { label: 'Edit user', action: function () { userDialog(u); } },
                            { label: u.isEnabled ? 'Disable user' : 'Enable user', action: function () { toggleUser(u); } },
                            { separator: true },
                            {
                                label: 'Delete user', danger: true, action: function () {
                                    confirmDialog('Delete user', 'Delete user "' + u.name + '" and all of their API keys? This cannot be undone.', function () {
                                        api('DELETE', '/api/users/' + u.id).then(function () { toast('User deleted.'); loadUsers(); });
                                    });
                                }
                            }
                        ])));
                    $card.append($title);
                    $card.append(kv('Email', u.email || '—'))
                        .append(kv('Dashboard login', u.dashboardLoginEnabled ? (u.dashboardUsername || '—') : 'disabled'))
                        .append(rolesRow(u))
                        .append(kv('Model access', grantSummary(u)))
                        .append(kv('Created', u.createdUtc ? new Date(u.createdUtc).toLocaleString() : '—'));

                    var $keys = $('<div class="user-keys">');
                    if (!(u.keys || []).length) {
                        $keys.append($('<p class="muted">').text('No API keys.'));
                    } else {
                        u.keys.forEach(function (k) {
                            var $row = $('<div class="key-row">');
                            var $head = $('<div class="key-head">')
                                .append($('<span class="key-name">').text(k.label || '(unlabeled)'))
                                .append($('<span class="key-prefix">').text(k.keyPrefix + '\u2026'))
                                .append(kebabButton([
                                    { label: 'Reveal key', action: function () { revealKey(u, k); } },
                                    { label: 'Edit label', action: function () { keyDialog(u, k); } },
                                    { label: 'Regenerate key', action: function () { regenerateKey(u, k); } },
                                    { separator: true },
                                    {
                                        label: 'Delete key', danger: true, action: function () {
                                            confirmDialog('Delete API key', 'Delete key "' + (k.label || k.keyPrefix) + '" for ' + u.name + '? Clients using it lose access immediately.', function () {
                                                api('DELETE', '/api/keys/' + k.id).then(function () { toast('Key deleted.'); loadUsers(); });
                                            });
                                        }
                                    }
                                ]));
                            $row.append($head);
                            var meta = 'last used ' + (k.lastUsedUtc ? new Date(k.lastUsedUtc).toLocaleString() : 'never');
                            if (k.expiresUtc) {
                                meta += ' \u00b7 expires ' + new Date(k.expiresUtc).toLocaleString() + (k.isExpired ? ' (expired)' : '');
                            }
                            $row.append($('<div class="key-meta">').text(meta));
                            $keys.append($row);
                        });
                    }
                    $card.append($keys);
                    $cards.append($card);
                });
            });
        }

        function toggleUser(u) {
            api('PUT', '/api/users/' + u.id, { isEnabled: !u.isEnabled })
                .then(function () { toast('User ' + (u.isEnabled ? 'disabled' : 'enabled') + '.'); loadUsers(); });
        }

        function userDialog(existing) {
            var $body = $('<div>');
            function field(label, $input, hint) {
                var $f = $('<div class="field">').append($('<label>').text(label)).append($input);
                if (hint) $f.append($('<span class="hint">').text(hint));
                $body.append($f);
                return $input;
            }
            var $name = field('Name', $('<input type="text">').val(existing ? existing.name : ''), 'Required — who this account belongs to.');
            var $email = field('Email', $('<input type="email">').val(existing ? existing.email : ''), 'Contact address (optional).');
            var $loginEnabled = $('<input type="checkbox">').prop('checked', !!(existing && existing.dashboardLoginEnabled));
            $body.append($('<div class="field bool">').append($loginEnabled).append($('<label>').text('Enable dashboard login')));
            var $username = field('Dashboard username', $('<input type="text" autocomplete="username">')
                .val(existing ? existing.dashboardUsername : ''), 'Separate from the proxy API keys used by model clients.');
            var $password = $('<input type="password" autocomplete="new-password">');
            $body.append($('<div class="field">')
                .append($('<label>').text('Dashboard password'))
                .append(window.KaeoSecrets.attachSecretToggle($password, 'Dashboard password'))
                .append($('<span class="hint">').text(
                    existing && existing.hasDashboardPassword ? 'Leave blank to keep the current password; enter a new one to reset it.' : 'Use at least 12 characters.')));

            var held = (existing && existing.dashboardRoles) || (existing && existing.dashboardRole ? [existing.dashboardRole] : ['readOnly']);
            var $roles = $('<div class="model-checks">');
            DASHBOARD_ROLES.forEach(function (role) {
                var $cb = $('<input type="checkbox">').val(role.key)
                    .prop('checked', held.indexOf(role.key) >= 0);
                $roles.append($('<label class="check">')
                    .append($cb)
                    .append($('<span>').append($('<strong>').text(role.label))
                        .append(document.createTextNode(' — ' + role.description))));
            });
            $body.append($('<div class="field">').append($('<label>').text('Dashboard roles'))
                .append($('<span class="hint">').text('Hold as many as apply; the permissions are combined. Admin already includes everything.'))
                .append($roles));

            var $models = null;
            var $mcpAccess = null;
            var $mcpModules = null;

            function buildGrants(models, modules) {
                var granted = (existing && existing.allowedModels) || [];
                var $wrap = $('<div class="field">').append($('<label>').text('Model access'))
                    .append($('<span class="hint">').text('Every API key this user holds inherits these grants. Admin users always have access to every model.'));
                var $list = $('<div class="model-checks">');
                if (!models.length) {
                    $list.append($('<p class="muted">').text('No models are configured yet.'));
                }
                models.forEach(function (name) {
                    var checked = granted.some(function (g) { return g.toLowerCase() === name.toLowerCase(); });
                    var $cb = $('<input type="checkbox">').val(name).prop('checked', checked);
                    $list.append($('<label class="check">').append($cb).append($('<span>').text(name)));
                });
                $wrap.append($list);
                $models = $list;

                $mcpAccess = $('<input type="checkbox">').prop('checked', !!(existing && existing.mcpAccess));
                $wrap.append($('<div class="field bool">').append($mcpAccess)
                    .append($('<label>').text('Allow MCP server access'))
                    .append($('<span class="hint">').text('Grants this user the MCP server and its tools.')));

                var grantedModules = (existing && existing.allowedMcpModules) || [];
                var $moduleList = $('<div class="model-checks">');
                if (!modules.length) {
                    $moduleList.append($('<p class="muted">').text('No MCP modules are registered.'));
                }
                modules.forEach(function (m) {
                    var checked = grantedModules.some(function (g) { return g.toLowerCase() === m.key.toLowerCase(); });
                    var $cb = $('<input type="checkbox">').val(m.key).prop('checked', checked);
                    $moduleList.append($('<label class="check">').append($cb)
                        .append($('<span>').text(m.name + (m.isEnabled ? '' : ' (disabled)'))));
                });
                $wrap.append($('<div class="field">').append($('<label>').text('MCP modules'))
                    .append($('<span class="hint">').text('Leave every box clear to allow every module. Ticking any box limits the user to exactly those modules, and a tool from any other module is refused.'))
                    .append($moduleList));
                $mcpModules = $moduleList;

                $body.append($wrap);
            }

            function selectedRoles() {
                return $roles.find('input:checked').map(function () { return $(this).val(); }).get();
            }

            function save() {
                var name = $name.val().trim();
                var username = $username.val().trim();
                var password = $password.val();
                var enabled = $loginEnabled.prop('checked');
                var roles = selectedRoles();
                if (!name) { modalError('User name is required.'); return; }
                if (enabled && !roles.length) { modalError('Pick at least one dashboard role.'); return; }
                if (enabled && !password && !(existing && existing.hasDashboardPassword)) {
                    modalError('Set a password when enabling a dashboard login.');
                    return;
                }
                var payload = {
                    name: name,
                    email: $email.val().trim(),
                    dashboardLoginEnabled: enabled,
                    dashboardUsername: username,
                    dashboardRoles: roles
                };
                if ($models) {
                    payload.allowedModels = $models.find('input:checked').map(function () { return $(this).val(); }).get();
                    payload.mcpAccess = $mcpAccess.prop('checked');
                    payload.allowedMcpModules = $mcpModules.find('input:checked').map(function () { return $(this).val(); }).get();
                }
                if (password) payload.dashboardPassword = password;
                var request = existing
                    ? api('PUT', '/api/users/' + existing.id, payload)
                    : api('POST', '/api/users', payload);
                request.then(function () {
                    closeModal();
                    toast(existing ? 'User updated.' : 'User added.');
                    loadUsers();
                }).catch(function (err) { modalError(err.message); });
            }

            // The role vocabulary, the model list, and the MCP module list all come from the server so
            // the dialog can never drift from what the endpoints accept.
            $.when(
                api('GET', '/api/auth/roles', undefined, { silent: true }).catch(function () { return { roles: DASHBOARD_ROLES }; }),
                api('GET', '/api/mappings', undefined, { silent: true }).catch(function () { return []; }),
                api('GET', '/api/users/mcp-modules', undefined, { silent: true }).catch(function () { return []; })
            ).then(function (rolesResult, mappings, modules) {
                if (rolesResult && rolesResult.roles && rolesResult.roles.length) DASHBOARD_ROLES = rolesResult.roles;
                var models = (mappings || [])
                    .filter(function (m) { return m.IsEnabled !== false && m.OllamaName; })
                    .map(function (m) { return m.OllamaName; })
                    .sort(function (a, b) { return a.toLowerCase().localeCompare(b.toLowerCase()); });
                buildGrants(models, modules || []);
                openModal(existing ? 'Edit user' : 'Add user', $body, [
                    { label: 'Cancel' },
                    { label: 'Save', cls: 'primary', onClick: save }
                ]);
            });
        }

        function keyDialog(user, existing) {
            var $body = $('<div>');
            var $label = $('<input type="text">').val(existing ? existing.label : '');
            $body.append($('<div class="field">').append($('<label>').text('Label')).append($label)
                .append($('<span class="hint">').text('What this key is for, e.g. "laptop" or "CI pipeline".')));
            // Administrators are not bound by the self-service ceiling: blank means the key never
            // expires, which is what a long-lived service account needs.
            var $days = null;
            if (!existing) {
                $days = $('<input type="number" min="1" step="1">');
                $body.append($('<div class="field">').append($('<label>').text('Valid for (days)')).append($days)
                    .append($('<span class="hint">').text('Optional. Leave blank for a key that never expires.')));
            }
            $body.append($('<p class="muted">').text(
                'Model and MCP access belong to ' + user.name + ', not to the key, so every key they hold has the same access. Change it with "Edit user".'));

            function save() {
                var payload = { label: $label.val().trim() };
                if (existing) {
                    api('PUT', '/api/keys/' + existing.id, payload).then(function () {
                        closeModal();
                        toast('Key updated.');
                        loadUsers();
                    }).catch(function (err) { modalError(err.message); });
                } else {
                    var days = $days ? parseInt($days.val(), 10) : NaN;
                    if (days < 0) { modalError('A lifetime must be at least one day.'); return; }
                    if (days > 0) payload.days = days;
                    api('POST', '/api/users/' + user.id + '/keys', payload).then(function (result) {
                        closeModal();
                        loadUsers();
                        showNewKeyDialog(user, result.plainText);
                    }).catch(function (err) { modalError(err.message); });
                }
            }

            openModal(existing ? 'Edit key' : 'Create API key for ' + user.name, $body, [
                { label: 'Cancel' },
                { label: existing ? 'Save' : 'Create', cls: 'primary', onClick: save }
            ]);
        }

    function showNewKeyDialog(user, plainText) {
        showKeyDialog('New API key', plainText,
            'Copy this key now, or reveal it again later from the Users tab. Send it as "Authorization: Bearer <key>" or "x-api-key".',
            false, user.name);
    }

    // Shared by create, reveal, and regenerate. When startMasked is set the value stays hidden
    // until the operator asks for it, so a revealed key is not left on screen by accident.
    function showKeyDialog(title, plainText, note, startMasked, subject) {
        var $input = $('<input type="text" readonly>').val(plainText).on('focus', function () { this.select(); });
        var keyLabel = subject ? 'API key for ' + subject : 'API key';
        var $reveal = window.KaeoSecrets.attachSecretToggle($input, keyLabel, !startMasked);
        var $body = $('<div>')
            .append($('<p>').text(note))
            .append($('<div class="field">').append($('<label>').text(keyLabel)).append($reveal));
        openModal(title, $body, [
            {
                label: 'Copy', cls: 'primary', onClick: function () {
                    function fallback() {
                        $reveal.setRevealed(true);
                        $input.trigger('focus').trigger('select');
                        try { document.execCommand('copy'); toast('Key copied to clipboard.'); }
                        catch (e) { toast('Copy failed - select the text and copy manually.', true); }
                    }
                    if (navigator.clipboard && navigator.clipboard.writeText) {
                        navigator.clipboard.writeText(plainText).then(function () { toast('Key copied to clipboard.'); }, fallback);
                    } else {
                        fallback();
                    }
                }
            },
            { label: 'Done' }
        ]);
    }

    function revealKey(user, key) {
        api('GET', '/api/keys/' + key.id + '/reveal').then(function (result) {
            showKeyDialog('API key', result.plainText,
                'Key "' + (key.label || key.keyPrefix) + '". Anyone holding it can use this user\'s models, so share it carefully.',
                true, user.name);
        }).catch(function (err) {
            if (err.status === 409) {
                openModal('Key cannot be shown', $('<p>').text(err.message), [
                    { label: 'Cancel' },
                    { label: 'Regenerate', cls: 'primary', onClick: function () { closeModal(); regenerateKey(user, key); } }
                ]);
            } else {
                toast(err.message, true);
            }
        });
    }

    function regenerateKey(user, key) {
        openModal('Regenerate API key', $('<p>').text(
            'Replace the key "' + (key.label || key.keyPrefix) + '" with a new one? The current key stops working immediately. The label stays the same, and model access is unchanged because it belongs to ' + user.name + '.'), [
            { label: 'Cancel' },
            {
                label: 'Regenerate', cls: 'danger', onClick: function () {
                    closeModal();
                    api('POST', '/api/keys/' + key.id + '/regenerate').then(function (result) {
                        loadUsers();
                        showKeyDialog('New API key', result.plainText,
                            'This replaced the previous key. Copy it now, or reveal it again later from the Users tab.',
                            false, user.name);
                    }).catch(function (err) { toast(err.message, true); });
                }
            }
        ]);
    }

    loaders.users = loadUsers;

    // ------------------------------------------------------------------ profile dialog
    // The caller's own record, opened from the top bar rather than a tab so it is reachable from
    // wherever you happen to be. Name, email, and password are editable; everything else is shown so
    // people know what they have and is deliberately disabled, because widening someone's own roles
    // or grants would be a privilege escalation. With the Self-Service Tokens role they may also
    // mint, renew, and delete their own time-limited keys — and there is no reveal path here at all,
    // since showing a stored key stays a Users-tab action.
    var profileData = null;
    var profileKeys = [];
    // The dialog body is held here instead of looked up by id: the API-key dialogs stack on top of
    // this one, and while they do the profile content sits detached in the modal layer stack.
    var profileBody = null;

    // The reveal control itself lives in js/secrets.js so the sign-in page, which never loads this
    // file, shows exactly the same eye instead of a second implementation.
    var secretField = window.KaeoSecrets.secretField;

    // Inline validation/error text for the Profile forms. The kind class is swapped rather than
    // added so a success banner does not keep the red styling of the failure it replaced.
    function showBanner($banner, message, kind) {
        $banner.removeClass('hidden error warn info').addClass(kind || 'error').text(message);
    }

    function textInput(id, type, value) {
        return $('<input>').attr({ type: type || 'text', id: id }).val(value == null ? '' : value);
    }

    // A read-only access section. Returns null when the caller has nothing of that type, so the
    // heading is not rendered at all rather than sitting above an empty table.
    function accessSection(title, note, headers, rows) {
        if (!rows.length) return null;
        var $section = $('<section class="profile-section">').append($('<h2>').text(title));
        if (note) $section.append($('<p class="muted">').text(note));
        return $section.append($('<div class="table-wrap">').append(profileTable(headers, rows)));
    }

    // A disabled checkbox column: the row reads as "you have this" while making it obvious the
    // control is not theirs to change.
    function heldCell() {
        var $box = $('<input type="checkbox" disabled>').prop('checked', true);
        return { cls: 'cell-center', text: '', $node: $box };
    }

    function appendCell($tr, cell) {
        var $td = $('<td>').addClass(cell.cls || '');
        if (cell.$node) $td.append(cell.$node);
        else $td.text(cell.text != null ? cell.text : cell);
        return $tr.append($td);
    }

    function profileTable(headers, rows) {
        var $table = $('<table class="profile-table">');
        var $headRow = $('<tr>');
        headers.forEach(function (h) { $headRow.append($('<th>').addClass(h.cls || '').text(h.text != null ? h.text : h)); });
        var $body = $('<tbody>');
        rows.forEach(function (cells) {
            var $tr = $('<tr>');
            cells.forEach(function (cell) { appendCell($tr, cell); });
            $body.append($tr);
        });
        return $table.append($('<thead>').append($headRow)).append($body);
    }

    function openProfileModal() {
        profileBody = $('<div>').append($('<p class="muted">').text('Loading…'));
        openModal('Your profile', profileBody, [
            { label: 'Reload', onClick: loadProfile },
            { label: 'Close' }
        ], true, function () { profileBody = null; });
        loadProfile();
    }

    function loadProfile() {
        api('GET', '/api/profile').then(function (p) {
            profileData = p;
            renderProfile();
            if (p.canManageOwnKeys) {
                api('GET', '/api/profile/keys', undefined, { silent: true })
                    .then(function (keys) { profileKeys = keys || []; renderProfileKeys(); })
                    .catch(function () { profileKeys = []; renderProfileKeys(); });
            }
        }).catch(function (err) {
            profileKeys = [];
            if (profileBody) profileBody.empty();
            // A reload can fail while one of the key dialogs is sitting on top of the profile, and
            // the error strip is shared by the whole stack — so it is only used when the profile is
            // what the user is actually looking at.
            if (profileBody && $.contains($('#modal-body')[0], profileBody[0])) modalError(err.message);
            else toast(err.message, true);
        });
    }

    function renderProfile() {
        var p = profileData;
        if (!profileBody) return;
        var $view = profileBody.empty();
        $view.append($('<p class="muted">').text(
            'This covers only your own details. Roles and access grants are set by an administrator.'));

        // ── Details ──
        var $details = $('<section class="profile-section">').append($('<h2>').text('My details'));
        var $detailsError = $('<div class="banner error hidden">');
        var $name = textInput('profile-name', 'text', p.name);
        var $email = textInput('profile-email', 'email', p.email);
        var $username = textInput('profile-username', 'text', p.dashboardUsername || '').prop('disabled', true);

        $details
            .append($('<div class="field">')
                .append($('<label for="profile-name">').text('Name'))
                .append($name)
                .append($('<span class="hint">').text('Your display name in the proxy.')))
            .append($('<div class="field">')
                .append($('<label for="profile-email">').text('Email'))
                .append($email)
                .append($('<span class="hint">').text('Contact record only; the proxy never sends mail.')))
            .append($('<div class="field">')
                .append($('<label for="profile-username">').text('Dashboard username'))
                .append($username)
                .append($('<span class="hint">').text('Issued by an administrator and cannot be changed.')))
            .append($detailsError)
            .append($('<div class="toolbar">').append(
                $('<button type="button" class="primary" id="btn-save-profile">').text('Update')));

        $details.find('#btn-save-profile').on('click', function () {
            // Validation and the server both report into the banner above the button; the inputs are
            // never cleared, so a correction can be made and retried immediately.
            var name = $name.val().trim();
            var email = $email.val().trim();
            if (!name) { showBanner($detailsError, 'Name cannot be empty.'); return; }
            if (email && email.indexOf('@') < 0) { showBanner($detailsError, 'Email address looks invalid.'); return; }
            $detailsError.addClass('hidden');
            api('PUT', '/api/profile', { name: name, email: email }).then(function (updated) {
                profileData = updated;
                toast('Profile updated.');
                refreshIdentity().then(renderProfile);
            }).catch(function (err) { showBanner($detailsError, err.message); });
        });
        $view.append($details);

        // ── Password ──
        var $password = $('<section class="profile-section">').append($('<h2>').text('Password'));
        if (!p.hasDashboardPassword) {
            $password.append($('<p class="muted">').text(
                'This account has no dashboard password yet, so it cannot be changed here. Ask an administrator to set one.'));
        } else {
            var $pwError = $('<div class="banner error hidden">');
            var $newPw = secretField('New Password', 'At least 12 characters.');
            var $confirmPw = secretField('Confirm New Password', 'Type the new password again.');
            var $oldPw = secretField('Old Password', 'Your current password, to confirm this is you.', 'current-password');

            $password
                .append($newPw.$field)
                .append($confirmPw.$field)
                .append($oldPw.$field)
                .append($pwError)
                .append($('<div class="toolbar">').append(
                    $('<button type="button" class="primary" id="btn-save-password">').text('Update')));

            $password.find('#btn-save-password').on('click', function () {
                var $button = $(this).prop('disabled', true);
                var body = {
                    currentPassword: $oldPw.$input.val(),
                    newPassword: $newPw.$input.val(),
                    confirmPassword: $confirmPw.$input.val()
                };
                // Every check reports and returns without touching the inputs — including the
                // server's answers — so a failed attempt keeps everything the user typed.
                if (!body.currentPassword) { showBanner($pwError, 'Enter your current password.'); $button.prop('disabled', false); return; }
                if (!body.newPassword) { showBanner($pwError, 'Enter a new password.'); $button.prop('disabled', false); return; }
                if (body.newPassword !== body.confirmPassword) { showBanner($pwError, 'The new passwords do not match.'); $button.prop('disabled', false); return; }
                if (body.newPassword.length < 12) { showBanner($pwError, 'New passwords must be at least 12 characters.'); $button.prop('disabled', false); return; }
                $pwError.addClass('hidden');
                api('PUT', '/api/profile/password', body).then(function () {
                    $newPw.$input.val(''); $confirmPw.$input.val(''); $oldPw.$input.val('');
                    showBanner($pwError, 'Password updated.', 'info');
                    toast('Password updated.');
                }).catch(function (err) { showBanner($pwError, err.message); })
                    .then(function () { $button.prop('disabled', false); });
            });
        }
        $view.append($password);

        // ── Read-only access ──
        var roles = (p.dashboardRoles || []).map(function (r) {
            return [{ text: r.label }, { text: r.description, cls: 'cell-wrap' }, heldCell()];
        });
        var models = (p.allowedModels || []).map(function (m) {
            return [{ text: m }, heldCell()];
        });
        var modules = (p.mcpModules || []).map(function (m) {
            return [{ text: m.name }, { text: m.key, cls: 'muted' }, heldCell()];
        });

        // Each section disappears entirely when there is nothing to list, so an account with no
        // model grants never sees a "Model Access" heading above an empty table.
        var sections = [
            accessSection('Roles', 'Roles are assigned by an administrator and cannot be changed here.',
                [{ text: 'Role' }, { text: 'What it allows' }, { text: 'Held', cls: 'cell-center' }], roles),
            accessSection('Model Access', null, [{ text: 'Model' }, { text: 'Allowed', cls: 'cell-center' }], models),
            accessSection('MCP Module Access', null, [{ text: 'Module' }, { text: 'Key' }, { text: 'Allowed', cls: 'cell-center' }], modules)
        ];
        sections.forEach(function ($section) { if ($section) $view.append($section); });

        // ── Self-service keys ──
        if (p.canManageOwnKeys) {
            var $keys = $('<section class="profile-section">')
                .append($('<h2>').text('My API keys'))
                .append($('<p class="muted">').text(
                    'Keys you mint here are time-limited — the maximum is ' + p.maxSelfIssuedKeyDays +
                    ' day(s). A key that goes unused for too long is removed automatically, and a key that has expired stops working until you renew it. ' +
                    'For security, a key can only be shown once, at the moment it is created.'));
            $keys.append($('<div class="toolbar">').append(
                $('<button type="button" class="primary" id="btn-new-own-key">').text('New API key')));
            $keys.append($('<div id="profile-keys"></div>'));
            $view.append($keys);
            $keys.find('#btn-new-own-key').on('click', ownKeyDialog);
        } else {
            profileKeys = [];
        }
    }

    function ownKeyDialog() {
        var max = (profileData && profileData.maxSelfIssuedKeyDays) || 120;
        var $label = $('<input type="text">');
        var $days = $('<input type="number" min="1" max="' + max + '" step="1">').val(max);
        var $body = $('<div>')
            .append($('<div class="field">').append($('<label>').text('Label')).append($label)
                .append($('<span class="hint">').text('What this key is for, e.g. "laptop" or "CI pipeline".')))
            .append($('<div class="field">').append($('<label>').text('Valid for (days)')).append($days)
                .append($('<span class="hint">').text('1 to ' + max + ' days. Model and MCP access come from your account, not the key.')))
            .append($('<div id="own-key-error" class="banner error hidden">'));

        function save() {
            var days = parseInt($days.val(), 10);
            if (!days || days < 1) { $('#own-key-error').removeClass('hidden').text('Enter how many days the key should be valid.'); return; }
            api('POST', '/api/profile/keys', { label: $label.val().trim(), days: days }).then(function (result) {
                closeModal();
                loadProfile();
                showKeyDialog('New API key', result.plainText,
                    'This key expires ' + new Date(result.key.expiresUtc).toLocaleString() +
                    '. Copy it now — for security it cannot be shown again, only renewed for a new one.',
                    false, 'you');
            }).catch(function (err) { $('#own-key-error').removeClass('hidden').text(err.message); });
        }

        openModal('New API key', $body, [
            { label: 'Cancel' },
            { label: 'Create', cls: 'primary', onClick: save }
        ]);
    }

    function renderProfileKeys() {
        var $host = profileBody ? profileBody.find('#profile-keys') : $();
        if (!$host.length) return;
        $host.empty();
        if (!profileKeys.length) {
            $host.append($('<p class="muted">').text('No API keys yet. Create one to call the proxy.'));
            return;
        }

        var $table = $('<table class="profile-table"><thead><tr><th>Label</th><th>Key</th><th>Created</th><th>Last used</th><th>Expires</th><th class="cell-center">Actions</th></tr></thead><tbody></tbody></table>');
        var $body = $table.find('tbody');
        profileKeys.forEach(function (k) {
            var $tr = $('<tr>');
            $tr.append($('<td>').text(k.label || '—'));
            $tr.append($('<td class="mono">').text(k.keyPrefix + '…'));
            $tr.append($('<td>').text(k.createdUtc ? new Date(k.createdUtc).toLocaleString() : '—'));
            $tr.append($('<td>').text(k.lastUsedUtc ? new Date(k.lastUsedUtc).toLocaleString() : 'never'));
            var $expires = $('<td>');
            if (!k.expiresUtc) $expires.text('never');
            else if (k.isExpired) $expires.addClass('text-error').text(new Date(k.expiresUtc).toLocaleString() + ' (expired)');
            else $expires.text(new Date(k.expiresUtc).toLocaleString() + ' · ' + k.daysRemaining + ' day(s) left');
            $tr.append($expires);

            var $actions = $('<td class="cell-center">');
            $actions.append($('<button type="button">').text('Renew').on('click', function () { renewOwnKey(k); }));
            $actions.append(' ');
            $actions.append($('<button type="button" class="danger">').text('Delete').on('click', function () { deleteOwnKey(k); }));
            $tr.append($actions);
            $body.append($tr);
        });
        $host.append($('<div class="table-wrap">').append($table));
    }

    function renewOwnKey(key) {
        openModal('Renew API key', $('<p>').text(
            'Renew "' + (key.label || key.keyPrefix) + '"? This issues a brand-new key rather than extending the current one, '
            + 'so the old key stops working immediately and you will need to copy the new one.'), [
            { label: 'Cancel' },
            {
                label: 'Renew', cls: 'primary', onClick: function () {
                    closeModal();
                    api('POST', '/api/profile/keys/' + key.id + '/renew').then(function (result) {
                        loadProfile();
                        showKeyDialog('Renewed API key', result.plainText,
                            'This replaced the previous key. Copy it now — it cannot be shown again.',
                            false, 'you');
                    }).catch(function (err) { toast(err.message, true); });
                }
            }
        ]);
    }

    function deleteOwnKey(key) {
        confirmDialog('Delete API key', 'Delete "' + (key.label || key.keyPrefix) +
            '"? Anything using it will stop authenticating immediately.', function () {
                api('DELETE', '/api/profile/keys/' + key.id).then(function () {
                    toast('Key deleted.');
                    loadProfile();
                });
            });
    }

    // ------------------------------------------------------------------ usage tab
    var USAGE_COLORS = ['#2563eb', '#16a34a', '#d97706', '#dc2626', '#7c3aed', '#0891b2', '#db2777', '#65a30d', '#ea580c', '#475569', '#0d9488', '#9333ea'];
    var usageState = { period: 'thisWeek', group: 'day', model: '', user: 'all', dayView: 'models' };
    var usageColorMap = {};
    var usageColorNext = 0;
    var lastUsageData = null;
    var usageResizeTimer = null;

    function usageColor(model) {
        if (!usageColorMap.hasOwnProperty(model)) {
            usageColorMap[model] = USAGE_COLORS[usageColorNext % USAGE_COLORS.length];
            usageColorNext++;
        }
        return usageColorMap[model];
    }

    function usagePad(n) { return (n < 10 ? '0' : '') + n; }
    function usageDateStr(d) { return d.getFullYear() + '-' + usagePad(d.getMonth() + 1) + '-' + usagePad(d.getDate()); }

    function usageRange(period) {
        var now = new Date();
        var y = now.getFullYear(), m = now.getMonth(), d = now.getDate();
        var from, to, dow;
        if (period === 'lastMonth') { from = new Date(y, m - 1, 1); to = new Date(y, m, 0); }
        else if (period === 'thisWeek') { dow = (now.getDay() + 6) % 7; from = new Date(y, m, d - dow); to = new Date(y, m, d); }
        else if (period === 'lastWeek') { dow = (now.getDay() + 6) % 7; from = new Date(y, m, d - dow - 7); to = new Date(y, m, d - dow - 1); }
        else if (period === 'last30') { from = new Date(y, m, d - 29); to = new Date(y, m, d); }
        else if (period === 'last90') { from = new Date(y, m, d - 89); to = new Date(y, m, d); }
        else { from = new Date(y, m, 1); to = new Date(y, m, d); }
        return { from: usageDateStr(from), to: usageDateStr(to) };
    }

    function loadUsage() {
        var range = usageRange(usageState.period);
        var url = '/api/usage?from=' + range.from + '&to=' + range.to + '&groupBy=' + usageState.group;
        // The browser's UTC offset (UTC minus local, minutes) lets the server bucket "By Day"
        // rows on the viewer's calendar days instead of the server's timezone.
        url += '&tzOffset=' + (new Date().getTimezoneOffset());
        if (usageState.model) url += '&model=' + encodeURIComponent(usageState.model);
        if (can('Admin') && usageState.user) url += '&userId=' + encodeURIComponent(usageState.user);
        api('GET', url).then(renderUsage).catch(function () { /* toast already shown */ });
    }
    loaders.usage = loadUsage;

    function renderUsage(data) {
        lastUsageData = data;
        $('#usage-range').text(data.from + ' \u2192 ' + data.to);

        // Rebuild model options only when unfiltered: a filtered response carries just the
        // selected model and would otherwise collapse the list.
        var $model = $('#usage-model');
        if (!usageState.model) {
            $model.empty().append($('<option>').val('').text('All models'));
            (data.models || []).forEach(function (m) { $model.append($('<option>').val(m).text(m)); });
        }

        // The user filter and the by-user breakdown are the cross-user part of the tab: Usage
        // Read-All and Admin hold them, plain Read Only does not.
        var seesAllUsers = can('ViewAllUsage');
        $('#usage-user-wrap').toggle(seesAllUsers);
        $('#usage-byuser-wrap').toggle(seesAllUsers);
        if (seesAllUsers) {
            var keepUser = usageState.user || 'all';
            var $user = $('#usage-user').empty().append($('<option>').val('all').text('All users'));
            if (currentIdentity && currentIdentity.username)
                $user.append($('<option>').val('me').text('Me (' + currentIdentity.username + ')'));
            (data.users || []).forEach(function (u) { $user.append($('<option>').val(String(u.id)).text(u.name)); });
            $user.val(keepUser);
            if (!$user.val()) { $user.val('all'); usageState.user = 'all'; }
        }

        var t = data.totals || {};
        var $cards = $('#usage-summary').empty();
        [
            ['Total tokens', fmt(t.totalTokens || 0)],
            ['Prompt tokens', fmt(t.promptTokens || 0)],
            ['Completion tokens', fmt(t.completionTokens || 0)],
            ['Avg P tok/s', fmtPromptSpeed(t.averagePromptTokensPerSecond)],
            ['Avg C tok/s', fmtPromptSpeed(t.averageCompletionTokensPerSecond)],
            ['Requests', fmt(t.requests || 0)],
            ['Cache hit', cacheHit(t.cachedPromptTokens, t.promptTokens)]
        ].forEach(function (pair) {
            $cards.append($('<div class="card usage-card">').append($('<h3>').text(pair[0]))
                .append($('<div class="usage-big">').text(pair[1])));
        });

        renderUsageChart(data);
        renderUsageLegend(data);
        if (seesAllUsers) renderUsageByUser(data);
        renderUsageDays(data, usageState.dayView);
    }

    function svgEl(tag, attrs) {
        var el = document.createElementNS('http://www.w3.org/2000/svg', tag);
        for (var k in attrs) if (attrs.hasOwnProperty(k)) el.setAttribute(k, attrs[k]);
        return el;
    }

    function usageNiceMax(value) {
        if (value <= 0) return 10;
        var exp = Math.pow(10, Math.floor(Math.log(value) / Math.LN10));
        var frac = value / exp;
        var nice = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10;
        return nice * exp;
    }

    function renderUsageChart(data) {
        var $wrap = $('#usage-chart').empty();
        var buckets = data.buckets || [];
        // Always fit the chart to the available width so it never scrolls horizontally;
        // bars scale to fit. The tab body scrolls vertically when content overflows.
        var width = Math.max($wrap.width() || 0, 1);
        var height = 260, padL = 64, padR = 12, padT = 12, padB = 34;
        var plotW = Math.max(1, width - padL - padR), plotH = height - padT - padB;
        var totals = buckets.map(function (b) { return b.totalTokens; }).concat([0]);
        var max = usageNiceMax(Math.max.apply(null, totals));
        var svg = svgEl('svg', { width: width, height: height, viewBox: '0 0 ' + width + ' ' + height, role: 'img' });

        var steps = 4, i;
        for (i = 0; i <= steps; i++) {
            var gy = padT + plotH - plotH * i / steps;
            svg.appendChild(svgEl('line', { x1: padL, y1: gy, x2: width - padR, y2: gy, 'class': 'usage-grid' }));
            var yLabel = svgEl('text', { x: padL - 8, y: gy + 4, 'text-anchor': 'end', 'class': 'usage-axis' });
            yLabel.textContent = fmt(Math.round(max * i / steps));
            svg.appendChild(yLabel);
        }

        var n = buckets.length || 1;
        var slot = plotW / n;
        var barW = Math.max(2, Math.min(48, slot * 0.7));
        var labelStep = Math.max(1, Math.ceil(n / Math.max(1, Math.floor(plotW / 70))));
        buckets.forEach(function (b, idx) {
            var x = padL + slot * idx + (slot - barW) / 2;
            var yCursor = padT + plotH;
            (b.byModel || []).forEach(function (m) {
                var h = max > 0 ? (m.totalTokens / max) * plotH : 0;
                if (h <= 0) return;
                yCursor -= h;
                var rect = svgEl('rect', { x: x, y: yCursor, width: barW, height: h, fill: usageColor(m.model), 'class': 'usage-bar' });
                var title = svgEl('title', {});
                title.textContent = b.label + ' \u2014 ' + m.model + ': ' + fmt(m.totalTokens) + ' tokens (' +
                    fmt(m.promptTokens) + ' prompt / ' + fmt(m.completionTokens) + ' completion)';
                rect.appendChild(title);
                svg.appendChild(rect);
            });
            if (idx % labelStep === 0) {
                var xLabel = svgEl('text', { x: padL + slot * idx + slot / 2, y: height - 10, 'text-anchor': 'middle', 'class': 'usage-axis' });
                xLabel.textContent = b.label;
                svg.appendChild(xLabel);
            }
        });

        if ((data.totals || {}).totalTokens === 0) {
            var empty = svgEl('text', { x: padL + plotW / 2, y: padT + plotH / 2, 'text-anchor': 'middle', 'class': 'usage-axis' });
            empty.textContent = 'No token usage in this range';
            svg.appendChild(empty);
        }
        $wrap.append(svg);
    }

    function renderUsageLegend(data) {
        var $l = $('#usage-legend').empty();
        (data.models || []).forEach(function (m) {
            $l.append($('<span class="usage-legend-item">')
                .append($('<span class="usage-swatch">').css('background', usageColor(m)))
                .append($('<span>').text(m)));
        });
    }

    function fmtPromptSpeed(value, digits) {
        return value > 0 ? Number(value).toFixed(digits === undefined ? 1 : digits) : '\u2014';
    }

    // Usage table sort state. Defaults reproduce today's server order (by-user/by-model totalTokens
    // desc, days by day asc), so the first paint is unchanged; clicking a header takes over.
    var usageByUserSort = { key: 'totalTokens', dir: 'desc' };
    var usageDaySort = { key: 'day', dir: 'asc' };
    var usageDayModelSort = { key: 'totalTokens', dir: 'desc' };
    var usageDayUserSort = { key: 'totalTokens', dir: 'desc' };

    function cacheRatio(o) { return o.promptTokens ? (o.cachedPromptTokens || 0) / o.promptTokens : null; }

    var USAGE_BYUSER_COLUMNS = [
        { label: '', cls: 'usage-caret' },
        { key: 'name', label: 'User', type: 'text', get: function (u) { return u.name; } },
        { key: 'requests', label: 'Requests', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.requests || 0; } },
        { key: 'promptTokens', label: 'Prompt', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.promptTokens || 0; } },
        { key: 'completionTokens', label: 'Completion', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.completionTokens || 0; } },
        { key: 'totalTokens', label: 'Total', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.totalTokens || 0; } },
        { key: 'avgP', label: 'Avg P tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.averagePromptTokensPerSecond || 0; } },
        { key: 'avgC', label: 'Avg C tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.averageCompletionTokensPerSecond || 0; } },
        { key: 'cacheHit', label: 'Cache hit', type: 'num', num: true, defaultDir: 'desc', get: cacheRatio },
        { label: 'Share', cls: 'usage-share-col' }
    ];
    var USAGE_DAY_COLUMNS = [
        { label: '', cls: 'usage-caret' },
        { key: 'day', label: 'Day', type: 'text', defaultDir: 'asc', get: function (d) { return d.day; } },
        { key: 'requests', label: 'Requests', type: 'num', num: true, defaultDir: 'desc', get: function (d) { return d.requests || 0; } },
        { key: 'promptTokens', label: 'Prompt', type: 'num', num: true, defaultDir: 'desc', get: function (d) { return d.promptTokens || 0; } },
        { key: 'completionTokens', label: 'Completion', type: 'num', num: true, defaultDir: 'desc', get: function (d) { return d.completionTokens || 0; } },
        { key: 'totalTokens', label: 'Total', type: 'num', num: true, defaultDir: 'desc', get: function (d) { return d.totalTokens || 0; } },
        { key: 'avgP', label: 'Avg P tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (d) { return d.averagePromptTokensPerSecond || 0; } },
        { key: 'avgC', label: 'Avg C tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (d) { return d.averageCompletionTokensPerSecond || 0; } },
        { key: 'cacheHit', label: 'Cache hit', type: 'num', num: true, defaultDir: 'desc', get: cacheRatio }
    ];
    var USAGE_DAY_MODEL_COLUMNS = [
        { key: 'model', label: 'Model', type: 'text', get: function (m) { return m.model; } },
        { key: 'requests', label: 'Requests', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.requests || 0; } },
        { key: 'promptTokens', label: 'Prompt', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.promptTokens || 0; } },
        { key: 'completionTokens', label: 'Completion', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.completionTokens || 0; } },
        { key: 'totalTokens', label: 'Total', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.totalTokens || 0; } },
        { key: 'cachedPromptTokens', label: 'Cached prompt', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.cachedPromptTokens || 0; } },
        { key: 'avgP', label: 'Avg P tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.averagePromptTokensPerSecond || 0; } },
        { key: 'avgC', label: 'Avg C tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.averageCompletionTokensPerSecond || 0; } },
        { key: 'cacheHit', label: 'Cache hit', type: 'num', num: true, defaultDir: 'desc', get: cacheRatio },
        { key: 'reasoningTokens', label: 'Reasoning', type: 'num', num: true, defaultDir: 'desc', get: function (m) { return m.reasoningTokens || 0; } }
    ];
    var USAGE_DAY_USER_COLUMNS = [
        { key: 'name', label: 'User', type: 'text', get: function (u) { return u.name; } },
        { key: 'requests', label: 'Requests', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.requests || 0; } },
        { key: 'promptTokens', label: 'Prompt', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.promptTokens || 0; } },
        { key: 'completionTokens', label: 'Completion', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.completionTokens || 0; } },
        { key: 'totalTokens', label: 'Total', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.totalTokens || 0; } },
        { key: 'avgP', label: 'Avg P tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.averagePromptTokensPerSecond || 0; } },
        { key: 'avgC', label: 'Avg C tok/s', type: 'num', num: true, defaultDir: 'desc', get: function (u) { return u.averageCompletionTokensPerSecond || 0; } },
        { key: 'cacheHit', label: 'Cache hit', type: 'num', num: true, defaultDir: 'desc', get: cacheRatio }
    ];

    // One inner-breakdown row: a model row (10 cells) or a user row (8 cells).
    function usageModelRow(m) {
        return $('<tr>')
            .append($('<td>').text(m.model))
            .append($('<td class="num">').text(fmt(m.requests)))
            .append($('<td class="num">').text(fmt(m.promptTokens)))
            .append($('<td class="num">').text(fmt(m.completionTokens)))
            .append($('<td class="num">').text(fmt(m.totalTokens)))
            .append($('<td class="num">').text(fmt(m.cachedPromptTokens)))
            .append($('<td class="num">').text(fmtPromptSpeed(m.averagePromptTokensPerSecond)))
            .append($('<td class="num">').text(fmtPromptSpeed(m.averageCompletionTokensPerSecond)))
            .append($('<td class="num">').text(cacheHit(m.cachedPromptTokens, m.promptTokens)))
            .append($('<td class="num">').text(fmt(m.reasoningTokens)));
    }
    function usageUserRow(u) {
        return $('<tr>')
            .append($('<td>').text(u.name))
            .append($('<td class="num">').text(fmt(u.requests)))
            .append($('<td class="num">').text(fmt(u.promptTokens)))
            .append($('<td class="num">').text(fmt(u.completionTokens)))
            .append($('<td class="num">').text(fmt(u.totalTokens)))
            .append($('<td class="num">').text(fmtPromptSpeed(u.averagePromptTokensPerSecond)))
            .append($('<td class="num">').text(fmtPromptSpeed(u.averageCompletionTokensPerSecond)))
            .append($('<td class="num">').text(cacheHit(u.cachedPromptTokens, u.promptTokens)));
    }

    function renderUsageByUser(data) {
        var $wrap = $('#usage-byuser').empty();
        var list = data.byUser || [];
        if (!list.length) { $wrap.append($('<p class="muted">').text('No usage in this range.')); return; }
        // The bar is each user's share of the whole range total, not of the largest user, so the
        // segments add up to the full bar (top user at 100% only when they used everything).
        // Unattributed traffic arrives as its own "Unattributed" row from /api/usage, which keeps
        // the bar honest even when a share can't be named.
        var totalTokens = data.totals && data.totals.totalTokens ? data.totals.totalTokens : 0;
        if (!totalTokens) totalTokens = Math.max.apply(null, list.map(function (u) { return u.totalTokens; }).concat([1]));
        var $table = $('<table class="usage-byuser-table">');
        var $head = $('<thead>').append($('<tr>'));
        renderSortableHead($head.children('tr'), USAGE_BYUSER_COLUMNS, usageByUserSort, function () { renderUsageByUser(data); });
        var $tbody = $('<tbody>');
        sortRows(list, USAGE_BYUSER_COLUMNS, usageByUserSort).forEach(function (u) {
            var pct = totalTokens ? u.totalTokens / totalTokens * 100 : 0;
            var $row = $('<tr class="usage-day-row">')
                .append($('<td class="usage-caret">').text('\u25b8'))
                .append($('<td>').text(u.name))
                .append($('<td class="num">').text(fmt(u.requests)))
                .append($('<td class="num">').text(fmt(u.promptTokens)))
                .append($('<td class="num">').text(fmt(u.completionTokens)))
                .append($('<td class="num">').text(fmt(u.totalTokens)))
                .append($('<td class="num">').text(fmtPromptSpeed(u.averagePromptTokensPerSecond)))
                .append($('<td class="num">').text(fmtPromptSpeed(u.averageCompletionTokensPerSecond)))
                .append($('<td class="num">').text(cacheHit(u.cachedPromptTokens, u.promptTokens)))
                .append($('<td class="usage-share-col">').append($('<div class="usage-share">')
                    .attr('title', u.name + ': ' + pct.toFixed(1) + '% of tokens')
                    .append($('<div class="usage-share-fill">').css('width', pct + '%'))));
            // Expandable per-model breakdown for this user (u.models comes from /api/usage).
            var $detail = $('<tr class="usage-day-detail hidden">').append($('<td colspan="10">'));
            var $inner = $('<table class="usage-model-table">').append($('<thead>').append($('<tr>')
                .append('<th>Model</th><th>Requests</th><th>Prompt</th><th>Completion</th><th>Total</th><th>Cached prompt</th><th>Avg P tok/s</th><th>Avg C tok/s</th><th>Cache hit</th><th>Reasoning</th>')));
            var $innerBody = $('<tbody>');
            var models = u.models || [];
            if (models.length) models.forEach(function (m) { $innerBody.append(usageModelRow(m)); });
            else $innerBody.append($('<tr>').append($('<td colspan="10" class="muted">').text('No model breakdown in this range.')));
            $detail.find('td').append($inner.append($innerBody));
            $row.on('click', function () {
                var wasOpen = !$detail.hasClass('hidden');
                $detail.toggleClass('hidden', wasOpen);
                $row.toggleClass('open', !wasOpen);
                $row.find('.usage-caret').text(wasOpen ? '\u25b8' : '\u25be');
            });
            $tbody.append($row).append($detail);
        });
        $wrap.append($('<div class="table-wrap">').append($table.append($head).append($tbody)));
    }

    function renderUsageDays(data, viewMode) {
        var $table = $('#usage-day-table');
        // Remember which days are expanded so a sort re-render keeps them open.
        var openDays = {};
        $table.children('tbody').children('tr.usage-day-row.open').each(function () {
            openDays[$(this).attr('data-day')] = true;
        });

        var $head = $table.children('thead').children('tr');
        renderSortableHead($head, USAGE_DAY_COLUMNS, usageDaySort, function () { renderUsageDays(data, viewMode); });

        var $tbody = $table.children('tbody').empty();
        var days = data.days || [];
        if (!days.length) {
            $tbody.append($('<tr>').append($('<td colspan="9" class="muted">').text('No token usage in this range.')));
            return;
        }
        var showUsers = viewMode === 'users';
        var innerColumns = showUsers ? USAGE_DAY_USER_COLUMNS : USAGE_DAY_MODEL_COLUMNS;
        var innerSort = showUsers ? usageDayUserSort : usageDayModelSort;

        sortRows(days, USAGE_DAY_COLUMNS, usageDaySort).forEach(function (d) {
            var $row = $('<tr class="usage-day-row">')
                .attr('data-day', d.day)
                .append($('<td class="usage-caret">').text('\u25b8'))
                .append($('<td>').text(d.day))
                .append($('<td class="num">').text(fmt(d.requests)))
                .append($('<td class="num">').text(fmt(d.promptTokens)))
                .append($('<td class="num">').text(fmt(d.completionTokens)))
                .append($('<td class="num">').text(fmt(d.totalTokens)))
                .append($('<td class="num">').text(fmtPromptSpeed(d.averagePromptTokensPerSecond)))
                .append($('<td class="num">').text(fmtPromptSpeed(d.averageCompletionTokensPerSecond)))
                .append($('<td class="num">').text(cacheHit(d.cachedPromptTokens, d.promptTokens)));
            var $detail = $('<tr class="usage-day-detail hidden">').append($('<td colspan="9">'));
            var $inner = $('<table class="usage-model-table">').append($('<thead>').append($('<tr>'))).append($('<tbody>'));
            var innerRows = showUsers ? (d.users || []) : (d.models || []);
            // The inner breakdown is sortable too; a header click re-renders the whole day table
            // (open days are restored above), so every breakdown stays consistent.
            renderSortableHead($inner.children('thead').children('tr'), innerColumns, innerSort, function () { renderUsageDays(data, viewMode); });
            var $innerBody = $inner.children('tbody').empty();
            sortRows(innerRows, innerColumns, innerSort).forEach(function (r) {
                $innerBody.append(showUsers ? usageUserRow(r) : usageModelRow(r));
            });
            $detail.find('td').append($inner);
            $row.on('click', function () {
                var wasOpen = !$detail.hasClass('hidden');
                $detail.toggleClass('hidden', wasOpen);
                $row.toggleClass('open', !wasOpen);
                $row.find('.usage-caret').text(wasOpen ? '\u25b8' : '\u25be');
            });
            if (openDays[d.day]) {
                $detail.removeClass('hidden');
                $row.addClass('open');
                $row.find('.usage-caret').text('\u25be');
            }
            $tbody.append($row).append($detail);
        });
    }

    $('#usage-period').on('change', function () { usageState.period = $(this).val(); loadUsage(); });
    $('#usage-group').on('change', function () { usageState.group = $(this).val(); loadUsage(); });
    $('#usage-model').on('change', function () { usageState.model = $(this).val() || ''; loadUsage(); });
    $('#usage-user').on('change', function () { usageState.user = $(this).val() || 'all'; loadUsage(); });
    $('#usage-day-view').on('change', function () { usageState.dayView = $(this).val() || 'models'; renderUsageDays(lastUsageData, usageState.dayView); });
    $('#btn-refresh-usage').on('click', loadUsage);
    $(window).on('resize', function () {
        if (activeTab !== 'usage' || !lastUsageData) return;
        clearTimeout(usageResizeTimer);
        usageResizeTimer = setTimeout(function () { renderUsageChart(lastUsageData); }, 150);
    });

    // ------------------------------------------------------------------ settings tab
    var SETTINGS_SCHEMA = [
        {
            title: 'Startup', fields: [
                { path: 'startWithDashboardOpen', label: 'Start with dashboard open', type: 'bool', hint: 'Open the web dashboard in a browser when the proxy launches. Applies on next launch.' },
                { path: 'runAsAdministrator', label: 'Run as administrator', type: 'bool', hint: 'Request elevation on next launch. Needed for binding privileged addresses.' }
            ]
        },
        {
            title: 'Proxy', fields: [
                { path: 'listenPort', label: 'Listen port', type: 'number', hint: '1–65535. Applies after proxy restart.' },
                { path: 'listenAddress', label: 'Listen address', type: 'listenAddress', hint: 'localhost, 0.0.0.0, or a specific IP. Suggestions are the addresses bound on this machine right now; anything else is still accepted.' },
                { path: 'autoStartProxy', label: 'Auto-start proxy on launch', type: 'bool' },
                { path: 'allowMultipleInstances', label: 'Allow multiple instances', type: 'bool', hint: 'Applies on next launch. Off = a second launch shows "already running" and exits.' },
                { path: 'maxConcurrentRequests', label: 'Max concurrent requests', type: 'number' },
                { path: 'maxRequestBodyBytes', label: 'Max request body (bytes)', type: 'number' },
                { path: 'enableCors', label: 'Enable CORS', type: 'bool' }
            ]
        },
        {
            title: 'Deployment', fields: [
                { path: 'teamCityVersion', label: 'TeamCity version', type: 'text', hint: 'Free text, shown on the Help tab\u2019s Build card. Any value is accepted; leave blank to unset. The assembly version increments by itself and does not depend on this.' },
                { path: 'octopusVersion', label: 'Octopus version', type: 'text', hint: 'Free text, shown on the Help tab\u2019s Build card. Any value is accepted; leave blank to unset.' }
            ]
        },
        {
            title: 'Modules', fields: [
                { path: 'moduleDirectory', label: 'Modules folder', type: 'text', hint: 'Absolute path scanned on startup and by \u201cScan folder\u201d on the MCP tab. Each level is searched up to three deep for a folder holding a module (manifest.json or a DLL implementing the module contract) or a .kaeomod package. Blank disables folder scanning and falls back to KAEO_MODULE_SEED_DIRECTORY.' }
            ]
        },
        {
            title: 'Logging & capture', fields: [
                { path: 'maxLogEntries', label: 'Max in-memory log entries', type: 'number' },
                { path: 'collectRequestDetails', label: 'Collect request details', type: 'bool', hint: 'Stores the client\u2019s request body and the upstream-bound body in full. A model\u2019s mapping can still replace them with a redaction marker \u2014 "Redact captured request bodies", off by default.' },
                { path: 'collectResponseDetails', label: 'Collect response details', type: 'bool', hint: 'Stores the response body in full. A model\u2019s mapping can still replace it with a redaction marker \u2014 "Redact captured response bodies", off by default.' },
                { path: 'debugMode', label: 'Debug mode (raw upstream capture)', type: 'bool' },
                { path: 'hideHeartbeatLogs', label: 'Hide heartbeat logs', type: 'bool' },
                { path: 'useIrTranslation', label: 'Use IR translation', type: 'bool', hint: 'Translate requests through the proxy\u2019s intermediate representation before forwarding them upstream.' },
                { path: 'enableIncludeUsage', label: 'Include usage in upstream requests', type: 'bool', hint: 'Inject stream_options.include_usage: true into upstream requests so the upstream reports real token counts.' },
                { path: 'collectNonProxiedCategories', label: 'Non-proxied traffic to log', type: 'categorySet', hint: 'Which non-proxied request categories are captured: health probes, version/explorer hits, CORS preflight, local stubs, and rejected requests.' },
                { path: 'logging.logRetentionHours', label: 'Log retention (hours)', type: 'number', hint: '0 or more. Hours of request history kept in the database; 0 keeps everything. Applies immediately.' },
                { path: 'logging.maxLogEntriesWithBodies', label: 'Max entries with bodies', type: 'number', hint: '0 or more, capped at Max in-memory log entries. How many of the newest entries keep their captured request/response bodies. Applies immediately.' },
                { path: 'logging.minimumLevel', label: 'Minimum level', type: 'levels', hint: 'Serilog floor for the application log. Applies immediately.' },
                { path: 'logging.heartbeatMinimumLevel', label: 'Heartbeat failure level', type: 'levels', hint: 'Separate floor for periodic upstream heartbeat failures, so a flaky upstream can be quieted without hiding everything else. Applies immediately.' },
                { path: 'logging.appLogFileSizeLimitMb', label: 'App log file size limit (MB)', type: 'number', hint: '1–1000. Size at which the rolling application log rolls. Applies on the next logger restart.' },
                { path: 'logging.appLogRetainedFileCount', label: 'App log files to keep', type: 'number', hint: '1–999. Rolled files retained before the oldest is deleted. Applies on the next logger restart.' },
                { path: 'logging.logDirectory', label: 'Log directory', type: 'text', hint: 'Absolute folder for text log files. Blank restores the default under the data directory (KAEO_DATA_DIRECTORY). Applies after restart.' },
                { path: 'logging.applicationDatabasePath', label: 'Application database', type: 'text', hint: 'Full file path for the SQLite database, including the directory. Blank restores the default under the data directory. Applies after restart \u2014 move the existing file before restarting or history will look empty.' }
            ]
        },
        {
            title: 'Streaming & health', fields: [
                { path: 'enableSseKeepAlive', label: 'SSE keep-alive', type: 'bool' },
                { path: 'sseKeepAliveIntervalSeconds', label: 'SSE keep-alive interval (s)', type: 'number' },
                { path: 'heartbeatIntervalSeconds', label: 'Heartbeat interval (s)', type: 'number' }
            ]
        },
        {
            title: 'Model auto-management', fields: [
                { path: 'enableModelAutoDiscovery', label: 'Enable auto-management', type: 'bool', hint: 'Polls the upstream of every auto-managed model and takes mappings out of service whose model is gone. Never adds models — registration is API/editor only.' },
                { path: 'modelAutoDiscoveryIntervalSeconds', label: 'Scan interval (s)', type: 'number', hint: '15–3600. How often each auto-managed upstream is polled.' },
                { path: 'modelAutoDiscoveryOfflineMinutes', label: 'Offline grace (minutes)', type: 'number', hint: '1–1440. How long a model must be absent or unreachable before it is taken out of service.' },
                { path: 'modelDiscoveryTimeoutSeconds', label: 'Upstream probe timeout (s)', type: 'number', hint: '5–120. How long each upstream model-list probe may take before it counts as unreachable.' }
            ]
        },
        {
            title: 'Context compaction', fields: [
                { path: 'compactionFallbackContextTokens', label: 'Fallback context tokens', type: 'number', hint: '1024–1048576. Context size assumed for models that do not report one.' },
                { path: 'compactionTargetTokens', label: 'Compaction target tokens', type: 'number', hint: '0–1048576. Size compaction aims to shrink the context to. 0 uses the default.' },
                { path: 'maxConcurrentCompactions', label: 'Max concurrent compactions', type: 'number', hint: '1–16. How many summarizations may run at once.' },
                { path: 'enableCopilotCompactionRouting', label: 'Copilot compaction routing', type: 'bool', hint: 'Route Copilot-style compaction requests through the proxy\u2019s own summarizer.' },
                { path: 'copilotCompactionModelName', label: 'Compaction model', type: 'models', hint: 'Model used for compaction summarization, chosen from the registered models. (none) clears the override.' },
                { path: 'compactionStoredPromptName', label: 'Compaction stored prompt', type: 'storedPrompts', hint: 'Named stored prompt prepended to summarization requests. (none) clears it.' }
            ]
        },
        {
            title: 'Decision flows', fields: [
                { path: 'enableDecisionFlows', label: 'Enable decision flows', type: 'bool', hint: 'Master switch. Off, flow mappings stream straight from their fast model with no gates — the proxy behaves exactly as before flows existed.' },
                { path: 'decisionModelName', label: 'Decision model', type: 'models', hint: 'Small deterministic model used for every verdict call (route, sufficiency, quality audit): max_tokens=1, temperature=0. (none) fails every gate open.' },
                { path: 'decisionRerankThreshold', label: 'Rerank threshold', type: 'number', hint: '0–1. Chunks scoring below this are dropped; zero survivors means no RAG injection. Default 0.45.' },
                { path: 'decisionVerificationAction', label: 'On verification FAIL', type: 'select', options: ['SilentRetry', 'WarnBanner', 'Off'], hint: 'What a flow does when the quality-audit gate fails: second pass on the strong model, a warning banner in the stream, or leave the draft as final.' },
                { path: 'decisionFlowMaxTotalRetries', label: 'Max total retries', type: 'number', hint: 'Hard cap on refinement retries across the whole flow run. Per-step retry limits bound each loop; this bounds the graph so a chain of failing gates can never refine forever. Default 3.' }
            ]
        },
        {
            title: 'Diagnostics and API documents', fields: [
                { path: 'enablePerformanceSampling', label: 'Performance sampling', type: 'bool' },
                { path: 'enableApiExplorer', label: 'Proxy API explorer', type: 'bool', hint: 'Serves the proxy OpenAPI document and the Scalar UI at /scalar. The Dashboard card and Help link to them only while this is on.' },
                { path: 'enableRegistrationApiSpec', label: 'Registration API document', type: 'bool', hint: 'Serves /api/mappings/openapi.json to the registration roles. Off answers 404 there and hides every link to it.' }
            ]
        },
        {
            title: 'Proxy access security', fields: [
                { path: 'proxySecurity.requireApiKey', label: 'Require API key on proxy requests', type: 'bool', hint: 'Every model request must present a valid user API key (Users tab). Health and version probes stay public.', confirmOff: 'Turning this off lets any client call the proxy without an API key — every model becomes reachable by anyone who can reach the listen address.\n\nOnly do this on a trusted, loopback-only network.\n\nDisable the API key requirement?' },
                { path: 'mcpAccess', label: 'MCP server access', type: 'note', hint: 'Always required: every MCP client must present a proxy API key whose user has "Allow MCP server access" (Users tab). Admin users always pass; each user\'s module list scopes the tools their session sees. There is no shared credential — MCP is permissioned per user, like the rest of the proxy.' },
                { path: 'proxySecurity.maxSelfIssuedKeyDays', label: 'Max self-service key lifetime (days)', type: 'number', hint: '1–3650. Ceiling on the lifetime a user may ask for when minting their own key from the Profile dialog. Keys an administrator creates are not bound by it.' },
                { path: 'proxySecurity.unusedKeyRetentionDays', label: 'Delete keys unused for (days)', type: 'number', hint: '0–3650. A key never presented to the proxy for this many days is removed automatically and the deletion is noted in the Sys Log. 0 disables the sweep.' }
            ]
        },
        {
            title: 'Web dashboard (applies after restart)', fields: [
                { path: 'webDashboard.enabled', label: 'Dashboard enabled', type: 'bool' },
                { path: 'webDashboard.port', label: 'Port (0 = proxy port + 1)', type: 'number' },
                { path: 'webDashboard.listenAddress', label: 'Listen address', type: 'listenAddress', hint: 'Blank follows the proxy listen address. 0.0.0.0 publishes the dashboard to every interface.' },
                { path: 'webDashboard.requireLogin', label: 'Require login', type: 'bool', hint: 'Applies immediately. Off = anyone who can reach the dashboard gets full admin access — use only on a trusted network.' },
                { path: 'webDashboard.scheme', label: 'Scheme', type: 'select', options: ['Http', 'Https'] },
                { path: 'webDashboard.certificateCredentialName', label: 'HTTPS certificate credential', type: 'credentials', hint: 'HTTPS only. Store the PFX (base64) or PEM certificate on the Credentials tab, then select it here.' }
            ]
        }
    ];

    // A stored value that is no longer offered — a deleted model, a renamed stored prompt — has to
    // stay selectable. Left out of the list, the select falls back to its blank option and the next
    // unrelated Save writes the blank back, clearing a setting the operator never touched.
    function keepKnownValue($select, value) {
        if (!value) return;
        var found = $select.children('option').filter(function () { return this.value === value; }).length > 0;
        if (!found) $('<option>').val(value).text(value + ' (no longer available)').appendTo($select);
    }

    // ------------------------------------------------------------------ shared form renderer
    //
    // Every settings form in the dashboard is drawn by this: the app's own Settings tab and each
    // module's Configure page. One set of control builders means a checkbox, a credential picker or
    // a bounded number looks, reads and saves identically wherever it appears — and a module never
    // supplies markup, it only describes its page declaratively (Core's ModuleSettingsSchema).
    // The kind names here are the contract and map one-to-one onto ModuleSettingsKind.

    var FORM_SKIP = { skipped: true };

    var FORM = (function () {
        var seq = 0;

        function normalize(spec) {
            return {
                path: spec.path || spec.key,
                label: spec.label,
                kind: spec.kind || spec.type || 'text',
                hint: spec.hint,
                readOnly: !!spec.readOnly,
                options: (spec.options || []).map(function (o) {
                    return { value: o.value !== undefined ? o.value : o.v, label: o.label || o.l };
                }),
                min: spec.min,
                max: spec.max,
                step: spec.step,
                placeholder: spec.placeholder,
                itemLabelPath: spec.itemLabelPath,
                addLabel: spec.addLabel,
                itemKeyImmutable: spec.itemKeyImmutable,
                fixedList: spec.fixedList,
                visibleWhen: spec.visibleWhen,
                itemFields: spec.itemFields,
                onBoolChange: spec.onBoolChange,
                reloadOnSave: spec.reloadOnSave
            };
        }

        // Visibility is evaluated against the document being edited, so a group appears or disappears
        // as soon as the operator changes the choice it depends on, before anything is saved.
        // A condition is an any-of over its values, and every clause in `all` must hold as well.
        function matches(cond, values) {
            if (!cond) return true;
            if (!satisfies(cond, values)) return false;
            return (cond.all || []).every(function (clause) { return matches(clause, values); });
        }

        function satisfies(cond, values) {
            var actual = getPath(values, cond.path);
            var accepted = [];
            if (cond.value !== undefined && cond.value !== null) accepted.push(String(cond.value));
            (cond.values || []).forEach(function (v) {
                if (v !== undefined && v !== null) accepted.push(String(v));
            });
            var text = typeof actual === 'boolean'
                ? (actual ? 'true' : 'false')
                : (actual === null || actual === undefined) ? '' : String(actual);
            return accepted.some(function (a) { return text.toLowerCase() === a.toLowerCase(); });
        }

        function blankValue(f) {
            switch (f.kind) {
                case 'bool': return false;
                case 'int':
                case 'number': return (f.min !== undefined && f.min !== null) ? f.min : 0;
                case 'enum': return f.options.length ? f.options[0].value : '';
                case 'stringList':
                case 'records': return [];
                default: return '';
            }
        }

        function labelled(f) {
            var $field = $('<div class="field">');
            $field.append($('<label>').attr('for', 'f-' + seq).text(f.label));
            if (f.hint) $field.append($('<span class="hint">').text(f.hint));
            return $field;
        }

        // Option lists for credentials and models live on other endpoints, so they arrive after the
        // form renders. The select stays disabled until they do: an enabled empty select would let
        // Save submit a blank and quietly clear a stored value the operator never touched.
        function loadChoices($select, kind, ctx, current) {
            var result = ctx.refresh ? ctx.refresh(kind) : null;
            if (!result || !result.then) {
                keepKnownValue($select, current);
                $select.val(current || '');
                return;
            }
            $select.prop('disabled', true);
            result.then(function (values) {
                var seen = {};
                $select.children('option').each(function () { seen[this.value] = true; });
                (values || []).forEach(function (v) {
                    if (v && !seen[v]) $('<option>').val(v).text(v).appendTo($select);
                });
                keepKnownValue($select, current);
                $select.val(current || '').prop('disabled', false);
            }, function () {
                keepKnownValue($select, current);
                $select.val(current || '').prop('disabled', false);
            });
        }

        function control(f, value, ctx) {
            var id = 'f-' + (++seq);
            var $field = $('<div class="field">');
            var read = function () { return FORM_SKIP; };

            switch (f.kind) {
                case 'note': {
                    // Informational row with no input, so Save never submits it.
                    $field.addClass('span-2');
                    $field.append($('<label>').text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    break;
                }

                case 'bool': {
                    var $check = $('<input type="checkbox">').attr('id', id).prop('checked', value === true);
                    $field.addClass('bool');
                    $field.append($check).append($('<label>').attr('for', id).text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    read = function () { return $check.is(':checked'); };
                    if (f.onBoolChange) $check.on('change', function () { f.onBoolChange($check.is(':checked')); });
                    break;
                }

                case 'int':
                case 'number': {
                    var $num = $('<input type="number">').attr('id', id)
                        .val((value === undefined || value === null) ? '' : value);
                    if (f.min !== undefined && f.min !== null) $num.attr('min', f.min);
                    if (f.max !== undefined && f.max !== null) $num.attr('max', f.max);
                    $num.attr('step', (f.step !== undefined && f.step !== null) ? f.step : (f.kind === 'int' ? '1' : 'any'));
                    $field.append($('<label>').attr('for', id).text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    $field.append($num);
                    read = function () {
                        var n = parseFloat($num.val());
                        return isNaN(n) ? FORM_SKIP : n;
                    };
                    break;
                }

                case 'multiline': {
                    var $multi = $('<textarea rows="4">').attr('id', id)
                        .val(value === undefined || value === null ? '' : value);
                    if (f.placeholder) $multi.attr('placeholder', f.placeholder);
                    $field.addClass('span-2');
                    $field.append($('<label>').attr('for', id).text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    $field.append($multi);
                    read = function () { return $multi.val(); };
                    break;
                }

                case 'secret': {
                    var $secret = $('<input type="password" autocomplete="new-password">').attr('id', id)
                        .val(value || '').attr('placeholder', f.placeholder || '(unchanged)');
                    $field.append($('<label>').attr('for', id).text(f.label));
                    $field.append($('<span class="hint">').text(f.hint || 'Leave blank to keep the stored value.'));
                    $field.append(window.KaeoSecrets.attachSecretToggle($secret, f.label));
                    // Blank means "unchanged", never "cleared" — a settings page can be shown and
                    // saved without the secret ever being read back off the server.
                    read = function () { return $secret.val() ? $secret.val() : FORM_SKIP; };
                    break;
                }

                case 'enum':
                case 'credential':
                case 'model':
                case 'listenAddress':
                case 'storedPrompts': {
                    var $sel = $('<select>').attr('id', id);
                    if (f.kind !== 'enum') $sel.append($('<option>').val('').text(f.kind === 'credential' ? '(none)' : '(default)'));
                    if (f.kind === 'enum') {
                        f.options.forEach(function (o) { $sel.append($('<option>').val(o.value).text(o.label)); });
                    } else {
                        (ctx.choices[f.kind] || []).forEach(function (v) { $sel.append($('<option>').val(v).text(v)); });
                        loadChoices($sel, f.kind, ctx, value);
                    }
                    keepKnownValue($sel, value);
                    $sel.val(value || '');
                    $field.append($('<label>').attr('for', id).text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    $field.append($sel);
                    read = function () { return $sel.val() || ''; };
                    break;
                }

                case 'categorySet': {
                    // Multi-select rendered as a checkbox list: a dropdown of eight categories where
                    // the whole point is seeing which are ticked.
                    var $boxes = $('<div class="check-row">');
                    var wanted = Array.isArray(value) ? value : [];
                    var checks = [];
                    f.options.forEach(function (o) {
                        var boxId = id + '-' + checks.length;
                        var $box = $('<input type="checkbox">').attr('id', boxId)
                            .prop('checked', wanted.indexOf(o.value) >= 0).data('value', o.value);
                        $boxes.append($('<label>').attr('for', boxId).append($box).append($('<span>').text(o.label)));
                        checks.push($box);
                    });
                    $field.addClass('span-2');
                    $field.append($('<label>').text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    $field.append($boxes);
                    read = function () {
                        return checks.filter(function (c) { return c.is(':checked'); })
                            .map(function (c) { return c.data('value'); });
                    };
                    break;
                }

                case 'stringList': {
                    // Editable list of strings. A textarea of newline-separated values is the same
                    // affordance the desktop uses for its command allowlist, and it keeps a long
                    // list readable.
                    var $lines = $('<textarea rows="5">').attr('id', id)
                        .val((Array.isArray(value) ? value : []).join('\n'));
                    if (f.placeholder) $lines.attr('placeholder', f.placeholder);
                    $field.addClass('span-2');
                    $field.append($('<label>').attr('for', id).text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    $field.append($lines);
                    read = function () {
                        return $lines.val().split(/\r?\n/).map(function (s) { return s.trim(); })
                            .filter(function (s) { return s.length > 0; });
                    };
                    break;
                }

                case 'records': {
                    read = recordsControl(f, value, ctx, $field, id);
                    break;
                }

                default: {
                    var $text = $('<input type="text">').attr('id', id).val(value === undefined || value === null ? '' : value);
                    if (f.placeholder) $text.attr('placeholder', f.placeholder);
                    if (f.readOnly) $text.prop('readonly', true);
                    $field.append($('<label>').attr('for', id).text(f.label));
                    if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                    $field.append($text);
                    read = function () { return $text.val(); };
                }
            }

            return { $field: $field, read: read, spec: f };
        }

        // A list of records — providers, repositories, channels, rules. Each item is edited through
        // the same control builders as everything else, and is written back onto a copy of the
        // object it came from, so properties the schema does not mention survive the round trip.
        function recordsControl(f, value, ctx, $field, id) {
            $field.addClass('span-2');
            $field.append($('<label>').text(f.label));
            if (f.hint) $field.append($('<span class="hint">').text(f.hint));

            var $list = $('<div class="record-list">');
            var $wrap = $('<div>').append($list);
            var items = [];   // { base, controls, $box }

            function titleOf(entry) {
                var label = f.itemLabelPath ? getPath(entry.base, f.itemLabelPath) : '';
                return label || '(unnamed)';
            }

            // What this row currently says: the stored object overlaid with every visible control.
            // A condition on an item field is relative to its own row, not to the document — each
            // channel picks its own provider, so each row shows the inputs that provider needs.
            function rowValues(entry) {
                var out = $.extend(true, {}, entry.base);
                entry.controls.forEach(function (c) {
                    if (!matches(c.spec.visibleWhen, out)) return;
                    var v = c.read();
                    if (v !== FORM_SKIP && c.spec.path) setPath(out, c.spec.path, v);
                });
                return out;
            }

            function refreshRows() {
                items.forEach(function (entry) {
                    var live = rowValues(entry);
                    entry.controls.forEach(function (c) {
                        c.$field.toggle(matches(c.spec.visibleWhen, live));
                    });
                    entry.$box.children('.record-title').text(titleOf(entry));
                });
            }

            function addItem(original) {
                var base = original && typeof original === 'object' ? $.extend(true, {}, original) : {};
                var entry = { base: base, controls: [] };
                var $box = $('<div class="record-item">');
                var $head = $('<div class="record-head">');
                entry.$box = $box;
                var $title = $('<span class="record-title">');
                $head.append($title);

                var $itemGrid = $('<div class="field-grid">');
                (f.itemFields || []).forEach(function (spec) {
                    var itemSpec = normalize(spec);
                    var v = getPath(base, itemSpec.path);
                    if (v === undefined && !Object.prototype.hasOwnProperty.call(base, itemSpec.path)) {
                        v = blankValue(itemSpec);
                        setPath(base, itemSpec.path, v);
                    }
                    // A record's key identifies the row on the server, so an existing record cannot
                    // be renamed through the form — the desktop enforces the same rule.
                    if (f.itemKeyImmutable && itemSpec.path === f.itemLabelPath && Object.keys(base).length)
                        itemSpec.readOnly = true;
                    var c = control(itemSpec, v, ctx);
                    c.$field.addClass('record-field');
                    c.$field.find('input, select, textarea').on('change', refreshRows);
                    entry.controls.push(c);
                    $itemGrid.append(c.$field);
                });

                var $remove = $('<button type="button" class="danger small">').text('Remove')
                    .on('click', function () {
                        items.splice(items.indexOf(entry), 1);
                        $box.remove();
                    });
                if (f.fixedList) $remove.prop('disabled', true).attr('title', 'This list is defined by the module.');
                $head.append($remove);

                // Actions the schema marks inline sit beside the row they act on, keyed by what the
                // row is labelled with — the same key the Operations bar would have sent.
                (ctx.actions || []).forEach(function (a) {
                    if (!a.inlineRecords || a.recordListPath !== f.path) return;
                    var $btn = $('<button type="button" class="small">').text(a.label);
                    if (a.hint) $btn.attr('title', a.hint);
                    $btn.on('click', function () {
                        if (a.confirm && !window.confirm(a.confirm)) return;
                        var key = titleOf(entry);
                        if (key === '(unnamed)') {
                            toast('Give this row a ' + (f.itemLabelPath || 'name') + ' first.', true);
                            return;
                        }
                        $btn.prop('disabled', true).text('Running…');
                        ctx.runAction(a.id, key).catch(function () { }).then(function () {
                            $btn.prop('disabled', false).text(a.label);
                        });
                    });
                    $head.append($btn);
                });

                $box.append($head).append($itemGrid);
                $list.append($box);
                items.push(entry);
                refreshRows();
            }

            (Array.isArray(value) ? value : []).forEach(addItem);

            // A catalog the module defines is edited in place; there is nothing to add to it.
            if (!f.fixedList) {
                $wrap.append($('<button type="button" class="small">')
                    .text(f.addLabel || 'Add')
                    .on('click', function () { addItem(null); }));
            }
            $field.append($wrap);

            return function () {
                return items.map(function (entry) {
                    var out = $.extend(true, {}, entry.base);
                    var live = rowValues(entry);
                    entry.controls.forEach(function (c) {
                        // A field hidden for this row contributes nothing. Several item fields share a
                        // path (one per provider) and only the visible one may write, or whichever
                        // happens to be last in the schema would overwrite the operator's value.
                        if (!matches(c.spec.visibleWhen, live)) return;
                        var v = c.read();
                        if (v !== FORM_SKIP) setPath(out, c.spec.path, v);
                    });
                    return out;
                });
            };
        }

        // Builds a form from [{ title, hint, visibleWhen, fields: [...] }]. Returns the element plus
        // read(), which assembles the document, and refreshVisibility(), which re-applies the
        // conditional rules against the current values.
        function build(groups, values, ctx) {
            ctx = ctx || {};
            ctx.choices = ctx.choices || {};
            var $el = $('<div>');
            var entries = [];

            if (ctx.notice) $el.append($('<div class="banner info">').text(ctx.notice));

            groups.forEach(function (group) {
                var $group = $('<fieldset class="group">').append($('<legend>').text(group.title));
                if (group.hint) $group.append($('<span class="hint group-hint">').text(group.hint));
                var $grid = $('<div class="field-grid">');
                var controls = [];
                (group.fields || []).forEach(function (spec) {
                    var f = normalize(spec);
                    var c = control(f, f.path ? getPath(values, f.path) : undefined, ctx);
                    controls.push(c);
                    $grid.append(c.$field);
                });
                $group.append($grid);
                $el.append($group);
                entries.push({ $group: $group, condition: group.visibleWhen, controls: controls });
            });

            function currentValues() {
                var out = $.extend(true, {}, values || {});
                var live = out;
                entries.forEach(function (e) {
                    if (!matches(e.condition, live)) return;
                    e.controls.forEach(function (c) {
                        // A field hidden by a conditional contributes nothing: the value it would
                        // write belongs to a backend or provider the operator has not selected, and
                        // submitting its blank would clear a setting they never touched.
                        if (!matches(c.spec.visibleWhen, live)) return;
                        var v = c.read();
                        if (v !== FORM_SKIP && c.spec.path) setPath(out, c.spec.path, v);
                    });
                });
                return out;
            }

            function refreshVisibility() {
                var live = currentValues();
                entries.forEach(function (e) {
                    e.$group.toggle(matches(e.condition, live));
                    e.controls.forEach(function (c) {
                        c.$field.toggle(matches(c.spec.visibleWhen, live));
                    });
                });
            }

            // Changing a choice has to re-evaluate visibility immediately, not only after a save.
            $el.on('change', 'input, select, textarea', refreshVisibility);
            refreshVisibility();

            return {
                $el: $el,
                values: currentValues,
                refreshVisibility: refreshVisibility,
                read: function () {
                    var out = currentValues();
                    entries.forEach(function (e) {
                        if (!matches(e.condition, out)) return;
                        e.controls.forEach(function (c) {
                            if (!matches(c.spec.visibleWhen, out)) return;
                            if (c.spec.reloadOnSave && c.read() !== FORM_SKIP) out.__reload = true;
                        });
                    });
                    return out;
                }
            };
        }

        return { build: build, control: control, normalize: normalize, skip: FORM_SKIP };
    })();

    function renderSettings(view) {
        var $form = $('#settings-form').empty();
        SETTINGS_SCHEMA.forEach(function (group) {
            var $group = $('<fieldset class="group">').append($('<legend>').text(group.title));
            var $grid = $('<div class="field-grid">');
            group.fields.forEach(function (f) {
                if (f.type === 'note') {
                    // Informational row with no input, so Save never submits it.
                    var $noteField = $('<div class="field span-2">').append($('<label>').text(f.label));
                    if (f.hint) $noteField.append($('<span class="hint">').text(f.hint));
                    $grid.append($noteField);
                    return;
                }
                var value = getPath(view, f.path);
                var $input;
                var $extra = null;
                if (f.type === 'bool') {
                    $input = $('<input type="checkbox">').prop('checked', !!value);
                    var $boolField = $('<div class="field bool">').append($input).append($('<label>').text(f.label));
                    if (f.hint) $boolField.append($('<span class="hint">').text(f.hint));
                    $input.attr('data-path', f.path).prop('disabled', !!f.readonly);
                    // A destructive toggle: un-checking it opens the proxy, so require an explicit
                    // acknowledgement and snap the box back to checked if the operator declines.
                    if (f.confirmOff) {
                        $input.on('change', function () {
                            if (!this.checked && !window.confirm(f.confirmOff)) {
                                this.checked = true;
                            }
                        });
                    }
                    $grid.append($boolField);
                    return;
                }
                if (f.type === 'categorySet') {
                    // Checkbox list bound to a list-of-names setting; the available names ship in
                    // the same view so the set cannot drift from the server's enum.
                    var selectedNames = value || [];
                    var allNames = getPath(view, 'nonProxiedCategories') || [];
                    var $box = $('<div class="check-row">').attr('data-category-set', f.path);
                    allNames.forEach(function (name) {
                        var $cb = $('<input type="checkbox">').val(name).prop('checked', selectedNames.indexOf(name) >= 0);
                        $box.append($('<label>').append($cb).append($('<span>').text(name)));
                    });
                    var $setField = $('<div class="field span-2">').append($('<label>').text(f.label)).append($box);
                    if (f.hint) $setField.append($('<span class="hint">').text(f.hint));
                    $grid.append($setField);
                    return;
                }
                if (f.type === 'select') {
                    $input = $('<select>');
                    f.options.forEach(function (o) { $('<option>').val(o).text(o).appendTo($input); });
                    $input.val(value || f.options[0]);
                } else if (f.type === 'credentials') {
                    // Credential names come from a separate endpoint, so the options arrive after
                    // the form renders. The select stays disabled until they do, which keeps Save
                    // from submitting an empty value and clearing the stored selection.
                    $input = $('<select>').append($('<option>').val('').text('(none)')).prop('disabled', true);
                    api('GET', '/api/credentials', undefined, { silent: true }).then(function (creds) {
                        (creds || []).forEach(function (c) {
                            $('<option>').val(c.name).text(c.name).appendTo($input);
                        });
                        keepKnownValue($input, value);
                        $input.val(value || '').prop('disabled', !!f.readonly);
                    }).catch(function () {
                        keepKnownValue($input, value);
                        $input.val(value || '').prop('disabled', !!f.readonly);
                    });
                } else if (f.type === 'password') {
                    var has = !!getPath(view, f.hasPath);
                    $input = $('<input type="password" autocomplete="new-password">')
                        .attr('placeholder', has ? '(set — leave blank to keep)' : '(not set)');
                } else if (f.type === 'levels') {
                    // The accepted names come from the server rather than a local array, so the
                    // dashboard cannot offer a level the parser would silently fall back on.
                    var levels = getPath(view, 'logLevels') || [];
                    $input = $('<select>');
                    levels.forEach(function (lvl) { $('<option>').val(lvl).text(lvl).appendTo($input); });
                    keepKnownValue($input, value);
                    $input.val(value || (levels.length ? levels[2] : 'Information'));
                } else if (f.type === 'storedPrompts') {
                    // The names ship in this same view, so unlike the credential picker this needs no
                    // second round trip and can never land after Save has already run.
                    $input = $('<select>').append($('<option>').val('').text('(none)'));
                    (getPath(view, 'storedPrompts') || []).forEach(function (set) {
                        $('<option>').val(set.name).text(set.name).appendTo($input);
                    });
                    keepKnownValue($input, value);
                    $input.val(value || '');
                } else if (f.type === 'models') {
                    // Model names live on /api/mappings, not in this view. Same discipline as the
                    // credential picker: stay disabled until the options arrive so Save cannot submit
                    // a blank and quietly clear the stored override.
                    $input = $('<select>').append($('<option>').val('').text('(none)')).prop('disabled', true);
                    api('GET', '/api/mappings', undefined, { silent: true }).then(function (models) {
                        // Enabled models with a name, exactly like the desktop dropdown: a disabled
                        // model cannot summarize anything, so offering it would only invite a
                        // compaction that fails at request time.
                        (models || []).filter(function (m) { return m.IsEnabled !== false && m.OllamaName; })
                            .forEach(function (m) {
                                var name = m.OllamaName;
                                var seen = $input.children('option').filter(function () { return this.value === name; }).length > 0;
                                if (!seen) $('<option>').val(name).text(name).appendTo($input);
                            });
                        keepKnownValue($input, value);
                        $input.val(value || '').prop('disabled', !!f.readonly);
                    }).catch(function () {
                        keepKnownValue($input, value);
                        $input.val(value || '').prop('disabled', !!f.readonly);
                    });
                } else if (f.type === 'listenAddress') {
                    // The desktop app fills a dropdown from the machine's interfaces and the same list
                    // arrives with this view. It is offered as suggestions rather than a strict select
                    // because the dashboard is often used to configure a remote host, and an address
                    // that is not bound here yet is still a value the operator may legitimately want.
                    var listId = 'addr-' + f.path.replace(/[^a-z0-9]/gi, '-');
                    $input = $('<input>').attr('list', listId)
                        .val(value === null || value === undefined ? '' : value);
                    $extra = $('<datalist>').attr('id', listId);
                    (getPath(view, 'listenAddressChoices') || []).forEach(function (a) {
                        $('<option>').val(a).appendTo($extra);
                    });
                } else {
                    $input = $('<input>').attr('type', f.type === 'number' ? 'number' : 'text')
                        .val(value === null || value === undefined ? '' : value);
                }
                $input.attr('data-path', f.path);
                // Only ever disable here: an async field (credentials) enables itself once its
                // options exist, and re-enabling it here would let Save submit an empty value.
                if (f.readonly) $input.prop('disabled', true);
                // A masked setting gets the same in-input eye as every other secret in the dashboard.
                var $control = f.type === 'password' ? window.KaeoSecrets.attachSecretToggle($input, f.label) : $input;
                var $field = $('<div class="field">').append($('<label>').text(f.label)).append($control);
                if ($extra) $field.append($extra);
                if (f.hint) $field.append($('<span class="hint">').text(f.hint));
                if (f.readonly) $field.append($('<span class="hint">').text('Read-only here.'));
                $grid.append($field);
            });
            $group.append($grid);
            $form.append($group);
        });
    }

    function loadSettings() {
        $('#settings-error').addClass('hidden');
        api('GET', '/api/settings').then(renderSettings);
    }

    function saveSettings() {
        var payload = {};
        var valid = true;
        $('#settings-form [data-path]').each(function () {
            var $input = $(this);
            if ($input.prop('disabled')) return;
            var path = $input.attr('data-path');
            var field = null;
            SETTINGS_SCHEMA.forEach(function (g) {
                g.fields.forEach(function (f) { if (f.path === path) field = f; });
            });
            if (!field) return;

            if (field.type === 'bool') {
                setPath(payload, path, $input.prop('checked'));
            } else if (field.type === 'password') {
                var secret = $input.val();
                if (secret) setPath(payload, path, secret); // blank = keep existing
            } else if (field.type === 'number') {
                var raw = $input.val();
                if (raw === '') return;
                var num = Number(raw);
                if (!isFinite(num)) { valid = false; return; }
                setPath(payload, path, num);
            } else {
                setPath(payload, path, $input.val());
            }
        });

        $('#settings-form [data-category-set]').each(function () {
            var names = [];
            $(this).find('input:checked').each(function () { names.push($(this).val()); });
            setPath(payload, $(this).attr('data-category-set'), names);
        });

        if (!valid) {
            $('#settings-error').removeClass('hidden').text('Numeric fields must contain valid numbers.');
            return;
        }

        api('PUT', '/api/settings', payload, { silent: true })
            .then(function (view) {
                $('#settings-error').addClass('hidden');
                toast('Settings saved.');
                renderSettings(view);
                // The API-document toggles change what the Dashboard and Help may link to, so the
                // identity is refreshed before those tabs redraw.
                refreshIdentity();
            })
            .catch(function (err) { $('#settings-error').removeClass('hidden').text(err.message); });
    }

    loaders.settings = loadSettings;

    // ------------------------------------------------------------------ MCP tab
    function loadMcp() {
        api('GET', '/api/mcp').then(function (m) {
            var $view = $('#mcp-view').empty();
            var s = m.settings || {};
            var $card = $('<div class="card">')
                .append($('<h3>').text('MCP server ').append(pill(m.isRunning, 'running', 'stopped')))
                .append(kv('Status', m.status || '—'))
                .append(kv('Endpoint', m.endpointUrl || '—'))
                .append(kv('Listen', (m.listenAddress || s.listenAddress || 'localhost') + ':' + (m.listenPort || s.listenPort || '—')));
            // A failed bind leaves the server stopped with the reason only in the status string;
            // repeat it as an error so it is not mistaken for "just disabled".
            if (!m.isRunning && /^failed/i.test(m.status || ''))
                $card.append($('<p class="card-error">').text(m.status));
            $card.append(kv('Enabled', s.enabled ? 'yes' : 'no'))
                .append(kv('Saved listen', (s.listenAddress || 'localhost') + ':' + (s.listenPort || '—')))
                .append(kv('API explorer', s.enableApiExplorer ? 'yes' : 'no'))
                .append(kv('Collect request details', s.collectRequestDetails ? 'yes' : 'no'))
                .append(kv('Collect response details', s.collectResponseDetails ? 'yes' : 'no'));
            // The explorer is a separate listener, so the tab links to it here as well as on the
            // Dashboard card: this is the page that shows the toggle's state. It is disabled by
            // default and only served while the MCP server is running.
            var mcpExplorer = explorers.mcp || {};
            if (mcpExplorer.enabled) {
                $card.append($('<p class="card-links">')
                    .append(explorerLink(explorerUrl(mcpExplorer, mcpExplorer.scalarPath), 'Scalar GUI', m.isRunning))
                    .append(explorerLink(explorerUrl(mcpExplorer, mcpExplorer.specPath), 'OpenAPI spec', m.isRunning)));
            } else {
                $card.append($('<p class="hint">').text(
                    'The MCP API explorer (Scalar GUI + OpenAPI spec) is disabled. Enable it in MCP settings; it is only served while the MCP server is running.'));
            }
            if (can('ManageSettings')) {
                $card.append($('<div class="actions">')
                    .append($('<button type="button">').text('MCP settings…').on('click', function () { mcpSettingsDialog(m); })));
            }
            $view.append($('<div class="cards">').append($card));
            $view.append($('<p class="muted">').text(
                'Clients authenticate with a proxy API key whose user has "Allow MCP server access" enabled '
                + '(Users tab). Admin users always have access; Read Only keys need the grant, and each '
                + 'user\'s module list scopes the tools their session sees.'));

            $view.append($('<h2>').text('Tool modules'));
            var $tools = $('<div class="cards">');
            if (!(m.toolModules || []).length) {
                $tools.append($('<p class="muted">').text('No loaded module exposes MCP tools.'));
            } else {
                m.toolModules.forEach(function (t) {
                    $tools.append($('<div class="card">').append($('<h3>').text(t.name)).append(kv('Registry ID', t.id)));
                });
            }
            $view.append($tools);
        });
    }

    // PUT /api/mcp/settings preserves the run state: a running server is restarted with the new
    // settings, a stopped-but-enabled one is started, and a disabled one stays off.
    function mcpSettingsDialog(m) {
        if (!can('ManageSettings')) return;
        var s = (m && m.settings) || {};
        var $body = $('<div>');
        function field(label, $input, hint) {
            var $f = $('<div class="field">').append($('<label>').text(label)).append($input);
            if (hint) $f.append($('<span class="hint">').text(hint));
            $body.append($f);
            return $input;
        }
        var $enabled = field('Enabled', $('<input type="checkbox">').prop('checked', !!s.enabled),
            'Allow the MCP server to run. Start and stop it from the Dashboard.');
        // Prefill from the persisted settings, never from the running snapshot: the snapshot is
        // empty while the server is stopped, and saving that blank back silently reverted a saved
        // wildcard address to localhost.
        var $address = field('Listen address', $('<input type="text">').val(s.listenAddress || m.listenAddress || 'localhost'),
            'Address the MCP server binds to. 0.0.0.0 listens on every interface. A running server restarts to apply the change.');
        var $port = field('Listen port', $('<input type="number" min="1" max="65535">').val(s.listenPort || m.listenPort || 8388));
        var $explorer = field('API explorer (Scalar GUI + OpenAPI spec)', $('<input type="checkbox">').prop('checked', !!s.enableApiExplorer),
            'Disabled by default. Only served while the MCP server is running.');
        var $collectReq = field('Collect request details', $('<input type="checkbox">').prop('checked', !!s.collectRequestDetails),
            'Store request payloads with MCP traffic logs.');
        var $collectRes = field('Collect response details', $('<input type="checkbox">').prop('checked', !!s.collectResponseDetails),
            'Store response payloads with MCP traffic logs.');
        $body.append($('<p class="hint">').text(
            'Access is permissioned per user: MCP clients present a proxy API key whose user has '
            + '"Allow MCP server access" enabled (Users tab).'));
        // Only meaningful for a wildcard/IP bind, so it appears once one is typed and tracks the port.
        var $bindHint = $('<p class="hint">').hide();
        function refreshBindHint() {
            var host = $address.val().trim();
            var isWildcard = !host || host === '0.0.0.0' || host === '+' || host === '*' || host === '::' || host === '[::]';
            var specific = host && !isWildcard && host.toLowerCase() !== 'localhost' && host !== '127.0.0.1' && host !== '::1';
            if (!isWildcard && !specific) { $bindHint.hide(); return; }
            var prefixHost = isWildcard ? '+' : host;
            $bindHint.text('On Windows a non-localhost bind needs the proxy to run elevated, or an HTTP '
                + 'namespace reservation made once as administrator: netsh http add urlacl url=http://'
                + prefixHost + ':' + ($port.val() || 8388) + '/ user="DOMAIN\\user". If the bind is refused '
                + 'the MCP tab shows the reason under Status.').show();
        }
        $address.on('input', refreshBindHint);
        $port.on('input', refreshBindHint);
        refreshBindHint();
        $body.append($bindHint);

        function save() {
            var port = parseInt($port.val(), 10);
            if (isNaN(port) || port < 1 || port > 65535) { modalError('Listen port must be between 1 and 65535.'); return; }
            api('PUT', '/api/mcp/settings', {
                enabled: $enabled.prop('checked'),
                listenAddress: $address.val().trim(),
                listenPort: port,
                enableApiExplorer: $explorer.prop('checked'),
                collectRequestDetails: $collectReq.prop('checked'),
                collectResponseDetails: $collectRes.prop('checked')
            }).then(function () {
                closeModal();
                toast('MCP settings saved.');
                loadMcp();
            }).catch(function (err) { modalError(err.message); });
        }

        openModal('MCP server settings', $body, [
            { label: 'Cancel' },
            { label: 'Save', cls: 'primary', onClick: save }
        ]);
    }

    loaders.mcp = function () { loadMcp(); loadModules(); loadModuleDirectory(); };

        // ------------------------------------------------------------------ test console tab
        // Talks to /api/testchat, which streams SSE frames: delta / thinking / usage / done / error.
        // The model list is filtered server-side to what this user may actually call, so there is no
        // client-side gate to bypass.
        var tcModels = [];
        var tcAbort = null;

        function tcSetStatus(text, isError) {
            $('#tc-status').text(text || '').toggleClass('err', !!isError);
        }

        function tcBusy(busy) {
            $('#tc-send').prop('disabled', busy);
            $('#tc-cancel').prop('disabled', !busy);
            $('#tc-model, #tc-prompt, #tc-system, #tc-temperature, #tc-repeat-penalty').prop('disabled', busy);
        }

        function tcApplyModelDefaults() {
            var model = tcModels.filter(function (m) { return m.name === $('#tc-model').val(); })[0];
            if (!model) return;
            var $temp = $('#tc-temperature');
            var $penalty = $('#tc-repeat-penalty');
            if (typeof model.temperature === 'number' && !$temp.val()) $temp.val(model.temperature);
            if (typeof model.repeatPenalty === 'number' && !$penalty.val()) $penalty.val(model.repeatPenalty);
            // A provider-priority setting wins over the request, so lock the input instead of letting
            // the operator type a value the proxy will overwrite.
            $temp.prop('disabled', !!model.temperatureLocked)
                .attr('title', model.temperatureLocked ? 'Temperature is fixed by this model\'s configuration.' : '');
            $penalty.prop('disabled', !!model.repeatPenaltyLocked)
                .attr('title', model.repeatPenaltyLocked ? 'Repeat penalty is fixed by this model\'s configuration.' : '');
        }

        function loadTestConsole() {
            api('GET', '/api/testchat/models').then(function (result) {
                tcModels = (result && result.models) || [];
                var $select = $('#tc-model').empty();
                if (!tcModels.length) {
                    $select.append($('<option>').val('').text('No models available'));
                    tcSetStatus('No models are available to your account. Ask an admin to grant you model access.', true);
                    return;
                }
                tcModels.forEach(function (m) { $select.append($('<option>').val(m.name).text(m.name)); });
                tcSetStatus('');
                tcApplyModelDefaults();
            }).catch(function (err) { tcSetStatus(err.message, true); });
        }

        function tcClear() {
            $('#tc-response').text('');
            $('#tc-thinking').text('');
            $('#tc-thinking-wrap').addClass('hidden');
            tcSetStatus('');
        }

        function tcAppend(target, text) {
            var el = document.getElementById(target);
            if (!el) return;
            var atBottom = el.scrollTop + el.clientHeight >= el.scrollHeight - 24;
            el.textContent += text;
            if (atBottom) el.scrollTop = el.scrollHeight;
        }

        function tcSend() {
            var model = $('#tc-model').val();
            var prompt = $('#tc-prompt').val();
            if (!model) { tcSetStatus('Select a model first.', true); return; }
            if (!prompt || !prompt.trim()) { tcSetStatus('Enter a prompt first.', true); return; }

            tcClear();
            tcBusy(true);
            tcSetStatus('Sending to ' + model + '\u2026');

            var body = { model: model, prompt: prompt };
            var system = $('#tc-system').val();
            if (system && system.trim()) body.system = system;
            var temperature = parseFloat($('#tc-temperature').val());
            if (!isNaN(temperature)) body.temperature = temperature;
            var penalty = parseFloat($('#tc-repeat-penalty').val());
            if (!isNaN(penalty)) body.repeatPenalty = penalty;

            var controller = new AbortController();
            tcAbort = controller;
            var started = Date.now();
            var chunks = 0;

            fetch('/api/testchat', {
                method: 'POST',
                credentials: 'same-origin',
                headers: { 'Content-Type': 'application/json', 'Accept': 'text/event-stream' },
                body: JSON.stringify(body),
                signal: controller.signal
            }).then(function (response) {
                var contentType = response.headers.get('content-type') || '';
                if (contentType.indexOf('application/json') >= 0) {
                    return response.json().then(function (payload) {
                        throw new Error((payload && payload.error) || 'The Test Console request was rejected.');
                    });
                }
                if (!response.ok) throw new Error('Request failed with status ' + response.status + '.');
                if (!response.body || !response.body.getReader) throw new Error('This browser cannot read a streaming response.');

                var reader = response.body.getReader();
                var decoder = new TextDecoder();
                var buffer = '';

                function handleFrame(frame) {
                    var line = frame.split('\n').filter(function (l) { return l.indexOf('data:') === 0; })[0];
                    if (!line) return;
                    var payload;
                    try { payload = JSON.parse(line.slice(5).trim()); } catch (e) { return; }
                    if (payload.type === 'delta') { tcAppend('tc-response', payload.text || ''); chunks++; }
                    else if (payload.type === 'thinking') {
                        $('#tc-thinking-wrap').removeClass('hidden');
                        tcAppend('tc-thinking', payload.text || '');
                    } else if (payload.type === 'usage') {
                        var usage = payload.usage || {};
                        var promptTokens = usage.prompt_tokens || usage.promptTokens || 0;
                        var completionTokens = usage.completion_tokens || usage.completionTokens || 0;
                        if (promptTokens || completionTokens) {
                            tcSetStatus('Prompt ' + promptTokens + ' \u00b7 completion ' + completionTokens + ' tokens');
                        }
                    } else if (payload.type === 'error') {
                        tcSetStatus(payload.message || 'The upstream rejected the request.', true);
                    } else if (payload.type === 'done') {
                        var elapsed = payload.durationMs != null ? Math.round(payload.durationMs) : Date.now() - started;
                        tcSetStatus('Done in ' + elapsed + ' ms \u00b7 ' + (payload.chunks != null ? payload.chunks : chunks) + ' chunks');
                    }
                }

                function pump() {
                    return reader.read().then(function (result) {
                        if (result.done) {
                            if (buffer.trim()) handleFrame(buffer);
                            return;
                        }
                        buffer += decoder.decode(result.value, { stream: true });
                        var split;
                        while ((split = buffer.indexOf('\n\n')) >= 0) {
                            handleFrame(buffer.slice(0, split));
                            buffer = buffer.slice(split + 2);
                        }
                        return pump();
                    });
                }

                return pump();
            }).catch(function (err) {
                if (err && err.name === 'AbortError') tcSetStatus('Cancelled.');
                else tcSetStatus(err && err.message ? err.message : String(err), true);
            }).then(function () {
                tcAbort = null;
                tcBusy(false);
                tcApplyModelDefaults();
            });
        }

        loaders.testconsole = loadTestConsole;

        // ------------------------------------------------------------------ help tab
        // Content lives in js/help.js. Each section names the capability that unlocks it, using the
        // same wire names the server puts in /api/auth/me, so this page can only ever describe the
        // surfaces the signed-in user can actually reach.
        var HELP_CAPABILITY_LABELS = {
            ViewLogs: 'Requests log',
            ViewUsage: 'Usage',
            ViewAllUsage: 'Usage for every user',
            ViewDashboard: 'Dashboard',
            DashboardControl: 'Proxy controls',
            ManageUsers: 'Users and keys',
            ManageModels: 'Models',
            ViewModels: 'Models (read only)',
            ViewOwnModels: 'Your models (read only)',
            ViewRegistration: 'Registration API (read only)',
            ManageRegistration: 'Registration API (read-write)',
            TestConsole: 'Test Console',
            ManageSettings: 'Settings, credentials, and modules',
            Admin: 'Everything (Admin)'
        };

        function renderHelpAccess() {
            var $wrap = $('#help-access').empty();
            var identity = currentIdentity || {};
            var roles = identity.roles || [];
            var $card = $('<div class="card">').append($('<h3>').text('Your access'));

            var $roleList = $('<div class="help-roles">');
            if (roles.length) {
                roles.forEach(function (role) { $roleList.append($('<span class="role-pill">').text(role.label || role.key)); });
            } else {
                $roleList.append($('<span class="muted">').text('No dashboard roles'));
            }
            $card.append($roleList);

            var granted = Object.keys(capabilities).filter(function (name) { return !!capabilities[name]; })
                .map(function (name) { return HELP_CAPABILITY_LABELS[name] || name; });
            $card.append($('<p>').text(granted.length
                ? 'You can use: ' + granted.join(' \u00b7 ')
                : 'Your account holds no dashboard permissions.'));
            if (identity.username) $card.append($('<p class="muted">').text('Signed in as ' + identity.username + '.'));

            $wrap.append($card);
        }

        /**
         * Renders the "Build and version" card, always the first card on the Help tab. It answers
         * "am I looking at the build I think I am?": the auto-incremented version, when the binaries
         * were produced, when the proxy listener last started, and the TeamCity / Octopus labels a
         * release pipeline stamped into settings.jsonc.
         */
        function renderHelpBuild() {
            var $wrap = $('#help-build').empty();
            var $card = $('<div class="card help-build">').append($('<h3>').text('Build and version'));

            var s = lastStatus || {};
            var b = s.build || {};
            var version = b.version || s.version || '—';

            function ago(iso) {
                if (!iso) return null;
                var t = Date.parse(iso.indexOf('Z') < 0 ? iso + 'Z' : iso);
                if (isNaN(t)) return null;
                var secs = Math.round((Date.now() - t) / 1000);
                if (secs < 0) secs = 0;
                if (secs < 60) return secs + 's ago';
                var mins = Math.round(secs / 60);
                if (mins < 60) return mins + 'm ago';
                var hours = Math.round(mins / 60);
                if (hours < 48) return hours + 'h ago';
                return Math.round(hours / 24) + 'd ago';
            }

            function local(iso) {
                if (!iso) return null;
                var d = new Date(iso.indexOf('Z') < 0 ? iso + 'Z' : iso);
                return isNaN(d.getTime()) ? null : d.toLocaleString();
            }

            function detail(iso) {
                if (!iso) return '—';
                var when = local(iso), rel = ago(iso);
                return rel ? when + ' (' + rel + ')' : when;
            }

            $card.append(kv('Version', version));
            if (b.buildNumber !== undefined && b.buildNumber !== null) {
                $card.append(kv('Build number', String(b.buildNumber)));
            }
            $card.append(kv('Built', detail(b.builtUtc)));

            var started = (s.proxy && s.proxy.startedUtc) || b.proxyStartedUtc;
            $card.append(kv('Proxy last started', started
                ? detail(started) + (s.proxy && s.proxy.isRunning ? '' : ' (now stopped)')
                : 'not started since launch'));

            // Only shown when set, so a local build without pipeline labels stays readable.
            if (b.teamCityVersion) $card.append(kv('TeamCity', b.teamCityVersion));
            if (b.octopusVersion) $card.append(kv('Octopus', b.octopusVersion));

            $card.append($('<p class="muted">').text(
                'The version increments automatically: Major.Minor.Patch come from src\\Version.props and the '
                + 'build number is the CI counter when one is supplied, otherwise days since 2024-01-01. '
                + 'TeamCity and Octopus labels are free text set on the Settings tab.'));

            $wrap.append($card);
        }

        function loadHelp() {
            var sections = (window.KaeoHelp && window.KaeoHelp.sections) || [];
            var $sections = $('#help-sections').empty();
            var shown = 0;

            sections.forEach(function (section) {
                if (!canAny(section.capability)) return;
                shown++;

                var $card = $('<div class="help-card">');
                // A topic with command examples needs the full width; the grid is multi-column.
                if (section.wide) $card.addClass('wide');
                $card.append($('<h3>').text(section.title));
                if (section.summary) $card.append($('<p>').text(section.summary));

                if (section.table) {
                    var $head = $('<tr>');
                    (section.table.head || []).forEach(function (cell) { $head.append($('<th>').text(cell)); });
                    var $body = $('<tbody>');
                    (section.table.rows || []).forEach(function (row) {
                        var $row = $('<tr>');
                        row.forEach(function (cell) { $row.append($('<td>').text(cell)); });
                        $body.append($row);
                    });
                    $card.append($('<table class="help-table">')
                        .append($('<thead>').append($head))
                        .append($body));
                }

                if (section.items && section.items.length) {
                    var $list = $('<ul>');
                    section.items.forEach(function (item) {
                        if (typeof item === 'string') {
                            $list.append($('<li>').text(item));
                            return;
                        }
                        $list.append($('<li>')
                            .append($('<strong>').text(item.label))
                            .append(document.createTextNode(' \u2014 ' + item.text)));
                    });
                    $card.append($list);
                }

                if (section.code && section.code.length) {
                    section.code.forEach(function (block) {
                        var $block = $('<div class="help-code-block">');
                        if (block.label) $block.append($('<p class="help-code-label">').text(block.label));
                        $block.append($('<pre class="help-code">').text(block.text));
                        $card.append($block);
                    });
                }

                if (section.note) $card.append($('<p class="help-note">').text(section.note));

                if (section.links && section.links.length) {
                    var $links = $('<p class="help-links">');
                    section.links.forEach(function (link) {
                        var href = helpLinkHref(link);
                        if (!href) return;
                        $links.append($('<a target="_blank" rel="noopener noreferrer">')
                            .attr('href', href)
                            .text(link.text));
                    });
                    if ($links.children().length) $card.append($links);
                }

                $sections.append($card);
            });

            if (!shown) {
                $sections.append($('<p class="muted">').text('No help topics apply to your account yet.'));
            }
            renderHelpAccess();
            renderHelpBuild();

            // The build card reads the cached status payload. Opening Help directly (a bookmark, or
            // a click before the first dashboard poll) has no cache yet, so fetch once; renderStatus
            // repopulates the cache and re-renders the card.
            if (!lastStatus) {
                api('GET', '/api/status', undefined, { silent: true })
                    .then(renderStatus)
                    .catch(function () { /* the card already shows em-dash placeholders */ });
            }
        }

        loaders.help = loadHelp;

            // ------------------------------------------------------------------ polling
    var lastStatusPoll = 0;
    var lastLogPoll = 0;
    var lastStreamPoll = 0;
    var lastSyslogPoll = 0;
    var lastHeartbeatPoll = 0;
    var lastAlertPoll = 0;

    // Manual is the default for both log views, so nothing is fetched until the user asks for it
    // or picks an interval. The status card keeps its own fixed 3-second cadence.
    setInterval(function () {
        if (document.hidden) return;
        var now = Date.now();
        if (activeTab === 'dashboard' && now - lastStatusPoll >= 3000) {
            lastStatusPoll = now;
            refreshDashboard();
        }

        // The alert bar is page-wide, so it keeps its own slower poll rather than only refreshing
        // while the Dashboard tab happens to be the visible one.
        if (now - lastAlertPoll >= 10000) {
            lastAlertPoll = now;
            refreshAlerts();
        }

        var requestsInterval = readRefreshSeconds(REFRESH_STORAGE.requests) * 1000;
        if (activeTab === 'requests' && requestsInterval > 0) {
            if (!logsPaused && now - lastLogPoll >= requestsInterval) {
                lastLogPoll = now;
                fetchLogs(logLoaded[currentSource()] ? 'poll' : 'initial');
            }
            if (now - lastStreamPoll >= requestsInterval) {
                lastStreamPoll = now;
                loadStreams();
            }
        }

        var syslogInterval = readRefreshSeconds(REFRESH_STORAGE.syslog) * 1000;
        if (activeTab === 'syslog' && syslogInterval > 0 && now - lastSyslogPoll >= syslogInterval) {
            lastSyslogPoll = now;
            loadSyslog();
        }

        // The heartbeat section keeps its own cadence (its dropdown), separate from the fixed
        // 3-second status poll above.
        var heartbeatInterval = readRefreshSeconds(REFRESH_STORAGE.heartbeat) * 1000;
        if (activeTab === 'dashboard' && heartbeatInterval > 0 && now - lastHeartbeatPoll >= heartbeatInterval) {
            lastHeartbeatPoll = now;
            loadHeartbeats();
        }
    }, 500);

    // ------------------------------------------------------------------ wiring
    $(function () {
        var savedTheme = 'auto';
        try { savedTheme = localStorage.getItem(THEME_STORAGE) || 'auto'; } catch (e) { /* ignore */ }
        applyTheme(savedTheme);

        $('#tabs a').on('click', function (e) {
            e.preventDefault();
            var name = $(this).data('tab');
            if (location.hash !== '#' + name) location.hash = name;
            else activateTab(name);
        });
        $(window).on('hashchange', function () { activateTab(location.hash.replace('#', '')); });

        $('#btn-theme').on('click', cycleTheme);
        $('#btn-profile').on('click', openProfileModal);
        $('#btn-signin').on('click', function () {
            api('POST', '/api/auth/logout', {}).then(function () {
                window.location.replace('/login.html');
            });
        });

        $('#modal-close').on('click', closeModal);
        $('#modal-backdrop').on('click', function (e) { if (e.target === this) closeModal(); });
        $(document).on('keydown', function (e) { if (e.key === 'Escape' && modalOpen) closeModal(); });

        $('#log-source').on('change', resetLogsView);
        // Every filter is a server-side query criterion now, so changing one reloads from the
        // database instead of hiding loaded rows. Text inputs are debounced: each keystroke would
        // otherwise fire a query.
        $('#log-client').on('change', resetLogsView);
        $('#log-status').on('change', resetLogsView);
        $('#log-from').on('change', resetLogsView);
        $('#log-to').on('change', resetLogsView);
        var logFilterTimer = null;
        function scheduleLogFilterReload() {
            clearTimeout(logFilterTimer);
            logFilterTimer = setTimeout(resetLogsView, 400);
        }
        $('#log-search').on('input', scheduleLogFilterReload);
        $('#log-model').on('input', scheduleLogFilterReload);
        $('#btn-pause').on('click', function () {
            logsPaused = !logsPaused;
            $(this).text(logsPaused ? 'Resume' : 'Pause');
        });

        // Refresh cadence. Manual (0) means the toolbar buttons are the only trigger.
        $('#log-refresh').val(String(readRefreshSeconds(REFRESH_STORAGE.requests)))
            .on('change', function () { writeRefreshSeconds(REFRESH_STORAGE.requests, parseInt(this.value, 10) || 0); });
        $('#syslog-refresh').val(String(readRefreshSeconds(REFRESH_STORAGE.syslog)))
            .on('change', function () { writeRefreshSeconds(REFRESH_STORAGE.syslog, parseInt(this.value, 10) || 0); });
        $('#btn-refresh-logs').on('click', function () {
            var source = currentSource();
            fetchLogs(logLoaded[source] ? 'poll' : 'initial');
            loadStreams();
        });
        $('#btn-refresh-syslog').on('click', loadSyslog);
        $('#btn-clear-syslog').on('click', function () {
            $('#syslog-table tbody').empty();
            $('#syslog-count').text('0 rows');
        });
        $('#syslog-levels').on('change', 'input', loadSyslog);
        $('#syslog-hide-heartbeats').on('change', loadSyslog);
        var syslogSearchTimer = null;
        $('#syslog-search').on('input', function () {
            clearTimeout(syslogSearchTimer);
            syslogSearchTimer = setTimeout(loadSyslog, 300);
        });

        // Heartbeat section controls. The auto-update cadence is remembered per view like the logs.
        $('#heartbeat-refresh').val(String(readRefreshSeconds(REFRESH_STORAGE.heartbeat)))
            .on('change', function () { writeRefreshSeconds(REFRESH_STORAGE.heartbeat, parseInt(this.value, 10) || 0); });
        $('#btn-refresh-heartbeats').on('click', loadHeartbeats);
        $('#btn-reset-heartbeats').on('click', function () {
            api('POST', '/api/heartbeat/reset', {}).then(function () {
                toast('Heartbeat counters reset.');
                loadHeartbeats();
            });
        });
        $('#btn-save-heartbeat-interval').on('click', saveHeartbeatInterval);

        // Virtual rendering + continuous scroll: re-render the visible slice on scroll (rAF-
        // throttled) and fetch the next database page as the reader nears the end.
        var logScrollFrame = null;
        $(logScrollWrap()).on('scroll', function () {
            if (logScrollFrame) return;
            logScrollFrame = requestAnimationFrame(function () {
                logScrollFrame = null;
                if (activeTab !== 'requests') return;
                renderLogWindow(false);
                maybeLoadOlderLogs();
            });
        });

        $('#btn-clear-streams').on('click', function () {
            api('POST', '/api/streams/clear-history', {}).then(function () { loadStreams(); });
        });

        $('#stream-table').on('click', 'tbody tr[data-id]', function () {
            if ($(this).attr('data-openable') !== '1') return;
            openStreamDetail($(this).attr('data-id'));
        });
        // <details> has no jQuery event; load the first snapshot as the panel opens.
        $('#streams-panel').on('click', 'summary', function () {
            var panel = document.getElementById('streams-panel');
            if (panel && panel.open) setTimeout(loadStreams, 0);
        });

        $('#btn-add-mapping').on('click', function () { mappingDialog(null); });
        $('#btn-remove-mapping').on('click', removeSelectedMapping);
        $('#btn-duplicate-mapping').on('click', duplicateSelectedMapping);
        $('#btn-configure-mapping').on('click', configureSelectedMapping);
        $('#btn-toggle-mapping').on('click', toggleSelectedMapping);
        $('#btn-add-flow').on('click', function () { openFlowEditor(null); });
        $('#btn-edit-flow').on('click', function () {
            var f = flowCache[selectedFlowId != null ? flowCache.findIndex(function (x) { return x.id === selectedFlowId; }) : -1];
            if (f) openFlowEditor(f);
        });
        $('#btn-duplicate-flow').on('click', function () {
            if (selectedFlowId == null) return;
            api('POST', '/api/flows/' + selectedFlowId + '/duplicate').then(function () {
                toast('Flow duplicated.');
                loadFlows();
            });
        });
        $('#btn-remove-flow').on('click', function () {
            if (selectedFlowId == null) return;
            if (!window.confirm('Delete the selected flow? Mappings pointing at it fall back to plain passthrough.')) return;
            api('DELETE', '/api/flows/' + selectedFlowId).then(function () {
                selectedFlowId = null;
                loadFlows();
            });
        });
        $('#btn-refresh-flows').on('click', loadFlows);
        $('#flow-table').on('dblclick', 'tbody tr', function () {
            var f = flowCache[selectedFlowId != null ? flowCache.findIndex(function (x) { return x.id === selectedFlowId; }) : -1];
            if (f) openFlowEditor(f);
        });
        $('#btn-refresh-mappings').on('click', loadMappings);
        $('#btn-discover-models').on('click', discoverModelsNow);
        $('#mapping-filter').on('input', function () { mappingFilter = $(this).val(); renderMappingRows(); });
        $('#mapping-table').on('click', 'tbody tr[data-id]', function () {
            selectMapping(Number($(this).attr('data-id')));
        });
        $('#mapping-table').on('dblclick', 'tbody tr[data-id]', function () {
            selectMapping(Number($(this).attr('data-id')));
            configureSelectedMapping();
        });
        $('#mapping-table').on('contextmenu', 'tbody tr[data-id]', function (e) {
            e.preventDefault();
            selectMapping(Number($(this).attr('data-id')));
            openMappingContextMenu(e.originalEvent, findMapping(selectedMappingId), $(this));
        });
        $('#credential-table').on('contextmenu', 'tbody tr[data-name]', function (e) {
            e.preventDefault();
            openCredentialContextMenu(e.originalEvent, findCredential($(this).attr('data-name')), $(this));
        });
        $('#btn-add-stored-prompt').on('click', function () { instructionDialog(); });
        $('#btn-refresh-stored-prompts').on('click', loadStoredPrompts);
        $('#btn-add-credential').on('click', function () { credentialDialog(); });
        $('#btn-refresh-credentials').on('click', loadCredentials);
        $('#btn-refresh-modules').on('click', loadModules);
        $('#btn-scan-modules').on('click', scanModuleFolder);
        $('#btn-upload-module').on('click', function () { $('#module-package-input').trigger('click'); });
        $('#module-package-input').on('change', function () {
            var file = this.files && this.files[0];
            this.value = '';
            if (file) uploadModulePackage(file);
        });
        $('#btn-add-user').on('click', function () { userDialog(null); });
        $('#btn-refresh-users').on('click', loadUsers);
        $('#btn-save-settings').on('click', saveSettings);
        $('#btn-reload-settings').on('click', loadSettings);
        $('#settings-form').on('submit', function (e) { e.preventDefault(); saveSettings(); });
        $('#btn-refresh-mcp').on('click', loadMcp);

                $('#tc-model').on('change', function () {
                    $('#tc-temperature').val('');
                    $('#tc-repeat-penalty').val('');
                    tcApplyModelDefaults();
                });
                $('#tc-send').on('click', tcSend);
                $('#tc-clear').on('click', tcClear);
                $('#tc-cancel').on('click', function () {
                    if (tcAbort) tcAbort.abort();
                });
                // Ctrl+Enter sends, matching the Windows GUI's Test Console.
                $('#tc-prompt').on('keydown', function (e) {
                    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); tcSend(); }
                });

        // Role labels drive the user cards and the role reference in Help, so refresh the fallback
                // list once at boot. A failure just leaves the built-in copy in place.
                api('GET', '/api/auth/roles', undefined, { silent: true })
                    .then(function (result) {
                        if (result && result.roles && result.roles.length) DASHBOARD_ROLES = result.roles;
                    })
                    .catch(function () { /* keep the built-in list */ });

                api('GET', '/api/auth/me', undefined, { silent: true })
                    .then(function (identity) {
                        setIdentity(identity);
                        activateTab(location.hash.replace('#', '') || 'dashboard');
                    })
                    .catch(function (err) { if (err.status !== 401) setConn('err'); });
    });
})(jQuery);