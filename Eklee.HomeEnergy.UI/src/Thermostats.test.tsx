// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { Thermostats } from './Thermostats';

afterEach(cleanup);

test.each([true, false])('shows collection status after discovery (thermostats found: %s)', async found => {
  let enabled = false;
  const adminFetch = vi.fn((path: string) => {
    if (path.endsWith('/test')) {
      enabled = found;
      return Promise.resolve(Response.json(found ? [{ id: 2, name: 'Upstairs' }] : []));
    }
    return Promise.resolve(Response.json({
      configured: true, enabled, latitude: null, longitude: null,
      devices: [{
        id: 1, name: 'Downstairs', observed: '2027-01-01T12:00:00Z', stale: true, outdoorCelsius: null,
        reading: { temperature: 68, unit: 'F', humidity: null, mode: null, activity: null },
      }],
    }));
  });

  render(<Thermostats adminFetch={adminFetch} />);

  fireEvent.click(await screen.findByRole('button', { name: 'Test connection and discover devices' }));
  expect(await screen.findByText(found ? 'Discovered: Upstairs' : 'No thermostats found.')).toBeTruthy();
  if (found) {
    expect(await screen.findByText('Five-minute collection is enabled.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Stop collection' })).toBeTruthy();
  } else {
    expect(screen.queryByRole('button', { name: 'Stop collection' })).toBeNull();
  }
  expect(screen.getByText(/\(stale\)/)).toBeTruthy();
  expect(screen.getByText(/activity: Unknown/)).toBeTruthy();
  expect(screen.queryByText(/activity: Idle/)).toBeNull();
  expect(adminFetch.mock.calls.map(([path]) => path)).toEqual([
    '/api/admin/thermostats', '/api/admin/thermostats/test', '/api/admin/thermostats',
  ]);
});

test('saves coordinates only after a ZIP match is selected and discards a selection when the ZIP changes', async () => {
  const location = { city: 'Boston', state: 'Massachusetts', latitude: 42.36, longitude: -71.06 };
  const adminFetch = vi.fn((path: string, init?: RequestInit) => {
    if (path.includes('/weather-locations?')) return Promise.resolve(Response.json([location]));
    if (init?.method === 'PUT') return Promise.resolve(new Response(null, { status: 204 }));
    return Promise.resolve(Response.json({
      configured: false, enabled: false, latitude: null, longitude: null, devices: [],
    }));
  });
  render(<Thermostats adminFetch={adminFetch} />);

  const zip = await screen.findByRole('textbox', { name: 'US ZIP code' });
  const lookup = screen.getByRole('button', { name: 'Look up ZIP code' });
  const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save weather location' });
  fireEvent.change(zip, { target: { value: '02108' } });
  fireEvent.click(lookup);
  const select = await screen.findByLabelText('Confirm city and state');
  expect(adminFetch.mock.calls[1]?.[0]).toBe('/api/admin/thermostats/weather-locations?zip=02108');
  expect(save.disabled).toBe(true);
  fireEvent.change(select, { target: { value: '0' } });
  fireEvent.change(zip, { target: { value: '02109' } });
  expect(screen.queryByLabelText('Confirm city and state')).toBeNull();
  expect(save.disabled).toBe(true);

  fireEvent.change(zip, { target: { value: '02108' } });
  fireEvent.click(lookup);
  fireEvent.change(await screen.findByLabelText('Confirm city and state'), { target: { value: '0' } });
  fireEvent.click(save);
  await waitFor(() => {
    expect(adminFetch).toHaveBeenCalledWith('/api/admin/thermostats/collection', expect.objectContaining({
      method: 'PUT', body: JSON.stringify({ latitude: location.latitude, longitude: location.longitude }),
    }));
  });
});
