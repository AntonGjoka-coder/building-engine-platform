using System.Text.Json;
using Npgsql;

namespace BuildingEngine.Companies;

/// <summary>
/// Something the company buys or pays for. <paramref name="Basis"/> says what of the building it is counted from and
/// <paramref name="Match"/> which of those; <paramref name="Norm"/> is how much of its unit goes on one of them (28 kg
/// of rebar on a m²), null until someone gives it. <paramref name="Symbol"/> is the code the plans draw it with.
/// It is bought in whole packs of <paramref name="Pack"/> units; <paramref name="Work"/> is done, not bought.
/// </summary>
public sealed record Item(Guid Id, string Category, string Name, string Symbol, string Unit, decimal? Price, decimal Waste, string Basis, string Match, decimal? Norm, bool Active, string Supplier, decimal? Pack, bool Work, Shape? Shape = null, string? Model = null, Choice? Option = null)
{
    /// <summary>Whether a plan that names an item by <paramref name="id"/> means this one.</summary>
    public bool Is(string? id) => id is not null && Guid.TryParse(id, out var g) && g == Id;
}

/// <summary>
/// What makes an item an object of the company's own, to put on plans: its size in metres, how high its bottom is and
/// what it is fixed to. It is drawn, on the plan and in 3D, as the fixture type it matches, unless it has a 3D model of
/// its own (<see cref="Item.Model"/>, the version of the file), turned by quarters of a circle until its front is at the front.
/// </summary>
public sealed record Shape(double Width, double Depth, double Height, double Elevation, string Mount, int Turn = 0);

/// <summary>How a surface or a front looks in 3D: its pattern (plain, wood, tile or stone) and its colour, #rrggbb.</summary>
public sealed record Look(string Pattern, string Color)
{
    public static readonly string[] Patterns = ["plain", "wood", "tile", "stone"];
}

/// <summary>
/// What makes an item one to choose. <paramref name="Of"/> is the standard item it stands in for where it is chosen (a
/// laminate for the floor's own), and it is then counted from the same; null for an object of the company's own, which
/// stands in for whatever of its type is there. When <paramref name="Offered"/>, clients may choose it, for
/// <paramref name="Extra"/> more per unit than the standard, or for a price to ask when that is null.
/// </summary>
public sealed record Choice(Guid? Of = null, Look? Look = null, bool Offered = false, decimal? Extra = null);

public sealed record ItemRequest(string? Category, string? Name, string? Symbol, string? Unit, decimal? Price, decimal Waste, string? Basis, string? Match, decimal? Norm, bool Active, string? Supplier = null, decimal? Pack = null, bool Work = false, Shape? Shape = null, Choice? Option = null);

/// <summary>What an item's quantity is counted from.</summary>
public static class Basis
{
    public const string Fixture = "fixture";
    public const string Door = "door";
    public const string Window = "window";
    public const string WindowArea = "window_area";
    public const string WallArea = "wall_area";
    public const string WallVolume = "wall_volume";
    public const string WallFinish = "wall_finish";
    public const string FloorArea = "floor_area";
    public const string CeilingArea = "ceiling_area";
    public const string GrossArea = "gross_area";
    public const string LayerArea = "layer_area";
    public const string LayerVolume = "layer_volume";

    /// <summary>Only what someone enters by hand.</summary>
    public const string Manual = "manual";

    public static readonly string[] All =
        [Fixture, Door, Window, WindowArea, WallArea, WallVolume, WallFinish, FloorArea, CeilingArea, GrossArea, LayerArea, LayerVolume, Manual];
}

/// <summary>The company's price list. Its symbols teach the reading which drawing is which item.</summary>
public sealed class Catalog(Db db)
{
    private const string Columns = "id, category, name, symbol, unit, price, waste, basis, match, norm, active, supplier, pack, work, shape, (SELECT version FROM catalog_models m WHERE m.item_id = catalog.id), option";

    /// <summary>What can have options: finishes, doors, windows and fixtures. The rest is the building's.</summary>
    private static readonly string[] Optional = [Basis.Fixture, Basis.Door, Basis.Window, Basis.WindowArea, Basis.WallFinish, Basis.FloorArea];

