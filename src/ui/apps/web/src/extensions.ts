import { alarmsExtension, journalsExtension, reportsExtension, synopticsExtension } from '@watchpoint/operation';

/** The parts of the operation UI in the web client (spec WEB §5). Video joins with its viewer (T6.06). */
export const webExtensions = [alarmsExtension, journalsExtension, reportsExtension, synopticsExtension];
