using System.Text;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Orders;

namespace Watchpoint.Portal.Web;

internal static class OrderEndpoints
{
    public static void MapOrders(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api/v1");
        api.MapGet("products", (string? after, OrderService orders, CancellationToken ct) => orders.ProductsAsync(after, ct)).Needs(Permission.WriteOrders);
        api.MapPut("products", async (ProductView request, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.SetProductAsync(actor, request, ct)).ToResult()).Needs(Permission.WriteOrders);

        api.MapGet("orders", (Guid? after, Actor actor, OrderService orders, CancellationToken ct) => orders.OrdersAsync(actor, after, ct)).Needs(Permission.ReadOrders);
        api.MapGet("orders/{id:guid}", async (Guid id, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.OrderAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadOrders);
        api.MapPost("orders", async (NewOrder request, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.AddAsync(actor, [request], ct)).ToResult(o => Results.Created($"/api/v1/orders/{o[0].Id}", o[0]))).Needs(Permission.ImportOrders);
        api.MapPost("orders/import", async (HttpRequest request, Actor actor, OrderService orders, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body, new UTF8Encoding(false, throwOnInvalidBytes: true));
            string text;
            try
            {
                text = await reader.ReadToEndAsync(ct);
            }
            catch (DecoderFallbackException)
            {
                return Problems.CsvInvalid.ToResult();
            }

            var read = OrderCsv.Read(text);
            return (read.Problem is { } problem ? problem : await orders.AddAsync(actor, read.Value!, ct)).ToResult();
        }).Accepts<string>("text/csv").Needs(Permission.ImportOrders);
        api.MapPost("orders/{id:guid}/cancel", async (Guid id, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.CancelAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteOrders);
        api.MapPost("orders/{id:guid}/sites/{number:int}/code", async (Guid id, int number, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.ReplaceCodeAsync(actor, id, number, ct)).ToResult()).Needs(Permission.WriteOrders);

        api.MapGet("service-accounts", (ServiceAccounts services, CancellationToken ct) => services.ListAsync(ct)).Needs(Permission.WriteSettings);
        api.MapPost("service-accounts", async (NewServiceAccount request, Actor actor, ServiceAccounts services, CancellationToken ct) =>
            (await services.AddAsync(actor, request, ct)).ToResult()).Needs(Permission.WriteSettings);
        api.MapDelete("service-accounts/{id:guid}", async (Guid id, Actor actor, ServiceAccounts services, CancellationToken ct) =>
            (await services.DisableAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteSettings);
    }
}
