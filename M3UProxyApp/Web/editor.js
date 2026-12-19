const editor = document.querySelector('[data-settings-editor]');
const form = editor.matches('form') ? editor : editor.querySelector('form');
const editPane = editor.querySelector('[data-edit]');
const fields = editor.querySelector('[data-fields]');
const status = editor.querySelector('[data-editor-status]');
const section = editor.dataset.settingsEditor;
const endpoint = '/_settings/config/' + section;
const fileUpdateStream = 'application/x-ndjson';
const levels = ['Trace', 'Debug', 'Information', 'Warning', 'Error', 'Critical', 'None'];
const channels = ['chrome', 'chrome-beta', 'chrome-dev', 'chrome-canary', 'msedge', 'msedge-beta', 'msedge-dev', 'msedge-canary'];
const runningPlaylists = document.querySelector('[data-running-playlists]');
const runningCards = new Map([...document.querySelectorAll('[data-running-source]')].map(card => [card.dataset.runningSource, card]));
const runningMatches = new WeakMap();
const playlistCards = new WeakMap();
const logoUploads = new WeakMap();
const maximumLogoBytes = 1024 * 1024;
const logoUploadProperty = '$logoUpload';
let revision = '';
let settings;
let savedSettings;
let request;

function element(tag, text) {
    const node = document.createElement(tag);

    if (text !== undefined) node.textContent = text;

    return node;
}

function property(object, name) {
    return Object.keys(object).find(key => key.toLowerCase() === name.toLowerCase()) ?? name;
}

function nested(object, name) {
    const key = property(object, name);

    return object[key] ??= {};
}

function button(text, action) {
    const control = element('button', text);
    control.type = 'button';
    control.addEventListener('click', action);

    return control;
}

function select(options, current) {
    const control = element('select');

    for (const [value, label] of options) {
        const option = element('option', label);
        option.value = value;
        control.append(option);
    }

    control.value = current;

    return control;
}

function labelled(label, control) {
    const field = element('label', label);
    field.append(control);

    return field;
}

function field(object, name, label, type, fallback) {
    const key = property(object, name);
    const original = object[key] ?? fallback ?? '';
    const input = element('input');
    input.type = type === 'integer' ? 'number' : type;

    if (type === 'checkbox') {
        input.checked = original === true || String(original).toLowerCase() === 'true';
        input.addEventListener('change', () => { object[key] = input.checked; });
    } else {
        input.value = original;

        if (input.type === 'number') input.step = type === 'integer' ? '1' : 'any';
        if (type === 'password') input.autocomplete = 'off';

        input.addEventListener('input', () => {
            if (input.value === '') {
                delete object[key];
            } else {
                object[key] = input.type === 'number' ? input.valueAsNumber : input.value;
            }
        });
    }

    return labelled(label, input);
}

function fieldset(title, ...controls) {
    const block = element('fieldset');
    const body = element('div');
    body.className = 'editor-group-fields';
    body.append(...controls);
    block.append(element('legend', title), body);

    return block;
}

function group(target, title, ...controls) {
    const block = fieldset(title, ...controls);
    target.append(block);

    return block.lastElementChild;
}

function browserFields() {
    const key = property(settings, 'Channel');
    const current = settings[key] ?? 'chrome';
    const choices = [...new Set([current, ...channels])].map(channel => [channel, channel]);
    const channel = select(choices, current);
    channel.addEventListener('change', () => { settings[key] = channel.value; });
    const actions = element('div');
    actions.className = 'connection-actions browser-test';
    const result = element('span');
    result.className = 'check-result';
    result.setAttribute('role', 'status');
    const test = button('Test browser', () => { void testBrowser(test, result); });
    actions.append(test, result);
    group(fields, 'Browser selection', labelled('Channel', channel),
        field(settings, 'ExecutablePath', 'Executable path', 'text'), actions);
}

async function testBrowser(control, result) {
    if (request) return;

    if (JSON.stringify(settings) !== savedSettings) {
        result.dataset.state = 'error';
        result.textContent = 'Save your browser settings before testing.';
        return;
    }

    const controller = new AbortController();
    request = controller;
    control.disabled = true;
    result.dataset.state = 'pending';
    result.textContent = 'Starting browser…';

    try {
        const response = await fetch('/_settings/browser/test', {method: 'POST', headers: {'If-Match': revision}, signal: controller.signal});
        result.dataset.state = response.ok ? 'success' : 'error';
        result.textContent = await response.text() || 'The browser test failed.';
    } catch (error) {
        if (error.name !== 'AbortError') {
            result.dataset.state = 'error';
            result.textContent = 'Could not reach M3U Proxy.';
        }
    } finally {
        if (request === controller) request = undefined;
        control.disabled = false;
    }
}

