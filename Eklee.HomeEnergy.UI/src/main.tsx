import { useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import './style.css';

function App() {
  const [status, setStatus] = useState('Checking API connection...');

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
  }, []);

  return (
    <>
      <h1>Home Energy</h1>
      <p role="status">{status}</p>
    </>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
