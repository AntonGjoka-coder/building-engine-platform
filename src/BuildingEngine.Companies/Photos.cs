using System.Buffers.Binary;

namespace BuildingEngine.Companies;

/// <summary>A picture for clients: of the whole building when <paramref name="ApartmentIds"/> is empty, else of those apartments (a type is often the same on every floor).</summary>
public sealed record Photo(Guid Id, string Caption, Guid[] ApartmentIds);

public sealed record PhotoRequest(string? Caption, Guid[]? ApartmentIds);

public sealed record PhotoOrder(Guid[]? Ids);

/// <summary>The gallery of each project. The pages make pictures small before sending them, with a smaller copy for lists.</summary>
public sealed class Photos(Db db, Projects projects)
{
    public const int MaxBytes = 10 * 1024 * 1024;

    private const int MostInProject = 200;

    /// <summary>What a photo (ph) shows clients of an apartment (a): its own first, then the building's.</summary>
    public const string Shows = "ph.project_id = f.project_id AND (cardinality(ph.apartment_ids) = 0 OR a.id = ANY (ph.apartment_ids))";

    public async Task<List<Photo>> ListAsync(Caller caller, Guid projectId, CancellationToken ct)
    {
        await projects.FindAsync(caller, projectId, ct);
        return await db.ListAsync("SELECT id, caption, apartment_ids FROM photos WHERE project_id = $1 ORDER BY position, created_at", r => new Photo(r.GetGuid(0), r.GetString(1), r.GetFieldValue<Guid[]>(2)), ct, projectId);
    }

    public async Task<Guid> AddAsync(Caller caller, Guid projectId, byte[] file, byte[] small, PhotoRequest request, CancellationToken ct)
    {
        await ForEditAsync(caller, projectId, ct);
        var type = TypeOf(file) ?? throw RefusedException.Invalid("Fotoja duhet të jetë JPG, PNG ose WebP.");
        if (file.Length > MaxBytes || small.Length > MaxBytes)
        {
            throw RefusedException.Invalid($"Fotoja është më e madhe se {MaxBytes / 1024 / 1024} MB.");
        }

        var apartments = await ApartmentsAsync(projectId, request.ApartmentIds, ct);
        var id = Guid.NewGuid();
        var added = await db.ExecuteAsync($"""
            INSERT INTO photos (id, project_id, apartment_ids, caption, type, file, small_type, small, position)
            SELECT $1, $2, $3, $4, $5, $6, $7, $8, COALESCE(max(position), 0) + 1 FROM photos WHERE project_id = $2 HAVING count(*) < {MostInProject}
            """, ct, id, projectId, apartments, Check.Optional(request.Caption, "përshkrimi", 200), type, file, TypeOf(small) ?? throw RefusedException.Invalid("Fotoja duhet të jetë JPG, PNG ose WebP."), small);
        return added == 1 ? id : throw RefusedException.Conflict($"Një projekt mban deri {MostInProject} foto.");
    }

    public async Task ChangeAsync(Caller caller, Guid projectId, Guid id, PhotoRequest request, CancellationToken ct)
    {
        await ForEditAsync(caller, projectId, ct);
        Found(await db.ExecuteAsync("UPDATE photos SET caption = $3, apartment_ids = $4 WHERE id = $1 AND project_id = $2", ct,
            id, projectId, Check.Optional(request.Caption, "përshkrimi", 200), await ApartmentsAsync(projectId, request.ApartmentIds, ct)));
    }

    /// <summary>Puts the photos in this order; the first of an apartment is its picture in the search.</summary>
    public async Task OrderAsync(Caller caller, Guid projectId, PhotoOrder order, CancellationToken ct)
    {
        await ForEditAsync(caller, projectId, ct);
        await db.ExecuteAsync("UPDATE photos p SET position = o.n FROM unnest($2::uuid[]) WITH ORDINALITY AS o (id, n) WHERE p.id = o.id AND p.project_id = $1", ct, projectId, order.Ids ?? []);
    }

