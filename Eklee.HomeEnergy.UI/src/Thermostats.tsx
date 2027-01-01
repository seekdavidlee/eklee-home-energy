import { Alert, Button, Checkbox, CircularProgress, FormControlLabel, Paper, Stack, TextField, Typography } from '@mui/material';
import { useEffect, useState } from 'react';
import type { AdminFetch } from './auth';

type Device = { id: number; name: string };
type Status = {
  configured: boolean;
  enabled: boolean;
  allowed: boolean;
  latitude: number | null;
  longitude: number | null;
  error: string | null;
  weatherError: string | null;
  devices: (Device & {
    observed: string | null;
    stale: boolean;
    reading: { temperature: number; unit: string; humidity: number | null; mode: number | null; activity: number | null } | null;
    outdoorCelsius: number | null;
  })[];
};

const endpoint = '/api/admin/thermostats';
const modes = ['Emergency heat', 'Heat', 'Off', 'Cool', 'Auto'];
const activities = ['Idle', 'Heating', 'Cooling'];

async function getStatus(adminFetch: AdminFetch, signal?: AbortSignal): Promise<Status> {
  const response = await adminFetch(endpoint, { signal: signal ?? AbortSignal.timeout(10000) });
  if (!response.ok) throw new Error('Thermostat settings are unavailable. Check storage or refresh to retry.');
  return response.json();
}

