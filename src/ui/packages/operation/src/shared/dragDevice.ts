import type { DragEvent } from 'react';

/** What a dragged device is called in a drag: only parts of Watchpoint take it. */
const deviceType = 'application/x-watchpoint-device';

/** The attributes that make an element a device one can drag to where devices are taken, e.g. a video tile (spec VID §8). */
export function dragsDevice(id: string | null | undefined) {
  return id === null || id === undefined
    ? {}
    : {
        draggable: true,
        onDragStart: (event: DragEvent) => {
          event.dataTransfer.setData(deviceType, id);
          event.dataTransfer.effectAllowed = 'copyMove';
        },
      };
}

export const hasDevice = (event: DragEvent): boolean => event.dataTransfer.types.includes(deviceType);

export const droppedDevice = (event: DragEvent): string | undefined =>
  event.dataTransfer.getData(deviceType) || undefined;
