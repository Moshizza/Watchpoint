import { useT } from '@watchpoint/i18n';
import { Check, Copy } from 'lucide-react';
import { useState } from 'react';
import { cn } from '../utils.ts';
import { Button } from './Button.tsx';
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
  const [copied, setCopied] = useState(false);

  const displayTitle = title ?? t('error.generic');

  const copyTraceId = () => {
    if (traceId && typeof navigator !== 'undefined' && navigator.clipboard) {
      void navigator.clipboard.writeText(traceId);
      setCopied(true);
      setTimeout(() => setCopied(false), 2000);
    }
  };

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
        <div className="mt-1 flex flex-wrap items-center justify-between gap-2 text-xs">
          <span className="min-w-0 truncate font-mono">
            {t('error.traceId')}: {traceId}
          </span>
          <Button
            size="sm"
            onClick={copyTraceId}
            icon={copied ? <Check aria-hidden="true" /> : <Copy aria-hidden="true" />}
          >
            {copied ? t('error.copied') : t('error.copyTraceId')}
          </Button>
        </div>
      )}
    </Message>
  );
}