function endpointField(playlist, name, label, standard, canDisable) {
    const key = property(playlist, name);
    const current = playlist[key];
    const choices = [['default', 'Default (' + standard + ')'], ['custom', 'Custom URL or path']];
    if (canDisable) choices.push(['disabled', 'Disabled']);
    const initialMode = current ? 'custom' : canDisable && current !== undefined ? 'disabled' : 'default';
    const mode = select(choices, initialMode);
    const input = element('input');
    input.type = /[?&](?:username|password|token|key)=|:\/\/[^/@]+@/i.test(current ?? '') ? 'password' : 'text';
    input.autocomplete = 'off';
    input.placeholder = standard;
    input.value = current ?? '';
    const custom = labelled('Custom ' + label + ' URL or path', input);
    custom.hidden = mode.value !== 'custom';
    input.required = !custom.hidden;
    input.disabled = custom.hidden;
    mode.addEventListener('change', () => {
        custom.hidden = mode.value !== 'custom';
        input.required = !custom.hidden;
        input.disabled = custom.hidden;

        if (mode.value === 'default') delete playlist[key];
        else playlist[key] = mode.value === 'disabled' ? null : input.value;
    });
    input.addEventListener('input', () => { playlist[key] = input.value; });

    const block = element('div');
    block.className = 'playlist-endpoint';
    block.append(labelled(label + ' endpoint', mode), custom);

    return block;
}

function backupServerFields(playlist) {
    const key = property(playlist, 'backupServerUrls');
    let urls = playlist[key] ?? [];
    const description = element('small', 'Use addresses supplied by your provider for the same account. Backups are tried in the order shown.');
    const list = element('div');
    list.className = 'backup-server-list';
    const add = button('Add backup URL', () => {
        playlist[key] = urls;
        urls.push('');
        render();
        list.lastElementChild.querySelector('input').focus();
    });
    const block = fieldset('Backup server addresses', description, list, add);
    block.className = 'backup-server-fields';

    function render() {
        list.replaceChildren(...urls.map((url, index) => {
            const row = element('div');
            row.className = 'backup-server-row';
            const input = element('input');
            input.type = 'url';
            input.required = true;
            input.placeholder = 'https://backup.example';
            input.value = url;
            input.addEventListener('input', () => { urls[index] = input.value; });
            const actions = element('div');
            actions.className = 'backup-server-order';

            function move(target) {
                [urls[index], urls[target]] = [urls[target], urls[index]];
                render();
                list.children[target].querySelector('input').focus();
            }

            const up = button('Move up', () => move(index - 1));
            const down = button('Move down', () => move(index + 1));
            up.disabled = index === 0;
            down.disabled = index === urls.length - 1;
            const remove = button('Remove URL', () => {
                urls.splice(index, 1);
                if (!urls.length) delete playlist[key];
                render();
                add.focus();
            });
            actions.append(up, down, remove);
            row.append(labelled('Backup URL ' + (index + 1), input), actions);

            return row;
        }));
    }

    render();

    return block;
}

function discardLogoUpload(playlist) {
    const upload = logoUploads.get(playlist);
    if (upload) URL.revokeObjectURL(upload.preview);
    logoUploads.delete(playlist);
}

