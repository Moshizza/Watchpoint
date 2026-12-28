/** Vite's worker import (`?worker`): the Monaco editor worker is bundled as a separate chunk. */
declare module '*?worker' {
  const WorkerFactory: new () => Worker;
  export default WorkerFactory;
}

/** The list of suggestions: a part of Monaco without types of its own; it registers itself. */
declare module 'monaco-editor/editor/contrib/suggest/browser/suggestController';
