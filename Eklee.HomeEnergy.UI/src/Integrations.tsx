import { useEffect, useState, type FormEvent } from 'react';
import { Alert, Button, Chip, CircularProgress, Paper, Stack, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, TextField, Typography } from '@mui/material';
import type { AdminFetch } from './auth';

type KeyMetadata = { id: string; name: string; prefix: string; createdAt: string; revoked: boolean };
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

/** Manages integration keys without persisting or redisplaying their full values. */
export function Integrations({ adminFetch }: { adminFetch: AdminFetch }) {
  const [keys, setKeys] = useState<KeyMetadata[]>();
  const [created, setCreated] = useState<CreatedKey>();
  const [notice, setNotice] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const abort = new AbortController();
    async function load() {
      try {
        const response = await requireSuccess(await adminFetch('/api/admin/integration-keys', { signal: abort.signal }));
        const keysData: KeyMetadata[] = await response.json();
        if (!abort.signal.aborted) {
          setKeys(keysData);
        }
      } catch (reason) {
        if (!abort.signal.aborted) {
          setError(reason instanceof Error ? reason.message : 'Integration keys could not be loaded.');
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
      setError(reason instanceof Error ? reason.message : 'Integration keys could not be changed.');
    } finally {
      setBusy(false);
    }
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
      setKeys(previous => previous && [issued.metadata, ...previous]);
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
      setKeys(previous => previous?.map(item => item.id === key.id ? { ...item, revoked: true } : item));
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
      {!keys && !error && <CircularProgress size={24} aria-label="Loading integration keys" />}
      {keys && (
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
                      { dateStyle: 'medium', timeStyle: 'short' })}</time></TableCell>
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
      )}
    </Stack>
  );
}