function playlistLogoFields(playlist, placeholder) {
    const urlKey = property(playlist, 'logoUrl');
    const fileKey = property(playlist, 'logoFile');
    const urlField = field(playlist, 'logoUrl', 'Playlist logo URL', 'url');
    const urlInput = urlField.querySelector('input');
    urlInput.placeholder = 'https://example.com/logo.png';
    urlInput.maxLength = 4096;
    urlInput.dataset.playlistLogoInput = '';
    const fileInput = element('input');
    fileInput.type = 'file';
    fileInput.accept = '.png,.jpg,.jpeg,.webp';
    fileInput.dataset.playlistLogoFile = '';
    const result = element('small');
    result.setAttribute('role', 'status');
    const remove = button('Remove logo', () => {
        discardLogoUpload(playlist);
        delete playlist[urlKey];
        delete playlist[fileKey];
        urlInput.value = '';
        fileInput.value = '';
        renderLogo();
    });
    remove.dataset.removePlaylistLogo = '';
    const block = fieldset('Playlist logo', urlField, labelled('Upload image', fileInput), result, remove);
    block.className = 'playlist-logo-fields';

    function renderLogo() {
        const upload = logoUploads.get(playlist);
        const file = playlist[fileKey];
        showPlaylistLogo(placeholder, upload?.preview ?? (file ? '/_playlist-logos/' + encodeURIComponent(file) : playlist[urlKey]), Boolean(upload));
        result.textContent = upload ? upload.file.name + ' · Save settings to upload.' : file ? 'Using an uploaded image.' : 'PNG, JPEG or WebP up to 1 MiB.';
        remove.hidden = !file && !playlist[urlKey];
    }

    urlInput.addEventListener('input', () => {
        if (urlInput.value) {
            discardLogoUpload(playlist);
            delete playlist[fileKey];
        }

        remove.hidden = !playlist[fileKey] && !urlInput.value;
    });
    urlInput.addEventListener('change', renderLogo);
    fileInput.addEventListener('change', () => {
        const file = fileInput.files[0];
        if (!file) return;
        const extension = file.name.match(/\.(png|jpe?g|webp)$/i)?.[1].toLowerCase();
        fileInput.value = '';

        if (!extension || !file.size || file.size > maximumLogoBytes) {
            result.textContent = 'Choose a PNG, JPEG or WebP file up to 1 MiB.';
            return;
        }

        discardLogoUpload(playlist);
        delete playlist[urlKey];
        urlInput.value = '';
        const id = Array.from(crypto.getRandomValues(new Uint8Array(16)), value => value.toString(16).padStart(2, '0')).join('');
        playlist[fileKey] = id + '.' + (extension === 'jpeg' ? 'jpg' : extension);
        logoUploads.set(playlist, {file, preview: URL.createObjectURL(file)});
        renderLogo();
    });
    renderLogo();

    return block;
}

