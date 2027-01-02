# ADR-006 raw results

Output of `tools/spikes/PostgresHa/measure.py report` and `cost`, run on 2027-01-01 and 2027-01-02 on one host (4 processors, 15 GB). Method, cases and decision: [ADR-006](ADR-006-postgres-ha.md).

How to read the tables:
- **waits**: the commit waits for the standby. **local**: it does not.
- **No write answered**: the longest time without an answer in a run. In `patroni-hangs` it differs much from run to run, because a client may find the old primary again.
- **Two primaries**: answers of one server after the other one had answered on a newer timeline; *longest* is from the first to the last of them in a run.
- **Whole again**: from the moment the fault was repaired until both servers agree and the standby is named in the key. It contains a fixed wait of the harness: 15 s in `pause`, 10 s in `patroni-hangs`, 5 s in `dcs-no-majority`, 25 s in `postgres-dies`, 30 s in `patroni-dies` and `dcs-leader-dies`, 60 s in `nothing`.

## 1. A: Patroni with etcd

| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | Two primaries: runs, waits | runs, local | longest s | Whole again, s |
|---|---|---|---|---|---|---|---|---|---|---|
| kill | 10 | 10 | 21.1 / 22.2 / 23.3 | 21.1 / 22.2 / 23.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 7.1 / 7.2 / 9.2 |
| cut-cluster | 10 | 10 | 20.7 / 21.4 / 25.5 | 11.1 / 11.6 / 12.8 | 0 | 11478 (1557) | 0 | 0 | 0.0 | 5.3 / 7.6 / 9.5 |
| patroni-hangs | 10 | 10 | 2.1 / 12.6 / 24.4 | 0.1 / 0.1 / 0.1 | 0 | 27178 (2835) | 0 | 10 | 24.6 | 10.0 / 10.0 / 11.3 |
| pause | 10 | 10 | 22.9 / 22.9 / 24.0 | 22.9 / 22.9 / 24.0 | 0 | 21 (3) | 0 | 10 | 0.3 | 15.0 / 15.0 / 15.0 |
| stop | 10 | 10 | 2.5 / 2.5 / 4.7 | 2.5 / 2.5 / 4.7 | 0 | 0 (0) | 0 | 0 | 0.0 | 5.0 / 5.1 / 5.4 |
| key-off | 10 | 6 | 21.8 / 23.7 / 26.9 | 11.2 / 12.7 / 26.9 | 0 | 7627 (1555) | 0 | 0 | 0.0 | 4.5 / 7.6 / 9.1 |
| cut-all | 10 | 10 | 21.8 / 22.9 / 24.0 | 21.8 / 22.9 / 24.0 | 0 | 1 (1) | 0 | 0 | 0.0 | 5.4 / 9.4 / 9.6 |
| witness-primary | 10 | 10 | 57.8 / 58.8 / 60.3 | 57.8 / 58.8 / 60.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 7.0 / 9.1 / 9.4 |
| witness | 10 | 0 | 0.0 / 0.0 / 0.1 | 0.0 / 0.0 / 0.1 | 0 | 0 (0) | 0 | 0 | 0.0 | 0.0 / 0.0 / 0.0 |
| postgres-dies | 10 | 0 | 1.4 / 2.7 / 3.5 | 0.7 / 1.6 / 2.5 | 0 | 0 (0) | 0 | 0 | 0.0 | 25.1 / 25.1 / 25.1 |
| key-on | 10 | 10 | 20.3 / 22.5 / 22.8 | 4.9 / 8.2 / 11.3 | 0 | 15539 (1778) | 0 | 0 | 0.0 | 8.7 / 9.0 / 9.2 |
| standby | 10 | 0 | 0.2 / 1.0 / 1.9 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.7 / 5.7 / 6.6 |
| switchover | 10 | 10 | 1.5 / 1.5 / 1.5 | 1.5 / 1.5 / 1.5 | 0 | 0 (0) | 0 | 0 | 0.0 | 7.7 / 7.8 / 8.0 |
| standby-cut | 10 | 0 | 6.1 / 6.1 / 7.1 | 0.0 / 0.0 / 0.1 | 0 | 0 (0) | 0 | 0 | 0.0 | 13.1 / 13.9 / 15.0 |
| patroni-dies | 10 | 0 | 0.0 / 0.0 / 0.1 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.2 |
| dcs-leader-dies | 10 | 0 | 0.0 / 0.0 / 0.1 | 0.0 / 0.0 / 0.1 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.1 |
| dcs-no-majority | 10 | 0 | 0.0 / 0.1 / 0.2 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 5.0 / 5.0 / 5.3 |

