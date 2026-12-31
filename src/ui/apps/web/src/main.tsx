import { startWebClient } from './bootstrap.tsx';
import '@watchpoint/ui/skins.css';
import './styles.css';

const root = document.getElementById('root');
if (root !== null) {
  void startWebClient(root, window);
}