function playlistFields() {
    if (settings.length === 0) {
        const empty = element('p', 'No playlists configured.');
        empty.className = 'note';
        fields.append(empty);
    }

    settings.forEach((playlist, index) => {
        const name = playlist[property(playlist, 'name')];
        const card = element('details');
        card.className = 'panel playlist';
        card.open = playlistCards.get(playlist)?.open ?? false;
        playlistCards.set(playlist, card);
        const header = element('summary');
        header.className = 'playlist-header';
        const title = element('h2');
        const logo = element('span');
        logo.className = 'playlist-logo';
        logo.setAttribute('aria-hidden', 'true');
        const titleText = element('span', name || 'New playlist');
        title.append(logo, titleText);
        header.append(title);
        const remove = button('Remove', () => {
            discardLogoUpload(playlist);
            settings.splice(index, 1);
            renderFields();
            document.querySelector('[data-add-playlist]').focus();
        });
        remove.className = 'remove-playlist';
        remove.setAttribute('aria-label', 'Remove playlist ' + (name || 'New playlist'));
        const body = element('div');
        body.className = 'playlist-body';
        const connection = element('div');
        connection.className = 'playlist-fields';
        const playlistName = field(playlist, 'name', 'Playlist name', 'text');
        playlistName.querySelector('input').required = true;
        playlistName.querySelector('input').addEventListener('input', event => {
            titleText.textContent = event.currentTarget.value || 'New playlist';
            remove.setAttribute('aria-label', 'Remove playlist ' + titleText.textContent);
        });
        const folder = field(playlist, 'folder', 'Download folder', 'text');
        folder.querySelector('input').placeholder = 'iptv';
        folder.append(element('small', 'Relative to the configuration file, or enter an absolute path.'));
        const movieFolder = field(playlist, 'movieFolder', 'Movie folder', 'text');
        movieFolder.append(element('small', 'Enter an absolute path to serve movies from this folder. Leave it blank for an external provider.'));
        const movieFolderInput = movieFolder.querySelector('input');
        const server = field(playlist, 'serverUrl', 'Primary server URL', 'url');
        const username = field(playlist, 'username', 'Username', 'text');
        const password = field(playlist, 'password', 'Password', 'password');
        connection.append(playlistName, movieFolder, server, username, password, folder);
        const endpoints = element('div');
        endpoints.className = 'playlist-fields';
        endpoints.append(endpointField(playlist, 'm3u', 'M3U', '/get.php', false), endpointField(playlist, 'epg', 'EPG', '/xmltv.php', true));
        const interval = field(playlist, 'vodInfoIntervalMilliseconds', 'Minimum interval (ms)', 'integer', 0);
        interval.append(element('small', 'Applies to movie details (get_vod_info). Set to 0 to disable rate limiting.'));
        const cache = field(playlist, 'vodInfoCacheMinutes', 'Movie cache lifetime override (minutes)', 'integer');
        const cacheInput = cache.querySelector('input');
        cacheInput.placeholder = 'Use proxy setting';
        cacheInput.min = 0;
        cache.append(element('small', 'Leave blank to use the proxy cache lifetime, or set to 0 to skip caching movies on this playlist.'));
        const cooldown = field(playlist, 'vodInfoCooldownSeconds', 'Fallback pause after HTTP 429 (seconds)', 'integer', 60);
        cooldown.append(element('small', 'Used when the provider sends no valid Retry-After header.'));

        for (const [control, min, max] of [[interval, 0, 60000], [cooldown, 1, 3600]]) {
            const input = control.querySelector('input');
            input.min = min;
            input.max = max;
        }

        const backups = backupServerFields(playlist);
        const logoFields = playlistLogoFields(playlist, logo);
        const details = fieldset('Movie details', interval, cache, cooldown);
        details.lastElementChild.classList.add('playlist-fields');
        body.append(connection, endpoints, logoFields, backups, details);
        const localHint = element('p', 'Connect to this proxy’s Xtream address using the credentials above. Empty fields use local/local.');
        localHint.className = 'note';
        body.append(localHint);

        function updateSourceFields() {
            const local = movieFolderInput.value.trim().length > 0;
            localHint.hidden = !local;
            for (const remoteField of [server, folder, endpoints, logoFields, backups, details]) {
                remoteField.hidden = local;
                for (const control of remoteField.querySelectorAll('input, select, button')) control.disabled = local;
            }
            username.querySelector('input').placeholder = local ? 'local' : '';
            password.querySelector('input').placeholder = local ? 'local' : '';
        }

        movieFolderInput.addEventListener('input', updateSourceFields);
        updateSourceFields();
        card.append(header, body);

        const runningCard = runningMatches.get(playlist);
        const actions = element('div');
        actions.className = 'connection-actions';
        actions.append(remove);
        body.append(actions);

        if (runningCard) {
            const localConnection = runningCard.querySelector('[data-local-connection]');
            if (localConnection) {
                card.append(localConnection.cloneNode(true));
            } else {
                body.append(runningCard.querySelector('[data-server-checks]').cloneNode(true));
                const files = runningCard.querySelector('.stored-files').cloneNode(true);
                files.querySelector('.running-folder').remove();
                card.append(files);
            }
        } else {
            const hint = element('p', 'Save and reload to use this playlist.');
            hint.className = 'note';
            body.append(hint);
        }

        fields.append(card);
    });
}

function logLevels(target, object) {
    const values = nested(object, 'LogLevel');
    const rows = element('div');
    rows.className = 'log-levels';
    target.append(rows);

    function render() {
        rows.replaceChildren();

        for (const [key, value] of Object.entries(values)) {
            const row = element('div');
            row.className = 'log-level';
            const category = element('input');
            category.value = key;
            category.required = true;
            category.setAttribute('aria-label', 'Logging category');
            const choices = [...new Set([value, ...levels])].map(level => [level, level]);
            const level = select(choices, value);
            level.setAttribute('aria-label', 'Log level for ' + key);
            let name = key;

            category.addEventListener('input', () => {
                const next = category.value;
                const duplicate = Object.keys(values).some(item => item !== name && item.toLowerCase() === next.toLowerCase());
                category.setCustomValidity(!next.trim() ? 'Enter a category.' : duplicate ? 'That category already exists.' : '');

                if (!category.validity.valid || next === name) return;

                Object.defineProperty(values, next, {value: values[name], writable: true, enumerable: true, configurable: true});
                delete values[name];
                name = next;
            });

            level.addEventListener('change', () => { values[name] = level.value; });
            row.append(category, level, button('Remove', () => {
                delete values[name];
                render();
            }));
            rows.append(row);
        }
    }

    target.append(button('Add log level', () => {
        let name = 'Default';
        let index = 1;

        while (Object.keys(values).some(key => key.toLowerCase() === name.toLowerCase())) name = 'Category ' + index++;

        values[name] = 'Information';
        render();
        rows.lastElementChild.querySelector('input').focus();
    }));
    render();
}

