using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Internal.Queries;
using Watchpoint.Kernel.Results;

namespace Watchpoint.History.Contracts;

/// <summary><c>POST /api/v1/history/series</c> (spec HIS §7.1): the recorded numbers of up to 100 properties, in buckets.</summary>
public static class HistorySeriesEndpoints
{
    /// <summary>Maps the endpoint.</summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapHistorySeriesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGroup("/api/v1/history/series").WithTags("History")
            .MapPost("/", ReadAsync).RequirePermission(HistorySeriesReader.Permission).Heavy().Produces<SeriesResponseDto>().WithName("History_Series")
            .WithSummary("Minimum, average and maximum per bucket of up to 100 properties");
        return endpoints;
    }

    /// <summary>One value wanted.</summary>
    internal sealed record SeriesItemDto(Guid Device, string? Property);

    /// <summary>The request: <paramref name="Bucket"/> in seconds.</summary>
    internal sealed record SeriesRequestDto(IReadOnlyList<SeriesItemDto>? Items, DateTimeOffset From, DateTimeOffset To, int Bucket);

    /// <summary>
    /// A bucket in which the value was known; any other has no point, which is a gap. <paramref name="Carried"/>: nothing was stored in it, the
    /// value stored before still held.
    /// </summary>
    internal sealed record SeriesPointDto(DateTimeOffset Time, decimal Min, decimal Avg, decimal Max, int Count, bool Carried);

    /// <summary>The line of one item: its points, or why there are none.</summary>
    internal sealed record SeriesLineDto(Guid Device, string Property, IReadOnlyList<SeriesPointDto>? Points,
        string? Error);

    internal sealed record SeriesResponseDto(IReadOnlyList<SeriesLineDto> Series);

    private static async Task<IResult> ReadAsync(SeriesRequestDto? body, HttpContext http, HistorySeriesReader reader)
    {
        if (body?.Items is not { } items)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/items")]));
        }

        var read = await reader.ReadAsync(http.CurrentUser(), [.. items.Select(i => (i.Device, i.Property ?? string.Empty))],
            body.From, body.To, body.Bucket, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(read, lines => Results.Json(
            new SeriesResponseDto([.. lines.Select(l => new SeriesLineDto(l.Device, l.Property,
                l.Points is null ? null : [.. l.Points.Select(p => new SeriesPointDto(p.Time, p.Min, p.Avg, p.Max, p.Count, p.Carried))],
                l.Points is null ? HistoryErrors.SeriesNotFoundCode : null))]),
            ApiJson.Options));
    }
}
