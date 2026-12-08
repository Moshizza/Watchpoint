# Network checks (ping, TCP, HTTP)

Supervises the reachability of IP equipment that has no richer integration (switches, recorders,
cameras, controllers, servers) and of HTTP(S) endpoints. Every target becomes a device:

| Check | Device type | Measures |
|---|---|---|
| `icmp` (ping) | Network host | round-trip time (median), packet loss |
| `tcp` | TCP service | connect time |
| `http` | HTTP endpoint | status code, response time, content match, certificate expiry |

## Setting up

1. Add a connection of type **Network checks**.
2. Set the defaults (interval 30 s, timeout 2 s, 3 echo requests, down after 3 failed rounds, up
   after 2 good rounds, degraded above 200 ms or 20 % loss).
3. Add the targets in the table, or import a CSV with the columns `id, name, kind, address, port,
   parent, interval, timeout`.
4. Run the connection test: it checks up to five targets. Unreachable targets are only warnings.

## States

`unknown` → `down` after *down after* consecutive failed rounds; → `up` after *up after* good
rounds. A slow, lossy, or content-mismatched round makes an up target `degraded` immediately.
When a target's **depends on** target is down, it reports `unknown` (reason `parentDown`) instead
of `down`, so a failed switch raises one alarm, not one per device behind it.

## HTTP

- `expectedStatus`: ranges and lists, e.g. `200-399` or `200,204`.
- `contentMatch`: a regular expression looked for in the first 64 KB (GET only).
- TLS trust: system store, a custom CA or a public-key pin. Errors are never ignored.
- `http://` URLs need **Allow plain HTTP**.
- Header values can use `{{secret}}`, replaced by the **Header secret** (never logged).
- A certificate warning event is raised once a day from *certificate warning days* before expiry.

## Linux and ICMP

ICMP uses unprivileged ICMP sockets when `net.ipv4.ping_group_range` includes the service group
(the installer sets it), else the `ping` utility. If neither works the connection test says
*ICMP is not permitted on this host*.

## Diagnostics

`checkNow` (one raw round), `traceroute` (TTL-limited echos, ≤ 60 s), `resolve` (DNS), `summary`
(counts by state, skipped rounds, average check duration).
