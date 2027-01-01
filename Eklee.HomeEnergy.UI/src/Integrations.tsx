import { useEffect, useState, type FormEvent } from 'react';

type KeyMetadata = { id: string; name: string; prefix: string; createdAt: string; revoked: boolean };
type Settings = { timeZone: string; providerSecretConfigured: boolean };
type CreatedKey = { metadata: KeyMetadata; key: string };

async function requireSuccess(response: Response) {
  if (!response.ok) {
    if (response.status === 401 || response.status === 403) {
      throw new Error('You no longer have administrator access. Return home and sign in again.');
    }
    throw new Error(`Request failed (HTTP ${response.status}).`);
  }
  return response;
}

/** Manages settings for an administrator without persisting or redisplaying credentials. */
export function Integrations({ csrfToken }: { csrfToken: string }) {
  const [settings, setSettings] = useState<Settings>();
  const [keys, setKeys] = useState<KeyMetadata[]>([]);
  const [created, setCreated] = useState<CreatedKey>();
  const [notice, setNotice] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const abort = new AbortController();
    async function load() {
      try {
        const [settingsResponse, keysResponse] = await Promise.all([
          fetch('/api/admin/settings', { signal: abort.signal }).then(requireSuccess),
          fetch('/api/admin/integration-keys', { signal: abort.signal }).then(requireSuccess),
        ]);
        const settingsData: Settings = await settingsResponse.json();
        const keysData: KeyMetadata[] = await keysResponse.json();
        if (!abort.signal.aborted) {
          setSettings(settingsData);
          setKeys(keysData);
        }
      } catch (reason) {
        if (!abort.signal.aborted) {
          setError(reason instanceof Error ? reason.message : 'Settings could not be loaded.');
        }
      }
    }
    void load();
    return () => abort.abort();
  }, []);

  async function mutate(action: () => Promise<void>) {
    setBusy(true);
    setError('');
    setNotice('');
    try {
      await action();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Settings could not be changed.');
    } finally {
      setBusy(false);
    }
  }

  async function saveSettings(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const fields = new FormData(event.currentTarget);
    const secret = fields.get('providerSecret');
    const timeZone = fields.get('timeZone');
    if (typeof timeZone !== 'string' || typeof secret !== 'string') {
      setError('Settings could not be read from the form.');
      return;
    }
    const clear = fields.has('clearSecret');
    if (clear && secret !== '') {
      setError('Choose either a replacement secret or removal, not both.');
      return;
    }
    event.currentTarget.reset();
    await mutate(async () => {
      const response = await fetch('/api/admin/settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken },
        body: JSON.stringify({ timeZone, providerSecret: clear ? '' : secret || null }),
      });
      if (response.status === 400) {
        throw new Error('Settings were not saved. Check the time zone and reload if the problem persists.');
      }
      const updated: Settings = await (await requireSuccess(response)).json();
      setSettings(updated);
      setNotice('Settings saved.');
    });
  }

  async function createKey(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const name = new FormData(form).get('name');
    if (typeof name !== 'string' || !name.trim()) {
      setError('Enter an integration name.');
      return;
    }
    await mutate(async () => {
      const response = await requireSuccess(await fetch('/api/admin/integration-keys', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken },
        body: JSON.stringify({ name }),
      }));
      const issued: CreatedKey = await response.json();
      setKeys(previous => [issued.metadata, ...previous]);
      setCreated(issued);
      form.reset();
    });
  }

  async function revokeKey(key: KeyMetadata) {
    if (!window.confirm(`Revoke the key for ${key.name} (${key.prefix})? This cannot be undone.`)) {
      return;
    }
    await mutate(async () => {
      await requireSuccess(await fetch(`/api/admin/integration-keys/${key.id}`, {
        method: 'DELETE',
        headers: { 'X-CSRF-Token': csrfToken },
      }));
      setKeys(previous => previous.map(item => item.id === key.id ? { ...item, revoked: true } : item));
      setNotice('Key revoked.');
    });
  }

  async function copyKey(key: string) {
    setError('');
    setNotice('');
    try {
      await navigator.clipboard.writeText(key);
      setNotice('Key copied.');
    } catch {
      setError('Clipboard access failed. Select and copy the key manually.');
    }
  }

  return (
    <section className="settings" aria-labelledby="integrations-title">
      <a href="/">Back to Home Energy</a>
      <h2 id="integrations-title">Settings / Integrations</h2>
      {error && <p role="alert">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      {!settings && !error && <p role="status">Loading settings...</p>}
      {settings && (
        <>
          <form onSubmit={saveSettings}>
            <fieldset disabled={busy}>
              <legend>Deployment settings</legend>
              <label>Time zone <input key={settings.timeZone} name="timeZone" defaultValue={settings.timeZone}
                maxLength={128} placeholder="America/Chicago" required /></label>
              <p>{settings.providerSecretConfigured ? 'A provider secret is stored.' : 'No provider secret is stored.'}</p>
              <label>Replace provider secret <input name="providerSecret" type="password" autoComplete="new-password"
                maxLength={4096} /></label>
              {settings.providerSecretConfigured && (
                <label><input type="checkbox" name="clearSecret" /> Remove the stored provider secret</label>
              )}
              <button type="submit">Save settings</button>
            </fieldset>
          </form>

          <h3>Integration keys</h3>
          <form onSubmit={createKey}>
            <label>Integration name <input name="name" maxLength={100} required disabled={busy || !!created} /></label>
            <button type="submit" disabled={busy || !!created}>Generate key</button>
          </form>
          {created && (
            <section aria-labelledby="key-created-title">
              <h4 id="key-created-title">New key for {created.metadata.name}</h4>
              <p role="status">Copy this key now. You cannot retrieve it after closing this confirmation.</p>
              <label>Full key <input className="full-key" type="text" readOnly value={created.key} /></label>
              <button type="button" onClick={() => void copyKey(created.key)}>Copy key</button>{' '}
              <button type="button" onClick={() => { setCreated(undefined); setNotice(''); }}>Done</button>
            </section>
          )}
          {keys.length === 0 ? <p>No integration keys yet.</p> : (
            <ul>
              {keys.map(key => (
                <li key={key.id}>
                  <strong>{key.name}</strong> ({key.prefix}){' '}
                  <time dateTime={key.createdAt}>{new Date(key.createdAt).toLocaleString(undefined,
                    { timeZone: settings.timeZone, dateStyle: 'medium', timeStyle: 'short' })}</time>{' '}
                  {key.revoked ? 'Revoked' : (
                    <>Active{' '}<button type="button" disabled={busy} onClick={() => void revokeKey(key)}
                      aria-label={`Revoke ${key.name} (${key.prefix})`}>Revoke</button></>
                  )}
                </li>
              ))}
            </ul>
          )}
        </>
      )}
    </section>
  );
}
