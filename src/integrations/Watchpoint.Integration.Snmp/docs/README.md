# SNMP (switches, UPS, sensors)

Polls SNMP v1, v2c and v3 agents, receives their traps and informs, and writes writable objects
(for example to enable or disable a switch port). Every agent is a server of the connection, and
the agent itself is a device `agent` (type *SNMP agent device*) that carries its uptime, restarts
and unmapped notifications. Profiles turn MIB objects and table rows into devices:

| Profile | MIB | Devices |
|---|---|---|
| `generic-mib2` | SNMPv2-MIB | agent attributes (description, name, location, contact), uptime |
| `if-mib-ports` | IF-MIB | one *switch port* per interface: status, speed, traffic, errors; enable/disable |
| `host-resources` | HOST-RESOURCES-MIB | processors and storage |
| `ups-mib-rfc1628` | UPS-MIB | the *UPS*: output source, battery, runtime, voltages, load, alarms |

## Setting up

1. Add a connection of type **SNMP**.
2. Under **Credential sets**, keep `default` (v2c) or add sets. Secrets are entered per set:
   `community:<id>` for v1/v2c, `authKey:<id>` and `privKey:<id>` for v3.
3. Add the agents: address, version, credential set and profiles (interval 60 s, timeout 2 s,
   1 retry by default).
4. Run the connection test: it reads `sysDescr` from up to five agents, counts the rows of each
   profile table and checks the trap port. Unreachable agents are only warnings; v1/v2c
   communities are reported as unencrypted.

## States

An agent that stops answering is `offline` (reason `agentUnreachable`) and its devices `unknown`.
Wrong credentials make it `degraded` with the fault `configError` and a plain reason (for example
*Wrong authentication key or protocol*). Rows that disappear are removed after two polls.

## Traps and informs

Traps are received on UDP 162 (shared by every SNMP connection of the node; the package needs the
`inboundUdp` permission). A trap belongs to the agent whose address or **trap sources** match the
sender. Profiles map known notifications (linkDown/linkUp, UPS alarms) to device events; others
become *Notification received* events with their varbinds. Informs are acknowledged once the event
is stored; repeated informs are acknowledged without a second event. v3 traps must use a user of a
credential set with at least its security level. With **Accept unknown sources**, traps from other
senders go to the server `unknownSources`.

## Site MIBs and profiles

Paste vendor MIB modules under **Site MIBs**; the diagnostic **Check a MIB** shows the parse result
first. Site profiles use the same format as the bundled ones (`profiles/*.json`).

## Diagnostics

`get`, `walk` (≤ 1,000 objects), `set` (logged for the audit trail), `importMib` (check a MIB),
`lookup` (MIB object details), `traps` (last notifications and their outcome) and `stats`
(requests, timeouts, traps by source).
