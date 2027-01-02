import {
  Alert, Box, Button, Checkbox, CircularProgress, FormControlLabel, FormGroup,
  Paper, Stack, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, Typography,
} from '@mui/material';
import { useEffect, useState } from 'react';
import type { AdminFetch } from './auth';

type Runtime = { heating: number; cooling: number; idle: number };
type Report = {
  date: string;
  timeZone: string;
  buckets: { label: string; minutes: number }[];
  devices: {
    id: number;
    name: string;
    total: Runtime | null;
    runtime: (Runtime | null)[];
    indoorCelsius: (number | null)[];
  }[];
  outdoorCelsius: (number | null)[];
};

const activities = [
  { key: 'heating', label: 'Heating', color: 'warning.dark' },
  { key: 'cooling', label: 'Cooling', color: 'info.dark' },
  { key: 'idle', label: 'Idle', color: 'text.secondary' },
] as const;
const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });

/** Loads historical buckets using the server's home date, independently of live collection. */
export function HvacReport({ adminFetch }: { adminFetch: AdminFetch }) {
  const [date, setDate] = useState<string>();
  const [period, setPeriod] = useState('daily');
  const [report, setReport] = useState<Report>();
  const [excluded, setExcluded] = useState<ReadonlySet<number>>(new Set());
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [defaultDate, setDefaultDate] = useState('');

  useEffect(() => {
    if (date === '') return;
    const lifetime = new AbortController();
    const query = new URLSearchParams({ period });
    if (date !== undefined) query.set('date', date);
    async function load() {
      try {
        const response = await adminFetch(`/api/admin/thermostats/runtime-report?${query}`, {
          signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(10000)]),
        });
        if (!response.ok) throw new Error(`HVAC runtime report returned HTTP ${response.status}.`);
        const data: Report = await response.json();
        if (!lifetime.signal.aborted) {
          setDefaultDate(data.date);
          setReport(data);
        }
      } catch {
        if (!lifetime.signal.aborted) setFailed(true);
      }
    }
    void load();
    return () => lifetime.abort();
  }, [adminFetch, date, period, attempt]);

  const selected = report?.devices.filter(device => !excluded.has(device.id)) ?? [];
  let low = Infinity;
  let high = -Infinity;
  if (report && selected.length > 0) {
    for (const series of [report.outdoorCelsius, ...selected.map(device => device.indoorCelsius)]) {
      for (const temperature of series) {
        if (temperature === null) continue;
        low = Math.min(low, temperature);
        high = Math.max(high, temperature);
      }
    }
  }

  function clearResult() {
    setReport(undefined);
    setFailed(false);
  }

  return <Stack spacing={2}>
    <Typography variant="h1">HVAC runtime reports</Typography>
    <Typography>Estimated runtime only. Not metered energy or billed cost.</Typography>
    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
      <label>Report date{' '}
        <input type="date" min="0002-01-01" max="9998-12-31" value={date ?? defaultDate}
          onChange={event => {
            clearResult();
            setDate(event.target.validity.valid ? event.target.value : '');
          }} />
      </label>
      <label>Report period{' '}
        <select value={period} onChange={event => {
          clearResult();
          if (date === undefined && defaultDate) setDate(defaultDate);
          setPeriod(event.target.value);
        }}>
          <option value="daily">Day (hourly)</option>
          <option value="weekly">Week (Monday start)</option>
          <option value="monthly">Month</option>
        </select>
      </label>
    </Stack>
    {date === '' ? <Alert severity="warning">Choose a valid report date.</Alert>
      : failed ? <Alert severity="error" action={<Button onClick={() => {
        clearResult();
        setAttempt(value => value + 1);
      }}>Retry</Button>}>The HVAC runtime report could not be loaded.</Alert>
        : !report ? <CircularProgress size={24} aria-label="Loading HVAC runtime report" /> : <>
          <Typography>Home time zone: {report.timeZone}</Typography>
          {report.devices.length === 0 ? <Typography>No thermostat history is available for the current account.</Typography>
            : <FormGroup role="group" aria-label="Thermostats to compare" row>
              {report.devices.map(device => <FormControlLabel key={device.id}
                label={`${device.name} (TCC ${device.id})`}
                control={<Checkbox checked={!excluded.has(device.id)} onChange={(_, checked) => {
                  setExcluded(previous => {
                    const next = new Set(previous);
                    if (checked) next.delete(device.id);
                    else next.add(device.id);
                    return next;
                  });
                }} />} />)}
            </FormGroup>}
          {report.devices.length > 0 && selected.length === 0 && <Typography>Select a thermostat to compare.</Typography>}
          {selected.length > 0 && <Typography>
            Runtime bars show the fraction of each interval with known heating, cooling, or idle activity.
            Temperature markers share a scale across the selected thermostats; values are bucket averages in °C.
          </Typography>}
          {selected.map(device => <Paper key={device.id} variant="outlined" sx={{ p: 2 }}>
            <Typography variant="h2">{device.name} (TCC {device.id})</Typography>
            <Typography>{device.total === null ? 'No runtime coverage for this period.'
              : `Estimated totals: ${runtimeText(device.total)}`}</Typography>
            <TableContainer>
              <Table size="small" aria-label={`${device.name} (TCC ${device.id}) runtime and temperature`}>
                <TableHead><TableRow>
                  <TableCell>Home time</TableCell>
                  <TableCell>Estimated runtime</TableCell>
                  <TableCell>Indoor (°C)</TableCell>
                  <TableCell>Outdoor (°C)</TableCell>
                </TableRow></TableHead>
                <TableBody>{report.buckets.map((bucket, index) => {
                  const runtime = device.runtime[index];
                  return <TableRow key={bucket.label}>
                    <TableCell component="th" scope="row">{bucket.label}</TableCell>
                    <TableCell>{runtime == null ? 'No coverage' : <>
                      <Box aria-hidden="true" sx={{ display: 'flex', height: 8, bgcolor: 'action.hover', mb: 0.5 }}>
                        {activities.map(({ key, color }) => <Box key={key}
                          sx={{ width: `${runtime[key] / bucket.minutes * 100}%`, bgcolor: color }} />)}
                      </Box>
                      {runtimeText(runtime)}
                    </>}</TableCell>
                    <TableCell><Temperature value={device.indoorCelsius[index]} low={low} high={high} /></TableCell>
                    <TableCell><Temperature value={report.outdoorCelsius[index]} low={low} high={high} /></TableCell>
                  </TableRow>;
                })}</TableBody>
              </Table>
            </TableContainer>
          </Paper>)}
        </>}
  </Stack>;
}

function runtimeText(runtime: Runtime) {
  return activities.map(({ key, label }) => {
    const minutes = runtime[key];
    const display = minutes > 0 && minutes < 0.01 ? `<${number.format(0.01)}` : number.format(minutes);
    return `${label} ${display} min`;
  }).join(' · ');
}

function Temperature({ value, low, high }: { value: number | null | undefined; low: number; high: number }) {
  if (value == null) return 'Unavailable';
  const percent = low === high ? 50 : (value - low) / (high - low) * 100;
  return <>
    <Box aria-hidden="true" sx={{ position: 'relative', height: 2, minWidth: 48, mx: 0.5, my: 0.5, bgcolor: 'action.disabled' }}>
      <Box sx={{ position: 'absolute', top: -3, left: `${percent}%`, ml: '-4px',
        width: 8, height: 8, borderRadius: '50%', bgcolor: 'text.primary' }} />
    </Box>
    {number.format(value)}
  </>;
}
