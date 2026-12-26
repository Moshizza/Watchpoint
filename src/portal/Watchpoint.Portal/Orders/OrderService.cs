using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Storage;
using Watchpoint.Portal.Web;

namespace Watchpoint.Portal.Orders;

/// <summary>
/// An order as the ERP or a person gives it. Customer and partner are the company's numbers for them, the countries two-letter codes with
/// a space between them.
/// </summary>
internal sealed record NewOrder(string Number, string Customer, LicenceModelKind Model, DateOnly Until, IReadOnlyList<NewOrderLine> Lines, string? Partner = null, string? Countries = null);

/// <summary><paramref name="Line"/> is only for messages: the line of the file, or the place in the list when it is not given.</summary>
internal sealed record NewOrderLine(string Product, int Quantity, int Site = 1, int Line = 0);

internal sealed record ProductView(string Code, string Name, ItemKind Kind, string? Value, int Amount, bool Disabled);

internal sealed record OrderView(
    Guid Id, string Number, Guid CustomerId, string CustomerName, Guid? PartnerId, string? PartnerName, LicenceModelKind Model, DateOnly Until, DateTimeOffset CreatedAt, bool Cancelled, IReadOnlyList<string> Countries, IReadOnlyList<OrderSiteView> Sites);

/// <summary><paramref name="Code"/> only in the answer that made it, <paramref name="InstallationId"/> only for the staff.</summary>
internal sealed record OrderSiteView(int Number, string CodeEnding, bool Used, IReadOnlyList<OrderItemView> Items, string? Code = null, string? InstallationId = null);

internal sealed record OrderItemView(int Line, string ProductCode, ItemKind Kind, string? Value, int Quantity);

/// <summary>The part of an order that a code opens, and whose it is.</summary>
internal sealed record GoodCode(Guid OrderSiteId, Guid CustomerId);

/// <summary>Products, orders and activation codes (spec LPT §5).</summary>
internal sealed partial class OrderService(PortalDbContext db, TimeProvider time)
{
    private const int PageSize = 100;
    private const int MostLines = 1000;
    private const int MostSites = 100;
    private const int MostOfAnItem = 1_000_000;
    private const int LongestYears = 10;
    private const int MostCountries = 250;

    public async Task<IReadOnlyList<ProductView>> ProductsAsync(string? after, CancellationToken ct) =>
        [.. (await db.Products.AsNoTracking().Where(p => after == null || EF.Functions.Collate(p.Code, "C").CompareTo(after) > 0)
            .OrderBy(p => EF.Functions.Collate(p.Code, "C")).Take(PageSize).ToListAsync(ct))
            .Select(p => new ProductView(p.Code, p.Name, p.Kind, p.Value, p.Amount, p.DisabledAt is not null))];

    /// <summary>Adds a product code or changes what it means for the orders to come.</summary>
    public async Task<Outcome<ProductView>> SetProductAsync(Actor actor, ProductView request, CancellationToken ct)
    {
        var valid = request.Kind switch
        {
            ItemKind.Edition => request is { Value: not null, Amount: 1 } && Editions.Find(request.Value) is not null,
            ItemKind.Feature => request is { Value: { Length: <= 100 }, Amount: 1 } && FeatureKey().IsMatch(request.Value),
            _ => request is { Value: null, Amount: >= 1 and <= MostOfAnItem },
        };
        if (!valid || !ProductCode().IsMatch(request.Code) || string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200)
        {
            return Problems.Invalid;
        }

        var product = await db.Products.SingleOrDefaultAsync(p => p.Code == request.Code, ct);
        if (product is null)
        {
            product = new Product { Code = request.Code, Name = request.Name, Kind = request.Kind, Amount = request.Amount };
            db.Products.Add(product);
        }

        (product.Name, product.Kind, product.Value, product.Amount) = (request.Name, request.Kind, request.Value, request.Amount);
        product.DisabledAt = request.Disabled ? product.DisabledAt ?? time.GetUtcNow() : null;
        db.Record(time.GetUtcNow(), actor.UserId, "product.set", null, null, new { request.Code, kind = request.Kind.ToString(), request.Value, request.Amount, request.Disabled });
        return await SaveAsync(ct) ? request : Problems.Conflict;
    }

