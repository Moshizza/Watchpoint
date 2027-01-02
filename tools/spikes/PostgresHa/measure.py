#!/usr/bin/env python3
"""Spike T9.04 (ADR-006): what happens to writes when something fails under a PostgreSQL pair with Patroni and a witness.

  measure.py up <k> [etcd|nats] [VAR=value ...]   starts cluster k: machines a and b with a database, w without
  measure.py run <k> <case> <times> <file.jsonl>  breaks something, repairs it, writes one line per run
  measure.py cost <k>                             what it costs when a commit waits for the standby
  measure.py report <file.jsonl> ...              the tables of the record
  measure.py down <k>

Needs root, Docker, iptables and nsenter: a machine is cut off by rules in its network namespace. Networks: 10.87.k.0/24
between the machines, 10.88.k.0/24 to the clients, so that a primary can lose the others and still be reached by clients."""
import asyncio, base64, json, os, random, socket, statistics, subprocess, sys, time, urllib.request, uuid
import asyncpg

IMAGE = os.environ.get("WPHA_IMAGE", "wpha:2")
MACHINES = {"a": 11, "b": 12, "w": 13}
SETTINGS = {"TTL": "20", "LOOP": "2", "RETRY": "5", "FAILSAFE": "true", "SKEW_a": "8", "SKEW_b": "-7"}


def sh(*args, check=True, timeout=120):
    r = subprocess.run(args, capture_output=True, text=True, timeout=timeout)
    if check and r.returncode:
        raise RuntimeError(f"{' '.join(args)}: {r.stderr.strip()}")
    return r.stdout.strip()


