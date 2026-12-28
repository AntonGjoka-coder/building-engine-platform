using System.Text.Json;

namespace BuildingEngine.Companies;

public sealed record ClientRequest(string? Name, string? Contact, string? Message, JsonElement? Layout, Guid? PackageId = null, string? Kind = null);

/// <summary>The company's word on a reservation: until when the apartment is kept, or no with the reason.</summary>
public sealed record ReservationReply(bool Yes, DateOnly? Until, string? Message);

public sealed record ClientReply(string? Message, string? Decision);

/// <summary>What the team says to one change: yes with its price, ask (the engineer is asked first), or no.</summary>
public sealed record Answer(string Key, string Text, string Verdict, decimal? Price);

public sealed record TeamReply(string? Message, decimal? Price, Answer[]? Answers = null, int? Days = null);

/// <summary>The finish package a client chose, at the price they saw.</summary>
public sealed record ChosenPackage(Guid Id, string Name, decimal? Price);

/// <summary>What anyone sees of a company: its published projects, and what they ask about an apartment.</summary>
public sealed class Storefront(Db db, Projects projects, Packages packages, Catalog catalog, Photos photos, BuildingClient building)
{
    private const int MaxLayout = 400_000;

    private sealed record Company(Guid Id, string Name, string Slug);

    private sealed record Home(Apartment Apartment, Floor Floor, Snapshot Part, Guid ProjectId, string ProjectName, string Location, string Listing);

    private const int MostListed = 3000;

    /// <summary>Every published apartment of every company, for the search. A sold one stays, shaded.</summary>
    public async Task<object> SearchAsync(CancellationToken ct) => await db.ListAsync($"""
        SELECT a.id, a.code, a.status, CASE WHEN p.listing = 'sale' AND a.status = 'available' THEN a.price END, f.level, f.name, p.id, p.name, p.location, p.description, p.listing, p.lat, p.lng, c.name, c.slug,
               (SELECT count(DISTINCT x.level) FROM floors x WHERE x.project_id = p.id), r.area, r.bedrooms, r.bathrooms,
               (SELECT ph.id FROM photos ph WHERE ph.project_id = p.id AND a.status <> 'sold' AND a.id = ANY (ph.apartment_ids) ORDER BY ph.position, ph.created_at LIMIT 1),
               (SELECT count(*) FROM photos ph WHERE a.status <> 'sold' AND {Photos.Shows}),
               (SELECT ph.id FROM photos ph WHERE ph.project_id = p.id AND cardinality(ph.apartment_ids) = 0 ORDER BY ph.position, ph.created_at LIMIT 1)
        FROM apartments a JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id JOIN companies c ON c.id = p.company_id
        CROSS JOIN LATERAL (SELECT COALESCE(sum((x->>'area')::double precision), 0) AS area, count(*) FILTER (WHERE x->>'type' = 'bedroom') AS bedrooms, count(*) FILTER (WHERE x->>'type' IN ('bathroom', 'toilet')) AS bathrooms
            FROM jsonb_array_elements(f.snapshot->'rooms') x WHERE (x->>'id')::integer = ANY (a.room_ids)) r
        WHERE p.stage = 'published' AND a.status <> 'hidden' AND f.snapshot IS NOT NULL
        ORDER BY a.status = 'sold', p.created_at DESC, f.level, a.code LIMIT {MostListed}
        """, r => new
    {
        Id = r.GetGuid(0), Code = r.GetString(1), Status = r.GetString(2), Price = r.Number(3), Level = r.GetInt32(4), Floor = r.GetString(5),
        ProjectId = r.GetGuid(6), Project = r.GetString(7), Location = r.GetString(8), Description = r.GetString(9), Listing = r.GetString(10),
        Lat = r.IsDBNull(11) ? (double?)null : r.GetDouble(11), Lng = r.IsDBNull(12) ? (double?)null : r.GetDouble(12), Company = r.GetString(13), Slug = r.GetString(14),
        Floors = r.GetInt64(15), Area = r.GetDouble(16), Bedrooms = r.GetInt64(17), Bathrooms = r.GetInt64(18),
        Photo = r.IsDBNull(19) ? (Guid?)null : r.GetGuid(19), Photos = r.GetInt64(20), Cover = r.IsDBNull(21) ? (Guid?)null : r.GetGuid(21),
    }, ct);

