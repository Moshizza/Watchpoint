# Modbus TCP Connector

Connects to Modbus TCP and RTU-over-TCP gateways and field devices using customizable mapping templates.

## Features
- Standard MBAP framing and RTU-over-TCP framing.
- Configurable register and coil polling with intelligent read coalescing.
- Comprehensive data type encodings (bit, integers, floats, BCD, UTF-8 strings, scale and offset, enum mapping).
- Command mapping for coils and holding registers with pulse sequences and verification read-backs.

## Templates
A unit names its template: one of the package (`generic-io-8di-8do`, `generic-analog-4ai`, `energy-meter-basic`) or the `id` of an own one.
Own templates are JSON documents in the setting `templates` of the connection. A template is not read from a file path: copy such a file into `templates`.

## Addresses that a unit does not have
Only the points of a refused address become bad; the others are read on. The address is asked for again after 10 minutes.

## Pulses
A pulse lasts as long as the command says, 0.1 to 60 seconds. When the link is lost meanwhile, the output goes back as soon as the unit can be reached again.
**If the service or the computer is ended by force during a pulse, the output stays on.** Where that is dangerous, use the pulse function of the module itself.
