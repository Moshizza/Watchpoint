import {
  compile,
  describe,
  formatDuration,
  parseXmlDuration,
  type ExpressionEnvironment,
  type TFunction,
} from '@watchpoint/expressions';
import { formatDuration as inWords } from '@watchpoint/i18n';
import type { RuleScope, RuleTrigger } from './alarmApi.ts';

/** A wire duration (`PT10S`) as a person writes it (`10 s`); the text itself when it does not parse. */
export function durationText(iso: string | null | undefined, culture: string): string {
  if (iso === null || iso === undefined || iso === '') {
    return '';
  }
  const ticks = parseXmlDuration(iso);
  return ticks === undefined ? iso : inWords(formatDuration(ticks), culture);
}

/** The translated name of an event kind (`doorPosition.forced` → "Forced"), the kind itself without a text. */
export function eventKindText(t: TFunction, kind: string): string {
  if (kind.startsWith('sysevent:')) {
    return kind.slice('sysevent:'.length);
  }
  const [capability, event] = kind.split('.');
  if (capability === undefined || event === undefined) {
    return kind;
  }
  const key = `types:capabilities.${capability}.events.${event}.name`;
  const text = t(key);
  return text === '' || text === key || text.startsWith('⟦') || text === key.slice('types:'.length) ? kind : text;
}

/** A condition in words (EXP `describe`) when it compiles, else its source. */
export function conditionText(source: string, env: ExpressionEnvironment, t: TFunction): string {
  const compiled = compile(source, env, 'bool');
  return compiled.expression === undefined ? source : describe(compiled.expression, t);
}

/**
 * The translated sentence of a trigger (UIF-U-071): "When Door position is Held open", "On Forced", "Connectivity
 * Offline", "3 × Denied within 5m", "Sequence of 2 events within 1m".
 */
export function triggerSummary(
  trigger: RuleTrigger,
  env: ExpressionEnvironment,
  t: TFunction,
  app: (key: string, args?: Record<string, unknown>) => string,
  culture: string,
): string {
  const kinds = (list: readonly string[]) => list.map((kind) => eventKindText(t, kind)).join(', ');
  switch (trigger.type) {
    case 'state':
      return app('config.alarms.summary.state', { condition: conditionText(trigger.condition, env, t) });
    case 'event':
      return app('config.alarms.summary.event', { kinds: kinds(trigger.kinds) });
    case 'health':
      return app('config.alarms.summary.health', {
        states: trigger.connectivity.map((state) => app(`config.alarms.connectivity.${state}`)).join(', '),
        faults: trigger.anyFaults.length,
      });
    case 'count':
      return app('config.alarms.summary.count', {
        count: trigger.count,
        kinds: kinds(trigger.kinds),
        within: durationText(trigger.within, culture),
      });
    case 'sequence':
      return app('config.alarms.summary.sequence', {
        steps: trigger.steps.length,
        within: durationText(trigger.within, culture),
      });
  }
}

/** The translated scope summary: each set member as "Types: Door", "Tags (any): VIP", "12 devices"… */
export function scopeSummary(
  scope: RuleScope,
  names: {
    type(id: string): string;
    category(id: string): string;
    location(id: string): string;
    tag(id: string): string;
  },
  app: (key: string, args?: Record<string, unknown>) => string,
): string {
  const parts: string[] = [];
  const list = (values: readonly string[] | null | undefined, name: (id: string) => string) =>
    (values ?? []).map(name).join(', ');
  if (scope.system === true) {
    parts.push(app('config.alarms.scope.systemEvents'));
  }
  if (scope.devices != null) {
    parts.push(app('config.alarms.scope.devicesCount', { count: scope.devices.length }));
  }
  if (scope.types != null) {
    parts.push(app('config.alarms.scope.typesList', { list: list(scope.types, names.type) }));
  }
  if (scope.categories != null) {
    parts.push(app('config.alarms.scope.categoriesList', { list: list(scope.categories, names.category) }));
  }
  if (scope.locationsSubtree != null) {
    parts.push(app('config.alarms.scope.locationsList', { list: list(scope.locationsSubtree, names.location) }));
  }
  if (scope.tagsAll != null) {
    parts.push(app('config.alarms.scope.tagsAllList', { list: list(scope.tagsAll, names.tag) }));
  }
  if (scope.tagsAny != null) {
    parts.push(app('config.alarms.scope.tagsAnyList', { list: list(scope.tagsAny, names.tag) }));
  }
  if (scope.tagsExclude != null) {
    parts.push(app('config.alarms.scope.tagsExcludeList', { list: list(scope.tagsExclude, names.tag) }));
  }
  return parts.length === 0 ? app('config.alarms.scope.empty') : parts.join(' · ');
}
