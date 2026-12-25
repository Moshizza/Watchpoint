import { useMutation, useQueries, useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useDeviceReads, useOperation } from '@watchpoint/operation';
import { useCallback, useEffect, useRef, useState } from 'react';
import { alarmApi } from '../alarms/alarmApi.ts';
import { alarmKeys, useExpressionText } from '../alarms/queries.ts';
import {
  readTemplate,
  type DataSource,
  type SourceColumn,
  type TemplateDocument,
  type TemplateSummary,
} from './reportTypes.ts';

export function useTemplateSummaries() {
  const { api } = useOperation();
  return useQuery({
    queryKey: ['reports', 'templates'],
    queryFn: async () =>
      (await api.send<{ items: TemplateSummary[] }>('GET', '/api/v1/report-template-documents')).body.items,
  });
}

/** The template a new one is a copy of. */
export function useTemplateToCopy(key: string | undefined) {
  const { api } = useOperation();
  return useQuery({
    queryKey: ['reports', 'template', key],
    enabled: key !== undefined,
    retry: false,
    queryFn: () => readTemplate(api, key ?? ''),
  });
}

/** The catalogue of data sources; it changes only with the product. */
export function useDataSources() {
  const { api } = useOperation();
  return useQuery({
    queryKey: ['reports', 'sources'],
    staleTime: Infinity,
    queryFn: async () => (await api.send<{ items: DataSource[] }>('GET', '/api/v1/report-data-sources')).body.items,
  });
}

/** The names of sources, columns, arguments and options; the word itself when there is no text. */
export function useSourceText() {
  const t = useT('app');
  const or = useCallback(
    (key: string, fallback: string) => {
      const text = t(key);
      return text === key || text.startsWith('⟦') ? fallback : text;
    },
    [t],
  );
  return {
    source: (source: DataSource) => or(source.labelKey, source.key),
    column: (column: SourceColumn) => or(column.labelKey, column.name),
    argument: (name: string) => or(`config.reports.arguments.${name}`, name),
    option: (option: string) =>
      or(
        `config.reports.options.${option}`,
        or(`reports.columns.${option}`, or(`eventJournal.severity.${option}`, option)),
      ),
  };
}

/** The properties with numbers of the types of these devices that the history keeps, by name. */
export function useNumberProperties(devices: readonly string[]): { value: string; text: string }[] {
  const { api } = useOperation();
  const expression = useExpressionText();
  const reads = useDeviceReads(devices);
  const types = new Map(
    [...reads.values()].flatMap(({ data }) => {
      const type = data && { id: data.type.id, version: String(data.type.version) };
      return type ? [[`${type.id}@${type.version}`, type] as const] : [];
    }),
  );
  const definitions = useQueries({
    queries: [...types.values()].map((type) => ({
      queryKey: alarmKeys.type(type.id, type.version),
      queryFn: () => alarmApi(api).typeDefinition(type),
      staleTime: Infinity,
    })),
  });
  const paths = new Set(
    definitions.flatMap(({ data }) =>
      Object.entries(data?.properties ?? {})
        .filter(([, p]) => (p.valueType === 'integer' || p.valueType === 'decimal') && p.history?.mode !== 'none')
        .map(([path]) => path),
    ),
  );
  return [...paths]
    .map((path) => {
      const at = path.lastIndexOf('.');
      const key = `types:capabilities.${path.slice(0, at)}.properties.${path.slice(at + 1)}.name`;
      const text = expression(key);
      return { value: path, text: text === key || text.startsWith('⟦') || text.endsWith('.name') ? path : text };
    })
    .sort((a, b) => a.text.localeCompare(b.text));
}

export interface PreviewRequest {
  document: TemplateDocument;
  parameters: Record<string, unknown>;
}

/** How long the form is left alone before the preview is made again. */
export const previewDelay = 800;

/**
 * The preview of what is in the form (RPT §8.5): made again when the form was left alone for a moment, one at a time. What
 * was shown stays until there is something new.
 */
export function useLivePreview(request: PreviewRequest | undefined) {
  const { api } = useOperation();
  const [html, setHtml] = useState<string>();
  const preview = useMutation({
    onSuccess: setHtml,
    mutationFn: async (body: string) =>
      (
        await api.send<{ html: string }>('POST', '/api/v1/report-template-documents/preview', {
          body: JSON.parse(body) as unknown,
        })
      ).body.html,
  });
  const wanted = request === undefined ? undefined : JSON.stringify(request);
  const asked = useRef<string | undefined>(undefined);
  const { mutate, isPending } = preview;
  useEffect(() => {
    if (wanted === undefined || isPending || wanted === asked.current) {
      return undefined;
    }
    const timer = setTimeout(() => {
      asked.current = wanted;
      mutate(wanted);
    }, previewDelay);
    return () => {
      clearTimeout(timer);
    };
  }, [wanted, isPending, mutate]);
  return {
    html,
    error: preview.error,
    making: isPending || (wanted !== undefined && wanted !== preview.variables),
  };
}
