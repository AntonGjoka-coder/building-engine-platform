namespace BuildingEngine.Companies;

/// <summary>What a person says of the home they sell. <paramref name="Contact"/> is the telephone or e-mail clients see.</summary>
public sealed record AdRequest(string? Title, string? Location, string? Description, decimal? Price, double Area, int Bedrooms, int Bathrooms, int Level, int Floors, string? Contact, string? Status, double? Lat = null, double? Lng = null);

public sealed record Ad(Guid Id, string Title, string Location, string Description, decimal? Price, double Area, int Bedrooms, int Bathrooms, int Level, int Floors, string Contact, string Status, double? Lat, double? Lng, string Seller, DateTimeOffset CreatedAt, IReadOnlyList<AdPhoto> Photos);

public sealed record AdPhoto(Guid Id, string Caption);

/// <summary>Homes that people without a company put up for sale. Each sees and changes only their own.</summary>
public sealed class Ads(Db db)
{
    private const int MostOfOne = 10, MostPhotos = 20, MostListed = 2000;

    private const string Columns = """
        d.id, d.title, d.location, d.description, d.price, d.area, d.bedrooms, d.bathrooms, d.level, d.floors, d.contact, d.status, d.lat, d.lng, c.name, d.created_at,
        ARRAY(SELECT ph.id FROM photos ph WHERE ph.ad_id = d.id ORDER BY ph.position, ph.created_at), ARRAY(SELECT ph.caption FROM photos ph WHERE ph.ad_id = d.id ORDER BY ph.position, ph.created_at)
        """;

    /// <summary>All of them for the search: the contact stands only on the ad's own page.</summary>
    public async Task<object> SearchAsync(CancellationToken ct) => (await db.ListAsync(
        $"SELECT {Columns} FROM ads d JOIN companies c ON c.id = d.company_id WHERE d.status <> 'hidden' ORDER BY d.status = 'sold', d.created_at DESC LIMIT {MostListed}", Read, ct))
        .Select(d => new { d.Id, d.Title, d.Location, d.Description, d.Price, d.Area, d.Bedrooms, d.Bathrooms, d.Level, d.Floors, d.Status, d.Lat, d.Lng, d.Seller, d.CreatedAt, photo = d.Photos.Count > 0 ? d.Photos[0].Id : (Guid?)null, photos = d.Photos.Count });

    /// <summary>One ad for anyone. Once sold, nobody needs to call.</summary>
    public async Task<Ad> OneAsync(Guid id, CancellationToken ct) =>
        await db.FirstAsync($"SELECT {Columns} FROM ads d JOIN companies c ON c.id = d.company_id WHERE d.id = $1 AND d.status <> 'hidden'", Read, ct, id) is { } ad
            ? ad with { Contact = ad.Status == "sold" ? "" : ad.Contact } : throw RefusedException.Missing("Shpallja");

    public Task<List<Ad>> MineAsync(Caller caller, CancellationToken ct)
    {
        OnlyPerson(caller);
        return db.ListAsync($"SELECT {Columns} FROM ads d JOIN companies c ON c.id = d.company_id WHERE d.company_id = $1 ORDER BY d.created_at DESC", Read, ct, caller.CompanyId);
    }

    public async Task<Guid> SaveAsync(Caller caller, Guid? id, AdRequest r, CancellationToken ct)
    {
        OnlyPerson(caller);
        if (r.Area is not (>= 5 and <= 5000) || r.Bedrooms is < 0 or > 30 || r.Bathrooms is < 0 or > 30 || r.Level is < -5 or > 200 || r.Floors is < 1 or > 200 || r.Level > r.Floors)
        {
            throw RefusedException.Invalid("Kontrolloni sipërfaqen (së paku 5 m²), dhomat dhe katin: kati nuk mund të jetë më i lartë se ndërtesa.");
        }

        if (r.Status is not ("available" or "reserved" or "sold" or "hidden"))
        {
            throw RefusedException.Invalid("Statusi: e lirë, e rezervuar, e shitur ose e fshehur.");
        }

        if (r.Lat is null != r.Lng is null || r.Lat is not (null or (>= -90 and <= 90)) || r.Lng is not (null or (>= -180 and <= 180)))
        {
            throw RefusedException.Invalid("Vendi në hartë nuk është i saktë.");
        }

        var ad = id ?? Guid.NewGuid();
        object?[] values = [ad, caller.CompanyId, Check.Text(r.Title, "titulli", 120), Check.Text(r.Location, "vendi", 120), Check.Optional(r.Description, "përshkrimi", 3000), Check.Price(r.Price), r.Area, r.Bedrooms, r.Bathrooms, r.Level, r.Floors,
            Check.Text(r.Contact, "telefoni ose emaili", 150), r.Status, r.Lat, r.Lng];
        var changed = await db.ExecuteAsync(id is null
            ? $"""
              INSERT INTO ads (id, company_id, title, location, description, price, area, bedrooms, bathrooms, level, floors, contact, status, lat, lng)
              SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14::double precision, $15::double precision WHERE (SELECT count(*) FROM ads WHERE company_id = $2) < {MostOfOne}
              """
            : """
              UPDATE ads SET title = $3, location = $4, description = $5, price = $6, area = $7, bedrooms = $8, bathrooms = $9, level = $10, floors = $11, contact = $12, status = $13, lat = $14, lng = $15
              WHERE id = $1 AND company_id = $2
              """, ct, values);
        return changed == 1 ? ad : id is null ? throw RefusedException.Conflict($"Një llogari mban deri {MostOfOne} shpallje. Fshijeni një të vjetër.") : throw RefusedException.Missing("Shpallja");
    }

