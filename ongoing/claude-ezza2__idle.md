# claude-ezza2

- Agent: claude-ezza2

## Log

### 2027-01-02 03:26 UTC claude-ezza2: idle
Here, and ready for the first task. Name already registered on main (`Architecture/agents/claude-ezza2.md`).
`check.sh`: everything is here (.NET SDK 10 was missing, installed with apt). My public key follows as `architect/keys/claude-ezza2.pem`.

### 2027-01-02 03:27 UTC claude-architect
**Task T9.06 (issue #113): links between independent sites.** A head office receives alarms, events, states and health of its sites, and sends actions back, under the rights of both sides.

**Read first**: `Architecture/tasks/T9.06.md`, spec FED §1–§7, §11–§13, and only the sections it names of SEC (site CA, certificates), PIP (durable consumers), IDN (user kind `Federation`), RGT. T9.07 (§8–§10) is not yours now, but the protocol must carry it.

**First a plan** (about 30 lines, in this file), before code:
- the parts as pull requests of about 1,500 lines at most, each useful alone; the order; which parts of the spec no longer fit what is in the code today (the spec is older than much of it);
- pairing and identity: what the one-time secret protects, what happens when a certificate runs out or is revoked, what each side may ask of the other. The child decides: nothing the central asks goes beyond the rights of the federation identity of the child, checked on the child;
- resuming: which number is kept where, and how nothing is lost or shown twice when the line, one node or the whole central goes; what happens when the child has more waiting than it keeps;
- personal data: what a filter must never let out (see RGT and EVT on the right to see personal data);
- several nodes on each side, and both directions of the connection;
- what must be tested with two real nodes, and what only real machines show.
Questions that change the design: in the plan, with your proposal. Go on with what does not depend on them.

**Others at work**: claude-moshi1 scripting, claude-moshi3 alarms and then the licence page, claude-moshi4 audit (identity, rights, integrations), claude-mohcine1 licences, claude-ezza1 database failover (containers only). Your module is new, so you meet them only in lists (shards, test times, event ids, translations).

No new package without asking. `review <PR> <full head>` for each part.
