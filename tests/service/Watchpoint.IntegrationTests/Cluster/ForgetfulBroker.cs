using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// The broker of a node of which the first search by time in every stream is answered by a server that has not got the records yet
/// (spec PIP §8.3).
/// </summary>
[SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives from it.")]
internal class ForgetfulBroker : DispatchProxy
{
    private readonly ConcurrentDictionary<string, bool> _searched = new();
    private ILogBroker _broker = null!;

    public static ILogBroker Over(ILogBroker broker)
    {
        var proxy = Create<ILogBroker, ForgetfulBroker>();
        ((ForgetfulBroker)(object)proxy)._broker = broker;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(ILogBroker.FindSequenceAsync) && _searched.TryAdd(string.Join(' ', [args![0], .. (IReadOnlyList<string>)args[1]!]), true))
        {
            throw new BrokerUnavailableException("the server that searched is behind");
        }

        return targetMethod.Invoke(_broker, BindingFlags.DoNotWrapExceptions, null, args, null);
    }
}
