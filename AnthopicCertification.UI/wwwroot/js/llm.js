// LLM page, "Chat with Claude" tab. The browser keeps the conversation and sends all of it on every turn,
// because Claude is stateless. Text is always inserted with textContent, never as HTML.
(() => {
    'use strict';

    const MAX_TURNS = 40; // same limit as the API (ChatRequest.Messages)

    const $ = (id) => document.getElementById(id);
    const log = $('chat-log');
    const empty = $('chat-empty');
    const form = $('chat-form');
    const input = $('chat-input');
    const send = $('chat-send');
    const status = $('chat-status');
    const system = $('chat-system');
    const token = document.querySelector('meta[name="request-verification-token"]')?.content ?? '';

    let history = []; // [{ role: 'user' | 'assistant', content }]
    let busy = false;

    function bubble(role, text, meta) {
        const node = document.createElement('div');
        node.className = `chat-bubble mb-2 ${role === 'user' ? 'chat-user ms-auto' : 'chat-assistant'}`;
        const body = document.createElement('div');
        body.textContent = text;
        node.append(body);
        if (meta) {
            const small = document.createElement('div');
            small.className = 'chat-meta';
            small.textContent = meta;
            node.append(small);
        }
        empty.hidden = true;
        log.append(node);
        log.scrollTop = log.scrollHeight;
        return node;
    }

    async function post(messages) {
        const response = await fetch('/llm/chat', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { Accept: 'application/json', 'Content-Type': 'application/json', RequestVerificationToken: token },
            body: JSON.stringify({ messages, system: system.value }),
        });
        const text = await response.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { /* not JSON */ }
        if (!response.ok) throw new Error(data?.detail ?? data?.title ?? `Request failed (${response.status}).`);
        return data;
    }

    function setBusy(value) {
        busy = value;
        send.disabled = value;
        input.disabled = value;
        if (!value) input.focus();
    }

    async function submit() {
        const text = input.value.trim();
        if (!text || busy) return;
        if (history.length + 1 > MAX_TURNS) {
            status.textContent = 'This chat is too long. Start a new chat.';
            return;
        }

        history.push({ role: 'user', content: text });
        bubble('user', text);
        input.value = '';
        status.textContent = '';
        const thinking = bubble('assistant', 'Thinking...');
        thinking.classList.add('text-muted');
        setBusy(true);

        try {
            const reply = await post(history);
            history.push({ role: 'assistant', content: reply.reply });
            thinking.remove();
            const seconds = (reply.elapsedMs / 1000).toFixed(1);
            bubble('assistant', reply.reply || '(empty reply)',
                `${reply.model} · ${seconds} s · ${reply.promptTokens.toLocaleString()} tokens in, ${reply.outputTokens.toLocaleString()} out`);
        } catch (error) {
            // Undo this turn so the user can fix the problem (for example sign in) and send the same text again.
            history.pop();
            thinking.previousElementSibling?.remove();
            thinking.remove();
            input.value = text;
            status.textContent = error.message;
            if (history.length === 0) empty.hidden = false;
        } finally {
            setBusy(false);
        }
    }

    form.addEventListener('submit', (event) => {
        event.preventDefault();
        submit();
    });

    input.addEventListener('keydown', (event) => {
        if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
            event.preventDefault();
            submit();
        }
    });

    $('chat-new').addEventListener('click', () => {
        if (busy) return;
        history = [];
        log.querySelectorAll('.chat-bubble').forEach((node) => node.remove());
        empty.hidden = false;
        status.textContent = '';
        input.focus();
    });

    // The chat is the second tab, so focus its box when the tab is shown instead of on page load.
    document.getElementById('tab-chat')?.addEventListener('shown.bs.tab', () => input.focus());
})();
