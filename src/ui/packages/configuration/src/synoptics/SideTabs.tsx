import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { Tab, TabList, TabPanel, Tabs } from '@watchpoint/ui';
import { useState, type ReactNode } from 'react';

const parts = ['elements', 'devices', 'symbols', 'layers'] as const;
type Part = (typeof parts)[number];
const isPart = (value: unknown): value is Part => parts.some((part) => part === value);

export const sideKey = (userId: string) => `config.synoptics.side.${userId}`;

/** The parts of the panel beside the drawing, one at a time; the one of last time is kept for the person at this workstation. */
export function SideTabs(props: Readonly<Record<Part, ReactNode>>) {
  const t = useT('app');
  const { platform, auth } = useOperation();
  const key = sideKey(auth.session?.user?.id ?? 'anonymous');
  const [part, setPart] = useState<Part>(() => {
    const kept = platform.storage.get(key);
    return isPart(kept) ? kept : 'elements';
  });
  return (
    <Tabs
      value={part}
      onValueChange={(next) => {
        if (isPart(next)) {
          setPart(next);
          platform.storage.set(key, next);
        }
      }}
      className="flex min-h-0 flex-1 flex-col"
    >
      <TabList label={t('config.synoptics.side')} className="gap-0!">
        {parts.map((one) => (
          <Tab key={one} value={one} className="px-2!">
            {t(`config.synoptics.parts.${one}`)}
          </Tab>
        ))}
      </TabList>
      <TabPanel value={part} className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto pt-3!">
        {props[part]}
      </TabPanel>
    </Tabs>
  );
}
