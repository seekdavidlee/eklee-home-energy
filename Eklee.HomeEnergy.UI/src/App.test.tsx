// @vitest-environment jsdom

import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, expect, test, vi } from 'vitest';
import { App } from './App';
import { loadBrowserAuth } from './auth';

vi.mock('./auth');

afterEach(() => {
  cleanup();
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});

test('a signed-in non-admin cannot open a bookmarked Integrations page', async () => {
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json({ status: 'ok' }))));
  const adminFetch = vi.fn(() => Promise.resolve(new Response(null, { status: 403 })));
  vi.mocked(loadBrowserAuth).mockResolvedValue({
    signedIn: true, adminFetch, signIn: vi.fn(), signOut: vi.fn(),
  });
  render(<MemoryRouter initialEntries={['/settings/integrations']}><App /></MemoryRouter>);

  await screen.findByText('Administrator sign-in is required to view integrations.');
  const nav = screen.getByRole('navigation', { name: 'Main navigation' });
  expect(within(nav).getByRole('link', { name: 'Dashboard' })).toBeTruthy();
  expect(within(nav).queryByRole('link', { name: 'Settings' })).toBeNull();
  expect(screen.queryByRole('navigation', { name: 'Settings sections' })).toBeNull();
  expect(adminFetch).toHaveBeenCalledExactlyOnceWith('/api/auth/session', { signal: expect.any(AbortSignal) });
});

test('an unconfigured instance still shows connectivity without offering sign-in', async () => {
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json({ status: 'ok' }))));
  vi.mocked(loadBrowserAuth).mockResolvedValue(null);
  render(<MemoryRouter><App /></MemoryRouter>);

  await screen.findByText('API connected');
  expect(screen.getByRole('status').textContent).toBe('API connected');
  expect(screen.queryByRole('button', { name: 'Sign in with Microsoft' })).toBeNull();
  expect(screen.queryByRole('navigation')).toBeNull();
});

test('the dashboard replaces connectivity with the saved readings for each thermostat', async () => {
  const fetch = vi.fn();
  vi.stubGlobal('fetch', fetch);
  const adminFetch = vi.fn((path: string) => Promise.resolve(path === '/api/auth/session'
    ? new Response(null, { status: 204 })
    : Response.json({
      enabled: true,
      error: 'Could not read all thermostats from Honeywell TCC.',
      weatherError: 'Open-Meteo outdoor temperature is unavailable.',
      devices: [
        {
          id: 1, name: 'Downstairs', readings: ['15', '10', '05'].map((minute, i) => ({
            observed: `2027-01-01T12:${minute}:00Z`,
            reading: { temperature: 73 - i, unit: 'F', humidity: null, mode: null, activity: null },
            outdoorCelsius: null,
            stale: i > 0,
          })),
        },
        { id: 2, name: 'Upstairs', readings: [] },
      ],
    })));
  vi.mocked(loadBrowserAuth).mockResolvedValue({
    signedIn: true, adminFetch, signIn: vi.fn(), signOut: vi.fn(),
  });
  render(<MemoryRouter><App /></MemoryRouter>);

  await screen.findByRole('heading', { name: 'Downstairs' });
  expect(screen.getByRole('heading', { name: 'Upstairs' })).toBeTruthy();
  const readings = screen.getAllByRole('listitem');
  expect(readings).toHaveLength(3);
  readings.forEach((item, i) => {
    expect(within(item).getByText(new RegExp(`^${73 - i} °F`))).toBeTruthy();
    expect(Boolean(within(item).queryByText(/\(stale\)$/))).toBe(i > 0);
  });
  expect(screen.getByText('Could not read all thermostats from Honeywell TCC.')).toBeTruthy();
  expect(screen.getByText('Open-Meteo outdoor temperature is unavailable.')).toBeTruthy();
  expect(screen.getByText('No valid reading has been recorded.')).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Connectivity' })).toBeNull();
  expect(fetch).not.toHaveBeenCalled();
  expect(adminFetch).toHaveBeenCalledWith('/api/admin/thermostats/recent-readings', { signal: expect.any(AbortSignal) });
});

test.each([
  [200, 'No thermostat configured.'],
  [500, 'Thermostat readings are unavailable. Retrying automatically.'],
])('the dashboard handles a readings response with HTTP %i', async (status, message) => {
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json({ status: 'ok' }))));
  const adminFetch = vi.fn((path: string) => Promise.resolve(path === '/api/auth/session'
    ? new Response(null, { status: 204 })
    : Response.json({ enabled: false, devices: [] }, { status })));
  vi.mocked(loadBrowserAuth).mockResolvedValue({
    signedIn: true, adminFetch, signIn: vi.fn(), signOut: vi.fn(),
  });
  render(<MemoryRouter><App /></MemoryRouter>);

  await screen.findByText(message);
  expect(screen.queryByText('API connected')).toBeNull();
});
