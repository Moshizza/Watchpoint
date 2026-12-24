import { act, fireEvent, render, screen } from '@testing-library/react';
import { initI18n } from '@watchpoint/i18n';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Procedure, ProcedureAnswers } from './procedure.ts';
import { ProcedureRunner } from './ProcedureRunner.tsx';

const procedure: Procedure = {
  id: 'p1',
  name: 'Door procedure',
  version: 1,
  steps: [{ id: 'pause', kind: 'wait', label: 'Wait', mandatory: false, parameters: { duration: 'PT1S' } }],
};

/** The parent: a new `onAnswer` in every render, as the alarm details have. */
function runner(answered: (value: string) => void, answers: ProcedureAnswers = {}) {
  return (
    <ProcedureRunner
      procedure={procedure}
      answers={answers}
      alarmDevice={null}
      onAnswer={(_step, value) => answered(value)}
    />
  );
}

describe('wait step of a procedure', () => {
  beforeEach(async () => {
    await initI18n({ culture: 'en', fetchTypesBundle: () => Promise.resolve({}) });
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('UIO-U-115 a parent that renders all the time does not hold up the wait', () => {
    const answered = vi.fn();
    const view = render(runner(answered));
    fireEvent.click(screen.getByTestId('step-wait-start'));

    // Every 100 ms: more often than the timer ticks.
    for (let i = 0; i < 15; i++) {
      act(() => {
        vi.advanceTimersByTime(100);
      });
      view.rerender(runner(answered));
    }

    expect(answered.mock.calls).toEqual([['waited']]);
  });

  it('UIO-U-115 an answer that was not saved is sent again by the user, not by the timer', () => {
    const answered = vi.fn();
    const view = render(runner(answered));
    fireEvent.click(screen.getByTestId('step-wait-start'));
    act(() => {
      vi.advanceTimersByTime(1000);
    });
    view.rerender(runner(answered, { pause: { value: 'waited' } }));
    // Refused: the parent takes the answer back.
    view.rerender(runner(answered));
    act(() => {
      vi.advanceTimersByTime(5000);
    });
    expect(answered).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByTestId('step-done'));
    expect(answered).toHaveBeenCalledTimes(2);
  });
});