    public async Task<object> CompanyAsync(string slug, CancellationToken ct)
    {
        var company = await FindAsync(slug, ct);
        var units = (await db.ListAsync("""
            SELECT p.id, f.level, a.code, a.status FROM apartments a JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id
            WHERE p.company_id = $1 AND p.stage = 'published' AND a.status <> 'hidden' ORDER BY f.level DESC, a.code
            """, r => (Project: r.GetGuid(0), Level: r.GetInt32(1), Code: r.GetString(2), Status: r.GetString(3)), ct, company.Id)).ToLookup(u => u.Project, u => new { u.Level, u.Code, u.Status });
        return new
        {
            company.Name, company.Slug,
            projects = await db.ListAsync("""
                SELECT p.id, p.name, p.location, p.description, p.listing,
                       (SELECT count(*) FROM apartments a JOIN floors f ON f.id = a.floor_id WHERE f.project_id = p.id AND a.status <> 'hidden'),
                       (SELECT count(*) FROM apartments a JOIN floors f ON f.id = a.floor_id WHERE f.project_id = p.id AND a.status = 'available'),
                       (SELECT min(a.price) FROM apartments a JOIN floors f ON f.id = a.floor_id WHERE f.project_id = p.id AND a.status = 'available' AND p.listing = 'sale'),
                       (SELECT count(*) FROM floors f WHERE f.project_id = p.id),
                       (SELECT ph.id FROM photos ph WHERE ph.project_id = p.id AND cardinality(ph.apartment_ids) = 0 ORDER BY ph.position, ph.created_at LIMIT 1)
                FROM projects p WHERE p.company_id = $1 AND p.stage = 'published' ORDER BY p.created_at DESC
                """, r => new
            {
                Id = r.GetGuid(0), Name = r.GetString(1), Location = r.GetString(2), Description = r.GetString(3), Listing = r.GetString(4),
                Apartments = r.GetInt64(5), Available = r.GetInt64(6), PriceFrom = r.Number(7), Floors = r.GetInt64(8), Units = units[r.GetGuid(0)], Photo = r.IsDBNull(9) ? (Guid?)null : r.GetGuid(9),
            }, ct, company.Id),
        };
    }

    public async Task<object> ProjectAsync(string slug, Guid id, CancellationToken ct)
    {
        var company = await FindAsync(slug, ct);
        var project = await db.FirstAsync("SELECT name, location, description, listing FROM projects WHERE id = $1 AND company_id = $2 AND stage = 'published'",
            r => new { Name = r.GetString(0), Location = r.GetString(1), Description = r.GetString(2), Listing = r.GetString(3) }, ct, id, company.Id) ?? throw RefusedException.Missing("Ndërtesa");
        var floors = await projects.FloorsAsync(id, ct);
        var apartments = await projects.ApartmentsAsync(id, ct);
        return new
        {
            company = new { company.Name, company.Slug },
            project = new { id, project.Name, project.Location, project.Description, project.Listing },
            photos = await photos.OfBuildingAsync(id, ct),
            floors = floors.Where(f => f.Snapshot is not null).Select(f => new
            {
                f.Id, f.Name, f.Level, f.Snapshot!.Height,
                rooms = f.Snapshot.Rooms.Select(r => new { apartmentId = apartments.Find(a => a.FloorId == f.Id && a.Status != "hidden" && a.RoomIds.Contains(r.Id))?.Id, r.Outline }),
                walls = f.Snapshot.Walls.SelectMany(w => Geometry.Split(w, f.Snapshot.Rooms, (left, right) => OnlyHome(left, right, f, apartments))).Select(w => new
                {
                    w.Part.Start, w.Part.End, w.Part.Thickness, apartmentId = w.Kind,
                    windows = w.Part.Openings.Where(o => o.Kind == "window").Select(o => new { o.Offset, o.Width, o.Sill, o.Head }),
                }),
            }),
            apartments = apartments.Where(a => a.Status != "hidden").Select(a => Public(a, floors, project.Listing)),
        };
    }

