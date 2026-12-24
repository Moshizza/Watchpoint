using System.Collections.Concurrent;
using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Storage;

namespace Watchpoint.Reports.Internal;

/// <summary>The templates a person can run, and previews. One time limit covers the wait, the queries and the rendering.</summary>
internal sealed class ReportService(TemplateStore templates, ReportExecutor executor, HtmlRenderer renderer, TimeProvider time, ReportAudit audit) : IDisposable
{
    /// <summary>The most rows of a table in a preview.</summary>
    public const int PreviewRows = 200;

    /// <summary>How many previews a node makes at the same time.</summary>
    public const int MaxPreviews = 2;

    private readonly SemaphoreSlim _running = new(MaxPreviews, MaxPreviews);
    private readonly ConcurrentDictionary<UserId, byte> _readers = new();

    public TimeSpan PreviewTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public void Dispose() => _running.Dispose();

    /// <summary>The templates whose sources the reader may all use.</summary>
    public async Task<IReadOnlyList<StoredTemplate>> ListAsync(ICurrentUser reader, CancellationToken ct)
    {
        List<StoredTemplate> list = [];
        foreach (var template in (await templates.GetAsync(ct).ConfigureAwait(false)).Values.OrderBy(t => t.Template.Key, StringComparer.Ordinal))
        {
            if (await executor.ForbiddenSourceAsync(template.Template, reader, ct).ConfigureAwait(false) is null)
            {
                list.Add(template);
            }
        }

        return list;
    }

    public async Task<Result<StoredTemplate>> GetAsync(string key, ICurrentUser reader, CancellationToken ct) =>
        !(await templates.GetAsync(ct).ConfigureAwait(false)).TryGetValue(key, out var template) ? ReportErrors.TemplateNotFound(key)
        : await executor.ForbiddenSourceAsync(template.Template, reader, ct).ConfigureAwait(false) is { } source ? ReportErrors.SourceForbidden(source)
        : template;

    public async Task<Result<string>> PreviewAsync(string key, IReadOnlyDictionary<string, JsonElement> parameters, string culture, string timeZone, ICurrentUser reader, CancellationToken ct)
    {
        if (!(await GetAsync(key, reader, ct).ConfigureAwait(false)).TryGetValue(out var template, out var error))
        {
            return error;
        }

        if (!_readers.TryAdd(reader.UserId, 0))
        {
            return ReportErrors.Busy();
        }

        try
        {
            using var clock = new CancellationTokenSource(PreviewTimeout, time);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
            try
            {
                await _running.WaitAsync(limit.Token).ConfigureAwait(false);
                try
                {
                    var request = new ReportRequest(template.Template, parameters, ReportTexts.LanguageOf(culture), timeZone, PreviewRows);
                    if (!(await executor.RunAsync(request, reader, limit.Token).ConfigureAwait(false)).TryGetValue(out var data, out error))
                    {
                        return error;
                    }

                    var html = renderer.Render(data, limit.Token);
                    await audit.WriteAsync(template, data, reader, limit.Token).ConfigureAwait(false);
                    return html;
                }
                finally
                {
                    _running.Release();
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return ReportErrors.Timeout((int)PreviewTimeout.TotalSeconds);
            }
        }
        finally
        {
            _readers.TryRemove(reader.UserId, out _);
        }
    }
}