    public Task<List<Item>> ItemsAsync(Guid companyId, CancellationToken ct) =>
        db.ListAsync($"SELECT {Columns} FROM catalog WHERE company_id = $1 ORDER BY position, name", Read, ct, companyId);

    public async Task<Item> SaveAsync(Caller caller, Guid? id, ItemRequest request, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        var basis = Basis.All.Contains(request.Basis) ? request.Basis! : throw RefusedException.Invalid("Zgjidhni nga çka llogaritet sasia.");
        if (request.Waste is < 0 or > 100 || request.Norm is <= 0 or > 1_000_000)
        {
            throw RefusedException.Invalid("Humbja është 0 deri 100 %, norma më e madhe se 0.");
        }

        if (request.Pack is <= 0 or > 1_000_000)
        {
            throw RefusedException.Invalid("Paketimi është më i madh se 0, ose i zbrazët kur blihet me masë.");
        }

        if (request.Shape is { } s && (basis != Basis.Fixture || s.Width is not (>= 0.02 and <= 20) || s.Depth is not (>= 0.02 and <= 20) || s.Height is not (>= 0.01 and <= 10) || s.Elevation is not (>= 0 and <= 10)
            || s.Turn is not (0 or 90 or 180 or 270) || s.Mount is not ("floor" or "wall" or "ceiling")))
        {
            throw RefusedException.Invalid("Masat e objektit janë nga 2 cm deri 20 m, lartësia deri 10 m.");
        }

        var match = request.Match;
        if (request.Option is { } option)
        {
            if ((option.Of is null && request.Shape is null) || option.Extra is < -1_000_000 or > 1_000_000
                || (option.Look is { } look && (!Look.Patterns.Contains(look.Pattern) || look.Color is not { Length: 7 } color || color[0] != '#' || !color.Skip(1).All(char.IsAsciiHexDigit))))
            {
                throw RefusedException.Invalid("Zgjidhni për çka është opsioni, dhe si duket.");
            }

            if (option.Of is { } of)
            {
                var standard = (await ItemsAsync(caller.CompanyId, ct)).Find(i => i.Id == of && i.Id != id && i.Option?.Of is null && i.Shape is null && Optional.Contains(i.Basis));
                if (standard is null || request.Shape is not null)
                {
                    throw RefusedException.Invalid("Opsioni zëvendëson një element standard: dysheme, mure, dyer, dritare ose pajisje.");
                }

                (basis, match) = (standard.Basis, standard.Match);
            }
        }

        var item = new Item(id ?? Guid.NewGuid(), Check.Text(request.Category, "kategoria", 60), Check.Text(request.Name, "emri i elementit"), Check.Optional(request.Symbol, "simboli", 20),
            Check.Text(request.Unit, "njësia", 12), Check.Price(request.Price), request.Waste, basis, Check.Optional(match, "përputhja", 80), request.Norm, request.Active,
            Check.Optional(request.Supplier, "furnitori", 100), request.Work ? null : request.Pack, request.Work, request.Shape, Option: request.Option);
        object?[] values = [item.Id, caller.CompanyId, item.Category, item.Name, item.Symbol, item.Unit, item.Price, item.Waste, item.Basis, item.Match, item.Norm, item.Active, item.Supplier, item.Pack, item.Work, item.Shape is { } shape ? new Jsonb(JsonSerializer.Serialize(shape, JsonSerializerOptions.Web)) : null, item.Option is { } o ? new Jsonb(JsonSerializer.Serialize(o, JsonSerializerOptions.Web)) : null];
        try
        {
            var changed = await db.ExecuteAsync(id is null
                ? "INSERT INTO catalog (id, company_id, category, name, symbol, unit, price, waste, basis, match, norm, active, supplier, pack, work, shape, option) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17)"
                : "UPDATE catalog SET category = $3, name = $4, symbol = $5, unit = $6, price = $7, waste = $8, basis = $9, match = $10, norm = $11, active = $12, supplier = $13, pack = $14, work = $15, shape = $16, option = $17 WHERE id = $1 AND company_id = $2", ct, values);
            return changed == 0 ? throw RefusedException.Missing("Elementi") : item;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw RefusedException.Conflict($"Simbolin {item.Symbol} e ka një element tjetër.");
        }
    }

