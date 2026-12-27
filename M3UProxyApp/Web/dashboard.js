(() => {
    const dashboard = document.querySelector('[data-dashboard]');
    const rangeButtons = [...dashboard.querySelectorAll('[data-range]')];
    const chart = dashboard.querySelector('[data-chart-bars]');
    const scale = dashboard.querySelector('[data-chart-scale]');
    const labels = dashboard.querySelector('[data-chart-labels]');
    const chartMessage = dashboard.querySelector('[data-chart-message]');
    const transferLine = dashboard.querySelector('[data-transfer-line]');
    const transferNumber = new Intl.NumberFormat(displayLocales, {maximumFractionDigits: 2});
    const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)');
    const refreshInterval = 1000;
    const status = dashboard.querySelector('[data-dashboard-status]');
    const counts = new Intl.NumberFormat(displayLocales, {maximumFractionDigits: 0});
    const clock = new Intl.DateTimeFormat(displayLocales, {hour: '2-digit', minute: '2-digit'});
    const fileStates = ['fresh', 'stale', 'missing'];
    let history = [];
    let mediaRates = [];
    let transferFrame = 0;
    let transferLimit = 0.2;
    let range = 60;
    let chartVersion = '';
    let loading = false;
    let streamRows = new Map();

    function text(selector, value) {
        dashboard.querySelector(selector).textContent = value;
    }

    function node(tag, value) {
        const element = document.createElement(tag);

        if (value !== undefined) element.textContent = value;

        return element;
    }

    function formatAge(totalSeconds) {
        const seconds = Math.max(0, Math.floor(totalSeconds));
        const minutes = Math.floor(seconds / 60);
        const hours = Math.floor(minutes / 60);
        const days = Math.floor(hours / 24);

        if (days) return counts.format(days) + 'd ' + counts.format(hours % 24) + 'h';
        if (hours) return counts.format(hours) + 'h ' + counts.format(minutes % 60) + 'm';
        if (minutes) return counts.format(minutes) + 'm ' + counts.format(seconds % 60) + 's';

        return counts.format(seconds) + 's';
    }

    function bucketTime(minute) {
        return clock.format(new Date(minute * 60000));
    }

    function chartLimit(buckets) {
        const maximum = Math.max(1, ...buckets.map(bucket => bucket.responses));
        const step = Math.pow(10, Math.floor(Math.log10(maximum)));

        return Math.max(2, Math.ceil(maximum / (2 * step)) * 2 * step);
    }

    function selectBar(button) {
        for (const bar of chart.children) bar.tabIndex = bar === button ? 0 : -1;
        chartMessage.textContent = button.title;
    }

    function drawChart() {
        const buckets = history.slice(-range);

        if (!buckets.length) return;

        const version = JSON.stringify(buckets);

        if (version === chartVersion) return;

        const activeBar = chart.querySelector('[tabindex="0"]')?.dataset.minute;
        const restoreFocus = chart.contains(document.activeElement);
        chartVersion = version;
        const limit = chartLimit(buckets);
        const bars = buckets.map(bucket => {
            const bar = node('button');
            bar.type = 'button';
            bar.className = 'traffic-bar';
            bar.dataset.minute = bucket.minute;
            bar.tabIndex = -1;
            const cacheHits = bucket.cacheHits ?? 0;
            bar.title = bucketTime(bucket.minute) + ' · ' + counts.format(bucket.responses) + ' responses, ' + counts.format(bucket.errors) + ' errors, ' + counts.format(cacheHits) + ' cache hits';
            bar.setAttribute('aria-label', bar.title);

            if (bucket.responses) {
                const fill = node('span');
                fill.className = 'traffic-fill';
                fill.style.setProperty('--height', bucket.responses / limit * 100 + '%');
                fill.style.setProperty('--error-height', bucket.errors / bucket.responses * 100 + '%');
                fill.style.setProperty('--cache-height', cacheHits / bucket.responses * 100 + '%');
                fill.append(node('i'), node('span'));
                bar.append(fill);
            }

            return bar;
        });
        chart.replaceChildren(...bars);
        scale.replaceChildren(...[limit, limit / 2, 0].map(value => node('span', counts.format(value))));
        labels.replaceChildren(...[buckets[0], buckets[Math.floor(buckets.length / 2)], buckets.at(-1)].map(bucket => node('span', bucketTime(bucket.minute))));
        const selected = bars.find(bar => bar.dataset.minute === activeBar) ?? bars.at(-1);
        selected.tabIndex = 0;

        if (restoreFocus) {
            selected.focus();
        } else {
            const responses = buckets.reduce((total, bucket) => total + bucket.responses, 0);
            chartMessage.textContent = responses ? counts.format(responses) + ' in this range' : 'No traffic in this range';
        }
    }

    function showTransfer(bytesPerSecond) {
        const rates = bytesPerSecond.map(bytes => bytes * 8 / 1_000_000);
        if (rates.length === mediaRates.length && rates.every((rate, index) => rate === mediaRates[index])) return;

        const slides = !reducedMotion.matches && rates.length === mediaRates.length
            && rates.slice(0, -1).every((rate, index) => rate === mediaRates[index + 1]);
        const outgoing = slides ? mediaRates[0] : null;
        mediaRates = rates;
        const peak = Math.max(...mediaRates);
        const step = Math.pow(10, Math.floor(Math.log10(Math.max(0.1, peak))));
        transferLimit = Math.max(0.2, Math.ceil(peak / (2 * step)) * 2 * step);
        text('[data-transfer-now]', transferNumber.format(mediaRates.at(-1)) + ' Mbit/s');
        text('[data-transfer-peak]', transferNumber.format(peak) + ' Mbit/s');
        text('[data-transfer-max]', transferNumber.format(transferLimit));
        text('[data-transfer-mid]', transferNumber.format(transferLimit / 2));
        drawTransfer(outgoing);
    }

    function drawTransfer(outgoing = null) {
        cancelAnimationFrame(transferFrame);
        if (mediaRates.length < 2) return;

        const {width, height} = transferLine.getBoundingClientRect();
        if (width < 4 || height < 4) return;

        const ratio = window.devicePixelRatio || 1;
        const pixelWidth = Math.round(width * ratio);
        const pixelHeight = Math.round(height * ratio);
        if (transferLine.width !== pixelWidth) transferLine.width = pixelWidth;
        if (transferLine.height !== pixelHeight) transferLine.height = pixelHeight;

        const context = transferLine.getContext('2d');
        if (!context) return;

        const scaleX = pixelWidth / width;
        const scaleY = pixelHeight / height;
        const spacing = (width - 4) / (mediaRates.length - 1);
        const rates = outgoing === null ? mediaRates : [outgoing, ...mediaRates];
        const firstX = outgoing === null ? 2 : 2 - spacing;
        const baseline = height - 2;
        const x = index => firstX + index * spacing;
        const y = rate => baseline - rate / transferLimit * (height - 4);
        const line = new Path2D();
        line.moveTo(x(0), y(rates[0]));
        for (let index = 1; index < rates.length; index++) {
            const midpoint = (x(index - 1) + x(index)) / 2;
            const previousY = y(rates[index - 1]);
            const currentY = y(rates[index]);
            line.bezierCurveTo(midpoint, previousY, midpoint, currentY, x(index), currentY);
        }

        const area = new Path2D(line);
        area.lineTo(x(rates.length - 1), baseline);
        area.lineTo(x(0), baseline);
        area.closePath();

        const accent = getComputedStyle(transferLine).getPropertyValue('--accent').trim();
        context.setTransform(scaleX, 0, 0, scaleY, 0, 0);
        const gradient = context.createLinearGradient(0, 0, 0, height);
        gradient.addColorStop(0, accent);
        gradient.addColorStop(1, 'transparent');

        function paint(offset) {
            context.setTransform(scaleX, 0, 0, scaleY, 0, 0);
            context.clearRect(0, 0, width, height);
            context.translate(offset, 0);
            context.globalAlpha = 0.3;
            context.fillStyle = gradient;
            context.fill(area);
            context.globalAlpha = 1;
            context.strokeStyle = accent;
            context.lineWidth = 2;
            context.lineJoin = 'round';
            context.lineCap = 'round';
            context.stroke(line);
        }

        if (outgoing === null) {
            paint(0);
            return;
        }

        const started = performance.now();
        function animate(now) {
            const progress = Math.min(1, Math.max(0, (now - started) / refreshInterval));
            paint(spacing * (1 - progress));
            if (progress < 1) transferFrame = requestAnimationFrame(animate);
        }

        paint(spacing);
        transferFrame = requestAnimationFrame(animate);
    }

    function fileCell(file) {
        const cell = node('td');
        const detail = node('div');
        detail.className = 'file-health';
        const label = node('span', file ? file.state[0].toUpperCase() + file.state.slice(1) : 'Disabled');
        label.className = 'health-label';
        label.dataset.state = file?.state ?? 'disabled';
        detail.append(label);

        if (file?.updated) {
            const updated = new Date(file.updated);
            const age = Math.max(0, Math.floor((Date.now() - updated.getTime()) / 1000));
            const time = node('small', age < 60 ? 'Just now' : formatAge(age) + ' ago');
            time.title = updated.toLocaleString(displayLocales);
            detail.append(time);
        }

        if (typeof file?.sizeBytes === 'number') {
            const kilobytes = Math.ceil(file.sizeBytes / 1024);
            detail.append(node('small', counts.format(kilobytes) + '\u00a0KB'));
        }

        cell.append(detail);

        return cell;
    }

    function showFiles(snapshot) {
        const countsByState = {fresh: 0, stale: 0, missing: 0};
        const rows = snapshot.playlists.map(playlist => {
            const row = node('tr');
            row.append(node('td', playlist.name), fileCell(playlist.m3u), fileCell(playlist.epg));

            for (const file of [playlist.m3u, playlist.epg]) {
                if (file) countsByState[file.state]++;
            }

            return row;
        });
        dashboard.querySelector('[data-playlist-rows]').replaceChildren(...rows);
        dashboard.querySelector('[data-playlist-table]').hidden = rows.length === 0;
        dashboard.querySelector('[data-empty-files]').hidden = rows.length > 0;
        const total = Object.values(countsByState).reduce((sum, count) => sum + count, 0);
        text('[data-metric="fresh"]', counts.format(countsByState.fresh));
        text('[data-metric="files"]', total ? 'Of ' + counts.format(total) + ' configured files' : 'No files configured');
        text('[data-cache-status]', snapshot.refreshing ? 'Downloading…' : 'Idle');
        text('[data-cache-serving]', snapshot.serveDownloadedFiles ? 'Local files' : 'Upstream');
        text('[data-uptime]', formatAge(snapshot.traffic.uptimeSeconds));

        for (const state of fileStates) {
            text('[data-count="' + state + '"]', counts.format(countsByState[state]));
            dashboard.querySelector('[data-cache="' + state + '"]').style.width = (total ? countsByState[state] / total * 100 : 0) + '%';
        }
    }

    function clientCell(client) {
        if (!client) return node('td', '–');

        const cell = node('td', client.ipAddress);
        const player = node('small', client.userAgent);
        player.className = 'stream-player';
        player.title = client.userAgent;
        cell.append(player);

        return cell;
    }

    function fileTransferRow(transfer) {
        const row = node('tr');
        const title = transfer.kind === 'M3U' ? 'M3U playlist' : 'EPG guide';
        const activity = node('td', title);
        const detail = node('small');
        detail.className = 'stream-transfer';
        const upstream = transfer.source === 'upstream';
        const total = transfer.totalBytes > 0 ? transfer.totalBytes : null;
        const transferred = transfer.bytesTransferred;
        const state = transfer.completed ? 'Completed' : upstream ? 'Downloading…' : 'Serving…';
        const size = transferred === null ? '' : ' · ' + formatByteSize(transferred, true) + (total === null ? '' : ' / ' + formatByteSize(total, true));
        detail.append(node('span', transferred === null && upstream && !transfer.completed ? 'Waiting for provider…' : state + size));

        if (upstream && !transfer.completed) {
            const progress = node('progress');
            progress.setAttribute('aria-label', title + ' download for ' + transfer.playlist);

            if (total !== null) {
                progress.max = total;
                progress.value = Math.min(transferred ?? 0, total);
            }

            detail.append(progress);
        }

        activity.append(detail);
        row.append(activity, node('td', transfer.playlist), node('td', upstream ? 'Upstream' : 'Local cache'), clientCell(transfer.client), node('td', formatAge(transfer.elapsedSeconds)));

        return row;
    }

    function streamImage(url, fallback, thumbnail) {
        const image = node('img');
        image.className = 'stream-logo';
        image.classList.toggle('stream-thumbnail', thumbnail);
        image.alt = '';
        image.width = image.height = 48;
        image.loading = 'lazy';
        image.decoding = 'async';
        image.referrerPolicy = 'no-referrer';
        image.addEventListener('load', () => { image.dataset.loaded = ''; });
        image.addEventListener('error', () => {
            if (fallback) {
                image.src = fallback;
                fallback = null;
            } else {
                image.remove();
            }
        });
        image.src = url;

        return image;
    }

    function streamRow(stream) {
        const row = node('tr');
        const activity = node('td');
        const playback = node('div');
        playback.className = 'stream-activity';
        const title = stream.title ?? (stream.id ? 'Stream #' + stream.id : 'Unknown title');
        const description = node('div', title);
        const programme = stream.programme;
        const detail = programme
            ? programme.title + ' · ' + clock.format(new Date(programme.startsAt)) + '–' + clock.format(new Date(programme.endsAt))
            : stream.detail;

        if (detail) {
            const subtitle = node('small', detail);
            subtitle.className = 'stream-detail';
            description.append(subtitle);
        }

        if (programme) {
            const progress = node('progress');
            progress.className = 'stream-programme-progress';
            progress.setAttribute('aria-label', 'Programme progress: ' + programme.title);
            description.append(progress);
        }

        if (stream.tracksTransfer) {
            const transfer = node('small');
            transfer.className = 'stream-transfer';
            const progress = node('progress');
            progress.setAttribute('aria-label', 'Transfer progress: ' + title);
            transfer.append(node('span'), progress);
            description.append(transfer);
        }

        if (stream.logoUrl || stream.guideLogoUrl) {
            playback.append(streamImage(stream.logoUrl ?? stream.guideLogoUrl, stream.logoUrl ? stream.guideLogoUrl : null, stream.kind === 'Movie' || stream.kind === 'Series'));
        }

        playback.append(description);
        activity.append(playback);
        row.append(activity, node('td', stream.playlist), node('td', stream.kind + (stream.isDownload ? ' · Download' : '')), clientCell(stream.client), node('td'));

        return row;
    }

    function showStreams(streams, transfers) {
        const previousRows = streamRows;
        const now = Date.now();
        streamRows = new Map();
        const rows = streams.map(({elapsedSeconds, transfer, ...stream}) => {
            const key = JSON.stringify(stream);
            const matches = streamRows.get(key) ?? [];
            const row = previousRows.get(key)?.[matches.length] ?? streamRow(stream);
            row.lastElementChild.textContent = formatAge(elapsedSeconds);
            matches.push(row);
            streamRows.set(key, matches);

            if (stream.programme) {
                const start = Date.parse(stream.programme.startsAt);
                const end = Date.parse(stream.programme.endsAt);
                row.querySelector('.stream-programme-progress').value = Math.max(0, Math.min(1, (now - start) / (end - start)));
            }

            if (stream.tracksTransfer) {
                const detail = row.querySelector('.stream-transfer');
                const progress = detail.lastElementChild;
                const total = transfer?.totalBytes;
                progress.hidden = !(total > 0);

                if (total > 0) {
                    progress.max = total;
                    progress.value = Math.min(transfer.bytesReceived, total);
                }

                detail.firstElementChild.textContent = transfer
                    ? formatByteSize(transfer.bytesReceived, true) + (total > 0 ? ' / ' + formatByteSize(total, true) : ' transferred')
                    : 'Transferring…';
            }

            return row;
        });
        rows.push(...transfers.map(fileTransferRow));
        const body = dashboard.querySelector('[data-stream-rows]');

        for (const [index, row] of rows.entries()) {
            if (body.children[index] !== row) body.insertBefore(row, body.children[index] ?? null);
        }

        while (body.children.length > rows.length) body.lastElementChild.remove();
        dashboard.querySelector('[data-stream-table]').hidden = rows.length === 0;
        dashboard.querySelector('[data-empty-streams]').hidden = rows.length > 0;
    }

    function showVodInfo(playlists) {
        const rows = playlists.map(playlist => {
            const row = node('tr');
            row.append(node('td', playlist.playlist),
                node('td', counts.format(playlist.requestsLastMinute)),
                node('td', counts.format(playlist.upstreamRateLimits)),
                node('td', counts.format(playlist.queued)),
                node('td', playlist.cooldownSeconds ? formatAge(playlist.cooldownSeconds) : '–'),
                node('td', playlist.lastRetryAfter ?? '–'));

            return row;
        });
        dashboard.querySelector('[data-vod-rows]').replaceChildren(...rows);
        dashboard.querySelector('[data-vod-panel]').hidden = rows.length === 0;
    }

    function render(snapshot) {
        const traffic = snapshot.traffic;
        text('[data-metric="responses"]', counts.format(traffic.responses));
        text('[data-metric="errors"]', counts.format(traffic.errors) + ' HTTP errors since startup');
        text('[data-metric="active"]', counts.format(traffic.inFlight));
        text('[data-metric="latency"]', traffic.averageResponseMilliseconds === null ? '–' : counts.format(traffic.averageResponseMilliseconds));
        history = traffic.history;
        showTransfer(snapshot.mediaBytesPerSecond);
        drawChart();
        showStreams(snapshot.activeStreams, snapshot.fileTransfers);
        showVodInfo(snapshot.vodInfo ?? []);
        showFiles(snapshot);
    }

    async function refresh() {
        if (loading || document.hidden) return;
        loading = true;

        try {
            const response = await fetch('/_dashboard/status', {cache: 'no-store', signal: AbortSignal.timeout(5000)});
            if (!response.ok) throw new Error('Dashboard request failed.');

            render(await response.json());
            status.hidden = true;
        } catch {
            status.textContent = 'Live statistics are temporarily unavailable.';
            status.hidden = false;
        } finally {
            loading = false;
        }
    }

    for (const button of rangeButtons) {
        button.addEventListener('click', () => {
            range = Number(button.dataset.range);

            for (const choice of rangeButtons) choice.setAttribute('aria-pressed', String(choice === button));

            drawChart();
        });
    }

    chart.addEventListener('pointerover', event => {
        const bar = event.target.closest('.traffic-bar');
        if (bar) chartMessage.textContent = bar.title;
    });
    chart.addEventListener('focusin', event => {
        if (event.target.matches('.traffic-bar')) selectBar(event.target);
    });
    chart.addEventListener('keydown', event => {
        if (!event.target.matches('.traffic-bar')) return;

        const neighbor = event.key === 'ArrowLeft' ? event.target.previousElementSibling
            : event.key === 'ArrowRight' ? event.target.nextElementSibling : null;

        if (neighbor) {
            event.preventDefault();
            neighbor.focus();
        }
    });

    document.addEventListener('visibilitychange', refresh);
    new ResizeObserver(() => drawTransfer()).observe(transferLine);
    reducedMotion.addEventListener('change', () => drawTransfer());
    setInterval(refresh, refreshInterval);
    void refresh();
})();
