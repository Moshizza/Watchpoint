import {
  alarmsExtension,
  journalsExtension,
  reportsExtension,
  synopticsExtension,
  videoExtension,
} from '@watchpoint/operation';

/** The parts of the operation UI in the web client (spec WEB §5). */
export const webExtensions = [alarmsExtension, journalsExtension, reportsExtension, synopticsExtension, videoExtension];
