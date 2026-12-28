import type { ArrangeAction } from './useArrange.ts';

/** What a key does with Ctrl (or Cmd) in the drawing. */
export type EditorCommand = ArrangeAction | 'undo' | 'redo' | 'save' | 'all';

/** The keys with Ctrl, all of them on every keyboard; the order goes by arrows, as brackets need AltGr on many. */
const commands: ReadonlyMap<string, EditorCommand> = new Map([
  ['z', 'undo'],
  ['Shift+z', 'redo'],
  ['y', 'redo'],
  ['s', 'save'],
  ['a', 'all'],
  ['c', 'copy'],
  ['x', 'cut'],
  ['v', 'paste'],
  ['d', 'duplicate'],
  ['g', 'group'],
  ['Shift+g', 'ungroup'],
  ['l', 'lock'],
  ['Shift+l', 'unlock'],
  ['ArrowUp', 'forward'],
  ['Shift+ArrowUp', 'front'],
  ['ArrowDown', 'backward'],
  ['Shift+ArrowDown', 'back'],
]);

/**
 * The key as the editor names it: a Latin letter as typed, wherever it is on the keyboard. A key that types a letter or
 * digit of another script (Arabic, Cyrillic, Greek) is the one at its place on a Latin keyboard.
 */
export function keyOf(event: Pick<KeyboardEvent, 'key' | 'code'>): string {
  const place = /^(?:Key|Digit)(.)$/.exec(event.code)?.[1];
  const foreign = /[\p{L}\p{Nd}]/u.test(event.key) && !/[\p{Script=Latin}0-9]/u.test(event.key);
  if (foreign && place !== undefined) {
    return place.toLowerCase();
  }
  return event.key.length === 1 ? event.key.toLowerCase() : event.key;
}

export function commandOf(
  event: Pick<KeyboardEvent, 'key' | 'code' | 'ctrlKey' | 'metaKey' | 'shiftKey' | 'altKey'>,
): EditorCommand | undefined {
  // AltGr is Ctrl and Alt together: it types a sign.
  return (event.ctrlKey || event.metaKey) && !event.altKey
    ? commands.get(`${event.shiftKey ? 'Shift+' : ''}${keyOf(event)}`)
    : undefined;
}