    /// <summary>One apartment to look into. A sold one is somebody's home: it shows on the building, not inside.</summary>
    public async Task<object> ApartmentAsync(string slug, Guid id, CancellationToken ct)
    {
        var company = await FindAsync(slug, ct);
        var home = await HomeAsync(company, id, ct);
        return new
        {
            company = new { company.Name, company.Slug },
            home.ProjectId, projectName = home.ProjectName, home.Location,
            floorName = home.Floor.Name,
            home.Listing,
            apartment = Public(home.Apartment, [home.Floor], home.Listing),
            model = home.Part.ToModel(),
            objects = await ObjectsAsync(company.Id, home, ct),
            photos = await photos.OfApartmentAsync(id, ct),
            inner = InnerWalls(home),
            packages = (await packages.OfferAsync(company.Id, home.Floor, home.Apartment, ct)).Select(p => new { p.Package.Id, p.Package.Name, p.Package.Description, price = home.Listing == "sale" ? p.Price : null }),
        };
    }

    /// <summary>The company's own objects and options that are there, and those a client may choose: by name, look and 3D model, with what each adds to the price.</summary>
    private async Task<object> ObjectsAsync(Guid companyId, Home home, CancellationToken ct)
    {
        var ids = home.Part.Fixtures.Select(f => f.ObjectId).Concat(home.Part.Rooms.SelectMany(r => new[] { r.FloorOption, r.WallOption })).Concat(home.Part.Walls.SelectMany(w => w.Openings).Select(o => o.Option))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (await catalog.ItemsAsync(companyId, ct)).Where(i => (i.Shape is not null || i.Option is not null) && (ids.Contains(i.Id.ToString()) || (i.Active && i.Option is { Offered: true }))).Select(i => new
        {
            i.Id, i.Name, i.Symbol, i.Model, turn = i.Shape?.Turn ?? 0, i.Basis, i.Match, i.Option?.Of, i.Option?.Look, offered = i.Active && i.Option is { Offered: true }, i.Unit, i.Shape,
            extra = home.Listing == "sale" ? i.Option?.Extra : null,
        });
    }

    /// <summary>The apartment on one page, for a client or for the team that sells it.</summary>
    public async Task<byte[]> SheetAsync(string slug, Guid id, string link, CancellationToken ct)
    {
        var company = await FindAsync(slug, ct);
        var home = await HomeAsync(company, id, ct);
        return Files.HomePdf(company.Name, home.ProjectName, home.Location, home.Floor, home.Apartment, home.Part, home.Listing == "sale" && home.Apartment.Status == "available" ? home.Apartment.Price : null, link);
    }

    public async Task<byte[]> GlbAsync(string slug, Guid id, CancellationToken ct) => await building.GlbAsync((await HomeAsync(await FindAsync(slug, ct), id, ct)).Part, ct);

    // ---- A client's question about an apartment ----

