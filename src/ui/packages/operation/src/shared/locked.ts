import { createContext, useContext } from 'react';

/** Whether the screen is locked (spec UIO §4.2): nothing of the page is shown, and nothing plays. */
export const LockedContext = createContext(false);

export const useLocked = (): boolean => useContext(LockedContext);