function loggingFields() {
    const console = nested(settings, 'Console');
    const file = nested(settings, 'File');
    logLevels(group(fields, 'Shared log levels'), settings);
    logLevels(group(fields, 'Console', field(console, 'Enabled', 'Enable console logging', 'checkbox', true)), console);
    logLevels(group(fields, 'Log file', field(file, 'Enabled', 'Enable file logging', 'checkbox', false),
        field(file, 'Path', 'Log file path', 'text', 'logs/m3uproxy.log'),
        field(file, 'MaxFileSizeBytes', 'Maximum file size in bytes', 'integer', 10485760),
        field(file, 'RetainedFileCount', 'Retained files', 'integer', 7)), file);
}

function renderFields() {
    fields.replaceChildren();

    switch (section) {
        case 'proxy':
            group(fields, 'Connection',
                field(settings, 'ListenUrl', 'Listen URL', 'url', 'http://127.0.0.1:5050'),
                field(settings, 'PublicBaseUrl', 'Public base URL', 'url', 'http://127.0.0.1:5050'));
            group(fields, 'Downloaded files',
                field(settings, 'ServeDownloadedFiles', 'Serve downloaded files', 'checkbox', true),
                field(settings, 'DownloadMaxAgeMinutes', 'Maximum file age in minutes', 'integer', 60));
            const metadata = nested(settings, 'MetadataCache');
            const cacheSize = field(metadata, 'MaxSizeMiB', 'Maximum cache size (MiB)', 'integer', 32);
            const cacheAge = field(metadata, 'MaxAgeMinutes', 'Cache lifetime (minutes)', 'integer', 15);
            const sizeInput = cacheSize.querySelector('input');
            sizeInput.min = 1;
            sizeInput.max = 1024;
            cacheAge.querySelector('input').min = 1;

            group(fields, 'Metadata cache', field(metadata, 'Enabled', 'Cache enabled', 'checkbox', true),
                field(metadata, 'Folder', 'Cache folder', 'text', 'cache'), cacheSize, cacheAge);
            break;
        case 'playlists':
            playlistFields();
            break;
        case 'browser':
            browserFields();
            break;
        case 'service':
            group(fields, 'Download schedule',
                field(settings, 'RefreshIntervalMinutes', 'Refresh interval in minutes', 'number', 60),
                field(settings, 'RefreshOnStartup', 'Refresh on startup', 'checkbox', true));
            break;
        case 'logging':
            loggingFields();
            break;
    }
}

function showStatus(message, state) {
    status.dataset.state = state;
    status.textContent = message;
}

function closeEditor() {
    request?.abort();
    request = undefined;
    revision = '';
    settings = undefined;
    savedSettings = undefined;
    editPane.hidden = true;
    fields.replaceChildren();
    showStatus('', '');
}

async function openEditor() {
    const controller = new AbortController();
    request = controller;
    showStatus('Loading settings…', 'pending');

    try {
        const response = await fetch(endpoint, {cache: 'no-store', signal: controller.signal});

        if (!response.ok) {
            showStatus(await response.text() || 'The settings could not be loaded.', 'error');
            return;
        }

        const data = await response.json();
        if (controller.signal.aborted) return;

        settings = data;
        revision = response.headers.get('ETag');
        savedSettings = JSON.stringify(settings);

        if (runningPlaylists) {
            const map = (response.headers.get('X-M3UProxy-Running-Playlists') ?? '').split(',');

            for (const [index, playlist] of settings.entries()) {
                const card = runningCards.get(map[index]);

                if (card && playlist) {
                    runningMatches.set(playlist, card);
                    card.hidden = true;
                }
            }

            if ([...runningCards.values()].some(card => !card.hidden)) {
                runningPlaylists.prepend(element('h2', 'Running playlists awaiting reload'));
            }
        }

        renderFields();
        editPane.hidden = false;
        showStatus('', '');
    } catch (error) {
        if (error.name !== 'AbortError') showStatus('Could not reach M3U Proxy.', 'error');
    } finally {
        if (request === controller) request = undefined;
    }
}

