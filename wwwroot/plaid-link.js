let loading;
async function load() {
    if (window.Plaid) return;
    loading ??= new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = 'https://cdn.plaid.com/link/v2/stable/link-initialize.js';
        script.onload = resolve; script.onerror = reject; document.head.appendChild(script);
    });
    await loading;
}
export async function open(token, dotnet, itemId, redirectUri) {
    await load();
    sessionStorage.setItem('simplebudget.plaid', JSON.stringify({ token, itemId }));
    const handler = window.Plaid.create({
        token,
        ...(redirectUri ? { receivedRedirectUri: redirectUri } : {}),
        onSuccess: async publicToken => {
            sessionStorage.removeItem('simplebudget.plaid');
            if (redirectUri) history.replaceState({}, '', '/accounts');
            try { await dotnet.invokeMethodAsync('LinkSucceeded', publicToken, itemId); } finally { handler.destroy(); }
        },
        onExit: async error => {
            sessionStorage.removeItem('simplebudget.plaid');
            if (redirectUri) history.replaceState({}, '', '/accounts');
            try { await dotnet.invokeMethodAsync('LinkExited', error?.error_code ?? null); } finally { handler.destroy(); }
        }
    });
    handler.open();
}
export async function resume(dotnet) {
    if (!new URLSearchParams(location.search).has('oauth_state_id')) return;
    const saved = sessionStorage.getItem('simplebudget.plaid');
    if (!saved) { await dotnet.invokeMethodAsync('LinkExited', 'MISSING_LINK_SESSION'); return; }
    const state = JSON.parse(saved);
    await open(state.token, dotnet, state.itemId, location.href);
}
