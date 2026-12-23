/** Vite's worker import (`?worker`): the Monaco editor worker is bundled as a separate chunk. */
declare module '*?worker' {
  const WorkerFactory: new () => Worker;
  export default WorkerFactory;
}