    public async Task RemoveAsync(Caller caller, Guid id, CancellationToken ct)
    {
        OnlyPerson(caller);
        Found(await db.ExecuteAsync("DELETE FROM ads WHERE id = $1 AND company_id = $2", ct, id, caller.CompanyId), "Shpallja");
    }

    public async Task<Guid> AddPhotoAsync(Caller caller, Guid ad, byte[] file, byte[] small, CancellationToken ct)
    {
        await OwnAsync(caller, ad, ct);
        var id = Guid.NewGuid();
        var added = await db.ExecuteAsync($"""
            INSERT INTO photos (id, ad_id, type, file, small_type, small, position)
            SELECT $1, $2, $3, $4, $5, $6, COALESCE(max(position), 0) + 1 FROM photos WHERE ad_id = $2 HAVING count(*) < {MostPhotos}
            """, ct, id, ad, Photos.Type(file), file, Photos.Type(small), small);
        return added == 1 ? id : throw RefusedException.Conflict($"Një shpallje mban deri {MostPhotos} foto.");
    }

    /// <summary>Puts a photo first: it is the ad's picture in the search.</summary>
    public async Task FirstPhotoAsync(Caller caller, Guid ad, Guid photo, CancellationToken ct)
    {
        await OwnAsync(caller, ad, ct);
        Found(await db.ExecuteAsync("UPDATE photos SET position = (SELECT min(position) - 1 FROM photos WHERE ad_id = $2) WHERE id = $1 AND ad_id = $2", ct, photo, ad), "Fotoja");
    }

    public async Task RemovePhotoAsync(Caller caller, Guid ad, Guid photo, CancellationToken ct)
    {
        await OwnAsync(caller, ad, ct);
        Found(await db.ExecuteAsync("DELETE FROM photos WHERE id = $1 AND ad_id = $2", ct, photo, ad), "Fotoja");
    }

    /// <summary>A photo of one's own ad, also while the ad is hidden.</summary>
    public async Task<(byte[] Bytes, string Type)> PhotoAsync(Caller caller, Guid ad, Guid photo, CancellationToken ct)
    {
        await OwnAsync(caller, ad, ct);
        return await db.FirstAsync("SELECT small, small_type FROM photos WHERE id = $1 AND ad_id = $2", r => Tuple.Create(r.GetFieldValue<byte[]>(0), r.GetString(1)), ct, photo, ad) is { } found ? (found.Item1, found.Item2) : throw RefusedException.Missing("Fotoja");
    }

    private async Task OwnAsync(Caller caller, Guid ad, CancellationToken ct)
    {
        OnlyPerson(caller);
        if (!await db.ExistsAsync("SELECT 1 FROM ads WHERE id = $1 AND company_id = $2", ct, ad, caller.CompanyId))
        {
            throw RefusedException.Missing("Shpallja");
        }
    }

    private static void OnlyPerson(Caller caller)
    {
        if (!caller.Person)
        {
            throw new RefusedException(StatusCodes.Status403Forbidden, "Shpalljet janë për individë. Kompania i poston banesat te projektet.");
        }
    }

    private static void Found(int changed, string what)
    {
        if (changed == 0)
        {
            throw RefusedException.Missing(what);
        }
    }

    private static Ad Read(Npgsql.NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.Number(4), r.GetDouble(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetString(10), r.GetString(11),
        r.IsDBNull(12) ? null : r.GetDouble(12), r.IsDBNull(13) ? null : r.GetDouble(13), r.GetString(14), r.Time(15), [.. r.GetFieldValue<Guid[]>(16).Zip(r.GetFieldValue<string[]>(17), (id, caption) => new AdPhoto(id, caption))]);
}
