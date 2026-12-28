/** Shows a text in turn with the title of the page. */
export interface TitleFlash {
  start(text: string): void;
  stop(): void;
}

export const flashMs = 1000;

export function createTitleFlash(page: Pick<Document, 'title'>): TitleFlash {
  let own: string | undefined;
  let timer: ReturnType<typeof setInterval> | undefined;
  let text = '';
  return {
    start(next) {
      own ??= page.title;
      text = next;
      page.title = text;
      timer ??= setInterval(() => {
        page.title = page.title === text ? (own ?? '') : text;
      }, flashMs);
    },
    stop() {
      clearInterval(timer);
      timer = undefined;
      if (own !== undefined) {
        page.title = own;
        own = undefined;
      }
    },
  };
}
