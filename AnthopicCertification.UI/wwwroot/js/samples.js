// Architect Foundation page: collapsible sections of runnable samples (rendered with DOM APIs, never innerHTML).
(() => {
    'use strict';

    const root = document.getElementById('samples');
    const token = document.querySelector('meta[name="request-verification-token"]')?.content ?? '';

    const el = (tag, props = {}, ...children) => {
        const node = Object.assign(document.createElement(tag), props);
        node.append(...children);
        return node;
    };

    async function call(method, path, body) {
        const headers = { Accept: 'application/json' };
        const init = { method, headers, credentials: 'same-origin' };
        if (method !== 'GET') headers.RequestVerificationToken = token;
        if (body !== undefined) { headers['Content-Type'] = 'application/json'; init.body = JSON.stringify(body); }
        const response = await fetch(path, init);
        const text = await response.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { /* not JSON */ }
        if (!response.ok) throw new Error(data?.detail ?? data?.title ?? `Request failed (${response.status}).`);
        return data;
    }

    // One entry per layer of the request path, outermost first. Depth indents the rows so the nesting is visible.
    const LAYERS = {
        app: { cls: 'text-bg-secondary', depth: 0 },
        agent: { cls: 'text-bg-primary', depth: 1 },
        tools: { cls: 'text-bg-warning', depth: 2 },
        model: { cls: 'text-bg-info', depth: 2 },
        cli: { cls: 'text-bg-dark', depth: 3 },
    };

    function traceRow(event) {
        const layer = LAYERS[event.layer] ?? LAYERS.app;
        const parts = [
            el('span', { className: 'trace-caret text-muted', textContent: event.detail ? '▸' : '' }),
            el('span', { className: 'text-muted font-monospace text-nowrap', style: 'min-width: 5.5rem;', textContent: `+${event.atMs} ms` }),
            el('span', { className: `badge ${layer.cls}`, textContent: event.layer }),
        ];
        if (event.call) parts.push(el('span', { className: 'badge text-bg-light border', textContent: `call #${event.call}` }));
        parts.push(el('span', { className: 'fw-medium', textContent: event.title }));
        if (event.durationMs != null) parts.push(el('span', { className: 'text-muted text-nowrap', textContent: `${event.durationMs} ms` }));
        parts.push(el('code', { className: 'ms-auto small text-muted text-nowrap ps-2', textContent: event.where }));

        const head = { className: 'd-flex align-items-baseline gap-2 py-1', style: `padding-left: ${layer.depth * 1.5}rem;` };
        if (!event.detail) return el('div', { className: 'border-bottom' }, el('div', head, ...parts));
        return el('details', { className: 'trace-row border-bottom' },
            el('summary', head, ...parts),
            el('pre', { className: 'trace-detail bg-light border rounded p-2 mb-2 small', style: `margin-left: ${layer.depth * 1.5 + 1}rem;`, textContent: event.detail }));
    }

    function traceView(result) {
        const t = result.totals;
        const summary = `${t.modelCalls} model call(s) · ${t.toolCalls} tool call(s) · tokens: ${t.inputTokens} in, ${t.outputTokens} out`
            + (t.cacheReadTokens + t.cacheWriteTokens > 0 ? `, ${t.cacheReadTokens} cache read, ${t.cacheWriteTokens} cache written` : '');
        return [
            el('summary', { className: 'fw-semibold' }, `Behind the scenes (${result.trace.length} events)`,
                el('span', { className: 'text-muted fw-normal ms-2', textContent: summary })),
            el('p', { className: 'text-muted mt-2 mb-1', textContent: 'In the order it happened. Indentation shows how deep in the call stack each step is; the grey text on the right is the C# method and line that recorded it. Click a row to see what was sent or received.' }),
            ...result.trace.map(traceRow),
        ];
    }

    function sampleCard(sample) {
        const card = el('div', { className: 'border rounded p-3 mb-3' }, el('h3', { className: 'h6 mb-1', textContent: sample.title }));
        if (sample.unavailable) {
            card.append(el('span', { className: 'badge text-bg-secondary me-2', textContent: 'Not available' }),
                el('span', { className: 'small text-muted', textContent: sample.unavailable }));
            return card;
        }

        const input = el('textarea', { className: 'form-control form-control-sm mb-2', rows: 2, value: sample.defaultInput, maxLength: 4000 });
        const run = el('button', { type: 'button', className: 'btn btn-sm btn-dark', textContent: 'Run' });
        const status = el('span', { className: 'small text-muted ms-2' });
        const output = el('pre', { className: 'bg-light border rounded p-2 mt-2 mb-0 small', hidden: true, style: 'white-space: pre-wrap; max-height: 28rem; overflow: auto;' });
        const steps = el('details', { className: 'mt-2 small', hidden: true });
        const trace = el('details', { className: 'mt-2 small', hidden: true });

        run.addEventListener('click', async () => {
            run.disabled = true;
            output.hidden = steps.hidden = trace.hidden = true;
            status.textContent = 'Running... (each Claude call can take a few seconds)';
            status.classList.remove('text-danger');
            try {
                const result = await call('POST', `/architect/samples/${encodeURIComponent(sample.id)}/run`, { input: input.value });
                output.textContent = result.output;
                output.hidden = false;
                if (result.trace?.length > 0) {
                    trace.replaceChildren(...traceView(result));
                    trace.open = true;
                    trace.hidden = false;
                }
                if (result.steps.length > 0) {
                    steps.replaceChildren(el('summary', { textContent: `Steps (${result.steps.length})` }), el('pre', { className: 'mb-0', style: 'white-space: pre-wrap;', textContent: result.steps.join('\n') }));
                    steps.hidden = false;
                }
                status.textContent = `Done in ${(result.elapsedMs / 1000).toFixed(1)} s`;
            } catch (error) {
                status.textContent = error.message;
                status.classList.add('text-danger');
            } finally {
                run.disabled = false;
            }
        });

        card.append(el('p', { className: 'small text-muted mb-2', textContent: sample.description }), input,
            el('div', {}, run, status), output, trace, steps);
        return card;
    }

    function render(sections) {
        root.replaceChildren(...sections.map((section, index) => {
            const collapseId = `section-${index}`;
            const runnable = section.samples.filter((s) => !s.unavailable).length;
            return el('div', { className: 'accordion-item' },
                el('h2', { className: 'accordion-header' },
                    el('button', {
                        className: `accordion-button${index === 0 ? '' : ' collapsed'}`, type: 'button',
                        ariaExpanded: String(index === 0),
                    }, section.section, el('span', { className: 'badge text-bg-light border ms-2', textContent: `${runnable}/${section.samples.length} runnable` }))),
                el('div', { id: collapseId, className: `accordion-collapse collapse${index === 0 ? ' show' : ''}` },
                    el('div', { className: 'accordion-body' }, ...section.samples.map(sampleCard))));
        }));

        root.querySelectorAll('.accordion-button').forEach((button, index) => {
            button.setAttribute('data-bs-toggle', 'collapse');
            button.setAttribute('data-bs-target', `#section-${index}`);
        });
    }

    call('GET', '/architect/samples').then(render).catch((error) => {
        root.replaceChildren(el('div', { className: 'alert alert-danger', textContent: error.message }));
    });
})();