    public async Task<string> AskAsync(string slug, Guid apartmentId, ClientRequest request, CancellationToken ct)
    {
        var company = await FindAsync(slug, ct);
        var home = await HomeAsync(company, apartmentId, ct);
        var name = Check.Text(request.Name, "emri juaj", 100);
        var contact = Check.Text(request.Contact, "telefoni ose emaili", 150);
        var kind = request.Kind ?? "question";
        if (kind is not ("question" or "reserve" or "buy"))
        {
            throw RefusedException.Invalid("Zgjidhni: pyetje, rezervim ose blerje.");
        }

        if (kind != "question" && (home.Listing != "sale" || home.Apartment.Status != "available"))
        {
            throw RefusedException.Conflict("Kjo banesë nuk është e lirë. Mund ta pyesni kompaninë.");
        }

        var message = kind == "question" || !string.IsNullOrWhiteSpace(request.Message) ? Check.Text(request.Message, "mesazhi", 3000) : kind == "buy" ? "Dua ta blej këtë banesë." : "Dua ta rezervoj këtë banesë.";
        Jsonb? layout = null;
        if (request.Layout is { ValueKind: JsonValueKind.Object } drawn)
        {
            layout = drawn.GetRawText() is { Length: <= MaxLayout } text && IsLayout(drawn) ? new Jsonb(text) : throw RefusedException.Invalid("Plani i ndryshuar nuk lexohet.");
        }

        Jsonb? package = null;
        if (request.PackageId is { } wanted)
        {
            var (chosen, price) = (await packages.OfferAsync(company.Id, home.Floor, home.Apartment, ct)).FirstOrDefault(p => p.Package.Id == wanted);
            package = chosen is null ? throw RefusedException.Conflict("Kjo paketë nuk ofrohet më. Rifreskoni faqen.") : Jsonb.Of(new ChosenPackage(chosen.Id, chosen.Name, home.Listing == "sale" ? price : null));
        }

        var token = Token.New();
        var id = Guid.NewGuid();
        await db.TogetherAsync(
        [
            ("INSERT INTO requests (id, apartment_id, token_hash, name, contact, layout, package, kind) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", [id, apartmentId, Token.Hash(token), name, contact, layout, package, kind]),
            ("INSERT INTO messages (request_id, author, from_team, text) VALUES ($1, $2, false, $3)", [id, name, message]),
        ], ct);
        return token;
    }

    /// <summary>The client's own page about what they asked, opened with the link they got.</summary>
    public async Task<object> FollowAsync(string token, CancellationToken ct)
    {
        var request = await db.FirstAsync("""
            SELECT q.id, q.name, q.status, q.price, a.code, p.name, c.name, c.slug, a.id, a.status, q.answers, q.days, q.package, q.kind, CASE WHEN q.kind <> 'question' AND q.status = 'accepted' THEN a.reserved_until END FROM requests q JOIN apartments a ON a.id = q.apartment_id
            JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id JOIN companies c ON c.id = p.company_id WHERE q.token_hash = $1
            """, r => new
        {
            Id = r.GetGuid(0), Name = r.GetString(1), Status = r.GetString(2), Price = r.Number(3), Apartment = r.GetString(4), Project = r.GetString(5), Company = r.GetString(6), Slug = r.GetString(7),
            ApartmentId = r.GetGuid(8), ApartmentStatus = r.GetString(9), Answers = r.Json<Answer[]>(10), Days = r.IsDBNull(11) ? (int?)null : r.GetInt32(11), Package = r.Json<ChosenPackage>(12), Kind = r.GetString(13), Until = r.IsDBNull(14) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(14),
        }, ct, Token.Hash(token)) ?? throw RefusedException.Missing("Kërkesa");
        return new { request, messages = await MessagesAsync(request.Id, ct) };
    }

    public async Task ClientReplyAsync(string token, ClientReply reply, CancellationToken ct)
    {
        var hash = Token.Hash(token);
        if (reply.Decision is { } decision)
        {
            if (decision is not ("accepted" or "declined"))
            {
                throw RefusedException.Invalid("Pranoni ose refuzoni.");
            }

            if (await db.ExecuteAsync("UPDATE requests SET status = $2 WHERE token_hash = $1 AND kind = 'question' AND status = 'answered' AND price IS NOT NULL", ct, hash, decision) == 0)
            {
                throw RefusedException.Conflict("Kompania ende nuk ka dhënë çmim për këtë kërkesë.");
            }
        }

        if (!string.IsNullOrWhiteSpace(reply.Message))
        {
            var sent = await db.ExecuteAsync("INSERT INTO messages (request_id, author, from_team, text) SELECT id, name, false, $2 FROM requests WHERE token_hash = $1", ct, hash, Check.Text(reply.Message, "mesazhi", 3000));
            if (sent == 0)
            {
                throw RefusedException.Missing("Kërkesa");
            }

            // A question after the answer waits for the team again.
            await db.ExecuteAsync("UPDATE requests SET status = 'new' WHERE token_hash = $1 AND status = 'answered'", ct, hash);
        }
    }