    /// <summary>Takes an object of the company's own, or an option, off the list. Where it stands on plans, what it looks like stays.</summary>
    public async Task RemoveAsync(Caller caller, Guid id, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        if (await db.ExecuteAsync("DELETE FROM catalog WHERE id = $1 AND company_id = $2 AND (shape IS NOT NULL OR option->>'of' IS NOT NULL)", ct, id, caller.CompanyId) == 0)
        {
            throw RefusedException.Missing("Objekti");
        }
    }

    /// <summary>The 3D model an object is shown with, in place of the one made from its type; null takes it away.</summary>
    public async Task SetModelAsync(Caller caller, Guid id, byte[]? glb, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        if ((await db.ListAsync("SELECT 1 FROM catalog WHERE id = $1 AND company_id = $2 AND shape IS NOT NULL", r => r.GetInt32(0), ct, id, caller.CompanyId)).Count == 0)
        {
            throw RefusedException.Missing("Objekti");
        }

        if (glb is null)
        {
            await db.ExecuteAsync("DELETE FROM catalog_models WHERE item_id = $1", ct, id);
            return;
        }

        if (Glb.Problem(glb) is { } problem)
        {
            throw RefusedException.Invalid(problem);
        }

        var version = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(glb))[..12];
        await db.ExecuteAsync("INSERT INTO catalog_models (item_id, version, glb) VALUES ($1, $2, $3) ON CONFLICT (item_id) DO UPDATE SET version = $2, glb = $3", ct, id, version, glb);
    }

    public async Task<byte[]> ModelAsync(Guid id, CancellationToken ct) =>
        (await db.ListAsync("SELECT glb FROM catalog_models WHERE item_id = $1", r => r.GetFieldValue<byte[]>(0), ct, id)).FirstOrDefault() ?? throw RefusedException.Missing("Modeli");

    public async Task<Dictionary<string, Guid>> LessonsAsync(Guid companyId, CancellationToken ct) =>
        (await db.ListAsync("SELECT key, item_id FROM symbol_lessons WHERE company_id = $1", r => (Key: r.GetString(0), Item: r.GetGuid(1)), ct, companyId)).ToDictionary(l => l.Key, l => l.Item);

    /// <summary>What a drawing was named: every later plan of this company with the same code or the same drawing gets the same item.</summary>
    public async Task LearnAsync(Guid companyId, Fixture fixture, Guid itemId, CancellationToken ct)
    {
        foreach (var key in Keys(fixture))
        {
            await db.ExecuteAsync("INSERT INTO symbol_lessons (company_id, key, item_id) VALUES ($1, $2, $3) ON CONFLICT (company_id, key) DO UPDATE SET item_id = $3", ct, companyId, key, itemId);
        }
    }

    /// <summary>How a drawing is known again: by the code written on it, else by its lines.</summary>
    public static IEnumerable<string> Keys(Fixture fixture)
    {
        if (!string.IsNullOrWhiteSpace(fixture.Label))
        {
            yield return "code:" + fixture.Label.Trim().ToUpperInvariant();
        }

        if (!string.IsNullOrWhiteSpace(fixture.Signature))
        {
            yield return "drawing:" + fixture.Signature;
        }
    }

    private static Item Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.Number(5), r.GetDecimal(6), r.GetString(7), r.GetString(8), r.Number(9), r.GetBoolean(10), r.GetString(11), r.Number(12), r.GetBoolean(13), r.Json<Shape>(14), r.Text(15), r.Json<Choice>(16));

    /// <summary>
    /// The list a company starts with: names, symbols and what each is counted from. No prices, and no norms for
    /// concrete and rebar: those come from the company and its structural engineer. Household appliances are known but
    /// not counted until the company says it supplies them.
    /// </summary>
    private static readonly (string Category, string Name, string Symbol, string Unit, string Basis, string Match, decimal? Norm, bool Active)[] Items =
    [
        ("Konstruksioni", "Beton për pllaka, shtylla e trarë", "", "m³", Basis.GrossArea, "", null, true),
        ("Konstruksioni", "Shufra metalike (armaturë)", "", "kg", Basis.GrossArea, "", null, true),
        ("Konstruksioni", "Kallëpe (punë dhe material)", "", "m²", Basis.GrossArea, "", null, true),
        ("Muret", "Blloka për mure", "", "m³", Basis.WallVolume, "", 1, true),
        ("Muret", "Punë muratori", "", "m²", Basis.WallArea, "", 1, true),
        ("Muret", "Suvatim", "", "m²", Basis.WallFinish, "", 1, true),
        ("Përfundimet", "Ngjyrosje e mureve", "", "m²", Basis.WallFinish, "dry", 1, true),
        ("Përfundimet", "Pllaka muri në banjo", "", "m²", Basis.WallFinish, "wet", 1, true),
        ("Përfundimet", "Estrih", "", "m²", Basis.FloorArea, "", 1, true),
        ("Përfundimet", "Parket / laminat", "", "m²", Basis.FloorArea, "dry", 1, true),
        ("Përfundimet", "Pllaka dyshemeje në banjo", "", "m²", Basis.FloorArea, "wet", 1, true),
        ("Përfundimet", "Ngjyrosje e tavanit", "", "m²", Basis.CeilingArea, "", 1, true),
        ("Dyer dhe dritare", "Derë", "", "copë", Basis.Door, "", 1, true),
        ("Dyer dhe dritare", "Dritare (me montim)", "", "m²", Basis.WindowArea, "", 1, true),
        ("Sanitare", "WC (tualet)", "WC", "copë", Basis.Fixture, "toilet", 1, true),
        ("Sanitare", "Lavaman", "LAV", "copë", Basis.Fixture, "washbasin", 1, true),
        ("Sanitare", "Dush", "DUSH", "copë", Basis.Fixture, "shower", 1, true),
        ("Sanitare", "Vaskë", "VASK", "copë", Basis.Fixture, "bathtub", 1, true),
        ("Sanitare", "Bide", "BIDE", "copë", Basis.Fixture, "bidet", 1, true),
        ("Sanitare", "Pisoar", "PIS", "copë", Basis.Fixture, "urinal", 1, true),
        ("Sanitare", "Lavaman dopio", "LAV2", "copë", Basis.Fixture, "double_washbasin", 1, true),
        ("Sanitare", "Dush këndor", "", "copë", Basis.Fixture, "corner_shower", 1, true),
        ("Sanitare", "Vaskë këndore", "", "copë", Basis.Fixture, "corner_bathtub", 1, true),
        ("Sanitare", "Dollap banjoje", "", "copë", Basis.Fixture, "bathroom_cabinet", 1, true),
        ("Sanitare", "Sifon dyshemeje", "SIFON", "copë", Basis.Fixture, "floor_drain", 1, true),
        ("Sanitare", "Bojler", "BOJ", "copë", Basis.Fixture, "water_heater", 1, true),
        ("Kuzhina", "Banak kuzhine", "BK", "copë", Basis.Fixture, "kitchen_counter", 1, true),
        ("Kuzhina", "Lavapjatë", "LP", "copë", Basis.Fixture, "kitchen_sink", 1, true),
        ("Kuzhina", "Ishull kuzhine", "ISHULL", "copë", Basis.Fixture, "kitchen_island", 1, true),
        ("Kuzhina", "Dollap i varur kuzhine", "", "copë", Basis.Fixture, "wall_cabinet", 1, true),
        ("Kuzhina", "Dollap i lartë kuzhine", "", "copë", Basis.Fixture, "tall_cabinet", 1, true),
        ("Elektrike", "Pikë ndriçimi", "", "copë", Basis.Fixture, "light", 1, true),
        ("Elektrike", "Prizë", "", "copë", Basis.Fixture, "socket", 1, true),
        ("Elektrike", "Çelës drite", "", "copë", Basis.Fixture, "switch", 1, true),
        ("Elektrike", "Pikë ndriçimi në mur", "", "copë", Basis.Fixture, "wall_light", 1, true),
        ("Elektrike", "Prizë dyshe", "", "copë", Basis.Fixture, "double_socket", 1, true),
        ("Elektrike", "Çelës dysh", "", "copë", Basis.Fixture, "double_switch", 1, true),
        ("Elektrike", "Prizë TV", "TV", "copë", Basis.Fixture, "tv_socket", 1, true),
        ("Elektrike", "Prizë interneti", "NET", "copë", Basis.Fixture, "network_socket", 1, true),
        ("Elektrike", "Interfon", "INTERF", "copë", Basis.Fixture, "intercom", 1, true),
        ("Elektrike", "Detektor tymi", "", "copë", Basis.Fixture, "smoke_detector", 1, true),
        ("Elektrike", "Kuadër elektrik", "KE", "copë", Basis.Fixture, "electrical_panel", 1, true),
        ("Ngrohja", "Radiator", "RAD", "copë", Basis.Fixture, "radiator", 1, true),
        ("Ngrohja", "Radiator peshqirësh", "", "copë", Basis.Fixture, "towel_radiator", 1, true),
        ("Ngrohja", "Kolektor ngrohjeje", "KOLEKT", "copë", Basis.Fixture, "heating_manifold", 1, true),
        ("Ngrohja", "Termostat", "TERM", "copë", Basis.Fixture, "thermostat", 1, true),
        ("Ngrohja", "Oxhak", "OXHAK", "copë", Basis.Fixture, "fireplace", 1, true),
        ("Ngrohja", "Kondicioner", "AC", "copë", Basis.Fixture, "air_conditioner", 1, true),
        ("Ngrohja", "Kaldajë", "KAL", "copë", Basis.Fixture, "boiler", 1, true),
        ("Pajisje shtëpiake", "Sobë / pianurë", "", "copë", Basis.Fixture, "stove", 1, false),
        ("Pajisje shtëpiake", "Furrë", "", "copë", Basis.Fixture, "oven", 1, false),
        ("Pajisje shtëpiake", "Frigorifer", "FRIGO", "copë", Basis.Fixture, "fridge", 1, false),
        ("Pajisje shtëpiake", "Pjatalarëse", "PL", "copë", Basis.Fixture, "dishwasher", 1, false),
        ("Pajisje shtëpiake", "Aspirator", "ASP", "copë", Basis.Fixture, "hood", 1, false),
        ("Pajisje shtëpiake", "Lavatriçe", "LR", "copë", Basis.Fixture, "washing_machine", 1, false),
        ("Ngrohja", "Ventilim", "VENT", "copë", Basis.Fixture, "ventilation", 1, true),
        ("Pajisje shtëpiake", "Tharëse rrobash", "THAR", "copë", Basis.Fixture, "dryer", 1, false),
        ("Pajisje shtëpiake", "Mikrovalë", "MIKRO", "copë", Basis.Fixture, "microwave", 1, false),
        ("Të tjera", "Ashensor", "", "copë", Basis.Manual, "", 1, true),
        ("Të tjera", "Gërmim dhe themele", "", "m³", Basis.Manual, "", 1, true),
    ];

    internal static IEnumerable<(string Sql, object?[] Args)> Seed(Guid companyId) =>
        Items.Select((i, n) => ("INSERT INTO catalog (id, company_id, category, name, symbol, unit, basis, match, norm, active, position, work) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)",
            new object?[] { Guid.NewGuid(), companyId, i.Category, i.Name, i.Symbol, i.Unit, i.Basis, i.Match, i.Norm, i.Active, n, i.Name.StartsWith("Punë", StringComparison.Ordinal) || i.Name.StartsWith("Kallëpe", StringComparison.Ordinal) || i.Name.StartsWith("Gërmim", StringComparison.Ordinal) }));

    /// <summary>
    /// Gives companies that registered earlier the fixtures the plans learned since: one they have no item for would
    /// stand in the cost as not in the catalog. No price, and no symbol where the company already uses it.
    /// </summary>
    public async Task UpgradeAsync(CancellationToken ct)
    {
        foreach (var (i, n) in Items.Select((i, n) => (i, n)).Where(x => x.i.Basis == Basis.Fixture))
        {
            await db.ExecuteAsync("""
                INSERT INTO catalog (id, company_id, category, name, symbol, unit, basis, match, norm, active, position)
                SELECT gen_random_uuid(), c.id, $1, $2, CASE WHEN EXISTS (SELECT FROM catalog s WHERE s.company_id = c.id AND lower(s.symbol) = lower($3)) THEN '' ELSE $3 END, $4, $5, $6, $7, $8, $9
                FROM companies c WHERE NOT c.person AND NOT EXISTS (SELECT FROM catalog o WHERE o.company_id = c.id AND o.basis = $5 AND o.match = $6)
                """, ct, i.Category, i.Name, i.Symbol, i.Unit, i.Basis, i.Match, i.Norm, i.Active, n);
        }
    }

    /// <summary>Options most companies have some of, by the standard item they stand in for. The company prices them, and says which it offers.</summary>
    private static readonly (string Basis, string Match, string Name, string Pattern, string Color)[] Options =
    [
        (Basis.FloorArea, "dry", "Laminat lisi natyral", "wood", "#c9a06c"),
        (Basis.FloorArea, "dry", "Laminat gri", "wood", "#a8a197"),
        (Basis.FloorArea, "dry", "Parket lisi i errët", "wood", "#72543f"),
        (Basis.FloorArea, "dry", "Pllaka gri 60 × 60", "tile", "#b7b9b8"),
        (Basis.FloorArea, "wet", "Pllaka të bardha", "tile", "#eceeed"),
        (Basis.FloorArea, "wet", "Pllaka antracit", "tile", "#565b5f"),
        (Basis.FloorArea, "wet", "Pllaka si mermer", "stone", "#e6e3de"),
        (Basis.WallFinish, "dry", "Ngjyrë rëre", "plain", "#e0c5a2"),
        (Basis.WallFinish, "dry", "Ngjyrë e gjelbër", "plain", "#b9c9b1"),
        (Basis.WallFinish, "dry", "Ngjyrë e kaltër", "plain", "#a6bbd0"),
        (Basis.WallFinish, "wet", "Pllaka muri gri", "tile", "#c3c7c8"),
        (Basis.WallFinish, "wet", "Pllaka muri si mermer", "stone", "#e9e6e1"),
        (Basis.Door, "", "Derë e bardhë", "plain", "#f3f1ec"),
        (Basis.Door, "", "Derë lisi", "wood", "#b98a5a"),
        (Basis.Door, "", "Derë antracit", "plain", "#454a4f"),
        (Basis.WindowArea, "", "Dritare antracit", "plain", "#3f454a"),
        (Basis.WindowArea, "", "Dritare me dekor lisi", "wood", "#a87a4c"),
        (Basis.Fixture, "kitchen_counter", "Kuzhinë e bardhë", "plain", "#f5f4f0"),
        (Basis.Fixture, "kitchen_counter", "Kuzhinë lisi", "wood", "#c19a6b"),
        (Basis.Fixture, "kitchen_counter", "Kuzhinë antracit", "plain", "#41464b"),
        (Basis.Fixture, "kitchen_counter", "Kuzhinë gjelbër ulliri", "plain", "#7c8769"),
    ];

    /// <summary>Puts the usual options on the list, each once, without prices and not yet offered to clients.</summary>
    public async Task UsualOptionsAsync(Caller caller, CancellationToken ct)
    {
        caller.Require(Can.EditCatalog);
        var items = await ItemsAsync(caller.CompanyId, ct);
        foreach (var o in Options.Where(o => !items.Exists(i => i.Name.Equals(o.Name, StringComparison.OrdinalIgnoreCase))))
        {
            if (items.Where(i => i.Basis == o.Basis && i.Match == o.Match && i.Shape is null && i.Option?.Of is null).OrderByDescending(i => i.Active).FirstOrDefault() is { } standard)
            {
                await SaveAsync(caller, null, new ItemRequest(standard.Category, o.Name, "", standard.Unit, null, standard.Waste, standard.Basis, standard.Match, standard.Norm, true, Pack: standard.Pack, Work: standard.Work,
                    Option: new Choice(standard.Id, new Look(o.Pattern, o.Color))), ct);
            }
        }
    }
}
