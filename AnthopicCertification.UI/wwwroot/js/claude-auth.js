// Nav bar: "Login with Claude" button and model drop-down.
// Talks only to this app's /claude/* endpoints (ClaudeController), which forward to the API / Claude Code CLI.
(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const els = {
        account: $('claude-account'),
        model: $('claude-model'),
        button: $('claude-auth-btn'),
        modal: $('claude-login-modal'),
        message: $('claude-login-message'),
        linkRow: $('claude-login-link-row'),
        link: $('claude-login-link'),
        codeForm: $('claude-login-code-form'),
        code: $('claude-login-code'),
        cancel: $('claude-login-cancel'),
    };
    if (!els.button) return;

    const csrfToken = document.querySelector('meta[name="request-verification-token"]')?.content ?? '';
    const loginModal = new bootstrap.Modal(els.modal);
    const POLL_MS = 2000;
    const RETRY_MS = 10000;

    let account = null;
    let selectedModel = '';
    let pollTimer = null;
    let noticeTimer = null;

    async function api(method, path, body) {
        const headers = { Accept: 'application/json' };
        const init = { method, headers, credentials: 'same-origin' };
        if (method !== 'GET') headers.RequestVerificationToken = csrfToken;
        if (body !== undefined) {
            headers['Content-Type'] = 'application/json';
            init.body = JSON.stringify(body);
        }

        const response = await fetch(path, init);
        const text = await response.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { /* not JSON */ }
        if (!response.ok) {
            throw new Error(data?.detail ?? data?.title ?? `Request failed (${response.status}).`);
        }
        return data;
    }

    // ---- account / button ----

    function renderAccount(next) {
        account = next;
        clearNotice();

        els.account.classList.remove('text-danger');
        if (!next.cliFound) {
            els.account.textContent = 'Claude CLI not found';
            els.account.title = next.message ?? '';
        } else if (next.loggedIn) {
            const type = next.subscriptionType;
            const plan = type ? ` (${type.charAt(0).toUpperCase()}${type.slice(1)})` : '';
            els.account.textContent = `${next.email ?? 'Signed in'}${plan}`;
            els.account.title = next.authMethod ? `Signed in with ${next.authMethod}` : '';
        } else {
            els.account.textContent = 'Not signed in';
            els.account.title = '';
        }

        els.button.textContent = next.loggedIn ? 'Logout' : 'Login with Claude';
        els.button.classList.toggle('btn-dark', !next.loggedIn);
        els.button.classList.toggle('btn-outline-dark', next.loggedIn);
        els.button.disabled = !next.cliFound;
    }

    function notice(text) {
        clearTimeout(noticeTimer);
        els.account.textContent = text;
        els.account.classList.add('text-danger');
        noticeTimer = setTimeout(() => account && renderAccount(account), 6000);
    }

    function clearNotice() {
        clearTimeout(noticeTimer);
    }

    async function loadAccount() {
        try {
            renderAccount(await api('GET', '/claude/account'));
        } catch (error) {
            els.account.textContent = 'Claude API unavailable';
            els.account.title = error.message;
            els.account.classList.add('text-danger');
            els.button.disabled = true;
            setTimeout(loadAccount, RETRY_MS);
        }
    }

    // ---- model drop-down ----

    function renderModels(data) {
        selectedModel = data.selected ?? '';
        els.model.replaceChildren(...data.models.map((model) => {
            const option = document.createElement('option');
            option.value = model.id;
            option.textContent = model.label;
            option.title = model.description;
            return option;
        }));
        els.model.value = selectedModel;
        els.model.disabled = false;
    }

    async function loadModels() {
        try {
            renderModels(await api('GET', '/claude/models'));
        } catch {
            setTimeout(loadModels, RETRY_MS);
        }
    }

    els.model.addEventListener('change', async () => {
        const wanted = els.model.value;
        els.model.disabled = true;
        try {
            renderModels(await api('PUT', '/claude/model', { model: wanted }));
        } catch (error) {
            els.model.value = selectedModel;
            els.model.disabled = false;
            notice(error.message);
        }
    });

    // ---- login / logout ----

    function showLogin(login) {
        els.message.textContent = login.message ?? '';

        const waiting = login.state === 'waiting';
        const hasUrl = waiting && typeof login.authUrl === 'string' && login.authUrl.startsWith('https://');
        els.linkRow.hidden = !hasUrl;
        if (hasUrl) els.link.href = login.authUrl;
        els.codeForm.hidden = !waiting;
        els.cancel.textContent = waiting ? 'Cancel' : 'Close';
    }

    function stopPolling() {
        clearInterval(pollTimer);
        pollTimer = null;
    }

    async function poll() {
        try {
            const next = await api('GET', '/claude/account');
            renderAccount(next);

            if (next.loggedIn) {
                stopPolling();
                loginModal.hide();
                return;
            }

            showLogin(next.login);
            if (next.login.state !== 'waiting') {
                stopPolling();
                if (next.login.state === 'cancelled') loginModal.hide();
            }
        } catch (error) {
            els.message.textContent = error.message;
        }
    }

    async function startLogin() {
        els.button.disabled = true;
        try {
            const login = await api('POST', '/claude/login');
            els.code.value = '';
            showLogin(login);
            loginModal.show();
            stopPolling();
            pollTimer = setInterval(poll, POLL_MS);
        } catch (error) {
            notice(error.message);
        } finally {
            els.button.disabled = !account?.cliFound;
        }
    }

    async function logout() {
        els.button.disabled = true;
        try {
            renderAccount(await api('POST', '/claude/logout'));
        } catch (error) {
            notice(error.message);
        } finally {
            els.button.disabled = !account?.cliFound;
        }
    }

    els.button.addEventListener('click', () => (account?.loggedIn ? logout() : startLogin()));

    els.codeForm.addEventListener('submit', async (event) => {
        event.preventDefault();
        const code = els.code.value.trim();
        if (!code) return;

        try {
            await api('POST', '/claude/login/code', { code });
            els.code.value = '';
            els.message.textContent = 'Code sent. Waiting for Claude to confirm...';
        } catch (error) {
            els.message.textContent = error.message;
        }
    });

    els.cancel.addEventListener('click', async () => {
        stopPolling();
        try {
            await api('POST', '/claude/login/cancel');
        } catch { /* nothing to cancel */ }
        loginModal.hide();
        loadAccount();
    });

    els.modal.addEventListener('hidden.bs.modal', stopPolling);

    loadAccount();
    loadModels();
})();
