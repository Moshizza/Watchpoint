/**
 * Takes everything in `body` off the screen except `cover`, also what is added later (dialogs and menus are put beside the page).
 * Not below a cover: then a dialog that was open would stay above it, and whatever is transparent would shine through.
 */
export function coverPage(cover: HTMLElement): () => void {
  const hidden = new Map<HTMLElement, { value: string; priority: string }>();
  const hide = () => {
    for (const element of document.body.children) {
      if (element instanceof HTMLElement && element !== cover && !hidden.has(element)) {
        hidden.set(element, {
          value: element.style.getPropertyValue('display'),
          priority: element.style.getPropertyPriority('display'),
        });
        element.style.setProperty('display', 'none', 'important');
      }
    }
  };
  hide();
  const observer = new MutationObserver(hide);
  observer.observe(document.body, { childList: true });
  // An element in full screen is above every other.
  if (document.fullscreenElement) {
    void document.exitFullscreen().catch(() => undefined);
  }
  return () => {
    observer.disconnect();
    for (const [element, { value, priority }] of hidden) {
      element.style.removeProperty('display');
      if (value !== '') {
        element.style.setProperty('display', value, priority);
      }
    }
  };
}