## 2. B: Patroni with our NATS servers (the adapter as it is in the folder)

| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | Two primaries: runs, waits | runs, local | longest s | Whole again, s |
|---|---|---|---|---|---|---|---|---|---|---|
| kill | 10 | 10 | 21.0 / 21.6 / 22.3 | 21.1 / 21.6 / 22.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.9 / 7.1 / 9.0 |
| patroni-hangs | 10 | 10 | 2.1 / 13.0 / 25.0 | 0.1 / 0.1 / 0.1 | 0 | 27763 (2852) | 0 | 10 | 24.9 | 10.0 / 10.0 / 10.1 |
| cut-cluster | 10 | 10 | 20.3 / 21.2 / 22.1 | 8.9 / 11.1 / 11.7 | 0 | 12256 (1403) | 0 | 0 | 0.0 | 9.2 / 24.2 / 31.4 |
| pause | 10 | 10 | 21.8 / 22.9 / 22.9 | 21.8 / 22.9 / 22.9 | 0 | 11 (2) | 1 | 10 | 0.1 | 15.0 / 15.0 / 15.0 |
| stop | 10 | 10 | 1.1 / 1.2 / 2.3 | 1.2 / 1.2 / 2.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.8 / 4.9 / 4.9 |
| cut-all | 10 | 10 | 21.8 / 22.9 / 22.9 | 21.8 / 22.9 / 22.9 | 0 | 0 (0) | 0 | 0 | 0.0 | 9.3 / 20.3 / 33.4 |
| witness-primary | 10 | 10 | 45.6 / 49.3 / 51.0 | 45.6 / 49.3 / 51.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 7.0 / 7.1 / 9.0 |
| key-off | 10 | 2 | 22.0 / 37.3 / 48.7 | 11.1 / 37.3 / 48.7 | 0 | 2823 (1568) | 0 | 0 | 0.0 | 6.8 / 22.7 / 117.2 |
| witness | 10 | 0 | 0.0 / 0.0 / 0.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 0.0 / 0.0 / 0.0 |
| key-on | 10 | 10 | 22.1 / 22.1 / 22.2 | 11.1 / 11.1 / 11.3 | 0 | 12772 (1297) | 0 | 0 | 0.0 | 10.3 / 17.2 / 23.3 |
| standby | 10 | 0 | 0.3 / 0.8 / 1.8 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.2 / 5.4 / 6.0 |
| standby-cut | 10 | 0 | 6.1 / 6.1 / 6.6 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 14.0 / 22.4 / 32.0 |
| postgres-dies | 10 | 0 | 1.2 / 2.5 / 3.2 | 0.9 / 1.7 / 2.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 25.1 / 25.1 / 25.2 |
| dcs-leader-dies | 10 | 0 | 0.0 / 0.0 / 0.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.1 |
| switchover | 10 | 10 | 1.1 / 1.1 / 1.2 | 1.1 / 1.1 / 1.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 6.8 / 7.1 / 7.1 |
| patroni-dies | 10 | 0 | 0.0 / 0.0 / 0.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.1 |
| dcs-no-majority | 10 | 0 | 0.0 / 0.0 / 1.1 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 5.0 / 5.0 / 7.3 |

