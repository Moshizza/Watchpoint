using NATS.Client.Core;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary>The options of <see cref="NatsConnectionProvider"/> for other modules' connections.</summary>
internal sealed class EventLogConnectionOptions(EventLogEndpoint endpoint, PipelineOptions options) : IEventLogConnectionOptions
{
    public NatsOpts Create(string clientName) => NatsConnectionProvider.BuildOptions(endpoint, clientName, options);
}