    /// <summary>
    /// The orders a person sees, the newest first: the staff all, a partner those it placed. <paramref name="search"/> is a part of the
    /// number or of the customer's name.
    /// </summary>
    public async Task<IReadOnlyList<OrderView>> OrdersAsync(Actor actor, string? search, Guid? after, CancellationToken ct) =>
        await ViewAsync(await Visible(actor).Where(o => (after == null || o.Id < after)
                && (search == null || EF.Functions.ILike(o.Number, SearchText.Pattern(search), SearchText.Escape)
                    || db.Organisations.Any(c => c.Id == o.CustomerId && EF.Functions.ILike(c.Name, SearchText.Pattern(search), SearchText.Escape))))
            .OrderByDescending(o => o.Id).Take(PageSize).ToListAsync(ct), actor.IsStaff, ct);

    public async Task<Outcome<OrderView>> OrderAsync(Actor actor, Guid id, CancellationToken ct) =>
        await Visible(actor).SingleOrDefaultAsync(o => o.Id == id, ct) is { } order ? (await ViewAsync([order], actor.IsStaff, ct))[0] : Problems.NotFound;

    /// <summary>Takes all of the orders or, when anything is wrong with one, none, and says which lines are wrong.</summary>
    public async Task<Outcome<IReadOnlyList<OrderView>>> AddAsync(Actor actor, IReadOnlyList<NewOrder> requests, CancellationToken ct)
    {
        if (requests.Count == 0 || requests.Sum(r => r.Lines.Count) > MostLines)
        {
            return Problems.OrderInvalid with { Lines = [new(0, "size")] };
        }

        var references = requests.SelectMany(r => new[] { r.Customer, r.Partner }).ToHashSet();
        var organisations = await db.Organisations.Where(o => references.Contains(o.Reference) && o.DisabledAt == null).ToDictionaryAsync(o => o.Reference, ct);
        var codes = requests.SelectMany(r => r.Lines).Select(l => l.Product).ToHashSet();
        var products = await db.Products.Where(p => codes.Contains(p.Code) && p.DisabledAt == null).ToDictionaryAsync(p => p.Code, ct);
        var numbers = requests.Select(r => r.Number).ToList();
        var taken = await db.Orders.Where(o => numbers.Contains(o.Number)).Select(o => o.Number).ToHashSetAsync(ct);

        var errors = new List<LineError>();
        var orders = new List<(Order Order, Dictionary<int, string> Codes)>();
        foreach (var request in requests)
        {
            orders.Add(Read(actor, request, organisations, products, taken, errors));
            taken.Add(request.Number);
        }

        if (errors.Count > 0)
        {
            return Problems.OrderInvalid with { Lines = errors };
        }

        foreach (var (order, _) in orders)
        {
            db.Orders.Add(order);
            db.Record(time.GetUtcNow(), actor.UserId, "order.created", order.Id, order.CustomerId, new { order.Number, order.PartnerId, sites = order.Sites.Count });
        }

        if (!await SaveAsync(ct))
        {
            return Problems.Conflict;
        }

        var names = organisations.Values.ToDictionary(o => o.Id, o => o.Name);
        return orders.ConvertAll(o => View(o.Order, names, o.Codes));
    }

    /// <summary>A cancelled order activates nothing any more. A licence that was issued with it stays until it is revoked.</summary>
    public async Task<Outcome<OrderView>> CancelAsync(Actor actor, Guid id, CancellationToken ct)
    {
        if (await db.Orders.Include(o => o.Sites).ThenInclude(s => s.Items).SingleOrDefaultAsync(o => o.Id == id, ct) is not { } order)
        {
            return Problems.NotFound;
        }

        if (order.CancelledAt is null)
        {
            order.CancelledAt = time.GetUtcNow();
            db.Record(time.GetUtcNow(), actor.UserId, "order.cancelled", order.Id, order.CustomerId);
            await db.SaveChangesAsync(ct);
        }

        return (await ViewAsync([order], actor.IsStaff, ct))[0];
    }

