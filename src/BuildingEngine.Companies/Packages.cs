using Npgsql;

namespace BuildingEngine.Companies;

/// <summary>One catalog item put in place of another.</summary>
public sealed record Swap(Guid From, Guid To);

public sealed record PackageRequest(string? Name, string? Description, decimal Markup, Swap[]? Swaps);

/// <summary>A finish the buyer may choose: what it changes in the catalog's standard, and the company's markup on the difference, in percent.</summary>
public sealed record Package(Guid Id, string Name, string Description, decimal Markup, IReadOnlyList<Swap> Swaps);

/// <summary>The finish packages a company offers with its apartments.</summary>
public sealed class Packages(Db db, Catalog catalog, Projects projects)
{
    private const int Most = 8;

    /// <summary>What is chosen for an apartment, not for the building: its finishes, doors, windows and fixtures.</summary>
    private static readonly string[] Chosen = [Basis.Fixture, Basis.Door, Basis.Window, Basis.WindowArea, Basis.WallFinish, Basis.FloorArea, Basis.CeilingArea];

    public Task<List<Package>> ListAsync(Guid companyId, CancellationToken ct) =>
        db.ListAsync("SELECT id, name, description, markup, swaps FROM packages WHERE company_id = $1 ORDER BY position, name", Read, ct, companyId);

    public async Task SaveAsync(Caller caller, Guid? id, PackageRequest request, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        var name = Check.Text(request.Name, "emri i paketës", 60);
        var description = Check.Optional(request.Description, "përshkrimi", 500);
        var swaps = request.Swaps ?? [];
        var items = (await catalog.ItemsAsync(caller.CompanyId, ct)).ToDictionary(i => i.Id);
        if (request.Markup is < 0 or > 500 || swaps.Length > 40 || swaps.DistinctBy(s => s.From).Count() != swaps.Length)
        {
            throw RefusedException.Invalid("Shtesa është 0 deri 500 %, dhe secili element ndërrohet një herë.");
        }

        foreach (var swap in swaps)
        {
            if (!items.TryGetValue(swap.From, out var from) || !items.TryGetValue(swap.To, out var to) || from.Id == to.Id)
            {
                throw RefusedException.Invalid("Zgjidhni çka ndërrohet dhe me çka.");
            }

            if (!Chosen.Contains(from.Basis))
            {
                throw RefusedException.Invalid($"{from.Name} është i tërë ndërtesës, blerësi nuk e zgjedh.");
            }
        }

        if (id is null && (await ListAsync(caller.CompanyId, ct)).Count is >= Most and var count)
        {
            throw RefusedException.Conflict($"Keni {count} paketa. Hiqeni njërën para se të shtoni tjetër.");
        }

        object?[] values = [id ?? Guid.NewGuid(), caller.CompanyId, name, description, request.Markup, Jsonb.Of(swaps)];
        var changed = await db.ExecuteAsync(id is null
            ? "INSERT INTO packages (id, company_id, name, description, markup, swaps, position) VALUES ($1, $2, $3, $4, $5, $6, (SELECT COALESCE(max(position), 0) + 1 FROM packages WHERE company_id = $2))"
            : "UPDATE packages SET name = $3, description = $4, markup = $5, swaps = $6 WHERE id = $1 AND company_id = $2", ct, values);
        if (changed == 0)
        {
            throw RefusedException.Missing("Paketa");
        }
    }

    public async Task RemoveAsync(Caller caller, Guid id, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        await db.ExecuteAsync("DELETE FROM packages WHERE id = $1 AND company_id = $2", ct, id, caller.CompanyId);
    }

    /// <summary>What each package adds to each apartment of a project.</summary>
    public async Task<object> PricesAsync(Caller caller, Guid projectId, CancellationToken ct)
    {
        caller.Require(Can.EditPrices);
        await projects.FindAsync(caller, projectId, ct);
        var floors = await projects.FloorsAsync(projectId, ct);
        var (items, lessons) = (await catalog.ItemsAsync(caller.CompanyId, ct), await catalog.LessonsAsync(caller.CompanyId, ct));
        var packages = await ListAsync(caller.CompanyId, ct);
        return (await projects.ApartmentsAsync(projectId, ct)).SelectMany(a => packages.Select(p => new { ApartmentId = a.Id, PackageId = p.Id, Price = Costs.PackagePrice(p, floors.First(f => f.Id == a.FloorId), a, items, lessons) }));
    }

    /// <summary>The packages a client may choose for an apartment, with what each adds.</summary>
    public async Task<List<(Package Package, decimal? Price)>> OfferAsync(Guid companyId, Floor floor, Apartment apartment, CancellationToken ct)
    {
        var packages = await ListAsync(companyId, ct);
        if (packages.Count == 0)
        {
            return [];
        }

        var (items, lessons) = (await catalog.ItemsAsync(companyId, ct), await catalog.LessonsAsync(companyId, ct));
        return [.. packages.Select(p => (p, Costs.PackagePrice(p, floor, apartment, items, lessons)))];
    }

    private static Package Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetDecimal(3), r.Json<Swap[]>(4)!);
}
