import { isRecord, pick, str, textOf, type Fields } from './document.ts';

/** What a click on an element does (spec SYN §7.3). */
export type Action =
  | { readonly kind: 'device'; readonly device: string; readonly open: 'panel' | 'page' }
  | { readonly kind: 'place'; readonly location: string }
  | { readonly kind: 'plan'; readonly plan: string }
  | {
      readonly kind: 'command';
      readonly device: string;
      readonly command: string;
      readonly arguments: Readonly<Record<string, unknown>>;
      /** The element's own words for the confirmation; the command and device are named besides them. */
      readonly confirm: string;
    };

/** `undefined` for an element that does nothing, also one whose target is not one this viewer opens. */
export function actionOf(e: Fields, culture: string): Action | undefined {
  const device = str(e.device);
  switch (e.type) {
    case 'device':
      // `video` shows the card until there is a video tile.
      return device === undefined
        ? undefined
        : { kind: 'device', device, open: e.onClick === 'page' ? 'page' : 'panel' };
    case 'zone': {
      const location = str(e.location);
      return location === undefined ? undefined : { kind: 'place', location };
    }
    case 'link': {
      const target = isRecord(e.target) ? (e.target as Readonly<Record<string, unknown>>) : {};
      const plan = str(target['synoptic']);
      const location = str(target['location']);
      return plan !== undefined
        ? { kind: 'plan', plan }
        : location === undefined
          ? undefined
          : { kind: 'place', location };
    }
    case 'commandButton': {
      const command = str(e.command);
      return device === undefined || command === undefined
        ? undefined
        : {
            kind: 'command',
            device,
            command,
            arguments: isRecord(e.arguments) ? (e.arguments as Readonly<Record<string, unknown>>) : {},
            confirm: pick(textOf(e.confirm), culture),
          };
    }
    default:
      return undefined;
  }
}