class Cluster:
    def __init__(self, k):
        self.k = k

    def name(self, m): return f"wpha{self.k}-{m}"
    def ip(self, m): return f"10.87.{self.k}.{MACHINES[m]}"
    def client_ip(self, m): return f"10.88.{self.k}.{MACHINES[m]}"

    def down(self):
        for m in MACHINES:
            sh("docker", "rm", "-fv", self.name(m), check=False)
        for n in ("net", "cli"):
            sh("docker", "network", "rm", f"wpha{self.k}-{n}", check=False)

    def up(self, dcs, settings):
        self.down()
        sh("docker", "network", "create", "--subnet", f"10.87.{self.k}.0/24", f"wpha{self.k}-net")
        sh("docker", "network", "create", "--subnet", f"10.88.{self.k}.0/24", f"wpha{self.k}-cli")
        s = {**SETTINGS, **settings}
        common = {"DCS": dcs, "HOSTS": ",".join(f"'{self.ip(m)}:2379'" for m in MACHINES),
                  "PEERS": ",".join(f"{m}=http://{self.ip(m)}:2380" for m in MACHINES),
                  "ROUTES": ",".join(f"nats://{self.ip(m)}:6222" for m in MACHINES),
                  "SERVERS": ",".join(f"nats://{self.ip(m)}:4222" for m in MACHINES),
                  **{v: s[v] for v in ("TTL", "LOOP", "RETRY", "FAILSAFE")}}
        for m in MACHINES:
            env = {**common, "NAME": m, "IP": self.ip(m), "ROLE": "witness" if m == "w" else "db", "WP_SKEW": s.get(f"SKEW_{m}", "0")}
            sh("docker", "create", "--name", self.name(m), "--network", f"wpha{self.k}-net", "--ip", self.ip(m), "--shm-size", "256m",
               *[x for a, b in env.items() for x in ("-e", f"{a}={b}")], IMAGE)
            sh("docker", "network", "connect", "--ip", self.client_ip(m), f"wpha{self.k}-cli", self.name(m))
        for m in MACHINES:
            sh("docker", "start", self.name(m))

    # --- what Patroni says -------------------------------------------------------------------------------------------
    def views(self):
        out = {}
        for m in ("a", "b"):
            try:
                with urllib.request.urlopen(f"http://{self.ip(m)}:8008/cluster", timeout=1) as r:
                    out[m] = {x["name"]: x for x in json.load(r)["members"]}
            except OSError:
                pass
        return out

    def leader(self):
        """The server that says of itself that it is the primary and has the lock (not what another one remembers)."""
        found = []
        for m in ("a", "b"):
            try:
                with urllib.request.urlopen(f"http://{self.ip(m)}:8008/primary", timeout=1) as r:
                    found += [m] if r.status == 200 else []
            except OSError:
                pass
        return found[0] if len(found) == 1 else None

    def healthy(self):
        """The primary, when both machines agree who it is and that the other one is the standby that writes wait for; else None."""
        lead, views = self.leader(), self.views()
        good = lead and len(views) == 2 and all(
            v.get(lead, {}).get("role") == "leader" and [x["role"] for n, x in v.items() if n != lead and x["state"] == "streaming"] == ["sync_standby"]
            for v in views.values())
        return lead if good else None

    # --- faults ------------------------------------------------------------------------------------------------------
    def rules(self, m, *rules):
        pid = sh("docker", "inspect", "-f", "{{.State.Pid}}", self.name(m))
        for r in rules:
            sh("nsenter", "-t", pid, "-n", "iptables", *r.split())

    def cut(self, m, also_clients=False):
        nets = [f"10.87.{self.k}.0/24"] + ([f"10.88.{self.k}.0/24"] if also_clients else [])
        self.rules(m, *[f"-I INPUT -s {n} ! -d 127.0.0.0/8 ! -i lo -j DROP".replace("! -d 127.0.0.0/8 ", "") for n in nets],
                   *[f"-I OUTPUT -d {n} ! -o lo -j DROP" for n in nets])

    def cut_pair(self, m, other):
        self.rules(m, f"-I INPUT -s {self.ip(other)} -j DROP", f"-I OUTPUT -d {self.ip(other)} -j DROP")

    def heal(self, m): self.rules(m, "-F")
    def docker(self, verb, m, *opts): sh("docker", verb, *opts, self.name(m))

    def signal(self, m, program, sig):
        """program: 'patroni' or 'major' (etcd or nats-server)."""
        sh("docker", "exec", self.name(m), "sh", "-c", f"kill -{sig} $(cat /tmp/{program}.pid)")

    def dcs_leader(self):
        """The machine whose etcd leads, or whose nats-server leads the stream with Patroni's keys."""
        if self.dcs() == "nats":
            return nats_request(self.ip("w"), "$JS.API.STREAM.INFO.KV_wp_postgres", {})["cluster"]["leader"]
        for m in MACHINES:
            with urllib.request.urlopen(f"http://{self.ip(m)}:2379/v3/maintenance/status", b"{}", timeout=2) as r:
                s = json.load(r)
            if s["leader"] == s["header"]["member_id"]:
                return m

    def dcs(self):
        if not hasattr(self, "_dcs"):
            self._dcs = "nats" if "DCS=nats" in sh("docker", "inspect", "-f", "{{range .Config.Env}}{{println .}}{{end}}", self.name("w")) else "etcd"
        return self._dcs

    def sync_key(self):
        """The standby that the majority program names as the one writes wait for, asked at the witness. "?": it has no majority just now."""
        try:
            return self._sync_key()
        except OSError:
            return "?"

    def _sync_key(self):
        if self.dcs() == "nats":
            # Any machine's monitoring port does not show values: asked over the protocol, which is a few lines of text.
            value = nats_request(self.ip("w"), "$JS.API.STREAM.MSG.GET.KV_wp_postgres", {"last_by_subj": "$KV.wp_postgres.service/wp/sync"})
            if "error" in value and value["error"].get("err_code") != 10037:
                return "?"
            text = base64.b64decode(value.get("message", {}).get("data") or "")
            return json.loads(text).get("sync_standby") if text else None
        key = base64.b64encode(b"/service/wp/sync").decode()
        with urllib.request.urlopen(f"http://{self.ip('w')}:2379/v3/kv/range", json.dumps({"key": key}).encode(), timeout=3) as r:
            kvs = json.load(r).get("kvs")
        return json.loads(base64.b64decode(kvs[0]["value"])).get("sync_standby") if kvs else None


