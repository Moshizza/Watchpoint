using Microsoft.Extensions.Logging;

namespace Watchpoint.Integration.Simulator;

internal static partial class SimLog
{
    [LoggerMessage(EventId = 5001, EventName = "SimulatorSiteGenerated", Level = LogLevel.Information, Message = "Simulator site generated: profile {Profile}, seed {Seed}, {Devices} devices")]
    public static partial void SimulatorSiteGenerated(ILogger logger, string profile, int seed, int devices);

    [LoggerMessage(EventId = 5002, EventName = "SimulatorConnected", Level = LogLevel.Information, Message = "Simulator connected to {Url}")]
    public static partial void SimulatorConnected(ILogger logger, string url);

    [LoggerMessage(EventId = 5003, EventName = "SimulatorConnectionLost", Level = LogLevel.Warning, Message = "Simulator connection lost: {Reason}")]
    public static partial void SimulatorConnectionLost(ILogger logger, string reason);

    [LoggerMessage(EventId = 5010, EventName = "SimulatorCommandExecuted", Level = LogLevel.Debug, Message = "Command {Command} on {Device} → {Outcome}")]
    public static partial void SimulatorCommandExecuted(ILogger logger, string command, string device, string outcome);

    [LoggerMessage(EventId = 5011, EventName = "SimulatorHeldEventsKept", Level = LogLevel.Debug, Message = "{Count} events of devices not imported yet are caught up again at the next start")]
    public static partial void SimulatorHeldEventsKept(ILogger logger, Exception exception, int count);

    [LoggerMessage(EventId = 5012, EventName = "SimulatorHeldEventsUnprotected", Level = LogLevel.Warning, Message = "{Count} more events of devices not imported yet than can be remembered: a crash or stop within the next seconds loses them")]
    public static partial void SimulatorHeldEventsUnprotected(ILogger logger, int count);
}
