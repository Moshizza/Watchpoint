using System.Text.Json.Serialization;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Events.Internal;

/// <summary>Source-generated JSON metadata of the stored event payloads the journal reads.</summary>
[JsonSerializable(typeof(Dictionary<string, WpValue>))]
internal sealed partial class EventsJsonContext : JsonSerializerContext;
