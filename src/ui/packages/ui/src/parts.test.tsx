import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { initI18n } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import {
  Button,
  CopyText,
  Dialog,
  DurationInput,
  EntityPicker,
  Field,
  Popover,
  PriorityBadge,
  type PriorityBand,
  Select,
  TextInput,
} from './index.ts';

const words = { door: 'Door', places: 'Places', create: 'New', newPlace: 'New place', name: 'Name' };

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

  it('UIC-U-119 a dialog with only its cross has the focus itself, and Escape stays with a part that uses it', async () => {
    const closed = vi.fn();
    const user = userEvent.setup();
    const { rerender } = render(<Dialog title={words.newPlace} onClose={closed} />);
    expect(document.activeElement).toBe(screen.getByRole('dialog'));
    rerender(
      <Dialog title={words.newPlace} onClose={closed}>
        <TextInput aria-label={words.places} data-own-escape />
        <TextInput aria-label={words.create} />
      </Dialog>,
    );
    await user.click(screen.getByLabelText(words.places));
    await user.keyboard('{Escape}');
    expect(closed).not.toHaveBeenCalled();
    await user.click(screen.getByLabelText(words.create));
    await user.keyboard('{Escape}');
    expect(closed).toHaveBeenCalledTimes(1);
  });

  it.each(['there', 'disabled', 'gone'] as const)(
    'UIC-U-094 a dialog opened from a popover gives the focus back: the button is %s',
    async (fate) => {
      function Page() {
        const [open, setOpen] = useState(false);
        const [done, setDone] = useState(false);
        return (
          <Popover label="More" trigger={<Button>{words.places}</Button>}>
            {done && fate === 'gone' ? null : (
              <Button disabled={done && fate === 'disabled'} onClick={() => setOpen(true)}>
                {words.create}
              </Button>
            )}
            {open && (
              <Dialog
                title={words.newPlace}
                onClose={() => {
                  setDone(true);
                  setOpen(false);
                }}
              >
                <TextInput aria-label={words.name} />
              </Dialog>
            )}
          </Popover>
        );
      }
      const user = userEvent.setup();
      render(<Page />);
      await user.click(screen.getByRole('button', { name: 'Places' }));
      const popover = screen.getByRole('dialog', { name: 'More' });
      await user.click(screen.getByRole('button', { name: 'New' }));
      await user.keyboard('{Escape}');
      await waitFor(() =>
        expect(document.activeElement).toBe(fate === 'there' ? screen.getByRole('button', { name: 'New' }) : popover),
      );
    },
  );

  it('UIC-U-094 a button that is busy keeps the focus and does nothing, nor does it send its form', async () => {
    const sent = vi.fn((event: FormEvent) => event.preventDefault());
    const clicked = vi.fn();
    const form = (busy: boolean) => (
      <form onSubmit={sent}>
        <TextInput aria-label={words.name} />
        <Button type="submit" busy={busy} onClick={clicked}>
          {words.create}
        </Button>
      </form>
    );
    const user = userEvent.setup();
    const { rerender } = render(form(false));
    const button = screen.getByRole('button', { name: 'New' });
    await user.click(button);
    expect(sent).toHaveBeenCalledTimes(1);

    rerender(form(true));
    expect(document.activeElement).toBe(button);
    expect(button.getAttribute('aria-disabled')).toBe('true');
    await user.click(button);
    await user.keyboard('{Enter}');
    await user.type(screen.getByRole('textbox', { name: 'Name' }), 'a{Enter}');
    expect(sent).toHaveBeenCalledTimes(1);
    expect(clicked).toHaveBeenCalledTimes(1);

    rerender(form(false));
    await user.click(button);
    expect(sent).toHaveBeenCalledTimes(2);
  });

  it('UIC-U-096 a text is copied with its button; where the browser does not allow it, it is selected and that is said', async () => {
    const user = userEvent.setup();
    const secret = 'AB-12';
    const other = 'CD-34';
    const clipboard = (value: unknown) => Object.defineProperty(navigator, 'clipboard', { value, configurable: true });
    const writeText = vi.fn(() => Promise.resolve());
    clipboard({ writeText });
    const { rerender } = render(<CopyText text={secret} />);
    await user.click(screen.getByRole('button', { name: 'Copy' }));
    expect(writeText).toHaveBeenCalledWith(secret);
    expect(await screen.findByRole('button', { name: 'Copied' })).toBeTruthy();

    // A page without HTTPS has no clipboard; another browser has one and refuses.
    for (const broken of [undefined, { writeText: () => Promise.reject(new Error('no')) }]) {
      clipboard(broken);
      // Another text is not copied yet.
      rerender(<CopyText key={String(broken)} text={other} />);
      window.getSelection()?.removeAllRanges();
      await user.click(screen.getByRole('button', { name: 'Copy' }));
      await screen.findByText(/The text is selected/);
      expect(window.getSelection()?.toString()).toBe(other);
      expect(screen.queryByRole('button', { name: 'Copied' })).toBeNull();
    }
  });
});
