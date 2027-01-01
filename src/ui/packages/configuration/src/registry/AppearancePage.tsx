import { useCulture, useT } from '@watchpoint/i18n';
import {
  Message,
  RadioGroup,
  Segmented,
  skinLabel,
  skinNames,
  standardSkin,
  themeNames,
  type SkinName,
  type ThemeName,
} from '@watchpoint/ui';
import { useState } from 'react';
import { FieldProblems, ObjectEditor } from '../forms/ObjectEditor.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { useSiteRecord } from './queries.ts';
import { siteObjectType } from './registryTypes.ts';
import { SkinSample } from './SkinSample.tsx';

/** `/config/appearance` (UIF §8): the look of the program for everybody, a member of the site. An example shows the chosen look before it is published. */
export function AppearancePage() {
  const t = useT('app');
  const { culture } = useCulture();
  const site = useSiteRecord();
  const [theme, setTheme] = useState<ThemeName>(
    () => themeNames.find((name) => name === document.documentElement.dataset['theme']) ?? 'dark',
  );
  const title = t('config.sections.appearance');
  if (site.data === undefined) {
    return <ConfigPage path="/config/appearance" title={title} error={site.error} />;
  }
  return (
    <ObjectEditor objectType={siteObjectType} id={site.data.id} title={title}>
      {(parts) => {
        const { skin = standardSkin } = (parts.value['appearance'] ?? {}) as { skin?: string };
        const chosen = skinNames.find((name) => name === skin);
        return (
          <div className="flex flex-col gap-4">
            <Message>{t('config.appearance.forAll')}</Message>
            <div className="flex flex-wrap gap-x-8 gap-y-4">
              <RadioGroup<SkinName>
                label={t('config.appearance.skin')}
                value={chosen}
                onChange={(name) => {
                  parts.setValue({ ...parts.value, appearance: { skin: name } });
                }}
                options={skinNames.map((name) => ({ value: name, label: skinLabel(name, culture) }))}
              />
              <div className="flex max-w-3xl min-w-72 flex-1 flex-col items-start gap-2">
                <Segmented
                  size="sm"
                  label={t('config.appearance.previewIn')}
                  value={theme}
                  onChange={setTheme}
                  options={themeNames.map((name) => ({ value: name, label: t(`userMenu.themes.${name}`) }))}
                />
                <SkinSample skin={chosen ?? standardSkin} theme={theme} />
              </div>
            </div>
            <FieldProblems messages={parts.messagesUnder('/appearance')} />
          </div>
        );
      }}
    </ObjectEditor>
  );
}
