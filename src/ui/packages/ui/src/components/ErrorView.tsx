import { useT } from '@watchpoint/i18n';
import { cn } from '../utils.ts';
import { CopyText } from './CopyText.tsx';
import { Message } from './Panels.tsx';

export interface ErrorViewProps {
  title?: string;
  message?: string;
  traceId?: string;
  fieldErrors?: Record<string, string>;
  className?: string;
}

export function ErrorView({ title, message, traceId, fieldErrors, className }: ErrorViewProps) {
  const t = useT('app');
  const displayTitle = title ?? t('error.generic');

  const fields = Object.entries(fieldErrors ?? {});

  return (
    <Message tone="error" title={displayTitle} testId="error-view" className={cn(className)}>
      {message && <p>{message}</p>}
      {fields.length > 0 && (
        <ul className="list-disc space-y-1 ps-4">
          {fields.map(([field, err]) => (
            <li key={field}>
              <strong>{field}:</strong> {err}
            </li>
          ))}
        </ul>
      )}
      {traceId && (
        <div className="mt-1 text-xs">
          <CopyText
            text={traceId}
            label={t('error.copyTraceId')}
            before={`${t('error.traceId')}: `}
            size="sm"
            testId="error-trace"
          />
        </div>
      )}
    </Message>
  );
}
