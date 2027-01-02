import { Typography } from '@mui/material';

/** A saved indoor reading in the thermostat's reported temperature unit. */
export type ThermostatReadingValue = {
  temperature: number;
  unit: string;
  humidity: number | null;
  mode: number | null;
  activity: number | null;
};

const modes = ['Emergency heat', 'Heat', 'Off', 'Cool', 'Auto'];
const activities = ['Idle', 'Heating', 'Cooling'];

/** Displays a stored reading in local time, without treating missing values as zero. */
export function ThermostatReading({ reading, observed, outdoorCelsius, stale }: {
  reading: ThermostatReadingValue;
  observed: string;
  outdoorCelsius: number | null;
  stale?: boolean;
}) {
  return <>
    <Typography>{reading.temperature} °{reading.unit} · <time dateTime={observed}>{new Date(observed).toLocaleString()}</time>
      {stale ? ' (stale)' : ''}</Typography>
    <Typography>Humidity: {reading.humidity === null ? 'Unknown' : `${reading.humidity}%`};
      mode: {reading.mode === null ? 'Unknown' : modes[reading.mode]};
      activity: {reading.activity === null ? 'Unknown' : activities[reading.activity]}</Typography>
    <Typography>Outdoor: {outdoorCelsius === null ? 'Unavailable' : `${outdoorCelsius} °C`}</Typography>
  </>;
}
