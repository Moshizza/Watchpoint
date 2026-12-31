import { startDesktopUi } from './bootstrap.tsx';
import { desktopBridge } from './platform/DesktopPlatform.ts';
import '@watchpoint/ui/skins.css';
import './styles.css';

// Outside the shell there is no bridge (no token vault): the browser gets the web UI instead.
const bridge = desktopBridge();
const root = document.getElementById('root');
if (bridge === undefined) {
  window.location.replace('/app/web/');
} else if (root !== null) {
  void startDesktopUi({
    bridge,
    origin: window.location.origin,
    storage: window.localStorage,
    language: navigator.language,
    root,
    hash: window.location.hash,
  });
}
