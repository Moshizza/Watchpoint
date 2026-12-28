import { describe, expect, it } from 'vitest';
import { commandOf, keyOf } from './keys.ts';

const press = (key: string, code: string, more: object = {}) => ({
  key,
  code,
  ctrlKey: true,
  metaKey: false,
  shiftKey: false,
  altKey: false,
  ...more,
});

describe('the keys of the editor', () => {
  it('SYN-U-271 on a keyboard without Latin letters the key at the place of the letter does it', () => {
    // Arabic, Russian and Greek: what the key types, and where it is.
    expect(commandOf(press('ؤ', 'KeyC'))).toBe('copy');
    expect(commandOf(press('ئ', 'KeyZ'))).toBe('undo');
    expect(commandOf(press('ئ', 'KeyZ', { shiftKey: true }))).toBe('redo');
    expect(commandOf(press('м', 'KeyV'))).toBe('paste');
    expect(commandOf(press('σ', 'KeyS'))).toBe('save');
    expect(commandOf(press('ل', 'KeyG', { shiftKey: true }))).toBe('ungroup');
    // One key of an Arabic keyboard types two letters.
    expect(keyOf({ key: 'لا', code: 'KeyB' })).toBe('b');
    expect(keyOf({ key: '٠', code: 'Digit0' })).toBe('0');
  });

  it('SYN-U-272 a Latin letter counts as typed, wherever its key is', () => {
    // French and German: A and Q, Z and W, Y and Z have changed places.
    expect(commandOf(press('a', 'KeyQ'))).toBe('all');
    expect(commandOf(press('q', 'KeyA'))).toBeUndefined();
    expect(commandOf(press('z', 'KeyW'))).toBe('undo');
    expect(commandOf(press('z', 'KeyY'))).toBe('undo');
    // Caps Lock changes nothing.
    expect(commandOf(press('C', 'KeyC'))).toBe('copy');
    expect(commandOf(press('é', 'Digit2'))).toBeUndefined();
    expect(commandOf(press('c', 'KeyC', { ctrlKey: false }))).toBeUndefined();
    expect(commandOf(press('c', 'KeyC', { ctrlKey: false, metaKey: true }))).toBe('copy');
    // AltGr, which types a sign of its own on many keyboards.
    expect(commandOf(press('z', 'KeyZ', { altKey: true }))).toBeUndefined();
    // The order goes by keys that every keyboard has.
    expect(commandOf(press('ArrowUp', 'ArrowUp'))).toBe('forward');
    expect(commandOf(press('ArrowDown', 'ArrowDown', { shiftKey: true }))).toBe('back');
  });
});