    // ---- The same, from the company's side ----

    /// <summary>How many requests wait for the caller's answer.</summary>
    public async Task<long> WaitingAsync(Caller caller, CancellationToken ct) => !caller.Has(Can.AnswerRequests) ? 0 : (await db.ListAsync("""
        SELECT count(*) FROM requests q JOIN apartments a ON a.id = q.apartment_id JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id
        WHERE p.company_id = $1 AND q.status = 'new' AND ($3 OR EXISTS (SELECT 1 FROM members m WHERE m.project_id = p.id AND m.user_id = $2))
        """, r => r.GetInt64(0), ct, caller.CompanyId, caller.UserId, caller.Has(Can.AllProjects))).Single();

    /// <summary>What clients asked about one project, or about all of those the caller sees.</summary>
    public async Task<object> RequestsAsync(Caller caller, Guid? projectId, CancellationToken ct)
    {
        caller.Require(Can.AnswerRequests);
        if (projectId is { } one)
        {
            await projects.FindAsync(caller, one, ct);
        }

        var requests = await db.ListAsync("""
            SELECT q.id, q.name, q.contact, q.status, q.price, q.created_at, a.id, a.code, q.layout, f.id, p.id, p.name, q.answers, q.days, q.package, q.kind, a.status FROM requests q
            JOIN apartments a ON a.id = q.apartment_id JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id
            WHERE p.company_id = $1 AND ($2::uuid IS NULL OR p.id = $2) AND ($4 OR EXISTS (SELECT 1 FROM members m WHERE m.project_id = p.id AND m.user_id = $3))
            ORDER BY q.status = 'new' DESC, q.created_at DESC LIMIT 300
            """, r => new
        {
            Id = r.GetGuid(0), Name = r.GetString(1), Contact = r.GetString(2), Status = r.GetString(3), Price = r.Number(4), CreatedAt = r.Time(5), ApartmentId = r.GetGuid(6), Apartment = r.GetString(7),
            Layout = r.IsDBNull(8) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(8)), FloorId = r.GetGuid(9),
            ProjectId = r.GetGuid(10), Project = r.GetString(11), Answers = r.Json<Answer[]>(12), Days = r.IsDBNull(13) ? (int?)null : r.GetInt32(13), Package = r.Json<ChosenPackage>(14), Kind = r.GetString(15), ApartmentStatus = r.GetString(16),
        }, ct, caller.CompanyId, projectId, caller.UserId, caller.Has(Can.AllProjects));
        var plans = new Dictionary<Guid, (List<Floor> Floors, List<Apartment> Apartments)>();
        foreach (var id in requests.Where(q => q.Layout is not null).Select(q => q.ProjectId).Distinct())
        {
            plans[id] = (await projects.FloorsAsync(id, ct), await projects.ApartmentsAsync(id, ct));
        }

        var answers = new List<object>();
        foreach (var q in requests)
        {
            var before = q.Layout is null ? null : plans[q.ProjectId].Floors.First(f => f.Id == q.FloorId).Snapshot?.Cut(plans[q.ProjectId].Apartments.First(a => a.Id == q.ApartmentId).RoomIds).ToModel();
            answers.Add(new { q.Id, q.Name, q.Contact, q.Status, q.Price, q.CreatedAt, q.ApartmentId, q.Apartment, q.ProjectId, q.Project, q.Layout, q.Answers, q.Days, q.Package, q.Kind, q.ApartmentStatus, before, messages = await MessagesAsync(q.Id, ct) });
        }

