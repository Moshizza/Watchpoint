using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Orders;

namespace Watchpoint.Portal.Web;

internal static class OrderEndpoints
{
    private const int LongestFile = 256 * 1024;

    public static void MapOrders(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api/v1");
        api.MapGet("products", (string? after, OrderService orders, CancellationToken ct) => orders.ProductsAsync(after, ct)).Needs(Permission.WriteOrders).Answers<IReadOnlyList<ProductView>>("listProducts");
        api.MapPut("products", async (ProductView request, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.SetProductAsync(actor, request, ct)).ToResult()).Needs(Permission.WriteOrders).Answers<ProductView>("setProduct");

        api.MapGet("orders", (string? search, Guid? after, Actor actor, OrderService orders, CancellationToken ct) => orders.OrdersAsync(actor, search, after, ct)).Needs(Permission.ReadOrders).Answers<IReadOnlyList<OrderView>>("listOrders");
        api.MapGet("orders/{id:guid}", async (Guid id, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.OrderAsync(actor, id, ct)).ToResult()).Needs(Permission.ReadOrders).Answers<OrderView>("getOrder");
        api.MapPost("orders", async (NewOrder request, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.AddAsync(actor, [request], ct)).ToResult(o => Results.Created($"/api/v1/orders/{o[0].Id}", o[0]))).Needs(Permission.ImportOrders).Answers<OrderView>("addOrder", StatusCodes.Status201Created);
        api.MapPost("orders/import", async (HttpRequest request, Actor actor, OrderService orders, CancellationToken ct) =>
        {
            if (await request.ReadTextAsync(LongestFile, ct) is not { } text)
            {
                return Problems.CsvInvalid.ToResult();
            }

            var read = OrderCsv.Read(text);
            return (read.Problem is { } problem ? problem : await orders.AddAsync(actor, read.Value!, ct)).ToResult();
        }).Accepts<string>("text/csv").Needs(Permission.ImportOrders).Answers<IReadOnlyList<OrderView>>("importOrders");
        api.MapPost("orders/{id:guid}/cancel", async (Guid id, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.CancelAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteOrders).Answers<OrderView>("cancelOrder");
        api.MapPost("orders/{id:guid}/sites/{number:int}/code", async (Guid id, int number, Actor actor, OrderService orders, CancellationToken ct) =>
            (await orders.ReplaceCodeAsync(actor, id, number, ct)).ToResult()).Needs(Permission.WriteOrders).Answers<OrderSiteView>("replaceCode");

        api.MapGet("service-accounts", (ServiceAccounts services, CancellationToken ct) => services.ListAsync(ct)).Needs(Permission.WriteSettings).Answers<IReadOnlyList<ServiceAccountView>>("listServiceAccounts");
        api.MapPost("service-accounts", async (NewServiceAccount request, Actor actor, ServiceAccounts services, CancellationToken ct) =>
            (await services.AddAsync(actor, request, ct)).ToResult()).Needs(Permission.WriteSettings).Answers<ServiceAccountView>("addServiceAccount");
        api.MapDelete("service-accounts/{id:guid}", async (Guid id, Actor actor, ServiceAccounts services, CancellationToken ct) =>
            (await services.DisableAsync(actor, id, ct)).ToResult()).Needs(Permission.WriteSettings).AnswersNothing("endServiceAccount");
    }
}
