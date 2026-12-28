import { act, fireEvent, render, screen } from '@testing-library/react';
import { initI18n } from '@watchpoint/i18n';
import { beforeAll, describe, expect, it } from 'vitest';
import { fakeMonaco } from '../test-support/alarms.tsx';
import { CelEditor, MonacoContext } from './CelEditor.tsx';

const env = { deviceTypes: [] };

beforeAll(async () => {
  await initI18n({ culture: 'en' });
});

describe('the text of the expression editor', () => {
  const open = async () => {
    const monaco = fakeMonaco();
    const said: string[] = [];
    const page = (value: string) => (
      <MonacoContext.Provider value={monaco.load}>
        <CelEditor label="Condition" value={value} env={env} expected="any" onChange={(next) => said.push(next)} />
      </MonacoContext.Provider>
    );
    const { rerender } = render(page(''));
    await act(async () => {
      await monaco.load();
    });
    const field = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'Condition' });
    return {
      field,
      said,
      type: (text: string) => fireEvent.input(field, { target: { value: text } }),
      /** The form around it draws again, with this value. */
      drawn: (value: string) => {
        rerender(page(value));
      },
    };
  };

  it('UIF-U-217 keeps what is typed faster than the form around it is drawn', async () => {
    const { field, said, type, drawn } = await open();
    type('d');
    type('de');
    type('dev');
    // The form is two letters behind.
    drawn('d');
    expect(field.value).toBe('dev');
    drawn('dev');
    expect(field.value).toBe('dev');
    expect(said).toEqual(['d', 'de', 'dev']);
    // Taken back before the form knew of it: the form is told.
    type('devi');
    type('dev');
    expect(said.slice(3)).toEqual(['devi', 'dev']);
    drawn('devi');
    expect(field.value).toBe('dev');
  });

  it('UIF-U-218 takes a value that comes from outside, also one that was typed before, and does not report it', async () => {
    const { field, said, type, drawn } = await open();
    type('a');
    type('ab');
    drawn('ab');
    drawn('a');
    expect(field.value).toBe('a');
    type('ax');
    drawn('other');
    expect(field.value).toBe('other');
    expect(said).toEqual(['a', 'ab', 'ax']);
  });
});
