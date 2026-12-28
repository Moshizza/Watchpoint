import { useT } from '@watchpoint/i18n';
import {
  AlignCenterHorizontal,
  AlignCenterVertical,
  AlignEndHorizontal,
  AlignEndVertical,
  AlignHorizontalSpaceBetween,
  AlignStartHorizontal,
  AlignStartVertical,
  AlignVerticalSpaceBetween,
  ArrowDown,
  ArrowDownToLine,
  ArrowUp,
  ArrowUpToLine,
  ClipboardPaste,
  Copy,
  CopyPlus,
  Group,
  Lock,
  LockOpen,
  Scissors,
  Ungroup,
  type LucideIcon,
} from 'lucide-react';
import { buttonClass } from '../shared/Dialog.tsx';
import type { Arrange, ArrangeAction } from './useArrange.ts';

/** The keys are the same in every language, so they are no texts. */
const groups: readonly (readonly (readonly [action: ArrangeAction, icon: LucideIcon, key?: string])[])[] = [
  [
    ['copy', Copy, 'Ctrl+C'],
    ['cut', Scissors, 'Ctrl+X'],
    ['paste', ClipboardPaste, 'Ctrl+V'],
    ['duplicate', CopyPlus, 'Ctrl+D'],
  ],
  [
    // The names of the icons say along which line things stand; a left side is a line from top to bottom.
    ['left', AlignStartVertical],
    ['centre', AlignCenterVertical],
    ['right', AlignEndVertical],
    ['top', AlignStartHorizontal],
    ['middle', AlignCenterHorizontal],
    ['bottom', AlignEndHorizontal],
    ['across', AlignHorizontalSpaceBetween],
    ['down', AlignVerticalSpaceBetween],
  ],
  [
    ['front', ArrowUpToLine, 'Ctrl+Shift+ArrowUp'],
    ['forward', ArrowUp, 'Ctrl+ArrowUp'],
    ['backward', ArrowDown, 'Ctrl+ArrowDown'],
    ['back', ArrowDownToLine, 'Ctrl+Shift+ArrowDown'],
  ],
  [
    ['group', Group, 'Ctrl+G'],
    ['ungroup', Ungroup, 'Ctrl+Shift+G'],
    ['lock', Lock, 'Ctrl+L'],
    ['unlock', LockOpen, 'Ctrl+Shift+L'],
  ],
];

/** The buttons for what is done with the selected elements as a whole. */
export function ArrangeBar({ arrange }: { arrange: Arrange }) {
  const t = useT('app');
  return (
    <div
      role="toolbar"
      aria-label={t('config.synoptics.arrange.title')}
      // Left stays left: the buttons speak of the plan, which is not mirrored.
      dir="ltr"
      className="flex flex-wrap items-center gap-3"
    >
      {groups.map((actions) => (
        <div key={actions[0]?.[0]} className="flex gap-1">
          {actions.map(([action, Icon, key]) => {
            const label = t(`config.synoptics.arrange.${action}`);
            return (
              <button
                key={action}
                type="button"
                className={`${buttonClass} px-2`}
                aria-label={label}
                title={
                  key === undefined ? label : `${label} (${key.replace('ArrowUp', '↑').replace('ArrowDown', '↓')})`
                }
                {...(key === undefined ? {} : { 'aria-keyshortcuts': key.replace('Ctrl', 'Control') })}
                disabled={!arrange.can(action)}
                onClick={() => {
                  arrange.run(action);
                }}
              >
                <Icon aria-hidden className="size-4" />
              </button>
            );
          })}
        </div>
      ))}
    </div>
  );
}