export function Thermostats({ adminFetch }: { adminFetch: AdminFetch }) {
  const [status, setStatus] = useState<Status>();
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [enabled, setEnabled] = useState(false);
  const [latitude, setLatitude] = useState('');
  const [longitude, setLongitude] = useState('');
  const [busy, setBusy] = useState(true);
  const [message, setMessage] = useState('');
  const [error, setError] = useState('');
  const [discovered, setDiscovered] = useState<Device[]>();

  function apply(next: Status) {
    setStatus(next);
    setEnabled(next.enabled);
    setLatitude(next.latitude?.toString() ?? '');
    setLongitude(next.longitude?.toString() ?? '');
  }

  useEffect(() => {
    const lifetime = new AbortController();
    void getStatus(adminFetch, AbortSignal.any([lifetime.signal, AbortSignal.timeout(10000)]))
      .then(next => { if (!lifetime.signal.aborted) apply(next); })
      .catch(() => { if (!lifetime.signal.aborted) setError('Thermostat settings are unavailable. Check storage or refresh to retry.'); })
      .finally(() => { if (!lifetime.signal.aborted) setBusy(false); });
    return () => lifetime.abort();
  }, [adminFetch]);

  async function run(action: 'refresh' | 'account' | 'collection' | 'test') {
    setBusy(true);
    setError('');
    setMessage('');
    if (action === 'account' || action === 'test') setDiscovered(undefined);
    try {
      if (action !== 'refresh') {
        const body = action === 'account' ? { username, password } : {
          enabled, latitude: latitude.trim() ? Number(latitude) : null, longitude: longitude.trim() ? Number(longitude) : null,
        };
        const response = await adminFetch(`${endpoint}/${action}`, {
          method: action === 'test' ? 'POST' : 'PUT',
          ...(action === 'test' ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
          signal: AbortSignal.timeout(35000),
        });
        if (!response.ok) {
          if (response.status === 400) throw new Error('Check the account fields or enter both valid coordinates.');
          if (response.status === 409) throw new Error('This action conflicts with the saved settings. Refresh and check collection status.');
          if (response.status === 502) throw new Error('Device discovery failed. Check the TCC credentials and provider connectivity.');
          throw new Error('The thermostat request failed. Check storage or refresh to retry.');
        }
        if (action === 'test') {
          setDiscovered(await response.json());
          return;
        }
        if (action === 'account') {
          setUsername('');
          setPassword('');
        }
        setMessage(action === 'account' ? 'TCC account saved.' : 'Collection settings saved.');
      }
      apply(await getStatus(adminFetch));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'The thermostat request failed.');
    } finally {
      setBusy(false);
    }
  }

  return <Stack spacing={2}>
    <Typography variant="h2">Thermostats</Typography>
    <Button disabled={busy} onClick={() => { void run('refresh'); }} sx={{ alignSelf: 'start' }}>Refresh status</Button>
    {busy && <CircularProgress size={24} aria-label="Working on thermostat settings" />}
    {message && <Alert severity="success">{message}</Alert>}
    {error && <Alert severity="error">{error}</Alert>}
    {status && <>
      {status.error && <Alert severity="error">{status.error}</Alert>}
      {status.weatherError && <Alert severity="warning">{status.weatherError}</Alert>}
      {!status.allowed && <Alert severity="info">Collection is blocked until the operator allows it after HomeApp polling stops.</Alert>}
      <Paper variant="outlined" sx={{ p: 2 }}>
        <Stack component="form" spacing={2} onSubmit={event => { event.preventDefault(); void run('account'); }}>
          <Typography variant="h3">Honeywell TCC account</Typography>
          <Typography>{status.configured ? 'Account saved. Credentials are not displayed.' : 'No account saved.'}</Typography>
          <TextField label="TCC username" autoComplete="off" required disabled={busy || status.enabled}
            value={username} onChange={event => setUsername(event.target.value)} />
          <TextField label="TCC password" type="password" autoComplete="new-password" required disabled={busy || status.enabled}
            value={password} onChange={event => setPassword(event.target.value)} />
          <Stack direction="row" useFlexGap spacing={1} sx={{ flexWrap: 'wrap' }}>
            <Button type="submit" disabled={busy || status.enabled}>Save account</Button>
            <Button disabled={busy || !status.configured || status.enabled}
              onClick={() => { void run('test'); }}>Test connection and discover devices</Button>
          </Stack>
          {status.enabled && <Typography>Disable collection to replace or test the account.</Typography>}
          {discovered && <Alert severity={discovered.length ? 'success' : 'warning'}>
            {discovered.length ? `Discovered: ${discovered.map(device => device.name).join(', ')}` : 'No thermostats found.'}
          </Alert>}
        </Stack>
      </Paper>
      <Paper variant="outlined" sx={{ p: 2 }}>
        <Stack component="form" spacing={2} onSubmit={event => { event.preventDefault(); void run('collection'); }}>
          <Typography variant="h3">Collection</Typography>
          <FormControlLabel label="Enable five-minute collection" control={<Checkbox checked={enabled}
            disabled={busy || (!enabled && (!status.allowed || !status.configured))}
            onChange={event => setEnabled(event.target.checked)} />} />
          <Typography>Optional: enter coordinates to include outdoor temperature from Open-Meteo.</Typography>
          <TextField label="Latitude" type="number" value={latitude} disabled={busy}
            slotProps={{ htmlInput: { min: -90, max: 90, step: 'any' } }}
            onChange={event => setLatitude(event.target.value)} />
          <TextField label="Longitude" type="number" value={longitude} disabled={busy}
            slotProps={{ htmlInput: { min: -180, max: 180, step: 'any' } }}
            onChange={event => setLongitude(event.target.value)} />
          <Button type="submit" disabled={busy} sx={{ alignSelf: 'start' }}>Save collection settings</Button>
        </Stack>
      </Paper>
      <Typography variant="h3">Latest stored readings</Typography>
      {status.devices.length === 0 && <Typography>No thermostat devices have been recorded.</Typography>}
      {status.devices.map(device => <Paper key={device.id} variant="outlined" sx={{ p: 2 }}>
        <Typography variant="h4">{device.name}</Typography>
        {device.reading && device.observed ? <>
          <Typography>{device.reading.temperature} °{device.reading.unit} · {new Date(device.observed).toLocaleString()}
            {device.stale ? ' (stale)' : ''}</Typography>
          <Typography>Humidity: {device.reading.humidity === null ? 'Unknown' : `${device.reading.humidity}%`};
            mode: {device.reading.mode === null ? 'Unknown' : modes[device.reading.mode]};
            activity: {device.reading.activity === null ? 'Unknown' : activities[device.reading.activity]}</Typography>
          <Typography>Outdoor: {device.outdoorCelsius === null ? 'Unavailable' : `${device.outdoorCelsius} °C`}</Typography>
        </> : <Typography>No valid reading has been recorded.</Typography>}
      </Paper>)}
    </>}
  </Stack>;
}
