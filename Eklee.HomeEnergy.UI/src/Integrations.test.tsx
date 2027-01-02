// @vitest-environment jsdom

import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { Integrations } from './Integrations';

afterEach(() => {
  cleanup();
});

test('shows key management without loading or displaying deployment settings', async () => {
  const fetchMock = vi.fn(() => Promise.resolve(Response.json([])));
  render(<Integrations adminFetch={fetchMock} />);

  expect(await screen.findByRole('button', { name: 'Generate key' })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Deployment settings' })).toBeNull();
  expect(screen.queryByLabelText('Time zone')).toBeNull();
  expect(screen.queryByLabelText(/provider secret/i)).toBeNull();
  expect(fetchMock).toHaveBeenCalledExactlyOnceWith('/api/admin/integration-keys', { signal: expect.any(AbortSignal) });
});
