// How late a command and a fresh event are while the first states of 50,000 devices come in (#884).
// Stage first (harness/global-setup.ts). Usage: node measure.ts <label> <isolated 0|1> <phases>. The phases: node and connection
// (the big connection starts again: its own commands and events), other (a small connection beside it) and storm (the big one
// starts again every 5 s, the small one beside it).
import { readFile } from 'node:fs/promises';
import { execSync } from 'node:child_process';
import { startNode, managementUrl } from '../../harness/node.ts';
import { ApiDriver } from '../../harness/api.ts';
const [label, isolated, phasesArg] = [process.argv[2]!, process.argv[3] === '1', process.argv[4] ?? 'node,connection'];
const EVERY = Number(process.env['EVERY'] ?? 250);
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
const t0 = Date.now();
const log = (...a: unknown[]) => console.log(`[${label} ${((Date.now() - t0) / 1000).toFixed(1)}]`, ...a);
async function metric(): Promise<number> {
  const text = await (await fetch(`${managementUrl}/metrics`)).text();
  let n = 0;
  for (const l of text.split('\n'))
    if (/^watchpoint_pipeline_observations\S*\{/.test(l)) n += Number(l.split('} ')[1]!.split(' ')[0]);
  return n;
}
function rss(): number {
  const pid = execSync("pgrep -f '[W]atchpoint.Host.dll --config' | head -1").toString().trim();
  return Number(/VmRSS:\s+(\d+)/.exec(execSync(`cat /proc/${pid}/status`).toString())![1]) / 1024 / 1024;
}
async function settled(quietMs = 4000, max = 400_000): Promise<{ at: number; count: number }> {
  let last = await metric().catch(() => 0),
    at = Date.now();
  const start = Date.now();
  while (Date.now() - start < max) {
    await sleep(250);
    const n = await metric().catch(() => last);
    if (n - last > 60) at = Date.now();
    last = n;
    if (Date.now() - at > quietMs && n > 1000) break;
  }
  return { at, count: last };
}
const stat = (v: number[]) => {
  const s = [...v].sort((a, b) => a - b);
  return s.length
    ? `n=${s.length} median=${s[Math.floor(s.length / 2)]} p95=${s[Math.min(s.length - 1, Math.floor(s.length * 0.95))]} max=${s.at(-1)}`
    : 'none';
};
const node = await startNode({
  seed: '../../bench/first-states/site-50000.json',
  settings: {
    ...JSON.parse(process.env['EXTRA'] ?? '{}'),
    Dev: { SeedFile: new URL('./site-50000.json', import.meta.url).pathname },
  },
});
try {
  let api = await ApiDriver.signIn('admin', 'E2e-Watchpoint-1!');
  type Connection = Awaited<ReturnType<ApiDriver['connections']>>[number];
  const named = async (name: string): Promise<Connection> =>
    (await api.connections()).find((c) => JSON.stringify(c.name).includes(name))!;
  const big = () => named('Simulator');
  for (;;) {
    const c = await big();
    const text = await (await fetch(`${managementUrl}/metrics`)).text();
    if (c.status.state === 'connected' && (await metric()) > 60_000) break;
    if (Date.now() - t0 > 300_000) throw new Error('import too slow ' + text.length);
    await sleep(1000);
  }
  const s0 = await settled();
  log('imported and settled', s0.count, 'rss GB', rss().toFixed(2));
  {
    const c = await big();
    log(
      'isolation',
      JSON.stringify(((await api.get(`/api/v1/connections/${c.id}`)) as { hostMode: unknown }).hostMode),
    );
    if (!isolated)
      for (const x of await api.connections())
        await api.patch(`/api/v1/connections/${x.id}`, { hostMode: 'inProcess' });
  }
  const smallId = (await named('Small')).id;
  const devices = await api.devices();
  const allDoors = devices.filter((d) => /^door-\d+$/.test(d.nativeId ?? ''));
  const smallServers = new Set(
    (await api.get<{ items: { id: string; connectionId: string }[] }>('/api/v1/servers')).items
      .filter((s) => s.connectionId === smallId)
      .map((s) => s.id),
  );
  const doorsOf = (small: boolean) =>
    allDoors.filter((d) => smallServers.has((d as unknown as { serverId: string }).serverId) === small);
  log('devices', devices.length, 'doors', doorsOf(false).length, 'and', doorsOf(true).length);
  for (const phase of phasesArg.split(',')) {
    const begin = Date.now();
    if (phase === 'node') {
      await node.stop();
      await node.start();
    } else if (phase !== 'storm') {
      await api.connectionAction((await big()).id, 'restart');
      await sleep(300);
    }
    const beside = phase === 'other' || phase === 'storm';
    const doors = doorsOf(beside);
    api = await ApiDriver.signIn('admin', 'E2e-Watchpoint-1!');
    let connId = '';
    for (;;) {
      const c = await big();
      connId = beside ? smallId : c.id;
      if (c.status.state === 'connected') break;
      await sleep(50);
    }
    const connected = Date.now();
    const base = phase === 'node' ? 0 : await metric();
    log(phase, 'connected', ((connected - begin) / 1000).toFixed(1), 's after stop');
    const shift = (Date.now() / 1000) | 0;
    let running = true,
      peak = 0;
    const storm =
      phase === 'storm'
        ? (async () => {
            for (let i = 0; i < 8; i++) {
              await api.connectionAction((await big()).id, 'restart');
              await sleep(5000);
            }
          })()
        : Promise.resolve();
    const all = storm
      .then(() => settled())
      .then((r) => {
        running = false;
        return r;
      });
    const cmds: { at: number; ok: number; ver: number }[] = [],
      evs: { at: number; ms: number }[] = [];
    let fails = 0,
      lost = 0;
    const slow: string[] = [];
    const oneCommand = async (i: number) => {
      const d = doors[((i + shift) * 7919 + 13) % doors.length]!;
      const s = Date.now();
      let ok = 0;
      try {
        const id = await api.requestCommand(d.id, 'openable.open');
        for (;;) {
          const c = await api.command(id);
          if (!ok && ['succeeded', 'verified', 'unverified'].includes(c.state)) ok = Date.now() - s;
          if (c.state === 'verified') {
            const r = (x: string | null) => (x ? Date.parse(x) - s : null);
            cmds.push({ at: s - connected, ok, ver: Date.now() - s });
            slow.push(
              `${((s - connected) / 1000).toFixed(0)}s disp ${r(c.dispatchedAt)} done ${r(c.completedAt)} ver ${r(c.verifiedAt)}`,
            );
            return;
          }
          if (['unverified', 'failed', 'timedOut', 'rejected', 'expired'].includes(c.state)) {
            fails++;
            log('command', c.state, JSON.stringify(c.failure), 'after', Date.now() - s);
            return;
          }
          await sleep(Math.min(250, 40 + (Date.now() - s) / 10));
        }
      } catch (e) {
        fails++;
        log('command error', String(e).slice(0, 200));
      }
    };
    const oneEvent = async (i: number) => {
      const d = doors[((i + shift) * 6007 + 4001) % doors.length]!;
      const s = Date.now();
      try {
        const act = (a: string, args: unknown) => api.post(`/api/v1/connections/${connId}/diagnostics/${a}`, { args });
        await act('setProperty', { device: d.nativeId, path: 'doorPosition.position', value: 'forced' });
        await act('injectEvent', { device: d.nativeId, event: 'doorPosition.forced' });
        for (;;) {
          const st = await api.get<{ lastEvents?: Record<string, { time: string }> }>(`/api/v1/devices/${d.id}/state`);
          const e = st.lastEvents?.['doorPosition.forced'];
          if (e && Date.parse(e.time) >= s - 1500) {
            evs.push({ at: s - connected, ms: Date.now() - s });
            return;
          }
          if (Date.now() - s > 40_000) {
            lost++;
            log('event never: sent', s - connected, 'ms after connected', new Date(s).toISOString(), d.nativeId, d.id);
            return;
          }
          await sleep(Math.min(250, 40 + (Date.now() - s) / 10));
        }
      } catch (e) {
        log('event error', String(e).slice(0, 200));
      }
    };
    const every = async (one: (i: number) => Promise<void>) => {
      const open: Promise<void>[] = [];
      for (let i = 0; running; i++) {
        open.push(one(i));
        await sleep(EVERY);
      }
      await Promise.all(open);
    };
    const commander = every(oneCommand);
    const eventer = every(oneEvent);
    const mem = (async () => {
      while (running) {
        peak = Math.max(peak, rss());
        await sleep(1000);
      }
    })();
    const r = await all;
    await Promise.all([commander, eventer, mem]);
    const during = (x: { at: number }) => x.at < r.at - connected;
    log(
      phase,
      'all states',
      ((r.at - connected) / 1000).toFixed(1),
      's; observations',
      r.count - base,
      '; peak rss GB',
      peak.toFixed(2),
      '; failed commands',
      fails,
      '; lost events',
      lost,
    );
    log(phase, 'command result   ms', stat(cmds.filter(during).map((c) => c.ok)));
    log(phase, 'command verified ms', stat(cmds.filter(during).map((c) => c.ver)));
    log(phase, 'fresh event      ms', stat(evs.filter(during).map((c) => c.ms)));
    log(phase, 'steps', slow.join(' | '));
    log(
      phase,
      'detail',
      cmds.map((c) => `${(c.at / 1000).toFixed(0)}:${c.ok}/${c.ver}`).join(' '),
      '| events',
      evs.map((c) => `${(c.at / 1000).toFixed(0)}:${c.ms}`).join(' '),
    );
  }
  const lines = (await readFile(node.logFile, 'utf8')).split('\n').filter((l) => /flooding|quota/i.test(l));
  log('log lines flooding/quota', lines.length);
  lines.slice(0, 12).forEach((l) => console.log('   ', l.slice(0, 260)));
} finally {
  await node.dispose();
}
process.exit(0);
