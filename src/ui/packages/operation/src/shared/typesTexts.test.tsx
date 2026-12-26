import { initI18n, useT } from '@watchpoint/i18n';
import { act, cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';

const bundle = { packages: { sim: { refused: 'Refused by the system' } } };

function Failure() {
  const t = useT('types');
  return <p data-testid="failure">{t('packages.sim.refused')}</p>;
}

describe('package texts', () => {
  afterEach(() => {
    cleanup();
    vi.useRealTimers();
  });

  it('UIC-U-073 a bundle that did not come is asked for again, and the page shows it', async () => {
    vi.useFakeTimers();
    const fetchTypesBundle = vi.fn<(culture: string) => Promise<object>>();
    fetchTypesBundle.mockRejectedValueOnce(new Error('503')).mockRejectedValueOnce(new Error('503'));
    fetchTypesBundle.mockResolvedValue(bundle);
    await initI18n({ culture: 'en', fetchTypesBundle });
    render(<Failure />);
    expect(screen.getByTestId('failure').textContent).not.toContain('Refused by the system');

    await act(() => vi.advanceTimersByTimeAsync(10_000));

    expect(screen.getByTestId('failure').textContent).toBe('Refused by the system');
    expect(fetchTypesBundle).toHaveBeenCalledTimes(3);
  });
});