    /// <summary>Makes a new code in place of a lost one, which is over with that. A site that used the old one stays the only one.</summary>
    public async Task<Outcome<OrderSiteView>> ReplaceCodeAsync(Actor actor, Guid id, int number, CancellationToken ct)
    {
        var order = await db.Orders.Include(o => o.Sites).ThenInclude(s => s.Items).SingleOrDefaultAsync(o => o.Id == id && o.CancelledAt == null, ct);
        if (order?.Sites.SingleOrDefault(s => s.Number == number) is not { } site)
        {
            return Problems.NotFound;
        }

        var code = ActivationCode.Create();
        (site.CodeHash, site.CodeEnding) = (ActivationCode.Hash(ActivationCode.Normalize(code)!), code[^5..]);
        db.Record(time.GetUtcNow(), actor.UserId, "order.codeReplaced", order.Id, order.CustomerId, new { site = number });
        await db.SaveChangesAsync(ct);
        return View(site, code, actor.IsStaff);
    }

    /// <summary>
    /// What a code is good for when this installation may use it, or <see langword="null"/>. Unknown, used by another and cancelled take the
    /// same way, so that neither the answer nor its time tells them apart; a code that is none looks for one that nobody has.
    /// </summary>
    public async Task<GoodCode?> FindCodeAsync(string? code, string installationId, CancellationToken ct)
    {
        var hash = ActivationCode.Hash(code is null ? "" : ActivationCode.Normalize(code) ?? "");
        var found = await db.OrderSites.Where(s => s.CodeHash == hash)
            .Join(db.Orders, s => s.OrderId, o => o.Id, (s, o) => new { s.Id, s.InstallationId, o.CustomerId, o.CancelledAt }).SingleOrDefaultAsync(ct);
        return found is { CancelledAt: null } && (found.InstallationId is null || found.InstallationId == installationId) ? new GoodCode(found.Id, found.CustomerId) : null;
    }

