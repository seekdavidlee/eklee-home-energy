type Config = { tenantId: string; clientId: string; scope: string };

/** Makes a same-origin API request with a current delegated access token. */
export type AdminFetch = (path: string, init?: RequestInit) => Promise<Response>;

/** Loads runtime settings and resumes an MSAL redirect, or returns null when sign-in is disabled. */
export async function loadBrowserAuth() {
  const response = await fetch('/api/auth/config', { signal: AbortSignal.timeout(5000) });
  if (response.status === 204) {
    return null;
  }
  if (!response.ok) {
    throw new Error(`Sign-in configuration returned HTTP ${response.status}.`);
  }
  const { tenantId, clientId, scope }: Config = await response.json();
  const { BrowserCacheLocation, CacheLookupPolicy, InteractionRequiredAuthError, PublicClientApplication }
    = await import('@azure/msal-browser');
  const client = new PublicClientApplication({
    auth: {
      clientId,
      authority: `https://login.microsoftonline.com/${tenantId}`,
      redirectUri: `${location.origin}/`,
    },
    cache: { cacheLocation: BrowserCacheLocation.SessionStorage },
  });
  await client.initialize();
  const result = await client.handleRedirectPromise();
  const accounts = client.getAllAccounts();
  const account = result?.account ?? client.getActiveAccount() ?? (accounts.length === 1 ? accounts[0] : null);
  if (account) {
    client.setActiveAccount(account);
  }

  const adminFetch: AdminFetch = async (path, init) => {
    if (!account || !path.startsWith('/api/') || new URL(path, location.origin).origin !== location.origin) {
      throw new Error('An active account and a same-origin API path are required.');
    }
    let accessToken: string;
    try {
      ({ accessToken } = await client.acquireTokenSilent({
        account, scopes: [scope], cacheLookupPolicy: CacheLookupPolicy.AccessTokenAndRefreshToken,
      }));
    } catch (error) {
      if (error instanceof InteractionRequiredAuthError) {
        throw new Error('Your session needs attention. Sign out and sign in again.', { cause: error });
      }
      throw error;
    }
    const headers = new Headers(init?.headers);
    headers.set('Authorization', `Bearer ${accessToken}`);
    return fetch(path, { ...init, headers, credentials: 'omit', redirect: 'error' });
  };

  return {
    signedIn: !!account,
    adminFetch,
    signIn: () => client.loginRedirect({ scopes: [scope], prompt: 'select_account' }),
    signOut: () => client.clearCache({ account: account ?? undefined }),
  };
}
