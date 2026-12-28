import type { AddProps } from './AddDialog.tsx';
import { AutomationDialog } from './AutomationDialog.tsx';
import { CommandDialog } from './CommandDialog.tsx';
import { DataDialog } from './DataDialog.tsx';
import { DeviceDialog } from './DeviceDialog.tsx';
import type { NewElement } from './drawing.ts';
import { IconDialog } from './IconDialog.tsx';
import { ImageDialog } from './ImageDialog.tsx';
import { LinkDialog } from './LinkDialog.tsx';
import { isReading } from './properties.ts';
import { TextDialog } from './TextDialog.tsx';
import { WidgetDialog } from './WidgetDialog.tsx';

/** Whether a new element needs more than its place before it can be on a plan. */
export const asksFor = (element: NewElement) =>
  ['text', 'link', 'image', 'icon', 'widget', 'cameraCone', 'commandButton', 'automationButton'].includes(
    element.type,
  ) || isReading(element.type);

/** The dialog that asks a new element for what it needs. */
export function NewDialog(props: AddProps & { plan: string; metersPerUnit: number | undefined }) {
  switch (props.element.type) {
    case 'link':
      return <LinkDialog {...props} />;
    case 'icon':
      return <IconDialog {...props} />;
    case 'image':
      return <ImageDialog {...props} />;
    case 'widget':
      return <WidgetDialog {...props} />;
    case 'commandButton':
      return <CommandDialog {...props} />;
    case 'automationButton':
      return <AutomationDialog {...props} />;
    case 'cameraCone':
    case 'device':
      return <DeviceDialog {...props} />;
    case 'value':
    case 'gauge':
    case 'bar':
    case 'sparkline':
      return <DataDialog {...props} />;
    default:
      return <TextDialog {...props} />;
  }
}
