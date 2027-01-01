import { useCulture } from '@watchpoint/i18n';
import { CircleCheck, OctagonX } from 'lucide-react';
import { toast, Toaster as SonnerToaster } from 'sonner';

/** Short messages about something that has just happened; they go by themselves, so nothing that must be read stands only there. */
export const Toaster = () => {
  const { dir } = useCulture();
  return (
    <SonnerToaster
      dir={dir}
      closeButton
      position={dir === 'rtl' ? 'top-left' : 'top-right'}
      icons={{
        success: <CircleCheck className="size-5 text-wp-state-normal" aria-hidden="true" />,
        error: <OctagonX className="size-5 text-wp-state-fault" aria-hidden="true" />,
      }}
      style={
        {
          '--normal-bg': 'var(--wp-surface)',
          '--normal-border': 'var(--wp-control)',
          '--normal-text': 'var(--wp-text)',
          '--border-radius': 'var(--wp-radius-card)',
          fontFamily: 'inherit',
        } as React.CSSProperties
      }
    />
  );
};

export const ProblemToast = {
  error: (title: string, options?: { description?: string }) => {
    toast.error(title, options);
  },
  success: (title: string, options?: { description?: string }) => {
    toast.success(title, options);
  },
};
