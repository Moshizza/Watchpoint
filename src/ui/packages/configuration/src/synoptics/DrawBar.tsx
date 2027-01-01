import { useT } from '@watchpoint/i18n';
import { IconButton } from '@watchpoint/ui';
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
  Ruler,
  Smile,
  Square,
  Type,
  Waypoints,
  type LucideIcon,
} from 'lucide-react';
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
  scale: Ruler,
};

/** The tools that draw. */
export function DrawBar(props: {
  tool: Tool | undefined;
  /** Whether a tool can be used now. */
  usable(tool: Tool): boolean;
  onTool(tool: Tool | undefined): void;
}) {
  const t = useT('app');
  const { tool, usable, onTool } = props;
  const button = (of: Tool | undefined) => {
    const Icon = of === undefined ? MousePointer2 : icons[of];
    const label = t(`config.synoptics.draw.tool.${of ?? 'select'}`);
    return (
      <IconButton
        size="sm"
        key={of ?? 'select'}
        label={label}
        aria-pressed={tool === of}
        disabled={of !== undefined && !usable(of)}
        onClick={() => {
          onTool(of);
        }}
      >
        <Icon aria-hidden />
      </IconButton>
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
