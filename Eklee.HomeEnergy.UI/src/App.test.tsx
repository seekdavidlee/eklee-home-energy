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
