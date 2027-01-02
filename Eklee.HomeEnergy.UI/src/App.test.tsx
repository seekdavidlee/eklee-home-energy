// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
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

test('a signed-in non-admin cannot open a bookmarked HVAC runtime reports page', async () => {
  const adminFetch = vi.fn(() => Promise.resolve(new Response(null, { status: 403 })));
  vi.mocked(loadBrowserAuth).mockResolvedValue({
    signedIn: true, adminFetch, signIn: vi.fn(), signOut: vi.fn(),
  });
  render(<MemoryRouter initialEntries={['/hvac-runtime-reports']}><App /></MemoryRouter>);

  await screen.findByText('Administrator sign-in is required to view HVAC runtime reports.');
  expect(screen.queryByRole('link', { name: 'HVAC runtime reports' })).toBeNull();
  expect(screen.queryByLabelText('Report date')).toBeNull();
  expect(adminFetch).toHaveBeenCalledExactlyOnceWith('/api/auth/session', { signal: expect.any(AbortSignal) });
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

test('runtime reports compare selected thermostats and distinguish missing coverage from zero', async () => {
  const runtime = { heating: 5, cooling: 0, idle: 0.2 / 60 };
  const adminFetch = vi.fn((path: string) => {
    if (path === '/api/auth/session') return Promise.resolve(new Response(null, { status: 204 }));
    if (path === '/api/admin/thermostats/recent-readings') return Promise.resolve(Response.json({ enabled: false }));
    const query = new URLSearchParams(path.split('?')[1]);
    return Promise.resolve(Response.json({
      date: query.get('date') ?? '2026-11-01',
      timeZone: 'America/Chicago',
      buckets: [{ label: '01:00 -05:00', minutes: 60 }, { label: '01:00 -06:00', minutes: 60 }],
      devices: [
        { id: 1, name: 'Downstairs', total: runtime, runtime: [runtime, null], indoorCelsius: [21, null] },
        { id: 2, name: 'Upstairs', total: null, runtime: [null, null], indoorCelsius: [null, null] },
      ],
      outdoorCelsius: [0, null],
    }));
  });
  vi.mocked(loadBrowserAuth).mockResolvedValue({
    signedIn: true, adminFetch, signIn: vi.fn(), signOut: vi.fn(),
  });
  render(<MemoryRouter><App /></MemoryRouter>);

  await screen.findByText('No thermostat configured.');
  const nav = screen.getByRole('navigation', { name: 'Main navigation' });
  expect(within(nav).getAllByRole('link').map(link => link.textContent))
    .toEqual(['Dashboard', 'HVAC runtime reports', 'Settings']);
  expect(screen.queryByRole('button', { name: /HVAC runtime reports/ })).toBeNull();
  expect(screen.queryByLabelText('Report date')).toBeNull();
  expect(adminFetch).not.toHaveBeenCalledWith(expect.stringContaining('/runtime-report'), expect.anything());

  const reportLink = within(nav).getByRole('link', { name: 'HVAC runtime reports' });
  fireEvent.click(reportLink);
  expect(reportLink.getAttribute('aria-current')).toBe('page');
  expect(await screen.findByRole('heading', { name: 'HVAC runtime reports', level: 1 })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Dashboard' })).toBeNull();
  const downstairs = await screen.findByRole('table', { name: 'Downstairs (TCC 1) runtime and temperature' });
  expect(screen.getByText('Home time zone: America/Chicago')).toBeTruthy();
  expect(within(downstairs).getByText(`Heating 5 min · Cooling 0 min · Idle <${new Intl.NumberFormat().format(0.01)} min`))
    .toBeTruthy();
  expect(within(downstairs).getByText('No coverage')).toBeTruthy();
  expect(within(downstairs).getByText('0')).toBeTruthy();
  expect(within(downstairs).getAllByText('Unavailable')).toHaveLength(2);
  fireEvent.click(screen.getByRole('checkbox', { name: 'Upstairs (TCC 2)' }));
  expect(screen.queryByRole('table', { name: 'Upstairs (TCC 2) runtime and temperature' })).toBeNull();

  fireEvent.change(screen.getByLabelText('Report date'), { target: { value: '2026-11-03' } });
  fireEvent.change(screen.getByLabelText('Report period'), { target: { value: 'weekly' } });
  await screen.findByRole('table', { name: 'Downstairs (TCC 1) runtime and temperature' });
  expect(adminFetch).toHaveBeenLastCalledWith('/api/admin/thermostats/runtime-report?period=weekly&date=2026-11-03',
    { signal: expect.any(AbortSignal) });
  expect(screen.queryByRole('table', { name: 'Upstairs (TCC 2) runtime and temperature' })).toBeNull();
});
