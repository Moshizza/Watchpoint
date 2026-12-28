import { useQueries, useQuery } from '@tanstack/react-query';
import { ExprTypes, type ExpressionEnvironment } from '@watchpoint/expressions';
import { useOperation, type TypeDefinition } from '@watchpoint/operation';
import { useMemo } from 'react';
import type { RuleScope } from '../alarms/alarmApi.ts';
import { alarmKeys, useAlarmApi, useScopeModel, useTypeSummaries, type ScopeModel } from '../alarms/queries.ts';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { objectQueryKey } from '../forms/useDraftObject.ts';
import {
  automationType,
  deviceTriggers,
  listAutomations,
  type AutomationDocument,
  type AutomationRecord,
  type Identity,
} from './automationTypes.ts';
import type { AutomationTemplate } from './templates.ts';

export const automationKeys = {
  documents: ['automations', 'documents'] as const,
  identities: ['automations', 'identities'] as const,
  templates: ['automations', 'templates'] as const,
};

export function useAutomationRecords() {
  const { api } = useOperation();
  return useQuery({ queryKey: automationKeys.documents, queryFn: () => listAutomations(api) });
}

/** The script users; none when the caller may not change automations. */
export function useIdentities() {
  const { api } = useOperation();
  return useQuery({
    queryKey: automationKeys.identities,
    queryFn: async () => (await api.send<Identity[]>('GET', '/api/v1/automations/identities')).body,
    retry: false,
  });
}

export function useTemplates(enabled: boolean) {
  const { api } = useOperation();
  return useQuery({
    queryKey: automationKeys.templates,
    queryFn: async () => (await api.send<AutomationTemplate[]>('GET', '/api/v1/automation-templates')).body,
    enabled,
    staleTime: Infinity,
  });
}

/** An automation of the list: published, or new in the active draft. */
export type ListedAutomation = Omit<AutomationRecord, 'version'>;

/** The automations as the active draft leaves them: with what it adds and what it changes. */
export function useListedAutomations() {
  const records = useAutomationRecords();
  const { api, draft, draftId } = useDrafts();
  const changed = (draft?.entries ?? []).filter(
    (entry) => entry.ref.type === automationType && entry.operation !== 'delete',
  );
  const documents = useQueries({
    queries: changed.map((entry) => ({
      queryKey: [...objectQueryKey(draftId, automationType, entry.ref.id), 'listed', entry.updatedAt] as const,
      queryFn: async () => (await api.getObject(draft?.id ?? '', entry.ref)).document?.content ?? null,
    })),
  });
  const inDraft = new Map(
    changed.flatMap((entry, at) => {
      const content = documents[at]?.data;
      return typeof content === 'object' && content !== null
        ? [[entry.ref.id, content as AutomationDocument] as const]
        : [];
    }),
  );
  const published = records.data ?? [];
  const list: ListedAutomation[] = [
    ...published.map((record) => ({
      id: record.id,
      canRun: record.canRun,
      document: inDraft.get(record.id) ?? record.document,
    })),
    ...[...inDraft]
      .filter(([id]) => !published.some((record) => record.id === id))
      .map(([id, document]) => ({ id, canRun: true, document })),
  ];
  return { list, error: records.error };
}

/** A command as the device types declare it. */
export interface CommandInfo {
  path: string;
  properties: Record<string, Record<string, unknown>>;
  required: string[];
}

/** The commands the device types declare, by path; of several with the same path the first. */
export function useCommands(): CommandInfo[] {
  const alarms = useAlarmApi();
  const summaries = useTypeSummaries().data ?? [];
  const definitions = useQueries({
    queries: summaries.map((summary) => ({
      queryKey: alarmKeys.type(summary.ref.id, summary.ref.version),
      queryFn: () => alarms.typeDefinition(summary.ref),
      staleTime: Infinity,
    })),
  });
  const loaded = definitions.map((query) => query.data);
  const key = loaded.map((definition) => definition?.ref.id ?? '').join();
  return useMemo(() => {
    const commands = new Map<string, CommandInfo>();
    for (const definition of loaded) {
      for (const [path, command] of Object.entries(
        (definition as (TypeDefinition & { commands?: Record<string, { parameters?: unknown }> }) | undefined)
          ?.commands ?? {},
      )) {
        if (!commands.has(path)) {
          const schema = (command.parameters ?? {}) as Partial<CommandInfo>;
          commands.set(path, { path, properties: schema.properties ?? {}, required: schema.required ?? [] });
        }
      }
    }
    return [...commands.values()].sort((a, b) => a.path.localeCompare(b.path));
    // `key` stands for the loaded definitions.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
}

const kindOf = (document: AutomationDocument): string => {
  const trigger = document['trigger'] as { kind?: unknown } | undefined;
  return typeof trigger?.kind === 'string' ? trigger.kind : '';
};

/** What the expressions of an automation can name (AUT §4.1): `trigger`, `vars`, `steps`, and `device` with some triggers. */
export function useAutomationModel(document: AutomationDocument): {
  env: ExpressionEnvironment;
  events: string[];
  payloadOf(event: string): string[];
  fieldOf: ScopeModel['fieldOf'];
} {
  const kind = kindOf(document);
  const hasDevice = deviceTriggers.includes(kind);
  const scope = (document['trigger'] as { scope?: RuleScope } | undefined)?.scope ?? {};
  const model = useScopeModel(scope);
  const env = useMemo<ExpressionEnvironment>(
    () => ({
      deviceTypes: hasDevice ? model.types : [],
      variables: { trigger: ExprTypes.object, vars: ExprTypes.object, steps: ExprTypes.object },
      ...(hasDevice ? {} : { unavailable: ['device'] }),
    }),
    [hasDevice, model.types],
  );
  return { env, events: model.events, payloadOf: model.payloadOf, fieldOf: model.fieldOf };
}