def nats_request(host, subject, body):
    with socket.create_connection((host, 4222), timeout=2) as s:
        data, inbox = json.dumps(body).encode(), f"_INBOX.{uuid.uuid4().hex}"
        s.sendall(b'CONNECT {"verbose":false}\r\n' + f"SUB {inbox} 1\r\nPUB {subject} {inbox} {len(data)}\r\n".encode() + data + b"\r\nPING\r\n")
        f = s.makefile("rb")
        while line := f.readline():
            if line.startswith(b"MSG"):
                return json.loads(f.read(int(line.split()[-1])))
    raise OSError("no answer")


class Load:
    """The clients. 'waits' commits wait for the standby, 'local' ones do not. Every answered write is kept with its time."""

    def __init__(self, c, run):
        self.c, self.run, self.acks, self.tasks, self.on, self.pending = c, run, [], [], True, set()
        self.start = time.monotonic()

    async def connect(self, m, kind, timeout=1.0):
        con = await asyncpg.connect(host=self.c.client_ip(m), user="postgres", database="postgres", timeout=timeout, statement_cache_size=0)
        await con.execute(f"SET synchronous_commit = {'on' if kind == 'waits' else 'local'}")
        return con

    async def write(self, con, who, kind, m, n):
        sent = time.monotonic()
        tl = await con.fetchval("INSERT INTO spike(run, who, kind, n) VALUES ($1,$2,$3,$4) RETURNING substr(pg_walfile_name(pg_current_wal_insert_lsn()),1,8)",
                                self.run, who, kind, n)
        self.acks.append((time.monotonic(), sent, who, kind, m, n, int(tl, 16)))

    async def app(self, kind):
        """A node: any server that takes writes, 2 s per write, then another connection; a write without an answer is not repeated."""
        n, con, where = 0, None, None
        while self.on:
            try:
                if con is None:
                    con, where = await self.find(kind)
                    if con is None:
                        await asyncio.sleep(0.1)
                        continue
                n += 1
                t = asyncio.ensure_future(self.write(con, "app", kind, where, n))
                done, _ = await asyncio.wait({t}, timeout=2)
                if not done:
                    con.terminate()
                await t
                await asyncio.sleep(0.01)
            except Exception:
                if con:
                    con.terminate()
                con = None
                await asyncio.sleep(0.05)
        if con:
            con.terminate()

    async def find(self, kind):
        async def one(m):
            con = await self.connect(m, kind)
            if await asyncio.wait_for(con.fetchval("SELECT pg_is_in_recovery() OR current_setting('transaction_read_only')::bool"), 1):
                con.terminate()
                raise ConnectionError
            return con, m
        for r in await asyncio.gather(one("a"), one("b"), return_exceptions=True):
            if not isinstance(r, BaseException):
                return r
        return None, None

    async def probe(self, m, kind):
        """Asks one server for ever, whatever its role. An unanswered write is left open: a machine that wakes up may still answer it."""
        n, con = 0, None
        while self.on:
            try:
                if con is None:
                    con = await self.connect(m, kind)
                n += 1
                t = asyncio.ensure_future(self.write(con, "probe", kind, m, n))
                self.pending.add(t)
                t.add_done_callback(lambda x: (self.pending.discard(x), x.cancelled() or x.exception()))
                done, _ = await asyncio.wait({t}, timeout=2)
                if not done or t.exception():
                    if done and isinstance(t.exception(), asyncpg.ReadOnlySQLTransactionError):
                        await asyncio.sleep(0.05)
                        continue
                    con = None
                await asyncio.sleep(0.03)
            except Exception:
                con = None
                await asyncio.sleep(0.1)

    async def __aenter__(self):
        for kind in ("waits", "local"):
            self.tasks.append(asyncio.create_task(self.app(kind)))
            for m in ("a", "b"):
                self.tasks.append(asyncio.create_task(self.probe(m, kind)))
        return self

    async def __aexit__(self, *_):
        self.on = False
        await asyncio.wait(self.tasks, timeout=5)
        for t in [*self.tasks, *self.pending]:
            t.cancel()


