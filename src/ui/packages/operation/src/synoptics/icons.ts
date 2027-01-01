import {
  Accessibility,
  ArrowUpDown,
  Ban,
  BatteryWarning,
  Bell,
  BellOff,
  BellRing,
  Building,
  Car,
  Cctv,
  CircleAlert,
  CircleCheck,
  CircleX,
  DoorClosed,
  DoorClosedLocked,
  DoorOpen,
  Droplets,
  Eye,
  EyeOff,
  Fan,
  FireExtinguisher,
  Flame,
  Footprints,
  HeartPulse,
  Info,
  KeyRound,
  Lightbulb,
  LightbulbOff,
  Lock,
  LockOpen,
  LogIn,
  LogOut,
  MapPin,
  Mic,
  Monitor,
  OctagonAlert,
  OctagonX,
  Package,
  Phone,
  Plug,
  Power,
  PowerOff,
  Server,
  Shield,
  ShieldAlert,
  Siren,
  SquareParking,
  Thermometer,
  TriangleAlert,
  Truck,
  User,
  Users,
  Video,
  VideoOff,
  Volume2,
  Wifi,
  WifiOff,
  Wind,
  Wrench,
  Zap,
  ZapOff,
  type LucideIcon,
} from 'lucide-react';
import { createElement } from 'react';
import { flushSync } from 'react-dom';
import { createRoot } from 'react-dom/client';

/**
 * The icons a plan can show, by their Lucide name (spec SYN §4.1): of all that Lucide has those a site needs, so that the
 * viewer does not bring thousands. What is not here is drawn as a mark.
 */
export const icons: ReadonlyMap<string, LucideIcon> = new Map([
  ['door-open', DoorOpen],
  ['door-closed', DoorClosed],
  ['door-closed-locked', DoorClosedLocked],
  ['lock', Lock],
  ['lock-open', LockOpen],
  ['key-round', KeyRound],
  ['cctv', Cctv],
  ['video', Video],
  ['video-off', VideoOff],
  ['bell', Bell],
  ['bell-ring', BellRing],
  ['bell-off', BellOff],
  ['siren', Siren],
  ['flame', Flame],
  ['fire-extinguisher', FireExtinguisher],
  ['thermometer', Thermometer],
  ['droplets', Droplets],
  ['wind', Wind],
  ['fan', Fan],
  ['zap', Zap],
  ['zap-off', ZapOff],
  ['plug', Plug],
  ['battery-warning', BatteryWarning],
  ['lightbulb', Lightbulb],
  ['lightbulb-off', LightbulbOff],
  ['wifi', Wifi],
  ['wifi-off', WifiOff],
  ['server', Server],
  ['monitor', Monitor],
  ['phone', Phone],
  ['mic', Mic],
  ['volume-2', Volume2],
  ['user', User],
  ['users', Users],
  ['accessibility', Accessibility],
  ['car', Car],
  ['truck', Truck],
  ['square-parking', SquareParking],
  ['building', Building],
  ['arrow-up-down', ArrowUpDown],
  ['log-in', LogIn],
  ['log-out', LogOut],
  ['map-pin', MapPin],
  ['info', Info],
  ['triangle-alert', TriangleAlert],
  ['octagon-alert', OctagonAlert],
  ['octagon-x', OctagonX],
  ['circle-alert', CircleAlert],
  ['circle-check', CircleCheck],
  ['circle-x', CircleX],
  ['ban', Ban],
  ['shield', Shield],
  ['shield-alert', ShieldAlert],
  ['eye', Eye],
  ['eye-off', EyeOff],
  ['wrench', Wrench],
  ['power', Power],
  ['power-off', PowerOff],
  ['heart-pulse', HeartPulse],
  ['package', Package],
  ['footprints', Footprints],
]);
export const iconNames = [...icons.keys()];
export const isIcon = (name: string | undefined): name is string => name !== undefined && icons.has(name);

const scheme = 'icon:';
/** Names an icon in a colour as `createPictures` takes it. */
export const iconPath = (name: string, colour: string) => `${scheme}${name}/${colour}`;

/**
 * The same on a disc of another colour, in one picture: many are drawn at once. A full one, for an icon in a circle, has the
 * circle filled with its colour, and what is in it in the other.
 */
export const signPath = (name: string, colour: string, under: string, full = false) =>
  `${iconPath(name, colour)}|${under}${full ? '|full' : ''}`;

export const isIconPath = (path: string) => path.startsWith(scheme);
export const isSignPath = (path: string) => isIconPath(path) && path.includes('|');

/**
 * The SVG of an icon named by `iconPath`; `undefined` for any other path and for an icon that is not known. Not to be called
 * while React draws the page: it would come out empty.
 */
export function iconSource(path: string): string | undefined {
  const end = path.indexOf('/');
  const icon = isIconPath(path) ? icons.get(path.slice(scheme.length, end)) : undefined;
  if (icon === undefined) {
    return undefined;
  }
  // What a plan has as a colour may be anything.
  const [colour = '', under, full] = path.slice(end + 1).split('|');
  const checked = (value: string) => (/^[#\w\s(),.%/-]+$/.test(value) ? value : '#888888');
  const color = checked(full === undefined ? colour : (under ?? ''));
  // Larger than on the plan, so that it stays sharp when that is enlarged.
  const host = document.createElement('div');
  const root = createRoot(host);
  flushSync(() => {
    root.render(createElement(icon, { size: 192, color }));
  });
  const svg = host.firstElementChild;
  if (under !== undefined) {
    if (full !== undefined) {
      const circle = svg?.querySelector('circle');
      circle?.setAttribute('fill', checked(colour));
      circle?.setAttribute('stroke', checked(colour));
    }
    const disc = document.createElementNS('http://www.w3.org/2000/svg', 'circle');
    for (const [name, value] of Object.entries({ cx: '12', cy: '12', r: '14', fill: checked(under), stroke: 'none' })) {
      disc.setAttribute(name, value);
    }
    svg?.setAttribute('viewBox', '-2 -2 28 28');
    svg?.prepend(disc);
  }
  const source = host.innerHTML;
  root.unmount();
  return source;
}
