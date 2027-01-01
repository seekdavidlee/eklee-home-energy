// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { Integrations } from './Integrations';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

test('rejects simultaneous replacement and removal of the provider secret', async () => {
  const fetchMock = vi.fn((url: string) => Promise.resolve(Response.json(url.endsWith('/settings')
    ? { timeZone: 'UTC', providerSecretConfigured: true }
    : [])));
  vi.stubGlobal('fetch', fetchMock);
  render(<Integrations csrfToken="test-csrf" />);

  fireEvent.change(await screen.findByLabelText('Replace provider secret'), { target: { value: 'replacement' } });
  fireEvent.click(screen.getByRole('checkbox', { name: 'Remove the stored provider secret' }));
  fireEvent.click(screen.getByRole('button', { name: 'Save settings' }));

  expect(screen.getByRole('alert').textContent).toBe('Choose either a replacement secret or removal, not both.');
  expect(fetchMock).toHaveBeenCalledTimes(2);
});
