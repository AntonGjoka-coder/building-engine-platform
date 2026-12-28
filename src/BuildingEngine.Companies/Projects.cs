using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace BuildingEngine.Companies;

public sealed record ProjectRequest(string? Name, string? Location, string? Description, string? Listing);

public sealed record MemberRequest(string? Task);

public sealed record FloorRequest(string? Name, int Level);

public sealed record StageRequest(string? To, string? Note, bool WithoutCost);

public sealed record ApartmentRequest(string? Code, int[]? RoomIds);

public sealed record SaleRequest(string? Status, decimal? Price, string? Note, string? Buyer = null, DateOnly? ReservedUntil = null);

public sealed record PlaceRequest(double? Lat, double? Lng);

public sealed record PriceByAreaRequest(decimal PerSquareMeter, decimal FloorPremiumPercent);

public sealed record FixtureItemRequest(Guid ItemId);

public sealed record ExtraRequest(Guid ItemId, decimal Quantity, string? Note);

public sealed record Project(Guid Id, string Name, string Location, string Description, string Stage, string Listing, DateTimeOffset CreatedAt, decimal Overhead, decimal Contingency, decimal Vat, double? Lat, double? Lng);

/// <summary>The stages a project goes through, in order.</summary>
public static class Stage
{
    /// <summary>Plans are read, checked and split into apartments.</summary>
    public const string Plan = "plan";

    /// <summary>Waits for the responsible architect.</summary>
    public const string Review = "review";

    /// <summary>The plan is approved and frozen; what it costs to build is worked out.</summary>
    public const string Costing = "costing";

    /// <summary>Each apartment gets its sale price.</summary>
    public const string Pricing = "pricing";

    /// <summary>Clients see it on the company's page.</summary>
    public const string Published = "published";
}

/// <summary>A company's projects: floors read from plans, apartments, approvals, cost, sale prices.</summary>
public sealed class Projects(Db db, Catalog catalog, PlatformClient platform)
{
    private const string Columns = "p.id, p.name, p.location, p.description, p.stage, p.listing, p.created_at, p.overhead, p.contingency, p.vat, p.lat, p.lng";

    /// <summary>How many columns <see cref="Read"/> takes.</summary>
    private const int Own = 12;

