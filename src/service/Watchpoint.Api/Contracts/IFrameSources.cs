namespace Watchpoint.Api.Contracts;

/// <summary>Origins the UI may show in a frame, named by a module for the content security policy (spec DSK §5, SYN §4).</summary>
public interface IFrameSources
{
    /// <summary>Gets the origins, each <c>https://host[:port]</c>.</summary>
    IReadOnlyList<string> Origins { get; }
}
