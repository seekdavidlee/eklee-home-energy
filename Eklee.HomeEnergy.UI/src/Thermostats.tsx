import { Alert, Button, CircularProgress, Paper, Stack, TextField, Typography } from '@mui/material';
import { useEffect, useState } from 'react';
import type { AdminFetch } from './auth';

type Device = { id: number; name: string };
type WeatherLocation = { city: string; state: string; latitude: number; longitude: number };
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

/** Manages the saved thermostat account and starts collection on a successful connection test when allowed. */
export function Thermostats({ adminFetch }: { adminFetch: AdminFetch }) {
  const [status, setStatus] = useState<Status>();
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [zip, setZip] = useState('');
  const [locations, setLocations] = useState<WeatherLocation[]>([]);
  const [locationIndex, setLocationIndex] = useState('');
  const selectedLocation = locationIndex === '' ? undefined : locations[Number(locationIndex)];
  const [busy, setBusy] = useState(true);
  const [message, setMessage] = useState('');
  const [error, setError] = useState('');
  const [discovered, setDiscovered] = useState<Device[]>();

  function apply(next: Status) {
    setStatus(next);
  }

  useEffect(() => {
    const lifetime = new AbortController();
    void getStatus(adminFetch, AbortSignal.any([lifetime.signal, AbortSignal.timeout(10000)]))
      .then(next => { if (!lifetime.signal.aborted) apply(next); })
      .catch(() => { if (!lifetime.signal.aborted) setError('Thermostat settings are unavailable. Check storage or refresh to retry.'); })
      .finally(() => { if (!lifetime.signal.aborted) setBusy(false); });
    return () => lifetime.abort();
  }, [adminFetch]);

  async function run(action: 'refresh' | 'account' | 'lookup' | 'weather' | 'clear-weather' | 'stop' | 'test') {
    setBusy(true);
    setError('');
    setMessage('');
    if (action === 'account' || action === 'test') setDiscovered(undefined);
    try {
      if (action === 'lookup') {
        setLocations([]);
        setLocationIndex('');
        if (!/^[0-9]{5}$/.test(zip)) throw new Error('Enter a five-digit US ZIP code.');
        const response = await adminFetch(`${endpoint}/weather-locations?zip=${zip}`, {
          signal: AbortSignal.timeout(10000),
        });
        if (response.status === 404) throw new Error('No US location was found for this ZIP code.');
        if (!response.ok) throw new Error('Weather location lookup is unavailable. Try again.');
        setLocations(await response.json());
        return;
      }
      if (action === 'weather' && !selectedLocation) throw new Error('Confirm a city and state before saving.');
      if (action !== 'refresh') {
        const body = action === 'account' ? { username, password } : action === 'stop' ? { enabled: false } : {
          latitude: action === 'weather' ? selectedLocation?.latitude : null,
          longitude: action === 'weather' ? selectedLocation?.longitude : null,
        };
        const route = action === 'weather' || action === 'clear-weather' || action === 'stop' ? 'collection' : action;
        const response = await adminFetch(`${endpoint}/${route}`, {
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
        } else if (action === 'account') {
          setUsername('');
          setPassword('');
          setMessage('TCC account saved.');
        } else {
          if (action === 'weather' || action === 'clear-weather') {
            setZip('');
            setLocations([]);
            setLocationIndex('');
          }
          setMessage(action === 'stop' ? 'Collection stopped.'
            : action === 'clear-weather' ? 'Weather location cleared.' : 'Weather location saved.');
        }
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
          {status.enabled && <Stack direction="row" useFlexGap spacing={1} sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
            <Typography>{status.allowed ? 'Five-minute collection is enabled.' : 'Collection is enabled but blocked.'}</Typography>
            <Button disabled={busy} onClick={() => { void run('stop'); }}>Stop collection</Button>
          </Stack>}
          {!status.enabled && status.allowed && <Typography>A successful connection test starts collection.</Typography>}
          {discovered && <Alert severity={discovered.length ? 'success' : 'warning'}>
            {discovered.length ? `Discovered: ${discovered.map(device => device.name).join(', ')}` : 'No thermostats found.'}
          </Alert>}
        </Stack>
      </Paper>
      <Paper variant="outlined" sx={{ p: 2 }}>
        <Stack component="form" spacing={2} onSubmit={event => {
          event.preventDefault();
          void run(selectedLocation ? 'weather' : 'lookup');
        }}>
          <Typography variant="h3">Outdoor temperature</Typography>
          <Typography>Optional: look up a US ZIP code with Open-Meteo to include outdoor temperature.</Typography>
          <Typography>{status.latitude !== null && status.longitude !== null
            ? `Saved coordinates: ${status.latitude}, ${status.longitude}` : 'No weather location saved.'}</Typography>
          <TextField label="US ZIP code" value={zip} disabled={busy} autoComplete="postal-code"
            slotProps={{ htmlInput: { inputMode: 'numeric', maxLength: 5 } }}
            onChange={event => {
              setZip(event.target.value);
              setLocations([]);
              setLocationIndex('');
            }} />
          <Button type="button" onClick={() => { void run('lookup'); }} disabled={busy || !zip}
            sx={{ alignSelf: 'start' }}>Look up ZIP code</Button>
          {locations.length > 0 && <TextField select label="Confirm city and state" value={locationIndex} disabled={busy}
            slotProps={{ select: { native: true }, inputLabel: { shrink: true } }}
            onChange={event => setLocationIndex(event.target.value)}>
            <option value="" disabled>Choose a location</option>
            {locations.map((location, index) => <option
              key={JSON.stringify([location.city, location.state, location.latitude, location.longitude])} value={index}>
              {`${location.city}, ${location.state} (${location.latitude}, ${location.longitude})`}
            </option>)}
          </TextField>}
          <Stack direction="row" useFlexGap spacing={1} sx={{ flexWrap: 'wrap' }}>
            <Button type="submit" disabled={busy || !selectedLocation}>Save weather location</Button>
            {status.latitude !== null && status.longitude !== null &&
              <Button type="button" disabled={busy} onClick={() => { void run('clear-weather'); }}>Clear weather location</Button>}
          </Stack>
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
