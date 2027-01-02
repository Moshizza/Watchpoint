# schemas/proto — Protocol Buffers

| File | Package | Used by |
|---|---|---|
| `values.proto` | `watchpoint.values.v1` | Kernel values (`WpValue`, errors) on any host link (`Watchpoint.Kernel.Protobuf`) |
| `integration_host.proto` | `watchpoint.host.v1` | Host link between the node and integration hosts ([spec IHO §5](../../Architecture/specs/IHO-integration-host.md)) |
| `federation.proto` | `watchpoint.federation.v1` | Link between two independent sites ([spec FED §5](../../Architecture/specs/FED-federation.md)) |

## Compatibility baseline

`descriptors/integration_host.pb` and `descriptors/federation.pb` are the published protocols (a `FileDescriptorSet` with imports). Tests IHO-U-002 and FED-U-079 check that
every message, field (number, name, type, label) and enum value in it still exists unchanged in the current `.proto` files:
add fields and messages freely, never renumber, retype or remove one (reserve it instead).

Refresh the baseline only when a protocol version is published (Hello `max_protocol` raised), with the `protoc` of Grpc.Tools:

```bash
protoc --proto_path=schemas/proto --descriptor_set_out=schemas/proto/descriptors/integration_host.pb --include_imports schemas/proto/integration_host.proto
```
