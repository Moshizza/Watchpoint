import { observeElementRect, type Virtualizer } from '@tanstack/react-virtual';

/** A height to begin with, and where nothing is laid out (tests). */
export const fallbackRect = { width: 1024, height: 360 };

export const observeWithFallback = (
  instance: Virtualizer<HTMLDivElement, Element>,
  callback: (rect: { width: number; height: number }) => void,
) => observeElementRect(instance, (rect) => callback(rect.height > 0 ? rect : fallbackRect));
