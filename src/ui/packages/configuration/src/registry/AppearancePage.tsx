import { useCulture, useT } from '@watchpoint/i18n';
import {
  knownSkin,
  Message,
  RadioGroup,
  refusedColours,
  Segmented,
  skinLabel,
  skinNames,
  standardSkin,
  themeNames,
  type OwnColours,
  type SkinName,
  type ThemeName,
} from '@watchpoint/ui';
import { useState } from 'react';
import { FieldProblems, ObjectEditor } from '../forms/ObjectEditor.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { OwnColoursCard, PoorColours } from './OwnColours.tsx';
import { useSiteRecord } from './queries.ts';
import { siteObjectType } from './registryTypes.ts';
import { SkinSample } from './SkinSample.tsx';

/** The look in a document of the site. */
const lookOf = (appearance: unknown) => {
  const { skin, colours } = (appearance ?? {}) as { skin?: string; colours?: OwnColours | null };
  return { skin: knownSkin(skin), named: skin ?? standardSkin, colours: colours ?? {} };
};

/**
 * `/config/appearance` (UIF §8): the look of the program for everybody, a member of the site: its skin, and its own colours on top of it.
 * An example shows both before they are published.
 */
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
  const published = lookOf(site.data.appearance);
  const problemsOf = (appearance: unknown) => refusedColours(lookOf(appearance), published);
  return (
    <ObjectEditor
      objectType={siteObjectType}
      id={site.data.id}
      title={title}
      invalid={(value) => problemsOf(value['appearance']).some(({ refused }) => refused)}
    >
      {(parts) => {
        const { skin, named, colours } = lookOf(parts.value['appearance']);
        // Always with the colours: a document without them leaves those there are (CFG §5).
        const choose = (next: string, own: OwnColours) => {
          parts.setValue({
            ...parts.value,
            appearance: { skin: next, colours: own },
          });
        };
        return (
          <div className="flex flex-col gap-4">
            <Message>{t('config.appearance.forAll')}</Message>
            <div className="flex flex-wrap gap-x-8 gap-y-4">
              <RadioGroup<SkinName>
                label={t('config.appearance.skin')}
                value={skinNames.find((name) => name === named)}
                onChange={(name) => {
                  choose(name, colours);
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
                <SkinSample skin={skin} theme={theme} colours={colours} />
              </div>
            </div>
            <PoorColours
              skin={skin}
              own={colours}
              problems={problemsOf(parts.value['appearance'])}
              onChange={(own) => {
                choose(named, own);
              }}
            />
            {theme === 'high-contrast' ? (
              <Message>{t('config.appearance.colours.highContrast')}</Message>
            ) : (
              <OwnColoursCard
                skin={skin}
                theme={theme}
                own={colours}
                onChange={(own) => {
                  choose(named, own);
                }}
              />
            )}
            <FieldProblems messages={parts.messagesUnder('/appearance')} />
          </div>
        );
      }}
    </ObjectEditor>
  );
}
