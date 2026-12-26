using System.Text.Json.Serialization;

namespace Watchpoint.Video.Internal;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class VideoJson : JsonSerializerContext;