function renderFileUpdate(key, state, message, sizeBytes) {
    for (const button of document.querySelectorAll(`[data-update-file="${key}"]`)) {
        const row = button.parentElement;
        const transfer = row.querySelector('[data-file-transfer]');
        const result = row.querySelector('[role=status]');
        const pending = state === 'pending';
        button.disabled = pending;
        transfer.hidden = !pending;
        result.dataset.state = state;
        result.textContent = message;

        if (pending) {
            const progress = transfer.querySelector('progress');
            progress.removeAttribute('value');
            progress.removeAttribute('aria-valuetext');
            transfer.querySelector('[data-transfer-amount]').textContent = '';
        }

        if (sizeBytes !== undefined) row.querySelector('[data-file-size]').textContent = sizeBytes === null ? '' : formatByteSize(sizeBytes);
    }
}

function renderFileTransfer(key, update) {
    const received = formatByteSize(update.bytesReceived);
    const amount = update.totalBytes > 0 ? received + ' / ' + formatByteSize(update.totalBytes) : received;

    for (const button of document.querySelectorAll(`[data-update-file="${key}"]`)) {
        const row = button.parentElement;
        const progress = row.querySelector('progress');

        if (update.totalBytes > 0) {
            progress.max = update.totalBytes;
            progress.value = update.bytesReceived;
        } else {
            progress.removeAttribute('value');
        }

        progress.setAttribute('aria-valuetext', amount + ' transferred');
        row.querySelector('[data-transfer-amount]').textContent = amount;
        row.querySelector('[role=status]').textContent = '';
    }
}

async function readFileUpdate(response, key) {
    const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
    let pending = '';

    try {
        while (true) {
            const {done, value} = await reader.read();

            if (done) return;

            const lines = (pending + value).split('\n');
            pending = lines.pop();

            for (const line of lines) {
                const update = JSON.parse(line);

                if (typeof update.success === 'boolean') return update;

                renderFileTransfer(key, update);
            }
        }
    } finally {
        reader.releaseLock();
    }
}

async function updateFile(button) {
    const key = button.dataset.updateFile;
    const failure = 'The file could not be updated.';
    renderFileUpdate(key, 'pending', 'Waiting to download…');

    try {
        const response = await fetch('/_settings/playlists/' + key, {method: 'POST', headers: {Accept: fileUpdateStream}});

        if (response.ok && response.headers.get('Content-Type')?.startsWith(fileUpdateStream)) {
            const update = await readFileUpdate(response, key);
            renderFileUpdate(key, update?.success ? 'success' : 'error', update?.message ?? failure, update?.sizeBytes);
        } else {
            renderFileUpdate(key, response.ok ? 'success' : 'error', await response.text() || failure);
        }
    } catch {
        renderFileUpdate(key, 'error', 'The update connection to M3U Proxy was interrupted.');
    }
}

document.addEventListener('click', event => {
    const updateButton = event.target.closest('[data-update-file]');
    if (updateButton && !updateButton.disabled) void updateFile(updateButton);
});

editor.querySelector('[data-add-playlist]')?.addEventListener('click', () => {
    settings.push({});
    renderFields();
    const card = fields.lastElementChild;
    card.open = true;
    card.querySelector('input').focus();
});

form.addEventListener('invalid', event => {
    const card = event.target.closest('details.playlist');
    if (card) card.open = true;
}, true);

if (editor.matches('details')) {
    editor.addEventListener('toggle', () => {
        if (editor.open) void openEditor();
        else closeEditor();
    });
} else {
    void openEditor();
}

async function waitForNewInstance(header, previous, signal, attempts) {
    for (let attempt = 0; attempt < attempts && !signal.aborted; attempt++) {
        await new Promise(resolve => setTimeout(resolve, 750));

        if (signal.aborted) return null;

        const probe = new AbortController();
        const abortProbe = () => probe.abort();
        const timeout = setTimeout(abortProbe, 1000);
        signal.addEventListener('abort', abortProbe, {once: true});

        try {
            const current = await fetch(location.href, {cache: 'no-store', signal: probe.signal}).catch(() => null);
            const instance = current?.headers.get(header);

            if (instance && instance !== previous) return current;
        } finally {
            clearTimeout(timeout);
            signal.removeEventListener('abort', abortProbe);
        }
    }

    return null;
}

