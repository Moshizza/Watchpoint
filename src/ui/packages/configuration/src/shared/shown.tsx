import { useCulture, useT } from '@watchpoint/i18n';
import { areaNames, priorityColours, skinLabel, skinNames, standardSkin, stateColours } from '@watchpoint/ui';
import type { ReactNode } from 'react';
import { useColourName } from '../registry/OwnColours.tsx';
import type { ObjectNames } from './configApi.ts';
import { pointerSegments } from './problems.ts';

/** The members of the documents by the name their editor gives them (translation keys, namespace `app`). */
const members: Readonly<Record<string, string>> = {
  name: 'config.registry.columns.name',
  key: 'config.registry.tags.key',
  type: 'config.registry.columns.type',
  kind: 'config.registry.links.kind',
  parentId: 'config.registry.tableColumns.parentId',
  serverId: 'config.registry.columns.server',
  locationId: 'config.registry.columns.location',
  tags: 'config.registry.columns.tags',
  enabled: 'config.registry.columns.enabled',
  maintenance: 'config.registry.columns.maintenance',
  attributes: 'config.registry.device.attributes',
  customFields: 'config.registry.device.customFields',
  geometry: 'config.registry.device.geometry',
  latitude: 'config.registry.device.latitude',
  longitude: 'config.registry.device.longitude',
  azimuth: 'config.registry.device.azimuth',
  fieldOfView: 'config.registry.device.fieldOfView',
  range: 'config.registry.device.range',
  timeZone: 'config.registry.locations.timeZone',
  address: 'config.registry.locations.address',
  appearance: 'config.sections.appearance',
  skin: 'config.appearance.skin',
  familyId: 'config.registry.tags.family',
  color: 'config.registry.tags.colour',
  target: 'config.registry.customFields.target',
  required: 'config.registry.customFields.required',
  descriptionKeyOrText: 'config.alarms.general.description',
  description: 'config.users.groups.description',
  priority: 'config.alarms.general.priority',
  activeCalendar: 'config.alarms.general.activeCalendar',
  activeCalendarInverted: 'config.alarms.general.activeCalendarInverted',
  evaluateInMaintenance: 'config.alarms.general.evaluateInMaintenance',
  scope: 'config.alarms.sections.scope',
  trigger: 'config.alarms.sections.trigger',
  condition: 'config.alarms.trigger.condition',
  lifecycle: 'config.alarms.sections.lifecycle',
  escalation: 'config.alarms.sections.escalation',
  actions: 'config.alarms.sections.actions',
  audience: 'config.alarms.sections.audience',
  acknowledgeRequired: 'config.alarms.lifecycle.acknowledgeRequired',
  reportRequired: 'config.alarms.lifecycle.reportRequired',
  autoCloseWhenResolvedAndAcknowledged: 'config.alarms.lifecycle.autoCloseWhenResolvedAndAcknowledged',
  allowCloseWhileActive: 'config.alarms.lifecycle.allowCloseWhileActive',
  startDelay: 'config.alarms.lifecycle.startDelay',
  endDelay: 'config.alarms.lifecycle.endDelay',
  procedure: 'config.alarms.procedure',
  rule: 'config.alarms.types.rule',
  appliesTo: 'config.alarms.overrides.appliesTo',
  steps: 'config.alarms.procedures.steps',
  package: 'config.integrations.connections.package',
  settings: 'config.integrations.settings.title',
  hostMode: 'config.integrations.placement.hostMode',
  autoImport: 'config.integrations.placement.autoImport',
  describeInterval: 'config.integrations.placement.describeInterval',
  login: 'config.users.identity.login',
  displayName: 'config.users.identity.displayName',
  email: 'config.users.identity.email',
  phone: 'config.users.identity.phone',
  language: 'config.users.identity.language',
  validFrom: 'config.users.identity.validFrom',
  validUntil: 'config.users.identity.validUntil',
  mfa: 'config.users.security.mfa',
  members: 'config.users.groups.members',
  managers: 'config.users.groups.managers',
  parameters: 'config.reports.parameters',
  blocks: 'config.reports.content',
};

/** Members that have another name in the editor of one type. */
const membersOf: Readonly<Record<string, Readonly<Record<string, string>>>> = {
  'registry.location': { parentId: 'config.registry.locations.parent' },
  'registry.customField': { valueType: 'config.registry.links.kind', options: 'config.registry.customFields.options' },
  'registry.site': {
    colours: 'config.appearance.colours.label',
    dark: 'userMenu.themes.dark',
    light: 'userMenu.themes.light',
    ...Object.fromEntries(areaNames.map((area) => [area, `config.appearance.colours.areas.${area}`])),
  },
  'integrations.connection': { locationId: 'config.integrations.placement.location' },
};

/** What a person reads of the changes of an object, in place of JSON pointers and ids. */
export interface Shown {
  /** The name of an object, or undefined when it is not known to the reader. */
  name(id: string): string | undefined;
  /** The label of a field, e.g. `Name › fr`; the pointer itself when its editor has none. */
  field(path: string, type?: string): string;
  /** The value of a field: the names of objects for their ids, and of the look as its page writes it; else JSON. */
  value(value: unknown, path: string): ReactNode;
}

/** Shows fields and values of configuration documents with the names the server sent along (CFG §7.5). */
export function useShown(names: ObjectNames = {}): Shown {
  const t = useT('app');
  const colourName = useColourName();
  const { culture } = useCulture();
  const name = (id: string) => {
    const found = Object.hasOwn(names, id) ? names[id] : undefined;
    return found === undefined
      ? undefined
      : found.deleted
        ? t('config.audit.deletedObject', { name: found.name })
        : found.name;
  };
  const isObject = (value: unknown): value is string => typeof value === 'string' && name(value) !== undefined;
  return {
    name,
    field(path, type = '') {
      const own = membersOf[type] ?? {};
      const label = (segment: string) => {
        const key = Object.hasOwn(own, segment)
          ? own[segment]
          : Object.hasOwn(members, segment)
            ? members[segment]
            : undefined;
        return key !== undefined
          ? t(key)
          : [...stateColours, ...priorityColours].includes(segment)
            ? colourName(segment)
            : undefined;
      };
      const [first, ...rest] = pointerSegments(path);
      const start = first === undefined ? undefined : label(first);
      if (start === undefined) {
        return path;
      }
      // The keys of attributes, custom fields and settings are the person's own or the package's, not members.
      const free = first === 'attributes' || first === 'customFields' || first === 'settings';
      return [
        start,
        ...rest
          .filter((segment) => segment !== 'default' && segment !== 'translations')
          .map((segment) =>
            /^\d+$/.test(segment)
              ? String(Number(segment) + 1)
              : (name(segment) ?? (free ? segment : (label(segment) ?? segment))),
          ),
      ].join(' › ');
    },
    value(value, path) {
      // Without a name it is the standard look; a name this version does not know stays as it is written.
      const skin = path === '/appearance/skin' ? skinNames.find((one) => one === (value ?? standardSkin)) : undefined;
      if (skin !== undefined) {
        return skinLabel(skin, culture);
      }
      if (isObject(value)) {
        return <bdi>{name(value)}</bdi>;
      }
      if (Array.isArray(value) && value.length > 0 && value.every(isObject)) {
        return <bdi>{value.map(name).join(', ')}</bdi>;
      }
      return (
        <code dir="ltr" className="break-all">
          {value === undefined || value === null
            ? '—'
            : JSON.stringify(value, (_, part: unknown) => (isObject(part) ? name(part) : part))}
        </code>
      );
    },
  };
}