    /// <summary>
    /// Uses a code for an installation: the first one that comes has it, and it stays good for that one. False when another one was
    /// faster or the order was cancelled meanwhile. Part of the caller's transaction.
    /// </summary>
    public async Task<bool> BindCodeAsync(GoodCode code, string installationId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return await db.OrderSites
            .Where(s => s.Id == code.OrderSiteId && (s.InstallationId == null || s.InstallationId == installationId)
                && db.Orders.Any(o => o.Id == s.OrderId && o.CancelledAt == null))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InstallationId, installationId).SetProperty(x => x.UsedAt, x => x.UsedAt ?? now), ct) == 1;
    }

    private (Order Order, Dictionary<int, string> Codes) Read(
        Actor actor, NewOrder request, Dictionary<string, Organisation> organisations, Dictionary<string, Product> products, HashSet<string> taken, List<LineError> errors)
    {
        var lines = request.Lines.Select((line, index) => line.Line > 0 ? line : line with { Line = index + 1 }).ToList();
        var first = lines.Count > 0 ? lines[0].Line : 0;
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var customer = organisations.GetValueOrDefault(request.Customer);
        var partner = request.Partner is null ? null : organisations.GetValueOrDefault(request.Partner);
        void Check(bool good, int line, string what)
        {
            if (!good)
            {
                errors.Add(new(line, what));
            }
        }

        Check(OrderNumber().IsMatch(request.Number) && !taken.Contains(request.Number), first, "order");
        Check(customer?.Kind == OrganisationKind.Customer, first, "customer");
        Check(request.Partner is null || partner?.Kind == OrganisationKind.Partner, first, "partner");
        Check(Enum.IsDefined(request.Model), first, "model");
        Check(request.Until >= today && request.Until <= today.AddYears(LongestYears), first, "until");
        Check(lines.Count > 0, first, "product");
        var countries = (request.Countries ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
        Check(countries.Count <= MostCountries && countries.All(c => c.Length == 2 && c.All(char.IsAsciiLetterUpper)), first, "countries");

        var (order, codes) = (new Order
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            Number = request.Number,
            CustomerId = customer?.Id ?? default,
            PartnerId = partner?.Id,
            Model = request.Model,
            Until = request.Until,
            CreatedAt = time.GetUtcNow(),
            CreatedBy = actor.UserId,
            Countries = countries,
        }, new Dictionary<int, string>());
        foreach (var group in lines.GroupBy(l => l.Site).OrderBy(g => g.Key))
        {
            var code = ActivationCode.Create();
            codes[group.Key] = code;
            var site = new OrderSite { Id = Guid.CreateVersion7(time.GetUtcNow()), Number = group.Key, CodeHash = ActivationCode.Hash(ActivationCode.Normalize(code)!), CodeEnding = code[^5..] };
            order.Sites.Add(site);
            Check(group.Key is >= 1 and <= MostSites, group.First().Line, "site");
            foreach (var line in group)
            {
                if (products.GetValueOrDefault(line.Product) is not { } product)
                {
                    errors.Add(new(line.Line, "product"));
                    continue;
                }

                // A site has one edition, and an edition or a feature is there or not: two of them are a mistake in the order.
                var counted = product.Kind is not (ItemKind.Edition or ItemKind.Feature);
                Check(line.Quantity >= 1 && (counted ? (long)line.Quantity * product.Amount <= MostOfAnItem : line.Quantity == 1), line.Line, "quantity");
                Check(counted || !site.Items.Any(i => i.Kind == product.Kind && (i.Kind == ItemKind.Edition || i.Value == product.Value)), line.Line, "twice");
                site.Items.Add(new OrderItem
                {
                    Id = Guid.CreateVersion7(time.GetUtcNow()),
                    Line = line.Line,
                    ProductCode = product.Code,
                    Kind = product.Kind,
                    Value = product.Value,
                    Quantity = unchecked(line.Quantity * product.Amount),
                });
            }
        }

        return (order, codes);
    }

    private IQueryable<Order> Visible(Actor actor) => db.Orders.AsNoTracking().Include(o => o.Sites).ThenInclude(s => s.Items)
        .Where(o => actor.IsStaff || (actor.OrganisationKind == OrganisationKind.Partner && o.PartnerId == actor.OrganisationId));

    // Two at the same moment: the second finds the number or the code taken.
    private async Task<bool> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private async Task<List<OrderView>> ViewAsync(List<Order> orders, bool staff, CancellationToken ct)
    {
        var ids = orders.SelectMany(o => new[] { o.CustomerId, o.PartnerId }).ToHashSet();
        var names = await db.Organisations.Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Name, ct);
        return orders.ConvertAll(o => View(o, names, staff: staff));
    }

    private static OrderView View(Order order, Dictionary<Guid, string> names, Dictionary<int, string>? codes = null, bool staff = false) => new(
        order.Id, order.Number, order.CustomerId, names[order.CustomerId], order.PartnerId, order.PartnerId is { } partner ? names[partner] : null, order.Model, order.Until, order.CreatedAt, order.CancelledAt is not null, order.Countries,
        [.. order.Sites.OrderBy(s => s.Number).Select(s => View(s, codes?[s.Number], staff))]);

    private static OrderSiteView View(OrderSite site, string? code, bool staff) => new(
        site.Number, site.CodeEnding, site.InstallationId is not null, [.. site.Items.OrderBy(i => i.Line).Select(i => new OrderItemView(i.Line, i.ProductCode, i.Kind, i.Value, i.Quantity))], code, staff ? site.InstallationId : null);

    [GeneratedRegex(@"\A(int|opt)(\.[a-z0-9]+(-[a-z0-9]+)*)+\z")]
    private static partial Regex FeatureKey();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9 ._/-]{0,49}\z")]
    private static partial Regex ProductCode();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,49}\z")]
    private static partial Regex OrderNumber();
}
