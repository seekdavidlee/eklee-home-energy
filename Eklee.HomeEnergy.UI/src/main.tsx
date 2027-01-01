import { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Integrations } from './Integrations';
import { loadBrowserAuth } from './auth';
import './style.css';

function App() {
  const [status, setStatus] = useState('Checking API connection...');
  const [session, setSession] = useState<Awaited<ReturnType<typeof loadBrowserAuth>>>();
  const [isAdmin, setIsAdmin] = useState(false);
  const [sessionError, setSessionError] = useState('');
  const showSettings = new URLSearchParams(location.search).get('settings') === 'integrations';

  useEffect(() => {
    async function checkHealth() {
      try {
        const response = await fetch('/api/health', { signal: AbortSignal.timeout(5000) });
        if (!response.ok || (await response.json())?.status !== 'ok') {
          throw new Error(`Unexpected health response (HTTP ${response.status})`);
        }
        setStatus('API connected');
      } catch (error) {
        console.error('Health check failed', error);
        setStatus('API unavailable. Reload to try again.');
      }
    }
    void checkHealth();

    async function checkSession() {
      try {
        const current = await loadBrowserAuth();
        setSession(current);
        if (current?.signedIn) {
          const response = await current.adminFetch('/api/auth/session', { signal: AbortSignal.timeout(5000) });
          if (response.status !== 204 && response.status !== 403) {
            throw new Error(`Session request returned HTTP ${response.status}.`);
          }
          setIsAdmin(response.status === 204);
        }
      } catch {
        setSessionError('Sign-in status is unavailable. Sign out and sign in again, or reload to retry.');
      }
    }
    void checkSession();
  }, []);

  async function signIn() {
    setSessionError('');
    try {
      await session?.signIn();
    } catch {
      setSessionError('Sign-in failed. Reload and try again.');
    }
  }

  async function logout() {
    setSessionError('');
    try {
      await session?.signOut();
      location.assign('/');
    } catch {
      setSessionError('Sign-out failed. Reload and try again.');
    }
  }

  return (
    <>
      <h1>Home Energy</h1>
      <p role="status">{status}</p>
      {sessionError && <p role="alert">{sessionError}</p>}
      {session && !session.signedIn && (
        <button type="button" onClick={() => void signIn()}>Sign in with Microsoft</button>
      )}
      {session?.signedIn && <button type="button" onClick={() => void logout()}>Sign out</button>}
      {!showSettings && isAdmin && (
        <p><a href="/?settings=integrations">Settings &gt; Integrations</a></p>
      )}
      {showSettings && session !== undefined && (isAdmin && session
        ? <Integrations adminFetch={session.adminFetch} />
        : <p>Administrator sign-in is required to view integrations. <a href="/">Go back</a>.</p>)}
    </>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