async def until(what, timeout, step=0.3):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        r = await asyncio.to_thread(what)
        if r:
            return r
        await asyncio.sleep(step)
    raise TimeoutError(getattr(what, "__name__", str(what)))


async def one_run(c, case, run):
    primary = await until(c.healthy, 180)
    standby = "b" if primary == "a" else "a"
    con = await asyncpg.connect(host=c.client_ip(primary), user="postgres", database="postgres", timeout=5)
    await con.execute("CREATE TABLE IF NOT EXISTS spike(run text, who text, kind text, n int, node text default inet_server_addr()::text)")
    await con.close()
    do = lambda f, *a, **k: asyncio.to_thread(f, *a, **k)
    note = {}
    async with Load(c, run) as load:
        await asyncio.sleep(3 + random.random() * 2)
        t0 = time.monotonic()
        healed = None
        if case == "kill":
            await do(c.docker, "kill", primary); await wait_write(load, standby, t0, 60); await do(c.docker, "start", primary); healed = time.monotonic()
        elif case == "stop":
            await do(c.docker, "stop", primary, "-t", "90"); await wait_write(load, standby, t0, 60); await do(c.docker, "start", primary); healed = time.monotonic()
        elif case in ("cut-all", "cut-cluster"):
            await do(c.cut, primary, case == "cut-all"); await wait_write(load, standby, t0, 60); await asyncio.sleep(10); await do(c.heal, primary); healed = time.monotonic()
        elif case == "pause":
            await do(c.docker, "pause", primary); await asyncio.sleep(60); await do(c.docker, "unpause", primary); healed = time.monotonic(); note["woke"] = healed - t0
            await asyncio.sleep(15)
        elif case == "patroni-hangs":
            await do(c.signal, primary, "patroni", "STOP"); await asyncio.sleep(45); await do(c.signal, primary, "patroni", "CONT"); healed = time.monotonic(); note["woke"] = healed - t0
            await asyncio.sleep(10)
        elif case == "postgres-dies":
            await do(sh, "docker", "exec", c.name(primary), "sh", "-c", "kill -9 $(head -1 /data/pg/postmaster.pid)"); await asyncio.sleep(25); healed = t0
        elif case == "witness":
            await do(c.docker, "kill", "w"); await asyncio.sleep(25); await do(c.docker, "start", "w"); healed = time.monotonic()
        elif case == "witness-primary":
            await do(c.docker, "kill", "w"); await asyncio.sleep(5); t0 = time.monotonic(); await do(c.docker, "kill", primary); await asyncio.sleep(35)
            note["writes_without_majority"] = sum(1 for a in load.acks if a[4] == standby and a[0] > t0)
            t0 = time.monotonic(); await do(c.docker, "start", "w"); await wait_write(load, standby, t0, 90); await do(c.docker, "start", primary); healed = time.monotonic()
        elif case == "standby":
            await do(c.docker, "kill", standby); await asyncio.sleep(25); await do(c.docker, "start", standby); healed = time.monotonic()
        elif case == "patroni-dies":
            await do(c.signal, primary, "patroni", "KILL"); await asyncio.sleep(30); healed = t0
        elif case == "dcs-leader-dies":
            note["dcs_leader"] = lead = await do(c.dcs_leader); t0 = time.monotonic(); await do(c.signal, lead, "major", "KILL"); await asyncio.sleep(30); healed = t0
        elif case == "dcs-no-majority":
            for m in ("w", standby): await do(c.signal, m, "major", "STOP")
            await asyncio.sleep(60)
            for m in ("w", standby): await do(c.signal, m, "major", "CONT")
            healed = time.monotonic(); await asyncio.sleep(5)
        elif case == "nothing":
            await asyncio.sleep(60); healed = t0
        elif case == "standby-cut":
            await do(c.cut, standby, True); await asyncio.sleep(30); await do(c.heal, standby); healed = time.monotonic()
        elif case == "switchover":
            await do(sh, "docker", "exec", c.name(primary), "/opt/patroni/bin/patronictl", "-c", "/data/patroni.yml", "switchover", "wp", "--leader", primary, "--candidate", standby, "--force")
            await wait_write(load, standby, t0, 60); healed = t0
        elif case == "key-off":
            # The link between the two databases breaks; around the moment the key lets go of the standby, the primary loses everybody.
            await do(c.cut_pair, primary, standby)
            if random.random() < 0.5:
                await until(lambda: not c.sync_key(), 40, 0.02); note["cut"] = "just after the key changed"
            else:
                await asyncio.sleep(random.random() * 6); note["cut"] = "before or after the key changed, by chance"
            await do(c.cut, primary); note["key"] = await do(c.sync_key); note["cut_at"] = time.monotonic() - t0
            await asyncio.sleep(35); await do(c.heal, primary); healed = time.monotonic()
        elif case == "key-on":
            # The standby comes back; at the moment the key names it again, the primary loses everybody.
            await do(c.docker, "kill", standby); await until(lambda: not c.sync_key(), 60); await do(c.docker, "start", standby)
            await until(lambda: c.sync_key() not in (None, "", "?"), 90, 0.02); t0 = time.monotonic(); await do(c.cut, primary); await asyncio.sleep(35); await do(c.heal, primary); healed = time.monotonic()
        else:
            raise SystemExit(f"no case {case}")
        try:
            now = await until(c.healthy, 180)
            note["whole_again"] = time.monotonic() - healed
        except TimeoutError:
            now, note["whole_again"] = None, None
        await asyncio.sleep(2)
    now = now or await until(c.leader, 60)
    return {"case": case, "run": run, "before": primary, "after": now, **note, **await judge(c, load, run, t0, primary, standby, now)}


