import { useT } from '@watchpoint/i18n';
import { Check, Copy } from 'lucide-react';
import { useEffect, useRef, useState, type ReactNode } from 'react';
import { cn } from '../utils.ts';
import { Button, type ButtonProps } from './Button.tsx';

/** Puts a text on the clipboard, and says whether it is there: a page without HTTPS has no clipboard, and the browser can refuse it. */
export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}

export interface CopyTextProps {
  text: string;
  /** What the button says, where "Copy" alone is not enough. */
  label?: string;
  /** Words before the text that are not copied. */
  before?: ReactNode;
  size?: ButtonProps['size'];
  /** Of the text. */
  className?: string;
  testId?: string;
}

/** A text with a button that copies it. Where the browser does not allow that, the text is selected and a line says so. */
export function CopyText({ text, label, before, size, className, testId }: CopyTextProps) {
  const t = useT('app');
  const shown = useRef<HTMLElement>(null);
  const [copied, setCopied] = useState<{ text: string; done: boolean }>();
  const done = copied?.text === text ? copied.done : undefined;
  useEffect(() => {
    if (done === false && shown.current !== null) {
      window.getSelection()?.selectAllChildren(shown.current);
    }
  }, [done, copied]);
  return (
    <div className="flex flex-col gap-1">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="min-w-0">
          {before}
          <code ref={shown} dir="ltr" data-testid={testId} className={cn('font-mono break-all select-all', className)}>
            {text}
          </code>
        </span>
        <Button
          size={size}
          icon={done === true ? <Check aria-hidden="true" /> : <Copy aria-hidden="true" />}
          onClick={() => void copyText(text).then((is) => setCopied({ text, done: is }))}
        >
          {done === true ? t('copy.copied') : (label ?? t('copy.copy'))}
        </Button>
      </div>
      <p aria-live="polite" className="text-sm empty:hidden">
        {done === false ? t('copy.byHand') : ''}
      </p>
    </div>
  );
}
