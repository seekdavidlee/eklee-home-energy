import { Alert, Box, Button, CircularProgress, Paper, Stack, Typography } from '@mui/material';
import { useEffect, useState } from 'react';
import type { AdminFetch } from './auth';
import { HvacReport } from './HvacReport';
import { ThermostatReading, type ThermostatReadingValue } from './ThermostatReading';

type History = {
  enabled: boolean;
  error: string | null;
  weatherError: string | null;
  devices: {
    id: number;
    name: string;
    readings: { observed: string; reading: ThermostatReadingValue; outdoorCelsius: number | null; stale: boolean }[];
  }[];
};

/** Loads recent samples and refreshes collector status while the administrator dashboard is open. */
export function Dashboard({ adminFetch, isAdmin }: { adminFetch: AdminFetch; isAdmin: boolean | undefined }) {
  const [history, setHistory] = useState<History>();
  const [failed, setFailed] = useState(false);
  const [showReport, setShowReport] = useState(false);

  useEffect(() => {
    if (!isAdmin) return;
    const lifetime = new AbortController();
    let refresh: number | undefined;
    async function load() {
      try {
        const response = await adminFetch('/api/admin/thermostats/recent-readings', {
          signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(10000)]),
        });
        if (!response.ok) throw new Error(`Thermostat history returned HTTP ${response.status}.`);
        const data: History = await response.json();
        if (!lifetime.signal.aborted) {
          setHistory(data);
          setFailed(false);
        }
      } catch {
        if (!lifetime.signal.aborted) setFailed(true);
      } finally {
        if (!lifetime.signal.aborted) refresh = window.setTimeout(() => { void load(); }, 30000);
      }
    }
    void load();
    return () => {
      lifetime.abort();
      window.clearTimeout(refresh);
    };
  }, [adminFetch, isAdmin]);

  let content;
  if (isAdmin === false) {
    content = <Alert severity="info">Administrator sign-in is required to view thermostat readings.</Alert>;
  } else if (failed) {
    content = <Alert severity="error">Thermostat readings are unavailable. Retrying automatically.</Alert>;
  } else if (!history) {
    content = <CircularProgress size={24} aria-label="Loading thermostat readings" />;
  } else if (!history.enabled) {
    content = <Typography>No thermostat configured.</Typography>;
  } else if (history.devices.length === 0) {
    content = <Typography>No thermostat devices have been recorded yet.</Typography>;
  } else {
    content = history.devices.map(device => <Paper key={device.id} variant="outlined" sx={{ p: 2 }}>
      <Typography variant="h2">{device.name}</Typography>
      {device.readings.length === 0 ? <Typography>No valid reading has been recorded.</Typography>
        : <Stack component="ol" spacing={2} sx={{ mb: 0, pl: 3 }}>
          {device.readings.map(sample => <Box component="li" key={sample.observed}>
            <ThermostatReading {...sample} />
          </Box>)}
        </Stack>}
    </Paper>);
  }

  return <Stack spacing={2}>
    <Typography variant="h1">Dashboard</Typography>
    {isAdmin && !failed && history?.error && <Alert severity="error">{history.error}</Alert>}
    {isAdmin && !failed && history?.weatherError && <Alert severity="warning">{history.weatherError}</Alert>}
    {content}
    {isAdmin && <Box>
      <Button aria-expanded={showReport} onClick={() => setShowReport(value => !value)}>
        {showReport ? 'Hide HVAC runtime reports' : 'Show HVAC runtime reports'}
      </Button>
      {showReport && <HvacReport adminFetch={adminFetch} />}
    </Box>}
  </Stack>;
}