async def wait_write(load, m, since, timeout):
    """Until server m has answered a write of both kinds."""
    await until(lambda: {a[3] for a in load.acks if a[4] == m and a[0] > since} == {"waits", "local"}, timeout, 0.1)


async def judge(c, load, run, t0, primary, standby, now):
    con = await asyncpg.connect(host=c.client_ip(now), user="postgres", database="postgres", timeout=10)
    have = {(r["who"], r["kind"], r["node"].split("/")[0][-2:] if r["who"] == "probe" else "", r["n"])
            for r in await con.fetch("SELECT who, kind, node, n FROM spike WHERE run = $1", run)}
    await con.close()
    at = {m: str(MACHINES[m]) for m in ("a", "b")}
    out = {}
    for kind in ("waits", "local"):
        app = sorted(a[0] for a in load.acks if a[2] == "app" and a[3] == kind)
        gaps = [(y - x, x - t0) for x, y in zip(app, app[1:])]
        long = max(gaps) if gaps else (None, None)
        answered = [a for a in load.acks if a[3] == kind]
        lost = [a for a in answered if (a[2], kind, at[a[4]] if a[2] == "probe" else "", a[5]) not in have]
        # Two primaries: an answer of one server after the other had answered with a newer timeline.
        both = []
        newest, since = 0, {}
        for a in sorted(load.acks):
            if a[6] > newest:
                newest = a[6]; since[newest] = a[0]
            elif a[6] < newest and a[3] == kind:
                both.append(a)
        out[kind] = {"gap": round(long[0], 3) if gaps else None, "gap_at": round(long[1], 3) if gaps else None, "answered": len(answered), "lost": len(lost),
                     "lost_app": sum(1 for a in lost if a[2] == "app"), "lost_before_fault_s": round(max((t0 - min(a[0] for a in lost)) if lost else 0, 0), 3),
                     "two_primaries": len(both), "two_primaries_s": round(max(a[0] for a in both) - min(since[t] for t in since if t > min(b[6] for b in both)), 3) if both else 0,
                     "two_primaries_first_at": round(min(a[0] for a in both) - t0, 3) if both else None, "two_primaries_last_at": round(max(a[0] for a in both) - t0, 3) if both else None,
                     "lost_not_old_timeline": sum(1 for a in lost if a not in both)}
    return out