The one run with an answer of two primaries among the writes that wait (`pause`), and the one in §3, are explained in [ADR-006 §4.2](ADR-006-postgres-ha.md#42-the-two-hard-rules).
`key-off` has one run that was whole again only after 117 s. Its cause was not looked for.

## 3. B under load on the log

5,000 records a second:

| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | Two primaries: runs, waits | runs, local | longest s | Whole again, s |
|---|---|---|---|---|---|---|---|---|---|---|
| dcs-leader-dies | 10 | 0 | 0.0 / 0.1 / 0.1 | 0.0 / 0.1 / 0.1 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.2 |
| nothing | 10 | 0 | 0.1 / 0.1 / 0.2 | 0.1 / 0.1 / 0.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 60.0 / 60.0 / 60.0 |
| pause | 10 | 10 | 21.8 / 22.9 / 23.0 | 21.8 / 22.9 / 22.9 | 0 | 12 (2) | 1 | 10 | 0.2 | 15.0 / 15.1 / 15.1 |
| kill | 10 | 10 | 21.1 / 22.1 / 22.3 | 21.1 / 22.2 / 22.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 6.9 / 7.1 / 9.1 |
| cut-cluster | 10 | 10 | 20.2 / 21.0 / 22.0 | 9.9 / 11.2 / 11.8 | 0 | 11293 (1384) | 0 | 0 | 0.0 | 11.1 / 21.3 / 35.1 |

20,000 records a second:

| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | Two primaries: runs, waits | runs, local | longest s | Whole again, s |
|---|---|---|---|---|---|---|---|---|---|---|
| nothing | 10 | 0 | 0.1 / 0.1 / 0.3 | 0.1 / 0.1 / 0.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 60.0 / 60.0 / 60.0 |
| kill | 10 | 10 | 21.1 / 22.2 / 22.2 | 21.1 / 22.2 / 22.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 6.9 / 7.1 / 9.2 |
| cut-cluster | 10 | 10 | 20.4 / 21.6 / 22.2 | 9.0 / 11.1 / 12.3 | 0 | 11932 (1428) | 0 | 0 | 0.0 | 23.1 / 31.1 / 33.3 |
| dcs-leader-dies | 10 | 0 | 0.1 / 0.1 / 0.2 | 0.1 / 0.1 / 0.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.2 |
| pause | 10 | 10 | 21.8 / 22.9 / 24.0 | 21.8 / 22.9 / 24.0 | 0 | 25 (14) | 0 | 10 | 0.5 | 15.0 / 15.0 / 16.0 |

What the log itself did in that time, in measurements of one minute each, over all faults:

| Asked for, records/s | Minutes | Answered/s: least / median | 99 of 100 within, ms: median / most | Longest, s | Refused |
|---|---|---|---|---|---|
| 5,000 | 47 | 4,924 / 5,000 | 6.1 / 92.9 | 7.71 | 0 |
| 20,000 | 48 | 16,019 / 19,998 | 43.2 / 119.2 | 7.57 | 0 |

## 4. B before the third correction of the adapter (ADR-006 §7.2)

Kept because it shows the mistake: in `dcs-no-majority` a healthy primary stepped down.

| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | Two primaries: runs, waits | runs, local | longest s | Whole again, s |
|---|---|---|---|---|---|---|---|---|---|---|
| kill | 10 | 10 | 21.0 / 22.2 / 23.2 | 21.0 / 22.2 / 23.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.9 / 6.9 / 7.2 |
| cut-cluster | 10 | 10 | 20.3 / 21.0 / 22.0 | 11.1 / 11.1 / 12.3 | 0 | 11085 (1237) | 0 | 0 | 0.0 | 13.2 / 24.2 / 33.3 |
| patroni-hangs | 10 | 10 | 2.1 / 12.7 / 24.7 | 0.1 / 0.1 / 0.1 | 0 | 27062 (2797) | 0 | 10 | 24.7 | 10.0 / 10.0 / 10.0 |
| pause | 10 | 10 | 21.8 / 22.4 / 24.0 | 21.8 / 21.8 / 24.0 | 0 | 12 (2) | 0 | 10 | 0.1 | 15.0 / 15.0 / 15.1 |
| stop | 10 | 10 | 1.2 / 1.2 / 3.4 | 1.2 / 1.2 / 3.4 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.6 / 4.9 / 5.0 |
| cut-all | 10 | 10 | 21.8 / 22.9 / 24.0 | 21.8 / 22.9 / 24.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 9.1 / 20.1 / 35.2 |
| witness-primary | 10 | 10 | 39.8 / 44.2 / 47.3 | 39.8 / 44.2 / 47.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 7.1 / 9.0 / 9.1 |
| key-off | 10 | 6 | 22.6 / 25.1 / 42.4 | 11.1 / 12.1 / 42.4 | 0 | 9016 (1598) | 0 | 0 | 0.0 | 9.5 / 22.0 / 27.4 |
| witness | 10 | 0 | 0.0 / 0.0 / 0.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 0.0 / 0.0 / 0.0 |
| key-on | 10 | 10 | 22.1 / 22.1 / 22.2 | 11.1 / 11.1 / 11.3 | 0 | 12592 (1272) | 0 | 0 | 0.0 | 8.4 / 18.4 / 32.3 |
| standby | 10 | 0 | 0.1 / 1.3 / 1.8 | 0.0 / 0.0 / 0.1 | 0 | 0 (0) | 0 | 0 | 0.0 | 4.2 / 5.2 / 6.1 |
| standby-cut | 10 | 0 | 6.1 / 6.5 / 7.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 13.3 / 29.4 / 33.7 |
| postgres-dies | 10 | 0 | 0.6 / 2.0 / 3.3 | 0.5 / 1.8 / 2.3 | 0 | 0 (0) | 0 | 0 | 0.0 | 25.1 / 25.1 / 25.1 |
| dcs-leader-dies | 10 | 0 | 0.0 / 0.0 / 0.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.1 |
| switchover | 10 | 10 | 1.1 / 1.2 / 1.2 | 1.1 / 1.2 / 1.2 | 0 | 0 (0) | 0 | 0 | 0.0 | 6.9 / 7.2 / 7.4 |
| patroni-dies | 10 | 0 | 0.0 / 0.0 / 0.0 | 0.0 / 0.0 / 0.0 | 0 | 0 (0) | 0 | 0 | 0.0 | 30.1 / 30.1 / 30.2 |
| dcs-no-majority | 10 | 0 | 0.0 / 2.0 / 2.8 | 0.0 / 2.0 / 2.6 | 0 | 0 (0) | 0 | 0 | 0.0 | 5.0 / 9.5 / 11.7 |

## 5. A with the times Patroni starts with (`ttl` 30, `loop_wait` 10, `retry_timeout` 10)

| Case | Runs | Other primary after it | No write answered, waits: min / median / max s | the same, local | Answered and lost: waits | local (most in a run) | Two primaries: runs, waits | runs, local | longest s | Whole again, s |
|---|---|---|---|---|---|---|---|---|---|---|
| kill | 10 | 10 | 24.4 / 25.5 / 35.5 | 24.4 / 25.5 / 35.5 | 0 | 0 (0) | 0 | 0 | 0.0 | 13.2 / 13.3 / 23.3 |

## 6. What waiting costs

| Rows in a commit | Connections | Commits/s local | Commits/s waits | Median ms local | Median ms waits |
|---|---|---|---|---|---|
| 1 | 1 | 2517 | 903 | 0.33 | 1.03 |
| 1 | 8 | 9301 | 6298 | 0.78 | 1.17 |
| 100 | 1 | 1655 | 655 | 0.53 | 1.41 |
| 100 | 8 | 3736 | 3045 | 1.78 | 2.25 |
| 5000 | 1 | 126 | 82 | 7.23 | 10.26 |
| 5000 | 8 | 145 | 118 | 51.96 | 65.74 |
