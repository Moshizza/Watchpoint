using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Tests.Support;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>
/// The check that every test host of the API has without asking for it: an endpoint answers what it names (spec API §5.7). Nothing here switches it on; a test
/// project that lost it would fail nowhere else.
/// </summary>
public sealed class AnswerTypesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/right", HttpStatusCode.OK, "\"name\":\"a\"")]
    [InlineData("/silent", HttpStatusCode.OK, "\"name\":\"a\"")]
    [InlineData("/wrong", HttpStatusCode.InternalServerError, "GET /wrong does not answer what it names (Other):\n/name: Other does not have it\n/size: is missing, Other says always")]
    [InlineData("/status", HttpStatusCode.InternalServerError, "GET /status answers 202, but names only 200")]
    [InlineData("/body", HttpStatusCode.InternalServerError, "GET /body answers 200 with JSON, but names no type for it")]
    [InlineData("/empty", HttpStatusCode.InternalServerError, "GET /empty answers 200 without a body, but names Named")]
    [InlineData("/refused", HttpStatusCode.NotFound, "")]
    public async Task API_U_110_A_test_host_refuses_an_answer_that_is_not_what_the_endpoint_names(string path, HttpStatusCode status, string body)
    {
        await using var host = await ApiHost.StartAsync(app =>
        {
            app.MapGet("/right", () => ApiResults.Ok(new Named("a"))).Produces<Named>().AllowAnonymous();
            app.MapGet("/silent", () => ApiResults.Ok(new Named("a"))).AllowAnonymous();
            app.MapGet("/wrong", () => ApiResults.Ok(new Named("a"))).Produces<Other>().AllowAnonymous();
            app.MapGet("/status", () => Results.Json(new Named("a"), ApiJson.Options, statusCode: StatusCodes.Status202Accepted)).Produces<Named>().AllowAnonymous();
            app.MapGet("/body", () => ApiResults.Ok(new Named("a"))).Produces(StatusCodes.Status200OK).AllowAnonymous();
            app.MapGet("/empty", () => Results.Ok()).Produces<Named>().AllowAnonymous();
            app.MapGet("/refused", () => Results.NotFound()).Produces<Named>().AllowAnonymous();
        });

        using var answer = await host.Client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        answer.StatusCode.ShouldBe(status);
        (await answer.Content.ReadAsStringAsync(Ct)).ShouldContain(body);
    }

    internal sealed record Named(string Name);

    internal sealed record Other(int Size);
}
