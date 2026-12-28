import { useT } from '@watchpoint/i18n';
import {
  Cctv,
  Circle,
  Gauge,
  Image,
  LandPlot,
  LayoutDashboard,
  Link,
  Minus,
  SquarePower,
  Workflow,
  MousePointer2,
  MoveUpRight,
  Pentagon,
  Smile,
  Square,
  Type,
  Waypoints,
  type LucideIcon,
} from 'lucide-react';
import { buttonClass } from '../shared/Dialog.tsx';
import { tools, type Tool } from './drawing.ts';

const icons: Readonly<Record<Tool, LucideIcon>> = {
  rect: Square,
  ellipse: Circle,
  line: Minus,
  arrow: MoveUpRight,
  polyline: Waypoints,
  polygon: Pentagon,
  zone: LandPlot,
  text: Type,
  link: Link,
  image: Image,
  icon: Smile,
  widget: LayoutDashboard,
  data: Gauge,
  camera: Cctv,
  command: SquarePower,
  automation: Workflow,
};

/** The tools that draw. */
export function DrawBar(props: { tool: Tool | undefined; disabled: boolean; onTool(tool: Tool | undefined): void }) {
  const t = useT('app');
  const { tool, disabled, onTool } = props;
  const button = (of: Tool | undefined) => {
    const Icon = of === undefined ? MousePointer2 : icons[of];
    const label = t(`config.synoptics.draw.tool.${of ?? 'select'}`);
    return (
      <button
        key={of ?? 'select'}
        type="button"
        className={`${buttonClass} px-2 ${tool === of ? 'bg-wp-accent/15' : ''}`}
        aria-label={label}
        title={label}
        aria-pressed={tool === of}
        disabled={disabled && of !== undefined}
        onClick={() => {
          onTool(of);
        }}
      >
        <Icon aria-hidden className="size-4" />
      </button>
    );
  };
  return (
    <div
      role="toolbar"
      aria-label={t('config.synoptics.draw.title')}
      aria-orientation="vertical"
      // Beside the drawing: above it they would take its height.
      className="flex shrink-0 flex-col gap-1 overflow-y-auto"
    >
      {button(undefined)}
      {tools.map(button)}
    </div>
  );
}
