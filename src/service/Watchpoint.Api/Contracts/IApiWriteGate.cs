using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Contracts;

/// <summary>
/// Puts the API in read-only mode (spec API §4, CLU §4): while a gate answers an error, every mutating request under
/// <c>/api/</c> is refused with it, except sign-in and sign-out (<c>/api/v1/auth/</c>), and every response carries the
/// header <see cref="ReadOnlyHeader"/> with the error code, which clients show as a banner. Modules register gates as
/// <see cref="IApiWriteGate"/> singletons (the cluster: <c>cluster.no_quorum</c> while the node is isolated).
/// </summary>
public interface IApiWriteGate
{
    /// <summary>The response header naming why the API is read-only.</summary>
    const string ReadOnlyHeader = "Wp-Read-Only";

    /// <summary>Gets the error writes are refused with, or <see langword="null"/> while writes are allowed.</summary>
    Error? Refusal { get; }
}