async def cost(c):
    """Commits of 1, 100 and 5,000 rows, from 1 and 8 connections, that wait for the standby or do not. 6 s each, both kinds in turns."""
    print("| Rows in a commit | Connections | Commits/s local | Commits/s waits | Median ms local | Median ms waits |\n|---|---|---|---|---|---|")
    p = c.healthy()
    async def worker(kind, rows, end, took):
        con = await asyncpg.connect(host=c.client_ip(p), user="postgres", database="postgres")
        await con.execute(f"SET synchronous_commit = {'on' if kind == 'waits' else 'local'}")
        while time.monotonic() < end:
            t = time.monotonic()
            await con.execute(f"INSERT INTO cost SELECT clock_timestamp(), g, repeat('x', 200) FROM generate_series(1, {rows}) g")
            took.append(time.monotonic() - t)
        await con.close()
    con = await asyncpg.connect(host=c.client_ip(p), user="postgres", database="postgres")
    await con.execute("DROP TABLE IF EXISTS cost; CREATE TABLE cost(at timestamptz, n int, text text)")
    for rows in (1, 100, 5000):
        for n in (1, 8):
            took = {"local": [], "waits": []}
            for _ in range(3):
                for kind in took:
                    end = time.monotonic() + 2
                    await asyncio.gather(*[worker(kind, rows, end, took[kind]) for _ in range(n)])
                    await con.execute("TRUNCATE cost")
            print(f"| {rows} | {n} | " + " | ".join(f"{len(took[k]) / 6:.0f}" for k in took) + " | " + " | ".join(f"{statistics.median(took[k]) * 1e3:.2f}" for k in took) + " |", flush=True)
    await con.execute("DROP TABLE cost")


def report(files):
    rows = {}
    for f in files:
        for line in open(f):
            r = json.loads(line)
            rows.setdefault(r["case"], []).append(r)
    mmm = lambda v: " / ".join(f"{x:.1f}" for x in (min(v), statistics.median(v), max(v))) if v else "-"
    print("| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | "
          "Two primaries: runs, waits | runs, local | longest s | Whole again, s |\n|---|---|---|---|---|---|---|---|---|---|---|")
    for case, rs in rows.items():
        g = {k: [r[k]["gap"] for r in rs if r[k]["gap"] is not None] for k in ("waits", "local")}
        s = lambda k, f: sum(r[k][f] for r in rs)
        print(f"| {case} | {len(rs)} | {sum(1 for r in rs if r['before'] != r['after'])} | {mmm(g['waits'])} | {mmm(g['local'])} | {s('waits', 'lost')} | {s('local', 'lost')} ({max(r['local']['lost'] for r in rs)}) | "
              f"{sum(1 for r in rs if r['waits']['two_primaries'])} | {sum(1 for r in rs if r['local']['two_primaries'])} | {max((r[k]['two_primaries_last_at'] or 0) - (r[k]['two_primaries_first_at'] or 0) for r in rs for k in ('waits', 'local')):.1f} | "
              f"{mmm([r['whole_again'] for r in rs if r.get('whole_again') is not None])} |")


def main():
    cmd, *a = sys.argv[1:]
    if cmd == "report":
        return report(a)
    c = Cluster(int(a[0]))
    if cmd == "down":
        return c.down()
    if cmd == "cost":
        return asyncio.run(cost(c))
    if cmd == "up":
        c.up(a[1] if len(a) > 1 else "etcd", dict(x.split("=", 1) for x in a[2:]))
        t = time.monotonic()
        while not c.healthy():
            if time.monotonic() - t > 180:
                raise SystemExit("not healthy after 180 s")
            time.sleep(1)
        return print("primary", c.healthy(), f"after {time.monotonic() - t:.0f} s")
    if cmd == "run":
        for _ in range(int(a[2])):
            r = asyncio.run(one_run(c, a[1], f"{a[1]}-{time.time_ns()}"))
            with open(a[3], "a") as f:
                f.write(json.dumps(r) + "\n")
            print(json.dumps(r), flush=True)


if __name__ == "__main__":
    main()
