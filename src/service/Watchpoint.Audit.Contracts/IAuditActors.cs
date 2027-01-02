namespace Watchpoint.Audit.Contracts;

/// <summary>Knows from where a person acts now: for the modules that have only the id of who does something (spec AUD §4).</summary>
public interface IAuditActors
{
    /// <summary>
    /// A person, with the client, the workstation and the address of the request that is being answered when it is theirs. A request that nobody is signed in to,
    /// such as one that chooses a new password, gives its address only; somebody else's request gives nothing.
    /// </summary>
    /// <param name="id">The user id.</param>
    /// <returns>The actor.</returns>
    AuditActor User(Guid id);
}

/// <summary>For the hosts without an audit trail.</summary>
public static class AuditActors
{
    /// <summary>The person, with what <paramref name="actors"/> knows.</summary>
    /// <param name="actors">Who knows; <see langword="null"/> when nobody does.</param>
    /// <param name="id">The user id.</param>
    /// <returns>The actor.</returns>
    public static AuditActor Of(this IAuditActors? actors, Guid id) => actors?.User(id) ?? AuditActor.User(id, id.ToString("D"));
}
