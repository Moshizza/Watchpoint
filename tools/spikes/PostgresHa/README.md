# Spike T9.04: who decides which PostgreSQL server is the primary

Results and decision: [ADR-006](../../../Architecture/decisions/ADR-006-postgres-ha.md). Nothing of this is part of the product.

**For a development machine only**: no passwords, no TLS. It needs Linux, root, Docker, `iptables`, `nsenter` and Python 3 with the Python package index in reach.

```
tools/spikes/PostgresHa/build.sh /tmp/wpha                       # the image of a machine, and a Python environment in /tmp/wpha/venv
/tmp/wpha/venv/bin/pip install asyncpg nats-py
cd tools/spikes/PostgresHa
/tmp/wpha/venv/bin/python measure.py up 1 etcd                   # cluster 1; or: up 1 nats
/tmp/wpha/venv/bin/python measure.py run 1 pause 10 /tmp/a.jsonl # a case, ten times, about a minute each
/tmp/wpha/venv/bin/python measure.py report /tmp/a.jsonl
/tmp/wpha/venv/bin/python measure.py cost 1                      # commits that wait against commits that do not
/tmp/wpha/venv/bin/python logload.py 10.87.1.13 5000 60          # load on the log, only with nats
/tmp/wpha/venv/bin/python measure.py down 1
```

Cases: `kill`, `stop`, `switchover`, `cut-all`, `cut-cluster` (clients still reach the old primary), `pause`, `patroni-hangs`, `patroni-dies`, `postgres-dies`, `witness`, `witness-primary`,
`standby`, `standby-cut`, `key-off`, `key-on`, `dcs-leader-dies`, `dcs-no-majority`, `nothing`. Four clusters at a time are fine on four processors.

| File | What |
|---|---|
| `measure.py` | Starts the machines, breaks them, writes all the time and counts |
| `machine.sh`, `Dockerfile`, `sitecustomize.py` | What runs on a machine; the last one makes the clock of Patroni wrong |
| `adapter/nats.py` | Candidate B: Patroni's lock in our JetStream servers |
| `cancel.cs` | What Npgsql answers when nobody waits for the standby any more |
