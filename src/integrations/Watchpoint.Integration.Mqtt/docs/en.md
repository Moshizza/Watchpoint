# MQTT Connector

Connects to MQTT brokers, receives topics, maps to properties and events.

## Connecting

- TLS is used unless it is switched off. A broker without TLS needs "Use TLS" off **and** "Allow plain TCP" on: the
  password and the messages then cross the network in clear.
- Without a port, 8883 is used with TLS and 1883 without.
- The broker's certificate is checked against the computer's trusted authorities (`system`), your own authority
  (`customCa`, including the host name) or one certificate's SHA-256 fingerprint (`pin`).
- The password, the client certificate and its key are secrets of the connection.
- With "Clean session" off, the broker keeps QoS 1 and 2 messages while the connection is away (MQTT 5: for a day).

## Events

An event that must not be lost needs a rule with `qos` 1 or 2, and a publisher that sends it so. At QoS 0 the broker may
drop messages, and messages arriving faster than they are processed pile up in memory.

## Diagnostics

The connection's Diagnostics tab listens to topics, tests a mapping rule against a payload without publishing anything,
publishes a message (after a confirmation) and shows the message counters.
