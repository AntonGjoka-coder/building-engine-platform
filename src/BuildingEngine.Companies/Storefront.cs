using System.Text.Json;

namespace BuildingEngine.Companies;

public sealed record ClientRequest(string? Name, string? Contact, string? Message, JsonElement? Layout);

public sealed record ClientReply(string? Message, string? Decision);

public sealed record TeamReply(string? Message, decimal? Price);

/// <summary>What anyone sees of a company: its published projects, and what they ask about an apartment.</summary>
public sealed class Storefront(Db db, Projects projects, BuildingClient building)
{
    private const int MaxLayout = 400_000;

    private sealed record Company(Guid Id, string Name, string Slug);

    private sealed record Home(Apartment Apartment, Floor Floor, Snapshot Part, string ProjectName, string Listing);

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
                       (SELECT count(*) FROM floors f WHERE f.project_id = p.id)
                FROM projects p WHERE p.company_id = $1 AND p.stage = 'published' ORDER BY p.created_at DESC
                """, r => new
            {
                Id = r.GetGuid(0), Name = r.GetString(1), Location = r.GetString(2), Description = r.GetString(3), Listing = r.GetString(4),
                Apartments = r.GetInt64(5), Available = r.GetInt64(6), PriceFrom = r.Number(7), Floors = r.GetInt64(8), Units = units[r.GetGuid(0)],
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
            projectName = home.ProjectName,
            floorName = home.Floor.Name,
            home.Listing,
            apartment = Public(home.Apartment, [home.Floor], home.Listing),
            model = home.Part.ToModel(),
            inner = InnerWalls(home),
        };
    }

    public async Task<byte[]> GlbAsync(string slug, Guid id, CancellationToken ct) => await building.GlbAsync((await HomeAsync(await FindAsync(slug, ct), id, ct)).Part, ct);

    // ---- A client's question about an apartment ----

    public async Task<string> AskAsync(string slug, Guid apartmentId, ClientRequest request, CancellationToken ct)
    {
        await HomeAsync(await FindAsync(slug, ct), apartmentId, ct);
        var name = Check.Text(request.Name, "emri juaj", 100);
        var contact = Check.Text(request.Contact, "telefoni ose emaili", 150);
        var message = Check.Text(request.Message, "mesazhi", 3000);
        Jsonb? layout = null;
        if (request.Layout is { ValueKind: JsonValueKind.Object } drawn)
        {
            layout = drawn.GetRawText() is { Length: <= MaxLayout } text && IsLayout(drawn) ? new Jsonb(text) : throw RefusedException.Invalid("Plani i ndryshuar nuk lexohet.");
        }

        var token = Token.New();
        var id = Guid.NewGuid();
        await db.TogetherAsync(
        [
            ("INSERT INTO requests (id, apartment_id, token_hash, name, contact, layout) VALUES ($1, $2, $3, $4, $5, $6)", [id, apartmentId, Token.Hash(token), name, contact, layout]),
            ("INSERT INTO messages (request_id, author, from_team, text) VALUES ($1, $2, false, $3)", [id, name, message]),
        ], ct);
        return token;
    }

    /// <summary>The client's own page about what they asked, opened with the link they got.</summary>
    public async Task<object> FollowAsync(string token, CancellationToken ct)
    {
        var request = await db.FirstAsync("""
            SELECT q.id, q.name, q.status, q.price, a.code, p.name, c.name, c.slug, a.id, a.status FROM requests q JOIN apartments a ON a.id = q.apartment_id
            JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id JOIN companies c ON c.id = p.company_id WHERE q.token_hash = $1
            """, r => new
        {
            Id = r.GetGuid(0), Name = r.GetString(1), Status = r.GetString(2), Price = r.Number(3), Apartment = r.GetString(4), Project = r.GetString(5), Company = r.GetString(6), Slug = r.GetString(7),
            ApartmentId = r.GetGuid(8), ApartmentStatus = r.GetString(9),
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

            if (await db.ExecuteAsync("UPDATE requests SET status = $2 WHERE token_hash = $1 AND status = 'answered' AND price IS NOT NULL", ct, hash, decision) == 0)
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

    public async Task<object> RequestsAsync(Caller caller, Guid projectId, CancellationToken ct)
    {
        caller.Require(Can.AnswerRequests);
        await projects.FindAsync(caller, projectId, ct);
        var requests = await db.ListAsync("""
            SELECT q.id, q.name, q.contact, q.status, q.price, q.created_at, a.id, a.code, q.layout, f.id FROM requests q
            JOIN apartments a ON a.id = q.apartment_id JOIN floors f ON f.id = a.floor_id WHERE f.project_id = $1 ORDER BY q.status = 'new' DESC, q.created_at DESC
            """, r => new
        {
            Id = r.GetGuid(0), Name = r.GetString(1), Contact = r.GetString(2), Status = r.GetString(3), Price = r.Number(4), CreatedAt = r.Time(5), ApartmentId = r.GetGuid(6), Apartment = r.GetString(7),
            Layout = r.IsDBNull(8) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.GetString(8)), FloorId = r.GetGuid(9),
        }, ct, projectId);
        var floors = await projects.FloorsAsync(projectId, ct);
        var apartments = await projects.ApartmentsAsync(projectId, ct);
        var answers = new List<object>();
        foreach (var q in requests)
        {
            var before = q.Layout is null ? null : floors.First(f => f.Id == q.FloorId).Snapshot?.Cut(apartments.First(a => a.Id == q.ApartmentId).RoomIds).ToModel();
            answers.Add(new { q.Id, q.Name, q.Contact, q.Status, q.Price, q.CreatedAt, q.ApartmentId, q.Apartment, q.Layout, before, messages = await MessagesAsync(q.Id, ct) });
        }

        return answers;
    }

    public async Task AnswerAsync(Caller caller, Guid projectId, Guid requestId, TeamReply reply, CancellationToken ct)
    {
        caller.Require(Can.AnswerRequests);
        await projects.FindAsync(caller, projectId, ct);
        var message = Check.Text(reply.Message, "përgjigjja", 3000);
        var changed = await db.ExecuteAsync("""
            UPDATE requests q SET status = 'answered', price = COALESCE($3, q.price) FROM apartments a JOIN floors f ON f.id = a.floor_id
            WHERE q.id = $1 AND a.id = q.apartment_id AND f.project_id = $2 AND q.status IN ('new', 'answered')
            """, ct, requestId, projectId, Check.Price(reply.Price));
        if (changed == 0)
        {
            throw RefusedException.Conflict("Klienti e ka mbyllur këtë kërkesë.");
        }

        await db.ExecuteAsync("INSERT INTO messages (request_id, author, from_team, text) VALUES ($1, $2, true, $3)", ct, requestId, caller.Name, message);
    }

    private Task<List<object>> MessagesAsync(Guid requestId, CancellationToken ct) => db.ListAsync("SELECT author, from_team, text, at FROM messages WHERE request_id = $1 ORDER BY id",
        r => (object)new { Author = r.GetString(0), FromTeam = r.GetBoolean(1), Text = r.GetString(2), At = r.Time(3) }, ct, requestId);

    private async Task<Company> FindAsync(string slug, CancellationToken ct) =>
        await db.FirstAsync("SELECT id, name, slug FROM companies WHERE lower(slug) = lower($1)", r => new Company(r.GetGuid(0), r.GetString(1), r.GetString(2)), ct, slug) ?? throw RefusedException.Missing("Kompania");

    /// <summary>A published apartment that is not sold or hidden.</summary>
    private async Task<Home> HomeAsync(Company company, Guid id, CancellationToken ct)
    {
        var found = await db.FirstAsync("""
            SELECT p.id, p.name, p.listing FROM apartments a JOIN floors f ON f.id = a.floor_id JOIN projects p ON p.id = f.project_id
            WHERE a.id = $1 AND p.company_id = $2 AND p.stage = 'published' AND a.status IN ('available', 'reserved')
            """, r => new { Project = r.GetGuid(0), Name = r.GetString(1), Listing = r.GetString(2) }, ct, id, company.Id) ?? throw RefusedException.Missing("Banesa");
        var apartment = (await projects.ApartmentsAsync(found.Project, ct)).First(a => a.Id == id);
        var floor = (await projects.FloorsAsync(found.Project, ct)).First(f => f.Id == apartment.FloorId);
        return new Home(apartment, floor, floor.Snapshot!.Cut(apartment.RoomIds), found.Name, found.Listing);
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

    /// <summary>Walls with two ends and a thickness, in believable numbers: the team's page draws them.</summary>
    private static bool IsLayout(JsonElement layout)
    {
        static bool Is(JsonElement e, string name, double low, double high) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d >= low && d <= high;
        static bool At(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object && Is(p, "x", -10_000, 10_000) && Is(p, "y", -10_000, 10_000);
        return layout.TryGetProperty("walls", out var walls) && walls.ValueKind == JsonValueKind.Array && walls.GetArrayLength() <= 500
            && walls.EnumerateArray().All(w => w.ValueKind == JsonValueKind.Object && At(w, "start") && At(w, "end") && Is(w, "thickness", 0.01, 2)
                && w.TryGetProperty("openings", out var o) && o.ValueKind == JsonValueKind.Array && o.GetArrayLength() <= 50
                && o.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Object && Is(x, "from", -1, 1000) && Is(x, "to", -1, 1000)
                    && x.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() is "door" or "window" or "passage"));
    }
}
