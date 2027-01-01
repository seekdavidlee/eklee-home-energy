import { useEffect, useState, type FormEvent } from 'react';
import { Alert, Button, Checkbox, Chip, CircularProgress, FormControlLabel, Paper, Stack, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, TextField, Typography } from '@mui/material';
import type { AdminFetch } from './auth';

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
export function Integrations({ adminFetch }: { adminFetch: AdminFetch }) {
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
          adminFetch('/api/admin/settings', { signal: abort.signal }).then(requireSuccess),
          adminFetch('/api/admin/integration-keys', { signal: abort.signal }).then(requireSuccess),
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
  }, [adminFetch]);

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
      const response = await adminFetch('/api/admin/settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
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
      const response = await requireSuccess(await adminFetch('/api/admin/integration-keys', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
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
      await requireSuccess(await adminFetch(`/api/admin/integration-keys/${key.id}`, {
        method: 'DELETE',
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
    <Stack component="section" spacing={2} aria-labelledby="integrations-title" sx={{ minWidth: 0 }}>
      <Typography variant="h2" id="integrations-title">Integrations</Typography>
      {error && <Alert severity="error">{error}</Alert>}
      {notice && <Alert severity="success" role="status">{notice}</Alert>}
      {!settings && !error && <CircularProgress size={24} aria-label="Loading settings" />}
      {settings && (
        <>
          <Paper variant="outlined" sx={{ p: 2 }}>
            <Stack component="form" onSubmit={saveSettings} spacing={2} sx={{ alignItems: 'flex-start' }}>
              <Typography variant="h3">Deployment settings</Typography>
              <TextField label="Time zone" key={settings.timeZone} name="timeZone" defaultValue={settings.timeZone}
                slotProps={{ htmlInput: { maxLength: 128 } }} placeholder="America/Chicago" required disabled={busy} />
              <Typography>{settings.providerSecretConfigured ? 'A provider secret is stored.' : 'No provider secret is stored.'}</Typography>
              <TextField label="Replace provider secret" name="providerSecret" type="password" autoComplete="new-password"
                slotProps={{ htmlInput: { maxLength: 4096 } }} disabled={busy} />
              {settings.providerSecretConfigured && (
                <FormControlLabel control={<Checkbox name="clearSecret" />} label="Remove the stored provider secret" disabled={busy} />
              )}
              <Button type="submit" variant="contained" disabled={busy}>Save settings</Button>
            </Stack>
          </Paper>
          <Paper variant="outlined" sx={{ p: 2 }}>
            <Stack spacing={2}>
              <Typography variant="h3">Integration keys</Typography>
              <Stack component="form" onSubmit={createKey} direction={{ xs: 'column', sm: 'row' }}
                spacing={1} sx={{ alignItems: { sm: 'center' } }}>
                <TextField label="Integration name" name="name" slotProps={{ htmlInput: { maxLength: 100 } }}
                  required disabled={busy || !!created} />
                <Button type="submit" variant="contained" disabled={busy || !!created} sx={{ flexShrink: 0 }}>Generate key</Button>
              </Stack>
              {created && (
                <Stack component="section" spacing={1} aria-labelledby="key-created-title" sx={{ overflowWrap: 'anywhere' }}>
                  <Typography component="h4" variant="h3" id="key-created-title">New key for {created.metadata.name}</Typography>
                  <Alert severity="warning" role="status">Copy this key now. You cannot retrieve it after closing this confirmation.</Alert>
                  <TextField label="Full key" value={created.key} slotProps={{ input: { readOnly: true },
                    htmlInput: { spellCheck: false, autoComplete: 'off' } }} />
                  <Stack direction="row" spacing={1}>
                    <Button onClick={() => void copyKey(created.key)}>Copy key</Button>
                    <Button variant="contained" onClick={() => { setCreated(undefined); setNotice(''); }}>Done</Button>
                  </Stack>
                </Stack>
              )}
              {keys.length === 0 ? <Typography>No integration keys yet.</Typography> : (
                <TableContainer>
                  <Table aria-label="Integration keys">
                    <TableHead><TableRow>
                      <TableCell>Integration</TableCell><TableCell>Key prefix</TableCell><TableCell>Created</TableCell>
                      <TableCell>Status</TableCell><TableCell>Actions</TableCell>
                    </TableRow></TableHead>
                    <TableBody>{keys.map(key => <TableRow key={key.id}>
                      <TableCell component="th" scope="row" sx={{ maxWidth: 240 }}>{key.name}</TableCell>
                      <TableCell><code>{key.prefix}</code></TableCell>
                      <TableCell><time dateTime={key.createdAt}>{new Date(key.createdAt).toLocaleString(undefined,
                        { timeZone: settings.timeZone, dateStyle: 'medium', timeStyle: 'short' })}</time></TableCell>
                      <TableCell><Chip size="small" label={key.revoked ? 'Revoked' : 'Active'}
                        color={key.revoked ? 'default' : 'success'} /></TableCell>
                      <TableCell>{!key.revoked && <Button color="error" disabled={busy} onClick={() => void revokeKey(key)}
                        aria-label={`Revoke ${key.name} (${key.prefix})`}>Revoke</Button>}</TableCell>
                    </TableRow>)}</TableBody>
                  </Table>
                </TableContainer>
              )}
            </Stack>
          </Paper>
        </>
      )}
    </Stack>
  );
}