    public async Task RemoveAsync(Caller caller, Guid projectId, Guid id, CancellationToken ct)
    {
        await ForEditAsync(caller, projectId, ct);
        Found(await db.ExecuteAsync("DELETE FROM photos WHERE id = $1 AND project_id = $2", ct, id, projectId));
    }

    /// <summary>The picture for the team, before anything is published.</summary>
    public async Task<(byte[] Bytes, string Type)> FileAsync(Caller caller, Guid projectId, Guid id, bool small, CancellationToken ct)
    {
        await projects.FindAsync(caller, projectId, ct);
        return await ReadAsync("ph.project_id = $2", small, ct, id, projectId);
    }

    /// <summary>The picture for anyone: only while its building is published, and not when all its apartments are sold or hidden.</summary>
    public Task<(byte[] Bytes, string Type)> PublicFileAsync(Guid id, bool small, CancellationToken ct) => ReadAsync("""
        EXISTS (SELECT 1 FROM projects p WHERE p.id = ph.project_id AND p.stage = 'published')
        AND (cardinality(ph.apartment_ids) = 0 OR EXISTS (SELECT 1 FROM apartments a WHERE a.id = ANY (ph.apartment_ids) AND a.status IN ('available', 'reserved')))
        """, small, ct, id);

    /// <summary>What clients see of an apartment.</summary>
    public Task<List<object>> OfApartmentAsync(Guid id, CancellationToken ct) => db.ListAsync($"""
        SELECT ph.id, ph.caption FROM photos ph, apartments a JOIN floors f ON f.id = a.floor_id WHERE a.id = $1 AND {Shows}
        ORDER BY cardinality(ph.apartment_ids) = 0, ph.position, ph.created_at
        """, Public, ct, id);

    /// <summary>What clients see of a building as a whole.</summary>
    public Task<List<object>> OfBuildingAsync(Guid projectId, CancellationToken ct) =>
        db.ListAsync("SELECT id, caption FROM photos WHERE project_id = $1 AND cardinality(apartment_ids) = 0 ORDER BY position, created_at", Public, ct, projectId);

    private static object Public(Npgsql.NpgsqlDataReader r) => new { Id = r.GetGuid(0), Caption = r.GetString(1) };

    private async Task<(byte[] Bytes, string Type)> ReadAsync(string where, bool small, CancellationToken ct, params object?[] args) =>
        await db.FirstAsync($"SELECT {(small ? "small, small_type" : "file, type")} FROM photos ph WHERE ph.id = $1 AND {where}", r => Tuple.Create(r.GetFieldValue<byte[]>(0), r.GetString(1)), ct, args) is { } found
            ? (found.Item1, found.Item2) : throw RefusedException.Missing("Fotoja");

    private async Task ForEditAsync(Caller caller, Guid projectId, CancellationToken ct)
    {
        await projects.FindAsync(caller, projectId, ct);
        if (!caller.Has(Can.Publish))
        {
            caller.Require(Can.ManageProjects);
        }
    }

    private async Task<Guid[]> ApartmentsAsync(Guid projectId, Guid[]? asked, CancellationToken ct)
    {
        var ids = (asked ?? []).Distinct().ToArray();
        return ids.Length == 0 || (await projects.ApartmentsAsync(projectId, ct)).Count(a => ids.Contains(a.Id)) == ids.Length ? ids : throw RefusedException.Missing("Banesa");
    }

    private static void Found(int changed)
    {
        if (changed == 0)
        {
            throw RefusedException.Missing("Fotoja");
        }
    }

    /// <summary>What the file is by its first bytes; its name and what the browser says of it are not trusted.</summary>
    private static string? TypeOf(ReadOnlySpan<byte> file) =>
        file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : file.Length > 8 && BinaryPrimitives.ReadUInt64BigEndian(file) == 0x89504E470D0A1A0A ? "image/png"
        : file.Length > 12 && file.StartsWith("RIFF"u8) && file[8..].StartsWith("WEBP"u8) ? "image/webp" : null;
}
