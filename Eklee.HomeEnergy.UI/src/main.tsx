import { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Integrations } from './Integrations';
import './style.css';

type Session = { signInAvailable: boolean; signedIn: boolean; isAdmin: boolean; csrfToken: string | null };

function App() {
  const [status, setStatus] = useState('Checking API connection...');
  const [session, setSession] = useState<Session>();
  const [sessionError, setSessionError] = useState('');
  const csrfToken = session?.csrfToken;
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
        const response = await fetch('/api/auth/session', { signal: AbortSignal.timeout(5000) });
        if (!response.ok) {
          throw new Error(`Session request returned HTTP ${response.status}.`);
        }
        const current: Session = await response.json();
        setSession(current);
      } catch (error) {
        console.error('Session check failed', error);
        setSessionError('Sign-in status is unavailable. Reload to try again.');
      }
    }
    void checkSession();
  }, []);

  async function logout(token: string) {
    setSessionError('');
    try {
      const response = await fetch('/api/auth/logout', { method: 'POST', headers: { 'X-CSRF-Token': token } });
      if (!response.ok) {
        throw new Error(`Sign-out returned HTTP ${response.status}.`);
      }
      location.assign('/');
    } catch (error) {
      console.error('Sign-out failed', error);
      setSessionError('Sign-out failed. Reload and try again.');
    }
  }

  return (
    <>
      <h1>Home Energy</h1>
      <p role="status">{status}</p>
      {sessionError && <p role="alert">{sessionError}</p>}
      {session?.signInAvailable && !session.signedIn && <a href="/api/auth/login">Sign in with Microsoft</a>}
      {session?.signedIn && csrfToken && (
        <button type="button" onClick={() => void logout(csrfToken)}>Sign out</button>
      )}
      {!showSettings && session?.isAdmin && (
        <p><a href="/?settings=integrations">Settings &gt; Integrations</a></p>
      )}
      {showSettings && session && (session.isAdmin && csrfToken
        ? <Integrations csrfToken={csrfToken} />
        : <p>Administrator sign-in is required to view integrations. <a href="/">Go back</a>.</p>)}
    </>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
