import { useT } from '@watchpoint/i18n';
import { Globe } from 'lucide-react';
import { useState } from 'react';
import { cn } from '../utils.ts';
import { Segmented } from './Choice.tsx';
import { Field, TextInput } from './Field.tsx';

export interface LocalizedNameInputProps {
  value: {
    default: string;
    translations?: Record<string, string>;
  };
  onChange: (value: { default: string; translations?: Record<string, string> }) => void;
  className?: string;
  /** Text of the default-language label ("Default name" otherwise), e.g. to tell several inputs apart. */
  label?: string;
}

export function LocalizedNameInput({ value, onChange, className, label }: LocalizedNameInputProps) {
  const t = useT('app');
  const [selectedLang, setSelectedLang] = useState<string>('fr');

  const supportedLanguages = ['fr', 'ar', 'de', 'es'];

  const handleDefaultChange = (newDefault: string) => {
    const updated: { default: string; translations?: Record<string, string> } = {
      default: newDefault,
    };
    if (value.translations) {
      updated.translations = value.translations;
    }
    onChange(updated);
  };

  const handleTranslationChange = (lang: string, trans: string) => {
    const nextTrans: Record<string, string> = {};
    for (const [k, v] of Object.entries(value.translations ?? {})) {
      if (k !== lang && v.trim() !== '') {
        nextTrans[k] = v;
      }
    }
    if (trans.trim() !== '') {
      nextTrans[lang] = trans;
    }

    const updated: { default: string; translations?: Record<string, string> } = {
      default: value.default,
    };
    if (Object.keys(nextTrans).length > 0) {
      updated.translations = nextTrans;
    }
    onChange(updated);
  };

  return (
    <div data-testid="localized-name-input" className={cn('space-y-2', className)}>
      <Field label={label ?? t('form.defaultLanguage')}>
        <TextInput
          data-testid="localized-default-input"
          value={value.default}
          onChange={(e) => handleDefaultChange(e.target.value)}
        />
      </Field>

      <div className="flex flex-col gap-1.5 pt-1 border-t border-wp-border">
        <div className="flex items-center justify-between text-xs text-wp-text-muted">
          <span className="flex items-center gap-1">
            <Globe className="w-3 h-3" aria-hidden="true" />
            <span>{t('form.translations')}</span>
          </span>
          <Segmented
            size="sm"
            label={t('form.translations')}
            value={selectedLang}
            onChange={setSelectedLang}
            options={supportedLanguages.map((lang) => ({ value: lang, label: lang }))}
          />
        </div>

        <TextInput
          data-testid={`localized-trans-input-${selectedLang}`}
          aria-label={`${t('form.translations')} ${selectedLang}`}
          placeholder={t('form.translations')}
          value={value.translations?.[selectedLang] ?? ''}
          onChange={(e) => handleTranslationChange(selectedLang, e.target.value)}
        />
      </div>
    </div>
  );
}