document.querySelector('[data-restart-service]')?.addEventListener('click', async event => {
    if (request) return;

    const control = event.currentTarget;
    const result = document.querySelector('[data-service-restart-status]');
    const controller = new AbortController();
    request = controller;
    control.disabled = true;
    result.dataset.state = 'pending';
    result.textContent = 'Requesting service restart…';

    try {
        const response = await fetch('/_settings/service/restart', {method: 'POST', signal: controller.signal});

        if (!response.ok) {
            result.dataset.state = 'error';
            result.textContent = await response.text() || 'The service could not be restarted.';
            return;
        }

        const header = 'X-M3UProxy-Service-Instance';
        const previous = response.headers.get(header);
        result.textContent = 'Restarting service. Waiting for the proxy…';

        if (await waitForNewInstance(header, previous, controller.signal, 90)) {
            location.reload();
            return;
        }

        if (!controller.signal.aborted) {
            result.dataset.state = 'error';
            result.textContent = 'Still waiting for the restarted service. Check Windows Services and the app log.';
        }
    } catch (error) {
        if (error.name !== 'AbortError') {
            result.dataset.state = 'error';
            result.textContent = 'Could not send the restart request.';
        }
    } finally {
        if (request === controller) request = undefined;
        control.disabled = false;
    }
});

editor.querySelector('[data-reload]')?.addEventListener('click', async event => {
    if (request) return;

    const control = event.currentTarget;
    const controller = new AbortController();
    request = controller;
    control.disabled = true;
    showStatus('Validating saved settings…', 'pending');

    try {
        const response = await fetch('/_settings/reload', {method: 'POST', signal: controller.signal});

        if (!response.ok) {
            showStatus(await response.text() || 'The settings could not be reloaded.', 'error');
            return;
        }

        const previous = response.headers.get('X-M3UProxy-Instance');
        showStatus('Reloading saved settings…', 'pending');

        const current = await waitForNewInstance('X-M3UProxy-Instance', previous, controller.signal, 40);

        if (current) {
            if (current.headers.get('X-M3UProxy-Reload') === 'restored') {
                showStatus('The new configuration could not start. Previous settings are running. See the app log.', 'error');
            } else {
                location.reload();
            }

            return;
        }

        if (!controller.signal.aborted) showStatus('Reload requested. Open Settings at the new listen address if it changed, or check the app log.', 'pending');
    } catch (error) {
        if (error.name !== 'AbortError') showStatus('Could not send the reload request to M3U Proxy.', 'error');
    } finally {
        if (request === controller) request = undefined;
        control.disabled = false;
    }
});

function readLogoUpload(file) {
    return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.addEventListener('load', () => resolve(reader.result.split(',')[1]));
        reader.addEventListener('error', () => reject(reader.error));
        reader.readAsDataURL(file);
    });
}

form.addEventListener('submit', async event => {
    event.preventDefault();

    if (request || !settings) return;

    const controller = new AbortController();
    request = controller;
    const button = event.submitter;
    if (button) button.disabled = true;
    showStatus('Saving…', 'pending');

    try {
        const headers = {'Content-Type': 'application/json', 'If-Match': revision};
        const saved = JSON.stringify(settings);
        const uploads = section === 'playlists' ? settings.map((playlist, index) => ({playlist, index, upload: logoUploads.get(playlist)})).filter(item => item.upload) : [];
        let body = saved;

        if (uploads.length) {
            const draft = JSON.parse(saved);

            for (const {index, upload} of uploads) {
                draft[index][logoUploadProperty] = await readLogoUpload(upload.file);
            }

            body = JSON.stringify(draft);
        }

        const response = await fetch(endpoint, {method: 'PUT', headers, body, cache: 'no-store', signal: controller.signal});

        if (!response.ok) {
            showStatus(await response.text() || 'The settings request failed.', 'error');
            return;
        }

        revision = response.headers.get('ETag');
        savedSettings = saved;

        for (const {playlist, upload} of uploads) {
            if (logoUploads.get(playlist) === upload) discardLogoUpload(playlist);
        }

        if (uploads.length) renderFields();
        showStatus(await response.text(), 'success');
    } catch (error) {
        if (error.name !== 'AbortError') showStatus('Could not reach M3U Proxy.', 'error');
    } finally {
        if (request === controller) request = undefined;
        if (button) button.disabled = false;
    }
});
