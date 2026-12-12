// LLM page, "Build your own LLM" tab. The model lives on the server (AnthropicCertification.MiniLlm, TorchSharp); this file only
// loads text, builds a model, asks it to learn a few steps at a time and draws what comes back. Text from the server or the user
// is always inserted with textContent, never as HTML.
(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const token = document.querySelector('meta[name="request-verification-token"]')?.content ?? '';
    if (!$('pane-lab')) return;

    const KINDS = {
        counting: { label: 'Counting table', buttons: [1, 5, 40], unit: 'chunk of text', autoText: 'Read all of the text', autoSteps: 200, chunk: 200, hasTable: true },
        neuralBigram: { label: 'Neural bigram', buttons: [10, 50, 200], unit: 'step', autoTarget: 300, chunk: 50, hasTable: true },
        transformer: { label: 'Tiny transformer', buttons: [10, 50, 200], unit: 'step', autoTarget: 600, chunk: 50, hasTable: false },
    };
    const SMOOTH = 20; // the training loss is shown as the average of the last 20 steps (same as the server's number)
    const MAX_EXPERIMENTS = 6; // the server keeps the newest six models
    const TINY_PROBE = 'the cat lives in the ';
    const TINY_WRITE = 'the fox eats ';
    const TINY_TOKENS = 'the cat';

    const state = {
        data: null,
        model: null, // ModelInfo + { finished }
        points: [], // checkpoints: { step, train, val, ppl, quiz }
        stepLosses: [], // the raw loss of every learning step
        latest: null, // latest Snapshot
        running: false,
        autoRunning: false,
        stopRequested: false,
        probeSeq: 0,
        inspect: null,
        grid: null, // { modelId, size, cells }
        experiments: [],
        cursor: -1,
    };

    // ---- Small helpers -------------------------------------------------------------------------------------------------

    function h(tag, className, text) {
        const node = document.createElement(tag);
        if (className) node.className = className;
        if (text !== undefined) node.textContent = text;
        return node;
    }

    function svg(name, attrs, parent) {
        const node = document.createElementNS('http://www.w3.org/2000/svg', name);
        for (const [key, value] of Object.entries(attrs ?? {})) node.setAttribute(key, value);
        parent?.append(node);
        return node;
    }

    const show = (t) => (t === '\n' ? '⏎' : t === ' ' ? '␣' : t); // make invisible characters visible
    const loss = (v) => (v == null ? '–' : v.toFixed(2));
    const pct = (p) => (p >= 0.995 ? '100%' : p < 0.01 ? '<1%' : `${Math.round(p * 100)}%`);
    const int = (n) => n.toLocaleString();
    const reveal = (...ids) => ids.forEach((id) => ($(id).hidden = false));

    function problemText(data, status) {
        if (data?.detail) return data.detail;
        const first = data?.errors && Object.values(data.errors).flat()[0];
        return first ?? data?.title ?? `Request failed (${status}).`;
    }

    async function post(url, body) {
        const response = await fetch(url, {
            method: 'POST',
            credentials: 'same-origin',
            headers: { Accept: 'application/json', 'Content-Type': 'application/json', RequestVerificationToken: token },
            body: JSON.stringify(body),
        });
        const text = await response.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { /* not JSON */ }
        if (!response.ok) throw new Error(problemText(data, response.status));
        return data;
    }

    // One-hue (blue) sequential ramp, light = unlikely / little attention, dark = likely / a lot.
    const STOPS = ['#f4f8fd', '#cde2fb', '#9ec5f4', '#6da7ec', '#3987e5', '#256abf', '#184f95', '#0d366b']
        .map((hex) => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16)));
    function ramp(t) {
        const x = Math.min(Math.max(t, 0), 1) * (STOPS.length - 1);
        const i = Math.min(Math.floor(x), STOPS.length - 2);
        const f = x - i;
        return `rgb(${STOPS[i].map((c, k) => Math.round(c + (STOPS[i + 1][k] - c) * f)).join(',')})`;
    }
    const inkOn = (t) => (t > 0.65 ? '#ffffff' : '#0b0b0b');

    // ---- Tooltip (shared by the chart, the heat map and the attention strip) --------------------------------------------

    const tip = $('lab-tip');
    function showTip(nodes, clientX, clientY) {
        tip.replaceChildren(...nodes);
        tip.hidden = false;
        let left = clientX + 14;
        if (left + tip.offsetWidth > window.innerWidth - 8) left = clientX - tip.offsetWidth - 14;
        let top = clientY + 14;
        if (top + tip.offsetHeight > window.innerHeight - 8) top = clientY - tip.offsetHeight - 14;
        tip.style.left = `${Math.max(left, 8)}px`;
        tip.style.top = `${Math.max(top, 8)}px`;
    }
    const hideTip = () => { tip.hidden = true; };

    function tipLine(value, caption, color) {
        const row = h('div', 'row-key');
        if (color) {
            const key = h('i');
            key.style.setProperty('--c', color);
            row.append(key);
        }
        row.append(h('strong', null, value), h('span', null, caption));
        return row;
    }

    // ---- Step 1: data --------------------------------------------------------------------------------------------------

    document.querySelectorAll('input[name="lab-source"]').forEach((radio) =>
        radio.addEventListener('change', () => { $('lab-custom-wrap').hidden = !$('lab-source-custom').checked; }));

    $('lab-load').addEventListener('click', async () => {
        if (state.running) return;
        const source = $('lab-source-custom').checked ? 'custom' : 'tiny-world';
        $('lab-data-msg').textContent = '';
        $('lab-load').disabled = true;
        try {
            const data = await post('/llm/lab/data', { source, text: source === 'custom' ? $('lab-custom-text').value : null });
            state.data = data;
            state.model = null; // an old model belongs to the old text
            ['step-teach', 'step-test'].forEach((id) => ($(id).hidden = true));
            renderData(data);
            reveal('step-tokens', 'step-model');
            $('step-tokens').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        } catch (error) {
            $('lab-data-msg').textContent = error.message;
        } finally {
            $('lab-load').disabled = false;
        }
    });

    function renderData(data) {
        const stats = $('lab-data-stats');
        stats.replaceChildren(
            ...[['Text', data.name], ['Letters', int(data.characters)], ['Learns from', `${int(data.trainCharacters)} (90%)`],
                ['Locked away for the exam', `${int(data.validationCharacters)} (10%)`], ['Different characters', int(data.vocabulary.length)]]
                .map(([label, value]) => {
                    const box = h('div');
                    box.append(h('span', 'text-muted', `${label}: `), h('strong', null, value));
                    return box;
                }));
        $('lab-data-preview').textContent = data.preview;
        $('lab-data-result').hidden = false;

        $('lab-vocab-count').textContent = data.vocabulary.length;
        const vocab = $('lab-vocab');
        vocab.replaceChildren(...data.vocabulary.map((t, id) => chip(t, id)));
        vocab.append(h('span', 'small text-muted align-self-center ms-2', '⏎ = new line, ␣ = space'));

        const firstLine = data.preview.split('\n')[0].slice(0, 12);
        $('lab-tok-input').value = data.hasQuiz ? TINY_TOKENS : firstLine;
        $('lab-probe-input').value = data.hasQuiz ? TINY_PROBE : firstLine;
        $('lab-gen-prompt').value = data.hasQuiz ? TINY_WRITE : firstLine;
        renderTokenizer();
        $('lab-quiz-wrap').hidden = !data.hasQuiz;
    }

    function chip(t, id, className) {
        const node = h('span', `lab-chip${className ? ` ${className}` : ''}`);
        node.title = `token ${id}`;
        node.append(h('b', null, show(t)), h('i', null, id === null ? '?' : String(id)));
        return node;
    }

    // ---- Step 2: tokenizer demo (the same char -> id rule as the server) -------------------------------------------------

    function renderTokenizer() {
        if (!state.data) return;
        const ids = new Map(state.data.vocabulary.map((t, i) => [t, i]));
        const text = $('lab-tok-input').value;
        const out = [];
        let unknown = 0;
        for (const ch of text) {
            if (ids.has(ch)) out.push(chip(ch, ids.get(ch)));
            else { unknown++; out.push(chip(ch, null, 'lab-chip-unknown')); }
        }
        $('lab-tok-out').replaceChildren(...out);
        $('lab-tok-note').textContent = text
            ? `${text.length} characters become ${text.length} tokens${unknown ? `. A dashed chip is a character the model has never seen (${unknown}): it has no id, so the model cannot take it in.` : '.'}`
            : '';
    }
    $('lab-tok-input').addEventListener('input', renderTokenizer);

    // ---- Step 3: build -------------------------------------------------------------------------------------------------

    $('lab-build').addEventListener('click', async () => {
        if (!state.data || state.running) return;
        const kind = document.querySelector('input[name="lab-kind"]:checked').value;
        $('lab-model-msg').textContent = '';
        $('lab-build').disabled = true;
        try {
            const model = await post('/llm/lab/models', { dataId: state.data.id, kind });
            model.finished = false;
            state.model = model;
            state.points = [toPoint(model.initial)];
            state.stepLosses = [];
            state.latest = model.initial;
            state.inspect = null;
            state.grid = null;
            $('lab-table').replaceChildren();
            $('lab-samples').replaceChildren();
            appendSample(state.points[0]);
            addExperiment(model);
            renderModelFacts();
            buildTeachButtons();
            reveal('step-teach', 'step-test', 'step-compare');
            renderAll();
            $('lab-gen-out').hidden = true;
            await refreshProbe();
            $('step-teach').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
        } catch (error) {
            $('lab-model-msg').textContent = error.message;
        } finally {
            $('lab-build').disabled = false;
        }
    });

    function renderModelFacts() {
        const m = state.model;
        const facts = $('lab-model-facts');
        facts.replaceChildren();
        const list = h('dl', 'row mb-0');
        const add = (term, text) => {
            list.append(h('dt', 'col-sm-3', term), h('dd', 'col-sm-9', text));
        };
        add('Design', `${KINDS[m.kind].label}. ${m.architecture}`);
        add('Parameters', `${int(m.parameters)} numbers (all start near-random; learning will change every one of them)`);
        add('Memory', m.contextSize === 1 ? 'It looks only at the single previous letter.' : `It looks back over the last ${m.contextSize} letters.`);
        add('Random-guess score', `A model that guesses at random scores a loss of ${m.randomGuessLoss.toFixed(2)} (= ln ${state.data.vocabulary.length}). Right now it should score about that: it knows nothing yet.`);
        facts.append(list);
    }

    // ---- Step 4: teach -------------------------------------------------------------------------------------------------

    function buildTeachButtons() {
        const kind = KINDS[state.model.kind];
        const holder = $('lab-teach-buttons');
        holder.replaceChildren(...kind.buttons.map((steps) => {
            const button = h('button', 'btn btn-outline-dark btn-sm', state.model.kind === 'counting'
                ? `Read ${steps} chunk${steps === 1 ? '' : 's'}`
                : `Teach ${steps} steps`);
            button.type = 'button';
            button.addEventListener('click', () => runTraining(async (model) => { await trainCall(model, steps); }));
            return button;
        }));
        $('lab-auto').textContent = kind.autoText ?? `Teach until step ${kind.autoTarget}`;
        $('lab-teach-status').textContent = state.model.kind === 'counting'
            ? 'Counting: each click reads another chunk of 2,048 letters and tallies which letter followed which.'
            : 'Each step shows the model 32 snippets of text. Try +10 first, then a few more, and watch the numbers.';
        syncControls();
    }

    function syncControls() {
        const m = state.model;
        const exhausted = m && (m.finished || (m.maxSteps > 0 && (state.latest?.step ?? 0) >= m.maxSteps));
        document.querySelectorAll('#lab-teach-buttons button').forEach((b) => { b.disabled = state.running || !m || exhausted; });
        const reachedTarget = m && KINDS[m.kind].autoTarget && (state.latest?.step ?? 0) >= KINDS[m.kind].autoTarget;
        $('lab-auto').disabled = state.running || !m || exhausted || reachedTarget;
        $('lab-auto').title = reachedTarget ? 'Already there. Use the buttons on the left to keep teaching.' : '';
        $('lab-stop').hidden = !state.running || !state.autoRunning;
        $('lab-build').disabled = state.running;
        $('lab-load').disabled = state.running;
        if (exhausted && !state.running) {
            $('lab-teach-status').textContent = m.finished
                ? 'The table has counted all of the text; reading more would change nothing.'
                : 'This model has had all the training the lab allows. Build a new one to try again.';
        }
    }

    async function runTraining(work) {
        const model = state.model;
        if (!model || state.running) return;
        state.running = true;
        state.stopRequested = false;
        $('lab-teach-msg').textContent = '';
        syncControls();
        try {
            await work(model);
        } catch (error) {
            $('lab-teach-msg').textContent = error.message;
        } finally {
            state.running = false;
            state.autoRunning = false;
            if (state.model === model && !model.finished) $('lab-teach-status').textContent = '';
            syncControls();
        }
    }

    async function trainCall(model, steps) {
        const unit = KINDS[model.kind].unit;
        $('lab-teach-status').textContent = `Teaching: ${steps} ${unit}${steps === 1 ? '' : 's'}...`;
        const reply = await post(`/llm/lab/models/${model.id}/train`, { steps });
        if (state.model !== model) return null;
        applyTrain(model, reply);
        await refreshProbe();
        return reply;
    }

    $('lab-auto').addEventListener('click', () => runTraining(async (model) => {
        const kind = KINDS[model.kind];
        state.autoRunning = true;
        syncControls();
        while (state.model === model && !state.stopRequested && !model.finished) {
            const step = state.latest?.step ?? 0;
            const remaining = kind.autoTarget ? kind.autoTarget - step : kind.autoSteps;
            if (remaining <= 0) break;
            await trainCall(model, Math.min(kind.chunk, remaining));
            if (kind.autoSteps) break; // counting finishes in one call
        }
    }));

    $('lab-stop').addEventListener('click', () => { state.stopRequested = true; $('lab-teach-status').textContent = 'Stopping after this chunk...'; });

    function toPoint(snapshot) {
        return { step: snapshot.step, train: snapshot.trainLoss, val: snapshot.validationLoss, ppl: snapshot.perplexity, quiz: snapshot.quiz, sample: snapshot.sample };
    }

    function applyTrain(model, reply) {
        const snapshot = reply.snapshot;
        model.finished = reply.finished;
        if (reply.stepLosses.length === 0) return; // nothing new was learned (a finished counting table)
        state.stepLosses.push(...reply.stepLosses);
        state.latest = snapshot;
        const point = toPoint(snapshot);
        state.points.push(point);
        appendSample(point);
        updateExperiment(model, snapshot);
        renderAll();
    }

    // ---- Rendering: metrics, exam, quiz, samples ------------------------------------------------------------------------

    function renderAll() {
        renderMetrics();
        renderChart();
        renderExam();
        renderQuiz();
        renderExperiments();
    }

    function metric(label, value, hint) {
        const box = h('div', 'lab-metric');
        box.append(h('div', 'lab-metric-label', label), h('div', 'lab-metric-value', value), h('div', 'lab-metric-hint', hint));
        return box;
    }

    function renderMetrics() {
        const s = state.latest;
        const m = state.model;
        const tiles = [
            metric(m.kind === 'counting' ? 'Chunks read' : 'Learning steps', int(s.step), m.kind === 'counting' ? '2,048 letters each' : '32 snippets per step'),
            metric('Training loss', loss(s.trainLoss), 'on text it learns from'),
            metric('Validation loss', loss(s.validationLoss), `random guess = ${m.randomGuessLoss.toFixed(2)}`),
            metric('Perplexity', s.perplexity.toFixed(1), s.perplexity < 1.5 ? 'nearly always sure' : `as unsure as ${Math.round(s.perplexity)} equal options`),
        ];
        if (s.quiz) tiles.push(metric('Fact quiz', `${s.quiz.correct} / ${s.quiz.total}`, 'facts it can complete'));
        $('lab-metrics').replaceChildren(...tiles);
    }

    function renderExam() {
        const s = state.latest;
        const m = state.model;
        const note = $('lab-exam-text');
        let text = `On the 10% of the text it never learned from, the model's loss is ${loss(s.validationLoss)} (perplexity ${s.perplexity.toFixed(1)}). A random guesser scores ${m.randomGuessLoss.toFixed(2)}.`;
        if (s.step === 0) text += ' This model has not learned anything yet, so it should be about as bad as guessing.';
        else if (s.trainLoss != null && s.validationLoss - s.trainLoss > 0.15)
            text += ` Warning: it does clearly better on the text it studied (${loss(s.trainLoss)}) than on the exam text. That gap is memorising instead of learning; it usually means the text is small for this model.`;
        else if (s.step > 0) text += ' The exam score is close to the training score, so what it learned carries over to new text.';
        note.textContent = text;
    }

    function renderQuiz() {
        const s = state.latest;
        const table = $('lab-quiz');
        if (!s.quiz) { table.replaceChildren(); $('lab-quiz-score').textContent = ''; return; }
        $('lab-quiz-score').textContent = `${s.quiz.correct} of ${s.quiz.total} right`;
        const head = h('thead');
        const headRow = h('tr');
        ['Question', 'Right answer', 'It wrote', 'Result'].forEach((t) => headRow.append(Object.assign(h('th', null, t), { scope: 'col' })));
        head.append(headRow);
        const body = h('tbody');
        for (const item of s.quiz.items) {
            const row = h('tr');
            row.append(h('td', null, `${item.prompt}…`), h('td', null, item.expected), h('td', 'font-monospace', item.got));
            row.append(h('td', 'text-nowrap', item.correct ? '✓ right' : '✗ wrong'));
            body.append(row);
        }
        table.replaceChildren(head, body);
    }

    function appendSample(point) {
        const box = h('div', 'lab-sample');
        box.append(
            h('div', 'lab-sample-head', point.step === 0 ? 'Step 0 · before any learning' : `Step ${int(point.step)} · validation loss ${loss(point.val)}`),
            h('pre', null, point.sample));
        const list = $('lab-samples');
        list.append(box);
        list.scrollTop = list.scrollHeight;
    }

    // ---- The loss chart ---------------------------------------------------------------------------------------------------

    const W = 700, H = 300, M = { l: 40, r: 112, t: 20, b: 38 };

    function niceStep(max, targetTicks, steps) {
        return steps.find((s) => max / s <= targetTicks) ?? steps.at(-1);
    }

    function trainSeries() {
        const losses = state.stepLosses;
        const stride = Math.max(1, Math.ceil(losses.length / 300));
        const out = [];
        let sum = 0;
        for (let i = 0; i < losses.length; i++) {
            sum += losses[i];
            if (i >= SMOOTH) sum -= losses[i - SMOOTH];
            if (i % stride === 0 || i === losses.length - 1) out.push({ step: i + 1, value: sum / Math.min(i + 1, SMOOTH) });
        }
        return out;
    }

    function renderLegend() {
        const legend = $('lab-legend');
        const key = (color, text) => {
            const item = h('span', 'lab-key');
            const swatch = h('i');
            swatch.style.setProperty('--c', color);
            item.append(swatch, h('span', null, text));
            return item;
        };
        legend.replaceChildren(
            key('var(--viz-train)', 'Training loss: on text it learns from'),
            key('var(--viz-val)', 'Validation loss: on text it never learns from'),
            key('var(--viz-muted)', 'Random guessing'));
    }

    function renderChart() {
        const root = $('lab-chart');
        root.replaceChildren();
        hideTip();
        renderLegend();
        const m = state.model;
        const points = state.points;
        const train = trainSeries();
        const lastStep = Math.max(points.at(-1).step, 10);

        const yStep = niceStep(Math.max(m.randomGuessLoss, ...points.map((p) => p.val), ...train.map((p) => p.value)), 5, [0.5, 1, 2, 5]);
        const yMax = Math.ceil(Math.max(m.randomGuessLoss, ...points.map((p) => p.val), ...train.map((p) => p.value)) / yStep) * yStep;
        const xStep = niceStep(lastStep, 6, [10, 20, 50, 100, 200, 250, 500, 1000, 2000, 5000]);
        const x = (s) => M.l + (s / lastStep) * (W - M.l - M.r);
        const y = (v) => H - M.b - (v / yMax) * (H - M.t - M.b);

        // Recessive grid and axes
        for (let v = 0; v <= yMax + 1e-9; v += yStep) {
            svg('line', { x1: M.l, x2: W - M.r, y1: y(v), y2: y(v), stroke: v === 0 ? 'var(--viz-axis)' : 'var(--viz-grid)', 'stroke-width': 1 }, root);
            const label = svg('text', { x: M.l - 6, y: y(v) + 4, 'text-anchor': 'end', class: 'lab-axis-text' }, root);
            label.textContent = String(+v.toFixed(2));
        }
        for (let s = 0; s <= lastStep; s += xStep) {
            const label = svg('text', { x: x(s), y: H - M.b + 16, 'text-anchor': 'middle', class: 'lab-axis-text' }, root);
            label.textContent = int(s);
        }
        svg('text', { x: M.l, y: 12, class: 'lab-axis-text' }, root).textContent = 'loss (lower is better)';
        svg('text', { x: (M.l + W - M.r) / 2, y: H - 4, 'text-anchor': 'middle', class: 'lab-axis-text' }, root).textContent =
            m.kind === 'counting' ? 'chunks of text read' : 'learning steps';

        // Random-guess reference
        const guess = y(m.randomGuessLoss);
        svg('line', { x1: M.l, x2: W - M.r, y1: guess, y2: guess, stroke: 'var(--viz-muted)', 'stroke-width': 1 }, root);
        svg('text', { x: W - M.r - 4, y: guess - 5, 'text-anchor': 'end', class: 'lab-axis-text' }, root).textContent = `random guess ${m.randomGuessLoss.toFixed(2)}`;

        const path = (series, getX, getY, color) => {
            if (series.length < 2) return;
            svg('path', {
                d: series.map((p, i) => `${i ? 'L' : 'M'}${getX(p).toFixed(1)},${getY(p).toFixed(1)}`).join(''),
                fill: 'none', stroke: color, 'stroke-width': 2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round',
            }, root);
        };
        path(train, (p) => x(p.step), (p) => y(p.value), 'var(--viz-train)');
        path(points, (p) => x(p.step), (p) => y(p.val), 'var(--viz-val)');

        const dot = (cx, cy, color) => {
            svg('circle', { cx, cy, r: 6, fill: 'var(--viz-surface)' }, root); // 2px surface ring
            svg('circle', { cx, cy, r: 4.5, fill: color }, root);
        };
        const lastVal = points.at(-1);
        const lastTrain = train.at(-1);
        dot(x(lastVal.step), y(lastVal.val), 'var(--viz-val)');
        if (lastTrain) dot(x(lastTrain.step), y(lastTrain.value), 'var(--viz-train)');

        // Direct labels at the line ends, but only if they do not collide (the legend and tooltip cover the rest).
        const ends = [{ text: `validation ${loss(lastVal.val)}`, cy: y(lastVal.val), cx: x(lastVal.step) }];
        if (lastTrain) ends.push({ text: `training ${loss(lastTrain.value)}`, cy: y(lastTrain.value), cx: x(lastTrain.step) });
        if (ends.length === 1 || Math.abs(ends[0].cy - ends[1].cy) > 15) {
            for (const end of ends) svg('text', { x: end.cx + 10, y: end.cy + 4 }, root).textContent = end.text;
        }

        // Hover layer: a crosshair that snaps to the nearest checkpoint
        const hover = svg('g', { 'pointer-events': 'none' }, root);
        const cross = svg('line', { y1: M.t, y2: H - M.b, stroke: 'var(--viz-axis)', 'stroke-width': 1, visibility: 'hidden' }, hover);
        const hoverDots = [svg('circle', { r: 5, fill: 'var(--viz-train)', stroke: 'var(--viz-surface)', 'stroke-width': 2, visibility: 'hidden' }, hover),
            svg('circle', { r: 5, fill: 'var(--viz-val)', stroke: 'var(--viz-surface)', 'stroke-width': 2, visibility: 'hidden' }, hover)];

        const pick = (index, clientX, clientY) => {
            const p = points[index];
            state.cursor = index;
            cross.setAttribute('x1', x(p.step));
            cross.setAttribute('x2', x(p.step));
            cross.setAttribute('visibility', 'visible');
            hoverDots[1].setAttribute('cx', x(p.step));
            hoverDots[1].setAttribute('cy', y(p.val));
            hoverDots[1].setAttribute('visibility', 'visible');
            hoverDots[0].setAttribute('visibility', p.train == null ? 'hidden' : 'visible');
            if (p.train != null) {
                hoverDots[0].setAttribute('cx', x(p.step));
                hoverDots[0].setAttribute('cy', y(p.train));
            }
            const rows = [h('strong', null, p.step === 0 ? 'Before any learning' : `${m.kind === 'counting' ? 'Chunk' : 'Step'} ${int(p.step)}`)];
            rows.push(tipLine(loss(p.val), 'validation loss', 'var(--viz-val)'));
            if (p.train != null) rows.push(tipLine(loss(p.train), 'training loss', 'var(--viz-train)'));
            rows.push(tipLine(p.ppl.toFixed(1), 'perplexity'));
            if (p.quiz) rows.push(tipLine(`${p.quiz.correct} / ${p.quiz.total}`, 'facts right'));
            showTip(rows, clientX, clientY);
        };

        const plot = svg('rect', { x: M.l, y: M.t, width: W - M.l - M.r, height: H - M.t - M.b, fill: 'transparent' }, root);
        const nearest = (clientX) => {
            const box = root.getBoundingClientRect();
            const step = (((clientX - box.left) / box.width) * W - M.l) / (W - M.l - M.r) * lastStep;
            let best = 0;
            points.forEach((p, i) => { if (Math.abs(p.step - step) < Math.abs(points[best].step - step)) best = i; });
            return best;
        };
        plot.addEventListener('pointermove', (e) => pick(nearest(e.clientX), e.clientX, e.clientY));
        plot.addEventListener('pointerleave', () => { hideTip(); cross.setAttribute('visibility', 'hidden'); hoverDots.forEach((d) => d.setAttribute('visibility', 'hidden')); });

        // The same readout on the keyboard
        root.onkeydown = (e) => {
            if (e.key === 'Escape') { plot.dispatchEvent(new Event('pointerleave')); return; }
            if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
            e.preventDefault();
            const next = Math.min(Math.max((state.cursor < 0 ? points.length - 1 : state.cursor) + (e.key === 'ArrowRight' ? 1 : -1), 0), points.length - 1);
            const box = root.getBoundingClientRect();
            pick(next, box.left + (x(points[next].step) / W) * box.width, box.top + (y(points[next].val) / H) * box.height);
        };
        root.onblur = () => plot.dispatchEvent(new Event('pointerleave'));

        root.setAttribute('aria-label',
            `Loss chart. At step ${lastVal.step} validation loss is ${loss(lastVal.val)}${lastVal.train != null ? ` and training loss is ${loss(lastVal.train)}` : ''}; a random guess is ${m.randomGuessLoss.toFixed(2)}. Use the arrow keys to read earlier checkpoints, or show the table.`);
        state.cursor = -1;
        renderChartTable();
    }

    function renderChartTable() {
        const holder = $('lab-chart-table');
        const table = h('table', 'table table-sm small mb-0');
        const head = h('thead');
        const headRow = h('tr');
        ['Step', 'Training loss', 'Validation loss', 'Perplexity', 'Fact quiz'].forEach((t) => headRow.append(Object.assign(h('th', null, t), { scope: 'col' })));
        head.append(headRow);
        const body = h('tbody');
        for (const p of state.points) {
            const row = h('tr');
            row.append(h('td', null, int(p.step)), h('td', null, loss(p.train)), h('td', null, loss(p.val)), h('td', null, p.ppl.toFixed(2)), h('td', null, p.quiz ? `${p.quiz.correct} / ${p.quiz.total}` : '–'));
            body.append(row);
        }
        table.append(head, body);
        holder.replaceChildren(table);
    }

    $('lab-chart-toggle').addEventListener('click', () => {
        const table = $('lab-chart-table');
        table.hidden = !table.hidden;
        $('lab-chart-toggle').textContent = table.hidden ? 'Show as table' : 'Hide table';
        $('lab-chart-toggle').setAttribute('aria-expanded', String(!table.hidden));
    });

    // ---- Peek inside: next-letter odds, attention, the learned table ---------------------------------------------------

    let probeTimer = 0;
    $('lab-probe-input').addEventListener('input', () => {
        clearTimeout(probeTimer);
        probeTimer = setTimeout(refreshProbe, 350);
    });

    async function refreshProbe() {
        const model = state.model;
        if (!model) return;
        const seq = ++state.probeSeq;
        try {
            const reply = await post(`/llm/lab/models/${model.id}/inspect`, { prompt: $('lab-probe-input').value, includeTable: KINDS[model.kind].hasTable });
            if (seq !== state.probeSeq || state.model !== model) return;
            $('lab-probe-msg').textContent = '';
            state.inspect = reply;
            renderProbe(reply);
        } catch (error) {
            if (seq === state.probeSeq) $('lab-probe-msg').textContent = error.message;
        }
    }

    function renderProbe(reply) {
        $('lab-probe-tokens').replaceChildren(...reply.tokens.map((t) => chip(t.token, t.id)));

        const bars = $('lab-probe-bars');
        bars.replaceChildren(...reply.next.map((n) => {
            const row = h('div', 'lab-bar-row');
            row.setAttribute('role', 'img');
            row.setAttribute('aria-label', `${show(n.token)}: ${pct(n.probability)}`);
            const track = h('div', 'lab-bar-track');
            const bar = h('div', 'lab-bar');
            bar.style.width = `${Math.max(n.probability * 100 * 0.8, 0.5)}%`;
            track.append(bar, h('span', 'lab-bar-value', pct(n.probability)));
            row.append(h('span', 'lab-bar-label', show(n.token)), track);
            return row;
        }));

        renderAttention();
        renderTable(reply.table);
    }

    function renderAttention() {
        const reply = state.inspect;
        const wrap = $('lab-attn-wrap');
        if (!reply?.attention) { wrap.hidden = true; return; }
        wrap.hidden = false;
        const select = $('lab-attn-layer');
        if (select.options.length !== reply.attention.length) {
            select.replaceChildren(...reply.attention.map((_, i) => new Option(`Block ${i + 1}`, String(i))));
        }
        const weights = reply.attention[+select.value || 0];
        $('lab-attn').replaceChildren(...reply.tokens.map((t, i) => {
            const w = weights[i] ?? 0;
            const t01 = Math.sqrt(w);
            const node = h('span', 'lab-attn-chip', show(t.token));
            node.style.background = ramp(t01);
            node.style.color = inkOn(t01);
            const move = (e) => showTip([tipLine(pct(w), `of the attention goes to "${show(t.token)}"`)], e.clientX, e.clientY);
            node.addEventListener('pointermove', move);
            node.addEventListener('pointerleave', hideTip);
            return node;
        }));
    }
    $('lab-attn-layer').addEventListener('change', renderAttention);

    function renderTable(table) {
        const wrap = $('lab-table-wrap');
        if (!table) { wrap.hidden = true; return; }
        wrap.hidden = false;
        const vocab = state.data.vocabulary;
        const size = vocab.length;
        const grid = $('lab-table');
        if (!state.grid || state.grid.modelId !== state.model.id) {
            grid.replaceChildren();
            grid.style.gridTemplateColumns = `repeat(${size + 1}, 15px)`;
            grid.append(h('span', 'head'));
            vocab.forEach((t) => grid.append(h('span', 'head', show(t))));
            const cells = [];
            for (let r = 0; r < size; r++) {
                grid.append(h('span', 'head', show(vocab[r])));
                for (let c = 0; c < size; c++) {
                    const cell = h('span', 'cell');
                    cell.dataset.r = r;
                    cell.dataset.c = c;
                    cells.push(cell);
                    grid.append(cell);
                }
            }
            state.grid = { modelId: state.model.id, size, cells };
        }
        state.grid.cells.forEach((cell, i) => { cell.style.background = ramp(Math.sqrt(table[Math.floor(i / size)][i % size])); });
        state.grid.table = table;
    }

    $('lab-table').addEventListener('pointermove', (e) => {
        const cell = e.target.closest?.('.cell');
        if (!cell || !state.grid?.table) { hideTip(); return; }
        const vocab = state.data.vocabulary;
        const r = +cell.dataset.r, c = +cell.dataset.c;
        showTip([tipLine(pct(state.grid.table[r][c]), `chance that "${show(vocab[c])}" comes after "${show(vocab[r])}"`)], e.clientX, e.clientY);
    });
    $('lab-table').addEventListener('pointerleave', hideTip);

    // ---- Step 5: write -------------------------------------------------------------------------------------------------

    $('lab-temp').addEventListener('input', () => { $('lab-temp-out').textContent = (+$('lab-temp').value).toFixed(1); });

    $('lab-generate').addEventListener('click', async () => {
        const model = state.model;
        if (!model) return;
        $('lab-gen-msg').textContent = '';
        $('lab-generate').disabled = true;
        try {
            const reply = await post(`/llm/lab/models/${model.id}/generate`, {
                prompt: $('lab-gen-prompt').value,
                maxTokens: +$('lab-len').value,
                temperature: +$('lab-temp').value,
                topK: 0,
            });
            const out = $('lab-gen-out');
            const prompt = h('span', 'lab-prompt', reply.prompt);
            out.replaceChildren(prompt, document.createTextNode(reply.text));
            out.hidden = false;
        } catch (error) {
            $('lab-gen-msg').textContent = error.message;
        } finally {
            $('lab-generate').disabled = false;
        }
    });

    // ---- Step 6: experiments -------------------------------------------------------------------------------------------

    function addExperiment(model) {
        state.experiments.push({ id: model.id, label: KINDS[model.kind].label, text: state.data.name, params: model.parameters, ...pickStats(model.initial) });
        while (state.experiments.length > MAX_EXPERIMENTS) state.experiments.shift();
    }

    function updateExperiment(model, snapshot) {
        const row = state.experiments.find((e) => e.id === model.id);
        if (row) Object.assign(row, pickStats(snapshot));
    }

    const pickStats = (s) => ({ step: s.step, val: s.validationLoss, ppl: s.perplexity, quiz: s.quiz });

    function renderExperiments() {
        $('lab-experiments').replaceChildren(...state.experiments.map((e) => {
            const row = h('tr', e.id === state.model?.id ? 'table-active' : '');
            row.append(h('td', null, e.label + (e.id === state.model?.id ? ' (current)' : '')), h('td', null, e.text), h('td', 'text-end', int(e.step)),
                h('td', 'text-end', int(e.params)), h('td', 'text-end', loss(e.val)), h('td', 'text-end', e.ppl.toFixed(1)),
                h('td', 'text-end', e.quiz ? `${e.quiz.correct} / ${e.quiz.total}` : '–'));
            return row;
        }));
    }
})();
