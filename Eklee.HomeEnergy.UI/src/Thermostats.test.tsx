// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { Thermostats } from './Thermostats';

afterEach(cleanup);

test('discovers devices without enabling collection and distinguishes unknown activity from idle', async () => {
  const adminFetch = vi.fn((path: string) => Promise.resolve(path.endsWith('/test')
    ? Response.json([{ id: 2, name: 'Upstairs' }])
    : Response.json({
      configured: true, enabled: false, allowed: false, latitude: null, longitude: null,
      devices: [{
        id: 1, name: 'Downstairs', observed: '2027-01-01T12:00:00Z', stale: true, outdoorCelsius: null,
        reading: { temperature: 68, unit: 'F', humidity: null, mode: null, activity: null },
      }],
    })));
  render(<Thermostats adminFetch={adminFetch} />);

  fireEvent.click(await screen.findByRole('button', { name: 'Test connection and discover devices' }));
  expect(await screen.findByText('Discovered: Upstairs')).toBeTruthy();
  expect(screen.getByText(/\(stale\)/)).toBeTruthy();
  expect(screen.getByText(/activity: Unknown/)).toBeTruthy();
  expect(screen.queryByText(/activity: Idle/)).toBeNull();
  expect(adminFetch.mock.calls.map(([path]) => path)).toEqual(['/api/admin/thermostats', '/api/admin/thermostats/test']);
});
