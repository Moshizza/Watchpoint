/**
 * What the synoptic editor (configuration side, spec SYN §9) draws with: the reading, the draw list and the renderers of
 * the viewer, so that a plan looks the same where it is made and where it is used.
 */
export {
  isRecord,
  num,
  pick,
  points,
  readPlan,
  records,
  str,
  type Fields,
  type Plan,
  type Point,
  type Text,
} from './document.ts';
export { drawList, type DrawItem, type DrawOptions } from './drawList.ts';
export { createDrawSchedule } from './drawRate.ts';
export { useLiveStale } from '../shell/useLiveStatus.ts';
export { iconNames, icons, isIcon } from './icons.ts';
export { createItemNodes } from './itemNodes.ts';
export { holds } from './appearance.ts';
export { createEvaluator } from './expressions.ts';
export { knownOf, looksOf, type LiveData, type LiveLook } from './looks.ts';
export { migrate } from './migrations.ts';
export { createPictureNodes } from './pictureNodes.ts';
export { createPictures, filePath, pictureSize, type Pictures } from './pictures.ts';
export { groundOf } from './ground.ts';
export type { Background, StageOptions } from './stage.ts';
export { createStageLooks } from './stageLooks.ts';
export { createPalette } from './theme.ts';
export { createTileLayer } from './tileLayer.ts';
export type { Pyramid } from './tiles.ts';
export { mayOpen, mayShow } from './widgets.ts';
export { boundsOf, maxDevices, ownBoundsOf, type Box } from './visible.ts';
