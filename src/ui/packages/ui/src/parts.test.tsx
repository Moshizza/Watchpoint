import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { initI18n } from '@watchpoint/i18n';
import { useState } from 'react';
import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import {
  Button,
  Dialog,
  DurationInput,
  EntityPicker,
  Field,
  PriorityBadge,
  type PriorityBand,
  Select,
  TextInput,
} from './index.ts';

const words = { door: 'Door', places: 'Places', create: 'New', newPlace: 'New place' };

beforeAll(async () => {
  await initI18n({ culture: 'en' });
});

afterEach(cleanup);

describe('shared parts', () => {
  it('UIC-U-094 a field ties its label, hint and error to its control', () => {
    const { rerender } = render(
      <Field label="Name" hint="As on the door" required>
        <TextInput />
      </Field>,
    );
    const input = screen.getByRole('textbox', { name: /^Name/ });
    expect(input.getAttribute('aria-required')).toBe('true');
    expect(input.getAttribute('aria-invalid')).toBeNull();
    const described = () =>
      (input.getAttribute('aria-describedby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent);
    expect(described()).toEqual(['As on the door']);

    rerender(
      <Field label="Name" hint="As on the door" error="Too long" required>
        <TextInput />
      </Field>,
    );
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(described()).toEqual(['Too long', 'As on the door']);
  });

  it('UIC-U-094 parts of several controls in a field have one id once, and a name for each', () => {
    const { container } = render(
      <>
        <Field label="Time">
          <DurationInput value="PT1H" onChange={() => undefined} />
        </Field>
        <Field label="Place">
          <EntityPicker entities={[{ id: 'a', name: 'Hall', kind: 'location' }]} value="a" onChange={() => undefined} />
        </Field>
        <Field label="Kind">
          <Select>
            <option>{words.door}</option>
          </Select>
        </Field>
      </>,
    );
    const ids = [...container.querySelectorAll('[id]')].map((element) => element.id);
    expect(new Set(ids).size).toBe(ids.length);
    expect(screen.getByRole('group', { name: 'Time' })).toBeTruthy();
    expect(screen.getAllByRole('spinbutton').map((input) => input.getAttribute('aria-label'))).toEqual([
      'hour',
      'minute',
      'second',
    ]);
    expect(screen.getByRole('button', { name: 'Place Hall' })).toBeTruthy();
    expect(screen.getByRole('combobox', { name: 'Kind' })).toBeTruthy();
  });

  it.each([
    ['critical', 'Critical', 4],
    ['high', 'High', 3],
    ['medium', 'Medium', 2],
    ['low', 'Low', 1],
    ['info', 'Info', 0],
  ] satisfies [PriorityBand, string, number][])(
    'UIC-U-094 the priority %s has its word and %s bars',
    (band, word, full) => {
      render(<PriorityBadge band={band} />);
      const badge = screen.getByTestId('priority-badge');
      expect(badge.textContent).toBe(word);
      const bars = [...badge.querySelectorAll('[aria-hidden] > span')];
      expect(bars.filter((bar) => !bar.className.includes('opacity-30'))).toHaveLength(full);
    },
  );

  it('UIC-U-094 a closed dialog gives the focus back, or to the title of the page when its button is gone', async () => {
    function Page({ goes }: { goes: boolean }) {
      const [open, setOpen] = useState(false);
      return (
        <>
          <h1 data-page-title tabIndex={-1}>
            {words.places}
          </h1>
          {goes && open ? null : <Button onClick={() => setOpen(true)}>{words.create}</Button>}
          {open && (
            <Dialog title={words.newPlace} onClose={() => setOpen(false)}>
              <Field label="Name">
                <TextInput />
              </Field>
            </Dialog>
          )}
        </>
      );
    }
    const user = userEvent.setup();
    const { unmount } = render(<Page goes={false} />);
    await user.click(screen.getByRole('button', { name: 'New' }));
    expect(document.activeElement).toBe(screen.getByRole('textbox', { name: 'Name' }));
    await user.keyboard('{Escape}');
    await waitFor(() => expect(document.activeElement?.textContent).toBe('New'));
    unmount();

    render(<Page goes />);
    await user.click(screen.getByRole('button', { name: 'New' }));
    await user.keyboard('{Escape}');
    await waitFor(() => expect(document.activeElement?.textContent).toBe('Places'));
  });
});
