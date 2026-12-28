import type { AddProps } from './AddDialog.tsx';
import type { NewElement } from './drawing.ts';
import { ImageDialog } from './ImageDialog.tsx';
import { LinkDialog } from './LinkDialog.tsx';
import { TextDialog } from './TextDialog.tsx';
import { WidgetDialog } from './WidgetDialog.tsx';

/** Whether a new element needs more than its place before it can be on a plan. */
export const asksFor = (element: NewElement) => ['text', 'link', 'image', 'widget'].includes(element.type);

/** The dialog that asks a new element for what it needs. */
export function NewDialog(props: AddProps & { plan: string }) {
  switch (props.element.type) {
    case 'link':
      return <LinkDialog {...props} />;
    case 'image':
      return <ImageDialog {...props} />;
    case 'widget':
      return <WidgetDialog {...props} />;
    default:
      return <TextDialog {...props} />;
  }
}
