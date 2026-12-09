import { z } from 'zod';
import type { JsonFiles } from './files.ts';

const instanceSchema = z.object({ clientInstanceId: z.uuid() });

/** `clientInstanceId`: generated at first launch and kept in `userData/instance.json` (spec DSK §7, DSK-U-014). */
export function clientInstanceId(files: JsonFiles, file: string, newId: () => string): string {
  const parsed = instanceSchema.safeParse(files.read(file));
  if (parsed.success) {
    return parsed.data.clientInstanceId;
  }
  const clientInstanceId = newId();
  files.write(file, { clientInstanceId });
  return clientInstanceId;
}
