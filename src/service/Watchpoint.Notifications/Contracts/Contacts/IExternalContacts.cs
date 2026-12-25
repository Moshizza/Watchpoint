using Watchpoint.Kernel.Results;

namespace Watchpoint.Notifications.Contracts.Contacts;

/// <summary>The external contacts, for modules that address one (spec NOT §5).</summary>
public interface IExternalContacts
{
    /// <summary>A contact.</summary>
    /// <param name="id">The contact.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>It, or <c>notifications.contact.not_found</c>.</returns>
    Task<Result<ExternalContact>> GetAsync(ContactId id, CancellationToken ct);

    /// <summary>Every contact.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The contacts by name.</returns>
    Task<IReadOnlyList<ExternalContact>> ListAsync(CancellationToken ct);
}