        return answers;
    }

    /// <summary>
    /// Says yes or no to a client who wants an apartment. Yes keeps it for them, and works only while it is free: of two
    /// clients the first confirmed has it. The sale itself is entered with the prices.
    /// </summary>
    public async Task ReserveAsync(Caller caller, Guid projectId, Guid requestId, ReservationReply reply, CancellationToken ct)
    {
        caller.Require(Can.AnswerRequests);
        caller.Require(Can.EditPrices);
        await projects.FindAsync(caller, projectId, ct);
        var message = reply.Yes ? Check.Optional(reply.Message, "mesazhi", 3000) : Check.Text(reply.Message, "arsyeja", 3000);
        if (reply.Yes && reply.Until is { } until && until < DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw RefusedException.Invalid("Data e rezervimit ka kaluar.");
        }

        // One statement, so that the apartment and the request change together.
        var changed = await db.ListAsync(reply.Yes
            ? """
              WITH wanted AS (SELECT q.id, q.apartment_id, left(q.name || ', ' || q.contact, 200) AS buyer FROM requests q JOIN apartments a ON a.id = q.apartment_id JOIN floors f ON f.id = a.floor_id
                              WHERE q.id = $1 AND f.project_id = $2 AND q.kind <> 'question' AND q.status IN ('new', 'answered')),
                   kept AS (UPDATE apartments a SET status = 'reserved', buyer = w.buyer, reserved_until = $3::date FROM wanted w WHERE a.id = w.apartment_id AND a.status = 'available' RETURNING a.id)
              UPDATE requests q SET status = 'accepted' FROM wanted w, kept k WHERE q.id = w.id AND k.id = w.apartment_id RETURNING q.id
              """
            : """
              UPDATE requests q SET status = 'declined' FROM apartments a JOIN floors f ON f.id = a.floor_id
              WHERE q.id = $1 AND a.id = q.apartment_id AND f.project_id = $2 AND q.kind <> 'question' AND q.status IN ('new', 'answered') AND $3::date IS NULL RETURNING q.id
              """, r => r.GetGuid(0), ct, requestId, projectId, reply.Yes ? reply.Until : null);
        if (changed.Count == 0)
        {
            throw RefusedException.Conflict("Banesa nuk është më e lirë, ose kërkesa është mbyllur.");
        }

        if (message.Length > 0)
        {
            await db.ExecuteAsync("INSERT INTO messages (request_id, author, from_team, text) VALUES ($1, $2, true, $3)", ct, requestId, caller.Name, message);
        }
    }

    public async Task AnswerAsync(Caller caller, Guid projectId, Guid requestId, TeamReply reply, CancellationToken ct)
    {
        caller.Require(Can.AnswerRequests);
        await projects.FindAsync(caller, projectId, ct);
        // With an answer to each change there need be no words besides.
        var message = reply.Answers is { Length: > 0 } ? Check.Optional(reply.Message, "përgjigjja", 3000) : Check.Text(reply.Message, "përgjigjja", 3000);
        var (answers, price) = Answered(reply);
        var changed = await db.ExecuteAsync("""
            UPDATE requests q SET status = 'answered', price = CASE WHEN $4::jsonb IS NULL THEN COALESCE($3, q.price) ELSE $3 END, answers = COALESCE($4, q.answers), days = $5 FROM apartments a JOIN floors f ON f.id = a.floor_id
            WHERE q.id = $1 AND a.id = q.apartment_id AND f.project_id = $2 AND q.status IN ('new', 'answered')
            """, ct, requestId, projectId, price, answers, reply.Days is < 0 or > 1000 ? throw RefusedException.Invalid("Ditët shtesë janë 0 deri 1000.") : reply.Days);
        if (changed == 0)
        {
            throw RefusedException.Conflict("Klienti e ka mbyllur këtë kërkesë.");
        }

        if (message.Length > 0)
        {
            await db.ExecuteAsync("INSERT INTO messages (request_id, author, from_team, text) VALUES ($1, $2, true, $3)", ct, requestId, caller.Name, message);
        }
    }

    /// <summary>
    /// The answer to each change and the price of them together. There is no price to accept while something is still
    /// asked, or when nothing can be done.
    /// </summary>
    private static (Jsonb? Answers, decimal? Price) Answered(TeamReply reply)
    {
        if (reply.Answers is not { Length: > 0 } answers)
        {
            return (null, Check.Price(reply.Price));
        }

        if (answers.Length > 200 || Array.Exists(answers, a => a.Verdict is not ("yes" or "ask" or "no") || string.IsNullOrWhiteSpace(a.Text) || a.Text.Length > 300 || a.Key is null or { Length: > 100 }))
        {
            throw RefusedException.Invalid("Për secilin ndryshim zgjidhni: bëhet, pyet ose nuk bëhet.");
        }

        if (Array.Find(answers, a => a.Verdict == "yes" && a.Price is null) is { } unpriced)
        {
            throw RefusedException.Invalid($"Shkruani çmimin, ose 0 kur nuk ka shtesë: {unpriced.Text}");
        }

        var priced = answers.Select(a => a with { Price = a.Verdict == "no" ? null : Check.Price(a.Price) }).ToList();
        return (Jsonb.Of(priced), priced.Exists(a => a.Verdict == "ask") || !priced.Exists(a => a.Verdict == "yes") ? null : Check.Price(priced.Sum(a => a.Price ?? 0)));
    }

    private Task<List<object>> MessagesAsync(Guid requestId, CancellationToken ct) => db.ListAsync("SELECT author, from_team, text, at FROM messages WHERE request_id = $1 ORDER BY id",
        r => (object)new { Author = r.GetString(0), FromTeam = r.GetBoolean(1), Text = r.GetString(2), At = r.Time(3) }, ct, requestId);

    private async Task<Company> FindAsync(string slug, CancellationToken ct) =>
        await db.FirstAsync("SELECT id, name, slug FROM companies WHERE lower(slug) = lower($1) AND NOT person", r => new Company(r.GetGuid(0), r.GetString(1), r.GetString(2)), ct, slug) ?? throw RefusedException.Missing("Kompania");

    /// <summary>A published apartment that is not sold or hidden.</summary>
    private async Task<Home> HomeAsync(Company company, Guid id, CancellationToken ct)
    {
        var found = await db.FirstAsync("""
            SELECT p.id, p.name, p.listing, p.location FROM apartments a JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id
            WHERE a.id = $1 AND p.company_id = $2 AND p.stage = 'published' AND a.status IN ('available', 'reserved')
            """, r => new { Project = r.GetGuid(0), Name = r.GetString(1), Listing = r.GetString(2), Location = r.GetString(3) }, ct, id, company.Id) ?? throw RefusedException.Missing("Banesa");
        var apartment = (await projects.ApartmentsAsync(found.Project, ct)).First(a => a.Id == id);
        var floor = (await projects.FloorsAsync(found.Project, ct)).First(f => f.Id == apartment.FloorId);
        return new Home(apartment, floor, floor.Snapshot!.Cut(apartment.RoomIds), found.Project, found.Name, found.Location, found.Listing);
    }

    /// <summary>The walls with the apartment on both sides all along: only these may a client move or take away.</summary>
    private static int[] InnerWalls(Home home)
    {
        var rooms = home.Floor.Snapshot!.Rooms;
        return [.. home.Part.Walls.Where(w =>
        {
            var beside = Geometry.Along(w).Select(at => w.Beside(rooms, at)).Where(s => s is not (null, null)).ToList();
            return beside.Count > 0 && beside.TrueForAll(s => s is ({ } left, { } right) && home.Apartment.RoomIds.Contains(left.Id) && home.Apartment.RoomIds.Contains(right.Id));
        }).Select(w => w.Id)];
    }

    /// <summary>The apartment a stretch of wall belongs to when no other is on its other side.</summary>
    private static Guid? OnlyHome(Room? left, Room? right, Floor floor, IReadOnlyList<Apartment> apartments)
    {
        Guid? Of(Room? room) => room is null ? null : apartments.FirstOrDefault(a => a.FloorId == floor.Id && a.Status != "hidden" && a.RoomIds.Contains(room.Id))?.Id;
        return (Of(left), Of(right)) switch
        {
            ({ } a, { } b) => a == b ? a : null,
            var (a, b) => a ?? b,
        };
    }

    private static object Public(Apartment a, IReadOnlyList<Floor> floors, string listing)
    {
        var rooms = floors.First(f => f.Id == a.FloorId).Snapshot?.Rooms.Where(r => a.RoomIds.Contains(r.Id)).ToList() ?? [];
        return new
        {
            a.Id, a.FloorId, a.Code, a.Status, area = rooms.Sum(r => r.Area), bedrooms = rooms.Count(r => r.Type == "bedroom"), bathrooms = rooms.Count(r => r.Type is "bathroom" or "toilet"),
            price = listing == "sale" && a.Status == "available" ? a.Price : null,
        };
    }

    /// <summary>Walls with two ends and a thickness, finishes by room and furniture, in believable numbers: the team's page draws them.</summary>
    private static bool IsLayout(JsonElement layout)
    {
        static bool Is(JsonElement e, string name, double low, double high) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d >= low && d <= high;
        static bool At(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object && Is(p, "x", -10_000, 10_000) && Is(p, "y", -10_000, 10_000);
        static bool List(JsonElement e, string name, int most, Func<JsonElement, bool> each) =>
            !e.TryGetProperty(name, out var list) || (list.ValueKind == JsonValueKind.Array && list.GetArrayLength() <= most && list.EnumerateArray().All(each));
        static bool Word(JsonElement e, string name) => !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null || (v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= 40);
        static bool Maybe(JsonElement e, string name, double low, double high) => !e.TryGetProperty(name, out _) || Is(e, name, low, high);
        return List(layout, "windows", 100, w => w.ValueKind == JsonValueKind.Number)
            && List(layout, "rooms", 200, r => r.ValueKind == JsonValueKind.Object && Is(r, "id", 0, int.MaxValue) && Word(r, "floor") && Word(r, "paint"))
            && List(layout, "furniture", 200, f => f.ValueKind == JsonValueKind.Object && Is(f, "x", -10_000, 10_000) && Is(f, "y", -10_000, 10_000) && Is(f, "rotation", -360, 360)
                && f.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString()!.Length <= 30)
            && List(layout, "fixtures", 500, f => f.ValueKind == JsonValueKind.Object && Is(f, "id", 0, int.MaxValue) && Is(f, "x", -10_000, 10_000) && Is(f, "y", -10_000, 10_000) && Is(f, "rotation", -720, 720)
                && f.TryGetProperty("gone", out var gone) && gone.ValueKind is JsonValueKind.True or JsonValueKind.False
                && Maybe(f, "width", 0.01, 20) && Maybe(f, "depth", 0.01, 20) && Maybe(f, "height", 0.01, 10) && Word(f, "option"))
            && List(layout, "doors", 200, d => d.ValueKind == JsonValueKind.Object && Is(d, "id", 0, int.MaxValue) && Word(d, "option"))
            && layout.TryGetProperty("walls", out var walls) && walls.ValueKind == JsonValueKind.Array && walls.GetArrayLength() <= 500
            && walls.EnumerateArray().All(w => w.ValueKind == JsonValueKind.Object && At(w, "start") && At(w, "end") && Is(w, "thickness", 0.01, 2)
                && w.TryGetProperty("openings", out var o) && o.ValueKind == JsonValueKind.Array && o.GetArrayLength() <= 50
                && o.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Object && Is(x, "from", -1, 1000) && Is(x, "to", -1, 1000) && Maybe(x, "sill", 0, 10) && Maybe(x, "head", 0, 10)
                    && x.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() is "door" or "window" or "passage"));
    }
}
