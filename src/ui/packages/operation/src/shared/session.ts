export type SessionClosing = 'sessionRevoked' | 'signedInElsewhere' | 'networkNotAllowed' | 'maintenance' | string;

/** The node has ended the session already: there is nothing to sign out of. */
export const endedByNode: ReadonlySet<SessionClosing> = new Set(['sessionRevoked', 'signedInElsewhere']);

/** Bridge between the live client's `onClosing` and the UI: the app creates it, passes `emit` to the live client and the object to `OperationApp`. */
export interface SessionEvents {
  emit(reason: SessionClosing): void;
  subscribe(listener: (reason: SessionClosing) => void): () => void;
}

export function createSessionEvents(): SessionEvents {
  const listeners = new Set<(reason: SessionClosing) => void>();
  return {
    emit(reason) {
      for (const listener of [...listeners]) {
        listener(reason);
      }
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
  };
}