    private static Project Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.Time(6),
        r.GetDecimal(7), r.GetDecimal(8), r.GetDecimal(9), r.IsDBNull(10) ? null : r.GetDouble(10), r.IsDBNull(11) ? null : r.GetDouble(11));

    public async Task<object> ListAsync(Caller caller, CancellationToken ct) => await db.ListAsync($"""
        SELECT {Columns},
               (SELECT count(*) FROM floors f WHERE f.project_id = p.id),
               (SELECT count(*) FROM apartments a JOIN floors f ON f.id = a.floor_id WHERE f.project_id = p.id),
               (SELECT count(*) FROM apartments a JOIN floors f ON f.id = a.floor_id WHERE f.project_id = p.id AND a.status = 'sold'),
               (SELECT count(*) FROM requests q JOIN apartments a ON a.id = q.apartment_id JOIN floors f ON f.id = a.floor_id WHERE f.project_id = p.id AND q.status = 'new'),
               (SELECT m.task FROM members m WHERE m.project_id = p.id AND m.user_id = $2)
        FROM projects p WHERE p.company_id = $1 AND ($3 OR EXISTS (SELECT 1 FROM members m WHERE m.project_id = p.id AND m.user_id = $2))
        ORDER BY p.created_at DESC
        """, r => new { Project = Read(r), Floors = r.GetInt64(Own), Apartments = r.GetInt64(Own + 1), Sold = r.GetInt64(Own + 2), NewRequests = r.GetInt64(Own + 3), Task = r.Text(Own + 4) }, ct,
        caller.CompanyId, caller.UserId, caller.Has(Can.AllProjects));

    public async Task<Guid> CreateAsync(Caller caller, ProjectRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageProjects);
        var id = Guid.NewGuid();
        await db.TogetherAsync(
        [
            ("INSERT INTO projects (id, company_id, name, location, description) VALUES ($1, $2, $3, $4, $5)",
                [id, caller.CompanyId, Check.Text(request.Name, "emri i projektit"), Check.Optional(request.Location, "vendi", 200), Check.Optional(request.Description, "përshkrimi")]),
            ("INSERT INTO members (project_id, user_id) VALUES ($1, $2)", [id, caller.UserId]),
            Event(id, caller, "created"),
        ], ct);
        return id;
    }

    public async Task ChangeAsync(Caller caller, Guid id, ProjectRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageProjects);
        await FindAsync(caller, id, ct);
        await db.ExecuteAsync("UPDATE projects SET name = $2, location = $3, description = $4, listing = $5 WHERE id = $1", ct,
            id, Check.Text(request.Name, "emri i projektit"), Check.Optional(request.Location, "vendi", 200), Check.Optional(request.Description, "përshkrimi"), request.Listing == "preview" ? "preview" : "sale");
    }

    /// <summary>Where the building stands, for the clients' map; nowhere takes it off the map.</summary>
    public async Task PlaceAsync(Caller caller, Guid id, PlaceRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageProjects);
        await FindAsync(caller, id, ct);
        if (request.Lat is null != request.Lng is null || request.Lat is < -85 or > 85 || request.Lng is < -180 or > 180)
        {
            throw RefusedException.Invalid("Zgjidhni një vend në hartë.");
        }

        await db.ExecuteAsync("UPDATE projects SET lat = $2, lng = $3 WHERE id = $1", ct, id, request.Lat, request.Lng);
    }

    /// <summary>The project, when it is the caller's company's and the caller may see it.</summary>
    public async Task<Project> FindAsync(Caller caller, Guid id, CancellationToken ct) => await db.FirstAsync(
        $"SELECT {Columns} FROM projects p WHERE p.id = $1 AND p.company_id = $2 AND ($4 OR EXISTS (SELECT 1 FROM members m WHERE m.project_id = p.id AND m.user_id = $3))",
        Read, ct, id, caller.CompanyId, caller.UserId, caller.Has(Can.AllProjects)) ?? throw RefusedException.Missing("Projekti");

    /// <summary>The project a plan belongs to, for the calls the editor makes about the plan.</summary>
    public async Task<Project> OfPlanAsync(Caller caller, Guid planId, CancellationToken ct)
    {
        var found = await db.FirstAsync("SELECT f.project_id FROM floors f JOIN projects p ON p.id = f.project_id WHERE f.plan_id = $1 AND p.company_id = $2 LIMIT 1", r => (object)r.GetGuid(0), ct, planId, caller.CompanyId)
            ?? throw RefusedException.Missing("Plani");
        return await FindAsync(caller, (Guid)found, ct);
    }

    public async Task<HashSet<Guid>> PlanIdsAsync(Caller caller, CancellationToken ct) => [.. await db.ListAsync("""
        SELECT f.plan_id FROM floors f JOIN projects p ON p.id = f.project_id
        WHERE p.company_id = $1 AND ($3 OR EXISTS (SELECT 1 FROM members m WHERE m.project_id = p.id AND m.user_id = $2))
        """, r => r.GetGuid(0), ct, caller.CompanyId, caller.UserId, caller.Has(Can.AllProjects))];

    public async Task<object> GetAsync(Caller caller, Guid id, CancellationToken ct)
    {
        var project = await FindAsync(caller, id, ct);
        if (project.Stage == Stage.Plan)
        {
            await SyncAsync(id, ct);
        }

        var floors = await FloorsAsync(id, ct);
        var apartments = await ApartmentsAsync(id, ct);
        var items = await catalog.ItemsAsync(caller.CompanyId, ct);
        var lessons = await catalog.LessonsAsync(caller.CompanyId, ct);
        var seesCost = caller.Has(Can.ViewCosts);
        var seesBuyers = caller.Has(Can.EditPrices) || caller.Has(Can.AnswerRequests);
        return new
        {
            project,
            floors = floors.Select(f => new
            {
                f.Id, f.Name, f.Level, f.PlanId, f.PlanStatus, f.PlanError,
                rooms = f.Snapshot?.Rooms.Select(r => new { r.Id, r.Name, r.Type, r.Outline, r.Area }),
                walls = f.Snapshot?.Walls.Select(w => new { w.Id, w.Start, w.End, w.Thickness }),
            }),
            apartments = apartments.Select(a => new { a.Id, a.FloorId, a.Code, a.RoomIds, a.Status, a.Price, a.Note, Buyer = seesBuyers ? a.Buyer : "", a.ReservedUntil, area = Costs.AreaOf(a, floors) }),
            components = floors.SelectMany(f => Costs.Components(f, apartments, items, lessons)),
            cost = seesCost ? await CostAsync(project, floors, apartments, items, lessons, ct) : null,
            extras = seesCost ? await ExtrasAsync(id, ct) : null,
            members = await db.ListAsync("SELECT u.id, u.name, r.name, m.task FROM members m JOIN users u ON u.id = m.user_id JOIN roles r ON r.id = u.role_id WHERE m.project_id = $1 ORDER BY u.name",
                r => new { Id = r.GetGuid(0), Name = r.GetString(1), Role = r.GetString(2), Task = r.GetString(3) }, ct, id),
            events = await db.ListAsync("SELECT user_name, action, note, at FROM events WHERE project_id = $1 ORDER BY id DESC LIMIT 50",
                r => new { User = r.GetString(0), Action = r.GetString(1), Note = r.GetString(2), At = r.Time(3) }, ct, id),
        };
    }

    // ---- The team on the project ----

    public async Task SetMemberAsync(Caller caller, Guid id, Guid userId, MemberRequest request, CancellationToken ct)
    {
        caller.Require(Can.ManageProjects);
        await FindAsync(caller, id, ct);
        var changed = await db.ExecuteAsync("INSERT INTO members (project_id, user_id, task) SELECT $1, u.id, $4 FROM users u WHERE u.id = $2 AND u.company_id = $3 ON CONFLICT (project_id, user_id) DO UPDATE SET task = $4", ct,
            id, userId, caller.CompanyId, Check.Optional(request.Task, "detyra", 300));
        if (changed == 0)
        {
            throw RefusedException.Missing("Përdoruesi");
        }
    }

    public async Task RemoveMemberAsync(Caller caller, Guid id, Guid userId, CancellationToken ct)
    {
        caller.Require(Can.ManageProjects);
        await FindAsync(caller, id, ct);
        await db.ExecuteAsync("DELETE FROM members WHERE project_id = $1 AND user_id = $2", ct, id, userId);
    }

    // ---- Floors ----

    public async Task<Guid> AddFloorAsync(Caller caller, Guid id, IFormFile file, string? name, int level, string? scale, int page, double? areaM2, double? widthM, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        var title = Check.Text(name, "emri i katit", 80);
        // The company's own symbols tell the reading what its drawings mean.
        var symbols = (await catalog.ItemsAsync(caller.CompanyId, ct)).Where(i => i.Symbol.Length > 0 && i.Basis == Basis.Fixture)
            .ToDictionary(i => i.Symbol, i => i.Match.Length > 0 ? i.Match : "other");
        var plan = await platform.UploadAsync(file, scale, page, symbols, ct, areaM2, widthM);
        var floorId = Guid.NewGuid();
        await db.TogetherAsync(
        [
            ("INSERT INTO floors (id, project_id, name, level, plan_id, plan_status) VALUES ($1, $2, $3, $4, $5, $6)", [floorId, id, title, level, plan.GetProperty("id").GetGuid(), plan.GetProperty("status").GetString()]),
            Event(id, caller, "floor_added", title),
        ], ct);
        return floorId;
    }

    /// <summary>Another floor built as this one: the same plan and the same apartments, with codes for its level.</summary>
    public async Task CopyFloorAsync(Caller caller, Guid id, Guid floorId, FloorRequest request, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        var name = Check.Text(request.Name, "emri i katit", 80);
        var floor = (await FloorsAsync(id, ct)).FirstOrDefault(f => f.Id == floorId) ?? throw RefusedException.Missing("Kati");
        var all = await ApartmentsAsync(id, ct);
        var copy = Guid.NewGuid();
        var statements = new List<(string, object?[])>
        {
            ("INSERT INTO floors (id, project_id, name, level, plan_id, plan_status, plan_error, plan_version, snapshot, fixture_items) SELECT $1, project_id, $3, $4, plan_id, plan_status, plan_error, plan_version, snapshot, fixture_items FROM floors WHERE id = $2",
                [copy, floorId, name, request.Level]),
            Event(id, caller, "floor_copied", $"{floor.Name} → {name}"),
        };
        statements.AddRange(all.Where(a => a.FloorId == floorId).Zip(FreeCodes(request.Level, all), (a, code) => Insert(copy, code, a.RoomIds)));
        await db.TogetherAsync(statements, ct);
    }

    public async Task ChangeFloorAsync(Caller caller, Guid id, Guid floorId, FloorRequest request, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        await db.ExecuteAsync("UPDATE floors SET name = $3, level = $4 WHERE id = $1 AND project_id = $2", ct, floorId, id, Check.Text(request.Name, "emri i katit", 80), request.Level);
    }

    public async Task RemoveFloorAsync(Caller caller, Guid id, Guid floorId, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        await db.ExecuteAsync("DELETE FROM floors WHERE id = $1 AND project_id = $2", ct, floorId, id);
    }

    /// <summary>Takes in what the Platform has read, or the architect edited there, since the last look.</summary>
    private async Task SyncAsync(Guid projectId, CancellationToken ct)
    {
        var symbols = (await db.ListAsync("SELECT c.symbol FROM catalog c JOIN projects p ON p.company_id = c.company_id WHERE p.id = $1 AND c.symbol <> ''", r => r.GetString(0), ct, projectId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var floors = await db.ListAsync("SELECT id, level, plan_id, plan_version, snapshot FROM floors WHERE project_id = $1",
            r => new { Id = r.GetGuid(0), Level = r.GetInt32(1), PlanId = r.GetGuid(2), Version = r.GetString(3), Before = r.Json<Snapshot>(4) }, ct, projectId);
        foreach (var plan in floors.GroupBy(f => f.PlanId))
        {
            JsonElement? answer;
            try
            {
                answer = await platform.PlanAsync(plan.Key, ct);
            }
            catch (HttpRequestException)
            {
                // The Platform is down: what is known stays as it is.
                continue;
            }

            if (answer is not { } read)
            {
                await db.ExecuteAsync("UPDATE floors SET plan_status = 'failed', plan_error = 'Plani nuk gjendet më.' WHERE plan_id = $1 AND project_id = $2", ct, plan.Key, projectId);
                continue;
            }

            var version = read.GetProperty("updatedAt").GetRawText();
            var status = read.GetProperty("status").GetString()!;
            var error = read.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            foreach (var floor in plan.Where(f => f.Version != version))
            {
                if (status != "succeeded" || Snapshot.From(read, symbols) is not { } now)
                {
                    await db.ExecuteAsync("UPDATE floors SET plan_status = $2, plan_error = $3 WHERE id = $1", ct, floor.Id, status, error);
                    continue;
                }

                await TakeAsync(projectId, floor.Id, floor.Level, version, floor.Before, now, ct);
            }
        }
    }

    private async Task TakeAsync(Guid projectId, Guid floorId, int level, string version, Snapshot? before, Snapshot now, CancellationToken ct)
    {
        var statements = new List<(string, object?[])>();
        if (before is null)
        {
            // Only the first reader proposes the apartments, when two look at the same moment.
            var first = await db.ExecuteAsync("UPDATE floors SET snapshot = $2, plan_status = 'succeeded', plan_error = NULL, plan_version = $3 WHERE id = $1 AND snapshot IS NULL", ct, floorId, Jsonb.Of(now), version);
            if (first == 0)
            {
                return;
            }

            var codes = FreeCodes(level, await ApartmentsAsync(projectId, ct));
            statements.AddRange(ApartmentFinder.Find(now).Zip(codes, (rooms, code) => Insert(floorId, code, rooms)));
            await db.TogetherAsync(statements, ct);
            return;
        }

        // Rooms are numbered again after an edit: each new one stays with the apartment that held its place.
        var moved = now.Rooms.Select(r => (Now: r.Id, Before: Geometry.Middle(r.Outline) is var m ? Geometry.RoomAt(before.Rooms, m.X, m.Y)?.Id : null)).Where(r => r.Before is not null).ToList();
        var apartments = await db.ListAsync("SELECT id, room_ids FROM apartments WHERE floor_id = $1", r => (Id: r.GetGuid(0), Rooms: r.GetFieldValue<int[]>(1)), ct, floorId);
        statements.AddRange(apartments.Select(a => ("UPDATE apartments SET room_ids = $2 WHERE id = $1", new object?[] { a.Id, moved.Where(r => a.Rooms.Contains(r.Before!.Value)).Select(r => r.Now).ToArray() })));

        // The same for what each drawing was named: the nearest one within a hand's width.
        var named = (await db.FirstAsync("SELECT fixture_items FROM floors WHERE id = $1", r => r.Json<Dictionary<string, Guid>>(0)!, ct, floorId))!;
        var kept = new Dictionary<string, Guid>();
        foreach (var f in now.Fixtures)
        {
            var old = before.Fixtures.Select(b => (b.Id, Away: Math.Sqrt(Math.Pow(b.Position.X - f.Position.X, 2) + Math.Pow(b.Position.Y - f.Position.Y, 2)))).Where(b => b.Away < 0.1).OrderBy(b => b.Away).FirstOrDefault();
            if (named.TryGetValue(old.Id.ToString(CultureInfo.InvariantCulture), out var item))
            {
                kept[f.Id.ToString(CultureInfo.InvariantCulture)] = item;
            }
        }

        statements.Add(("UPDATE floors SET snapshot = $2, plan_status = 'succeeded', plan_error = NULL, plan_version = $3, fixture_items = $4 WHERE id = $1", [floorId, Jsonb.Of(now), version, Jsonb.Of(kept)]));
        await db.TogetherAsync(statements, ct);
    }

    // ---- Apartments ----

    public async Task SaveApartmentAsync(Caller caller, Guid id, Guid floorId, Guid? apartmentId, ApartmentRequest request, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        var floor = (await FloorsAsync(id, ct)).FirstOrDefault(f => f.Id == floorId) ?? throw RefusedException.Missing("Kati");
        var code = Check.Text(request.Code, "kodi i banesës", 20);
        var rooms = (request.RoomIds ?? []).Distinct().ToArray();
        if (rooms.Length == 0 || rooms.Any(r => floor.Snapshot?.Rooms.Any(x => x.Id == r) != true))
        {
            throw RefusedException.Invalid("Zgjidhni dhomat e banesës.");
        }

        var others = (await ApartmentsAsync(id, ct)).Where(a => a.Id != apartmentId).ToList();
        if (others.Exists(a => a.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
        {
            throw RefusedException.Conflict($"Një banesë me kodin {code} ekziston.");
        }

        if (apartmentId is { } known && !await db.ExistsAsync("SELECT 1 FROM apartments WHERE id = $1 AND floor_id = $2", ct, known, floorId))
        {
            throw RefusedException.Missing("Banesa");
        }

        // A room is in one apartment: it leaves the one it was in, which goes away when nothing is left of it.
        var statements = others.Where(a => a.FloorId == floorId && a.RoomIds.Intersect(rooms).Any()).Select(a => a.RoomIds.Except(rooms).ToArray() is { Length: > 0 } left
            ? ("UPDATE apartments SET room_ids = $2 WHERE id = $1", new object?[] { a.Id, left })
            : ("DELETE FROM apartments WHERE id = $1", [a.Id])).ToList();
        statements.Add(apartmentId is { } same ? ("UPDATE apartments SET code = $2, room_ids = $3 WHERE id = $1", [same, code, rooms]) : Insert(floorId, code, rooms));
        await db.TogetherAsync(statements, ct);
    }

    public async Task RemoveApartmentAsync(Caller caller, Guid id, Guid apartmentId, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        await db.ExecuteAsync("DELETE FROM apartments a USING floors f WHERE a.id = $1 AND f.id = a.floor_id AND f.project_id = $2", ct, apartmentId, id);
    }

    public async Task SetSaleAsync(Caller caller, Guid id, Guid apartmentId, SaleRequest request, CancellationToken ct)
    {
        await ForPricingAsync(caller, id, ct);
        if (request.Status is not ("available" or "reserved" or "sold" or "hidden"))
        {
            throw RefusedException.Invalid("Statusi: e lirë, e rezervuar, e shitur ose e fshehur.");
        }

        var changed = await db.ExecuteAsync("UPDATE apartments a SET status = $3, price = $4, note = $5, buyer = $6, reserved_until = $7 FROM floors f WHERE a.id = $1 AND f.id = a.floor_id AND f.project_id = $2", ct,
            apartmentId, id, request.Status, Check.Price(request.Price), Check.Optional(request.Note, "shënimi", 500),
            request.Status is "reserved" or "sold" ? Check.Optional(request.Buyer, "blerësi", 200) : "", request.Status == "reserved" ? request.ReservedUntil : null);
        if (changed == 0)
        {
            throw RefusedException.Missing("Banesa");
        }
    }

    /// <summary>Prices every free apartment by its area, each floor above the lowest a little dearer, rounded to hundreds.</summary>
    public async Task PriceByAreaAsync(Caller caller, Guid id, PriceByAreaRequest request, CancellationToken ct)
    {
        await ForPricingAsync(caller, id, ct);
        if (request.PerSquareMeter is <= 0 or > 1_000_000 || request.FloorPremiumPercent is < -20 or > 20)
        {
            throw RefusedException.Invalid("Çmimi për m² duhet të jetë më i madh se 0, shtesa për kat mes -20 dhe 20 %.");
        }

        var floors = await FloorsAsync(id, ct);
        var lowest = floors.Count == 0 ? 0 : floors.Min(f => f.Level);
        await db.TogetherAsync((await ApartmentsAsync(id, ct)).Where(a => a.Status == "available").Select(a =>
        {
            var up = floors.First(f => f.Id == a.FloorId).Level - lowest;
            var price = (decimal)Costs.AreaOf(a, floors) * request.PerSquareMeter * (1 + (request.FloorPremiumPercent * up / 100));
            return ("UPDATE apartments SET price = $2 WHERE id = $1", new object?[] { a.Id, Math.Max(0, Math.Round(price / 100, MidpointRounding.AwayFromZero) * 100) });
        }), ct);
    }

    // ---- Components and cost ----

    /// <summary>The architect says what a drawing is. The answer is remembered for the company's later plans.</summary>
    public async Task NameFixtureAsync(Caller caller, Guid id, Guid floorId, int fixtureId, FixtureItemRequest request, CancellationToken ct)
    {
        await ForEditAsync(caller, id, ct);
        var floor = (await FloorsAsync(id, ct)).FirstOrDefault(f => f.Id == floorId) ?? throw RefusedException.Missing("Kati");
        var fixture = floor.Snapshot?.Fixtures.FirstOrDefault(f => f.Id == fixtureId) ?? throw RefusedException.Missing("Pajisja");
        var items = await catalog.ItemsAsync(caller.CompanyId, ct);
        if (!items.Exists(i => i.Id == request.ItemId))
        {
            throw RefusedException.Missing("Elementi");
        }

        if (items.Find(i => i.Is(fixture.ObjectId)) is { } put && put.Id != request.ItemId)
        {
            throw RefusedException.Conflict($"Në plan është zgjedhur {put.Name}. Ndërrojeni te ndërtuesi.");
        }

        await db.ExecuteAsync("UPDATE floors SET fixture_items = fixture_items || jsonb_build_object($2::text, $3::text) WHERE id = $1", ct,
            floorId, fixtureId.ToString(CultureInfo.InvariantCulture), request.ItemId.ToString());
        await catalog.LearnAsync(caller.CompanyId, fixture, request.ItemId, ct);
    }

    public async Task AddExtraAsync(Caller caller, Guid id, ExtraRequest request, CancellationToken ct)
    {
        await ForCostingAsync(caller, id, ct);
        if (request.Quantity is 0 or < -1_000_000 or > 1_000_000 || !(await catalog.ItemsAsync(caller.CompanyId, ct)).Exists(i => i.Id == request.ItemId))
        {
            throw RefusedException.Invalid("Zgjidhni elementin dhe sasinë.");
        }

        await db.ExecuteAsync("INSERT INTO extras (id, project_id, item_id, quantity, note) VALUES ($1, $2, $3, $4, $5)", ct, Guid.NewGuid(), id, request.ItemId, request.Quantity, Check.Optional(request.Note, "shënimi", 300));
    }

    public async Task SetRatesAsync(Caller caller, Guid id, Rates rates, CancellationToken ct)
    {
        await ForCostingAsync(caller, id, ct);
        if (rates.Overhead is < 0 or > 100 || rates.Contingency is < 0 or > 100 || rates.Vat is < 0 or > 100)
        {
            throw RefusedException.Invalid("Përqindjet janë 0 deri 100.");
        }

        await db.ExecuteAsync("UPDATE projects SET overhead = $2, contingency = $3, vat = $4 WHERE id = $1", ct, id, rates.Overhead, rates.Contingency, rates.Vat);
    }

    /// <summary>The project's cost as it stands, for the files made of it.</summary>
    public async Task<(Project Project, Cost Cost)> CostOfAsync(Caller caller, Guid id, CancellationToken ct)
    {
        caller.Require(Can.ViewCosts);
        var project = await FindAsync(caller, id, ct);
        return (project, await CostAsync(project, await FloorsAsync(id, ct), await ApartmentsAsync(id, ct), await catalog.ItemsAsync(caller.CompanyId, ct), await catalog.LessonsAsync(caller.CompanyId, ct), ct)
            ?? throw RefusedException.Missing("Kostoja"));
    }

    public async Task RemoveExtraAsync(Caller caller, Guid id, Guid extraId, CancellationToken ct)
    {
        await ForCostingAsync(caller, id, ct);
        await db.ExecuteAsync("DELETE FROM extras WHERE id = $1 AND project_id = $2", ct, extraId, id);
    }

    /// <summary>The approved cost once there is one, which later prices do not change; until then, today's.</summary>
    private async Task<Cost?> CostAsync(Project project, IReadOnlyList<Floor> floors, IReadOnlyList<Apartment> apartments, IReadOnlyList<Item> items, IReadOnlyDictionary<string, Guid> lessons, CancellationToken ct) =>
        project.Stage is Stage.Pricing or Stage.Published
            ? await db.FirstAsync("SELECT cost FROM projects WHERE id = $1 AND cost IS NOT NULL", r => r.Json<Cost>(0)!, ct, project.Id)
            : Costs.Calculate(floors, apartments, items, lessons, await ExtrasAsync(project.Id, ct), new Rates(project.Overhead, project.Contingency, project.Vat));

    private Task<List<Extra>> ExtrasAsync(Guid id, CancellationToken ct) =>
        db.ListAsync("SELECT id, item_id, quantity, note FROM extras WHERE project_id = $1", r => new Extra(r.GetGuid(0), r.GetGuid(1), r.GetDecimal(2), r.GetString(3)), ct, id);

    // ---- Stages ----

    public async Task MoveAsync(Caller caller, Guid id, StageRequest request, CancellationToken ct)
    {
        var project = await FindAsync(caller, id, ct);
        var note = Check.Optional(request.Note, "shënimi", 1000);
        Jsonb? cost = null;
        string action;
        switch (project.Stage, request.To)
        {
            case (Stage.Plan, Stage.Review):
                caller.Require(Can.EditPlans);
                await SyncAsync(id, ct);
                await RequireCompleteAsync(caller, id, ct);
                action = "submitted";
                break;
            case (Stage.Review, Stage.Costing):
                caller.Require(Can.ApprovePlans);
                action = "plan_approved";
                break;
            case (Stage.Review, Stage.Plan):
                caller.Require(Can.ApprovePlans);
                note = Check.Text(note, "çka duhet ndryshuar", 1000);
                action = "plan_returned";
                break;
            case (Stage.Costing or Stage.Pricing, Stage.Plan):
                caller.Require(Can.ApprovePlans);
                action = "plan_reopened";
                break;
            case (Stage.Costing, Stage.Pricing):
                caller.Require(Can.ApproveCosts);
                action = request.WithoutCost ? "cost_skipped" : "cost_approved";
                if (!request.WithoutCost)
                {
                    var floors = await FloorsAsync(id, ct);
                    var result = (await CostAsync(project, floors, await ApartmentsAsync(id, ct), await catalog.ItemsAsync(caller.CompanyId, ct), await catalog.LessonsAsync(caller.CompanyId, ct), ct))!;
                    cost = result.Missing.Count == 0 && result.Lines.Count > 0 ? Jsonb.Of(result)
                        : throw RefusedException.Conflict($"Kostoja nuk është e plotë: {string.Join(" ", result.Missing.Take(3))}{(result.Missing.Count > 3 ? $" Edhe {result.Missing.Count - 3} të tjera." : "")}");
                }

                break;
            case (Stage.Pricing, Stage.Costing):
                caller.Require(Can.ApproveCosts);
                action = "cost_reopened";
                break;
            case (Stage.Pricing, Stage.Published):
                caller.Require(Can.Publish);
                action = "published";
                break;
            case (Stage.Published, Stage.Pricing):
                caller.Require(Can.Publish);
                action = "unpublished";
                break;
            default:
                throw RefusedException.Conflict("Projekti nuk mund të kalojë në këtë fazë tani.");
        }

        // The approved cost stays while the project is priced and published, and goes when it is worked out again.
        var changed = await db.ExecuteAsync("UPDATE projects SET stage = $3, cost = CASE WHEN $3 IN ('plan', 'review', 'costing') THEN NULL ELSE COALESCE($4, cost) END WHERE id = $1 AND stage = $2", ct,
            id, project.Stage, request.To, cost ?? (object?)null);
        if (changed == 0)
        {
            throw RefusedException.Conflict("Dikush sapo e ndryshoi fazën. Rifreskoni faqen.");
        }

        var (sql, args) = Event(id, caller, action, note);
        await db.ExecuteAsync(sql, ct, args);
    }

    private async Task RequireCompleteAsync(Caller caller, Guid id, CancellationToken ct)
    {
        var floors = await FloorsAsync(id, ct);
        var apartments = await ApartmentsAsync(id, ct);
        if (floors.Count == 0)
        {
            throw RefusedException.Conflict("Ngarkoni së paku një kat.");
        }

        if (floors.FirstOrDefault(f => f.PlanStatus != "succeeded") is { } waiting)
        {
            throw RefusedException.Conflict($"{waiting.Name}: plani nuk është lexuar ende.");
        }

        if (apartments.Count == 0 || apartments.Exists(a => a.RoomIds.Length == 0))
        {
            throw RefusedException.Conflict("Caktoni dhomat e secilës banesë.");
        }

        var items = await catalog.ItemsAsync(caller.CompanyId, ct);
        var lessons = await catalog.LessonsAsync(caller.CompanyId, ct);
        var unknown = floors.Sum(f => Costs.Components(f, apartments, items, lessons).Count(c => c.Unknown));
        if (unknown > 0)
        {
            throw RefusedException.Conflict($"{unknown} pajisje nuk janë njohur. Tregoni çka janë te Komponentët.");
        }
    }

    // ---- Reading rows ----

    public Task<List<Floor>> FloorsAsync(Guid projectId, CancellationToken ct) => db.ListAsync(
        "SELECT id, name, level, plan_id, plan_status, plan_error, snapshot, fixture_items FROM floors WHERE project_id = $1 ORDER BY level, name",
        r => new Floor(r.GetGuid(0), r.GetString(1), r.GetInt32(2), r.GetGuid(3), r.GetString(4), r.Text(5), r.Json<Snapshot>(6), r.Json<Dictionary<string, Guid>>(7)!), ct, projectId);

    public Task<List<Apartment>> ApartmentsAsync(Guid projectId, CancellationToken ct) => db.ListAsync(
        "SELECT a.id, a.floor_id, a.code, a.room_ids, a.status, a.price, a.note, a.buyer, a.reserved_until FROM apartments a JOIN floors f ON f.id = a.floor_id WHERE f.project_id = $1 ORDER BY f.level, a.code",
        r => new Apartment(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetFieldValue<int[]>(3), r.GetString(4), r.Number(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateOnly>(8)), ct, projectId);

    private static (string, object?[]) Insert(Guid floorId, string code, int[] rooms) =>
        ("INSERT INTO apartments (id, floor_id, code, room_ids) VALUES ($1, $2, $3, $4)", [Guid.NewGuid(), floorId, code, rooms]);

    /// <summary>The first apartment of the second floor is 2A. Codes the project already has are passed over.</summary>
    private static IEnumerable<string> FreeCodes(int level, IReadOnlyList<Apartment> taken) =>
        Enumerable.Range(0, 10_000).Select(i => Code(level, i)).Where(code => !taken.Any(a => a.Code.Equals(code, StringComparison.OrdinalIgnoreCase)));

    private static string Code(int level, int index) => string.Create(CultureInfo.InvariantCulture, $"{level}{(char)('A' + (index % 26))}{(index >= 26 ? (index / 26).ToString(CultureInfo.InvariantCulture) : "")}");

    private static (string Sql, object?[] Args) Event(Guid projectId, Caller caller, string action, string note = "") =>
        ("INSERT INTO events (project_id, user_name, action, note) VALUES ($1, $2, $3, $4)", [projectId, caller.Name, action, note]);

    private async Task ForEditAsync(Caller caller, Guid id, CancellationToken ct)
    {
        caller.Require(Can.EditPlans);
        RequireOpen(await FindAsync(caller, id, ct));
    }

    public static void RequireOpen(Project project)
    {
        if (project.Stage != Stage.Plan)
        {
            throw RefusedException.Conflict("Plani është dërguar ose aprovuar. Kthejeni te faza e planit për ta ndryshuar.");
        }
    }

    private async Task ForCostingAsync(Caller caller, Guid id, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        if ((await FindAsync(caller, id, ct)).Stage is Stage.Pricing or Stage.Published)
        {
            throw RefusedException.Conflict("Kostoja është aprovuar. Rihapeni për ta ndryshuar.");
        }
    }

    private async Task ForPricingAsync(Caller caller, Guid id, CancellationToken ct)
    {
        caller.Require(Can.EditPrices);
        if ((await FindAsync(caller, id, ct)).Stage is not (Stage.Pricing or Stage.Published))
        {
            throw RefusedException.Conflict("Çmimet vendosen pasi të aprovohet projekti dhe kostoja.");
        }
    }
}
