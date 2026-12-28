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
    }
  | {
      readonly kind: 'group';
      readonly group: Group;
      readonly command: string;
      readonly arguments: Readonly<Record<string, unknown>>;
      readonly confirm: string;
    }
  | {
      readonly kind: 'automation';
      readonly automation: string;
      readonly parameters: Readonly<Record<string, unknown>>;
    }
  /** An address outside; opened only when the server lists it. */
  | { readonly kind: 'web'; readonly url: string };

/** The devices a group button commands: of these types, in this place and under it, with this tag. */
export interface Group {
  readonly location: string | undefined;
  readonly types: readonly string[];
  readonly tags: readonly string[];
}

const words = (value: unknown) => (Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : []);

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
      const url = str(target['url']);
      return plan !== undefined
        ? { kind: 'plan', plan }
        : location !== undefined
          ? { kind: 'place', location }
          : url === undefined
            ? undefined
            : { kind: 'web', url };
    }
    case 'automationButton': {
      const automation = str(e.automation);
      return automation === undefined
        ? undefined
        : {
            kind: 'automation',
            automation,
            parameters: isRecord(e.parameters) ? (e.parameters as Readonly<Record<string, unknown>>) : {},
          };
    }
    case 'commandButton': {
      const command = str(e.command);
      if (command === undefined) {
        return undefined;
      }
      const args = isRecord(e.arguments) ? (e.arguments as Readonly<Record<string, unknown>>) : {};
      const confirm = pick(textOf(e.confirm), culture);
      if (device !== undefined) {
        return { kind: 'command', device, command, arguments: args, confirm };
      }
      const group = isRecord(e.group) ? (e.group as Readonly<Record<string, unknown>>) : {};
      const types = words(group['types']);
      return types.length === 0
        ? undefined
        : {
            kind: 'group',
            group: { location: str(group['location']), types, tags: words(group['tags']) },
            command,
            arguments: args,
            confirm,
          };
    }
    default:
      return undefined;
  }
}
