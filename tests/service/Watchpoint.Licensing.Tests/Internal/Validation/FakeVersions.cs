using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>The versions of a configuration, of which only the first is asked for.</summary>
internal sealed class FakeVersions(DateTimeOffset? first) : IVersionService
{
    public Task<Result<ConfigVersionDetail>> GetAsync(long version, CancellationToken ct) => Task.FromResult<Result<ConfigVersionDetail>>(version == 1 && first is { } at
        ? new ConfigVersionDetail(new ConfigVersion(1, at, UserId.New(), null, DraftId.New(), new Dictionary<string, int>()), [], [])
        : Error.Create(ErrorKind.NotFound, "config.version.not_found"));

    public Task<Page<ConfigVersion>> ListAsync(VersionQuery query, PageRequest page, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<DraftId>> CreateRollbackDraftAsync(long version, UserId actor, bool restore, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<JsonElement>> GetObjectAtVersionAsync(ConfigObjectRef obj, long version, CancellationToken ct) => throw new NotSupportedException();
}
