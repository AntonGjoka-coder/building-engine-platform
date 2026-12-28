using System.Net;
using System.Text.Json.Nodes;

namespace BuildingEngine.Companies.Tests;

public sealed class CompaniesTests(TestDatabase database) : IClassFixture<TestDatabase>, IDisposable
{
    private readonly FakeEngine engine = new();
    private Service? running;

    private Service Service => running ??= new Service(database, engine);

    public void Dispose()
    {
        running?.Dispose();
        engine.Dispose();
    }

    private static JsonArray List(JsonNode node, string name) => node[name]!.AsArray();

    [Theory]
    [InlineData("Antoni Commerce", "AntoniCommerce")]
    [InlineData("Çeliku & Ëndrra sh.p.k.", "CelikuEndrraShPK")]
    [InlineData("建築", "Kompania")]
    public void A_companys_link_is_its_name_in_plain_letters(string name, string slug) => Assert.Equal(slug, Accounts.Slug(name));

    [Fact]
    public async Task Companies_of_one_name_get_different_links_and_an_email_belongs_to_one_user()
    {
        var first = await Service.CompanyAsync("Dy Vëllezërit");
        var second = await Service.CompanyAsync("Dy Vellezerit");
        Assert.Equal("DyVellezerit", (await first.GetAsync("account/me"))["slug"]!.GetValue<string>());
        Assert.Equal("DyVellezerit2", (await second.GetAsync("account/me"))["slug"]!.GetValue<string>());

        var email = (await first.GetAsync("account/me"))["email"]!.GetValue<string>();
        var visitor = Service.Visitor();
        Assert.Equal(HttpStatusCode.Conflict, (await visitor.RefusedAsync(HttpMethod.Post, "account/register", new { company = "Tjetër", name = "X", email = email.ToUpperInvariant(), password = "fjalekalim-prove" })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.RefusedAsync(HttpMethod.Post, "account/sign-in", new { email, password = "gabim-gabim" })).Status);
        await visitor.PostAsync("account/sign-in", new { email, password = "fjalekalim-prove" });
        await visitor.PostAsync("account/sign-out", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.RefusedAsync(HttpMethod.Get, "account/me")).Status);
    }

    [Fact]
    public async Task A_floor_from_a_picture_sends_its_measure_and_says_in_albanian_why_one_is_refused()
    {
        var owner = await Service.CompanyAsync("Fotoja");
        var project = await owner.ProjectAsync();

        using var taken = await owner.PictureAsync(project, "areaM2", "89.992");
        Assert.True(taken.IsSuccessStatusCode);
        Assert.Contains("areaM2", engine.Uploads[^1], StringComparison.Ordinal);
        Assert.Contains("89.992", engine.Uploads[^1], StringComparison.Ordinal);

        engine.Refusal = "No walls were found in the picture.";
        using var refused = await owner.PictureAsync(project, "widthM", "11.9");
        Assert.False(refused.IsSuccessStatusCode);
        Assert.Contains("nuk u gjetën mure", JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("widthM", engine.Uploads[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_company_from_before_gets_the_new_fixtures_once_and_keeps_its_own_symbols()
    {
        var owner = await Service.CompanyAsync("E hershme");
        await using (var connection = new Npgsql.NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("DELETE FROM catalog WHERE match IN ('urinal', 'corner_shower'); UPDATE catalog SET symbol = 'PIS' WHERE match = 'toilet'", connection);
            await command.ExecuteNonQueryAsync();
        }

        var before = (await owner.GetAsync("catalog")).AsArray().Count;
        for (var start = 0; start < 2; start++)
        {
            using var again = new Service(database, engine);
            await again.Visitor().RefusedAsync(HttpMethod.Get, "account/me");
        }

        var items = (await owner.GetAsync("catalog")).AsArray();
        Assert.Equal(before + 2, items.Count);
        var urinal = Assert.Single(items, i => i!["match"]!.GetValue<string>() == "urinal")!;
        Assert.Equal(("Pisoar", "", null), (urinal["name"]!.GetValue<string>(), urinal["symbol"]!.GetValue<string>(), urinal["price"]?.GetValue<decimal?>()));
    }

    private static byte[] Model(string json)
    {
        var text = System.Text.Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) / 4 * 4));
        return [.. "glTF"u8, .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(20 + text.Length), .. BitConverter.GetBytes(text.Length), .. "JSON"u8, .. text];
    }

    [Fact]
    public async Task A_companys_own_object_is_counted_where_it_stands_and_shown_with_its_model()
    {
        var owner = await Service.CompanyAsync("Objektet");
        object Bar(double width) => new { category = "Mobilje", name = "Banak bari", symbol = "BAR", unit = "copë", price = 700, waste = 0, basis = "fixture", match = "kitchen_counter", norm = 1, active = true,
            shape = new { width, depth = 0.5, height = 1.1, elevation = 0, mount = "floor" } };
        await owner.RefusedAsync(HttpMethod.Post, "catalog", Bar(0));
        var bar = (await owner.PostAsync("catalog", Bar(1.8)))!["id"]!.GetValue<Guid>();

        // Only a whole GLB is taken, from someone who may change the catalog.
        var at = $"catalog/{bar}/model";
        foreach (var bad in new[] { "nothing"u8.ToArray(), Model("{}"), Model("""{"meshes":[{}],"images":[{"uri":"https://example.com/a.png"}]}"""), Model("""{"meshes":[{}],"extensionsRequired":["KHR_draco_mesh_compression"]}""") })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.UploadAsync(at, bad)).StatusCode);
        }

        var good = Model("""{"asset":{"version":"2.0"},"meshes":[{}]}""");
        Assert.True((await owner.UploadAsync(at, good)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await Service.CompanyAsync("Tjetër")).UploadAsync(at, good)).StatusCode);
        Assert.Equal(good, (await Service.Visitor().FileAsync($"public/objects/{bar}/model.glb")).Bytes);

        // One of the plan's fixtures is that object; the others of its type stay what they are.
        engine.Edit = plan => plan["model"]!["floors"]![0]!["fixtures"]!.AsArray().First(f => f!["type"]?.GetValue<string>() == "kitchen_counter" && f["roomId"] is not null)!["objectId"] = bar.ToString();
        var project = await owner.PublishedAsync();
        var seen = await owner.GetAsync($"projects/{project}");
        var line = Assert.Single(List(seen["cost"]!, "lines"), l => l!["name"]!.GetValue<string>() == "Banak bari")!;
        Assert.Equal(1, line["quantity"]!.GetValue<decimal>());
        Assert.Contains(List(seen["cost"]!, "lines"), l => l!["name"]!.GetValue<string>() == "Banak kuzhine");

        var found = 0;
        foreach (var home in List(seen, "apartments"))
        {
            foreach (var o in List(await Service.Visitor().GetAsync($"public/companies/objektet/apartments/{home!["id"]}"), "objects"))
            {
                found++;
                Assert.Equal("Banak bari", o!["name"]!.GetValue<string>());
                Assert.Equal(12, o["model"]!.GetValue<string>().Length);
            }
        }

        Assert.Equal(1, found);
        await owner.DeleteAsync(at);
        await owner.DeleteAsync($"catalog/{bar}");
        var standard = (await owner.GetAsync("catalog"))[0]!["id"];
        Assert.Equal(HttpStatusCode.NotFound, (await owner.RefusedAsync(HttpMethod.Delete, $"catalog/{standard}")).Status);
    }

    [Fact]
    public async Task An_option_is_paid_only_where_it_is_chosen_and_clients_see_those_offered()
    {
        var owner = await Service.CompanyAsync("Opsionet");
        await owner.PriceAllAsync();
        await owner.PostAsync("catalog/options", new { });
        await owner.PostAsync("catalog/options", new { });
        var items = (await owner.GetAsync("catalog")).AsArray();
        JsonNode Named(string name) => Assert.Single(items, i => i!["name"]!.GetValue<string>() == name)!;
        var (parquet, grey, kitchen, door) = (Named("Parket / laminat"), Named("Laminat gri"), Named("Kuzhinë lisi"), Named("Derë lisi"));
        Assert.Equal("floor_area", grey["basis"]!.GetValue<string>());
        Assert.Equal(parquet["id"]!.GetValue<Guid>(), grey["option"]!["of"]!.GetValue<Guid>());

        // An option takes the place of a standard item, not of another option, and has a colour that is one.
        async Task Set(JsonNode item, decimal? price, object option) =>
            await owner.PutAsync($"catalog/{item["id"]}", new { category = "Opsione", name = item["name"], unit = item["unit"], price, waste = 0, basis = "manual", norm = 1, active = true, option });
        var wrong = new { category = "Opsione", name = "X", unit = "m²", waste = 0, basis = "manual", norm = 1, active = true };
        await owner.RefusedAsync(HttpMethod.Post, "catalog", new { wrong.category, wrong.name, wrong.unit, wrong.basis, wrong.norm, wrong.active, option = new { of = grey["id"] } });
        await owner.RefusedAsync(HttpMethod.Post, "catalog", new { wrong.category, wrong.name, wrong.unit, wrong.basis, wrong.norm, wrong.active, option = new { of = parquet["id"], look = new { pattern = "wood", color = "red" } } });
        await Set(grey, 25, new { of = parquet["id"], look = new { pattern = "wood", color = "#a8a197" }, offered = true, extra = 6 });
        await Set(kitchen, 900, new { of = kitchen["option"]!["of"], look = kitchen["option"]!["look"] });
        await Set(door, 300, new { of = door["option"]!["of"], look = door["option"]!["look"] });

        double chosen = 0;
        engine.Edit = plan =>
        {
            var floor = plan["model"]!["floors"]![0]!;
            var room = floor["rooms"]!.AsArray().First(r => r!["type"]?.GetValue<string>() == "living_room")!;
            chosen = room["area"]!.GetValue<double>();
            plan["roomBuilds"] = new JsonArray(new JsonObject { ["roomId"] = room["id"]!.DeepClone(), ["floor"] = new JsonArray(), ["ceiling"] = new JsonArray(), ["floorOption"] = grey["id"]!.DeepClone() });
            floor["fixtures"]!.AsArray().First(f => f!["type"]?.GetValue<string>() == "kitchen_counter")!["objectId"] = kitchen["id"]!.DeepClone();
            plan["openings"]!["openings"]!.AsArray().First(o => o!["kind"]!.GetValue<string>() == "door")!["option"] = door["id"]!.DeepClone();
        };
        var project = await owner.PublishedAsync();
        var seen = await owner.GetAsync($"projects/{project}");
        decimal Measured(string name) => List(seen["cost"]!, "lines").Where(l => l!["name"]!.GetValue<string>() == name).Sum(l => l!["measured"]!.GetValue<decimal>());
        var doors = List(seen, "components").Count(c => c!["kind"]!.GetValue<string>() == "door");
        Assert.True(chosen > 5);
        Assert.Equal((decimal)Math.Round(chosen, 3), Measured("Laminat gri"));
        Assert.Equal((1m, 1m, doors - 1m), (Measured("Kuzhinë lisi"), Measured("Derë lisi"), Measured("Derë")));
        Assert.True(Measured("Parket / laminat") > 0);
        Assert.Contains(List(seen, "components"), c => c!["kind"]!.GetValue<string>() == "door" && c["detail"]!.GetValue<string>().EndsWith("Derë lisi", StringComparison.Ordinal));

        // A client is told of what is offered, with what it adds, and of what is already there.
        var home = await Service.Visitor().GetAsync($"public/companies/opsionet/apartments/{List(seen, "apartments")[0]!["id"]}");
        var offered = Assert.Single(List(home, "objects"), o => o!["offered"]!.GetValue<bool>())!;
        Assert.Equal(("Laminat gri", 6m, "#a8a197"), (offered["name"]!.GetValue<string>(), offered["extra"]!.GetValue<decimal>(), offered["look"]!["color"]!.GetValue<string>()));
        Assert.DoesNotContain("\"price\":25", home.ToJsonString(), StringComparison.Ordinal);

        // An option can be taken off the list, a standard item cannot.
        await owner.DeleteAsync($"catalog/{Named("Pllaka antracit")["id"]}");
    }

    [Fact]
    public async Task Clients_see_the_photos_of_what_is_for_sale()
    {
        static byte[] Jpeg(byte n) => [0xFF, 0xD8, 0xFF, 0xE0, n];
        var owner = await Service.CompanyAsync("Galeria");
        var visitor = Service.Visitor();
        var project = await owner.ProjectAsync();
        await owner.FloorAsync(project, 1);
        await owner.NameAllAsync(project);
        await owner.PriceAllAsync();
        var homes = List(await owner.GetAsync($"projects/{project}"), "apartments").Select(a => a!["id"]!.GetValue<Guid>()).ToList();
        async Task<Guid> Add(byte n, params Guid[] at)
        {
            using var answer = await owner.PhotoAsync($"projects/{project}", Jpeg(n), Jpeg((byte)(n + 100)), at);
            Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
            return JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["id"]!.GetValue<Guid>();
        }

        var building = await Add(1);
        var first = await Add(2, homes[0], homes[1]);
        var second = await Add(3, homes[0]);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PhotoAsync($"projects/{project}", "<svg/>"u8.ToArray(), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PhotoAsync($"projects/{project}", Jpeg(1), null, Guid.NewGuid())).StatusCode);

        // Only the team sees them before the building is published, and never another company.
        Assert.Equal(("image/jpeg", 102), await owner.FileAsync($"projects/{project}/photos/{first}/file?size=small") is var (type, bytes) ? (type, bytes[^1]) : default);
        await visitor.RefusedAsync(HttpMethod.Get, $"public/photos/{first}");
        var other = await Service.CompanyAsync("Fqinji");
        await other.RefusedAsync(HttpMethod.Get, $"projects/{project}/photos/{first}/file");
        await other.RefusedAsync(HttpMethod.Delete, $"projects/{project}/photos/{first}");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PhotoAsync($"projects/{project}", Jpeg(1), null)).StatusCode);

        foreach (var stage in new[] { "review", "costing", "pricing", "published" })
        {
            await owner.MoveAsync(project, stage);
        }

        await owner.PutAsync($"projects/{project}/photos/order", new { ids = new[] { second, first, building } });
        async Task<Guid[]> Seen(string path) => [.. List(await visitor.GetAsync($"public/companies/galeria/{path}"), "photos").Select(p => p!["id"]!.GetValue<Guid>())];
        Assert.Equal([second, first, building], await Seen($"apartments/{homes[0]}"));
        Assert.Equal([first, building], await Seen($"apartments/{homes[1]}"));
        Assert.Equal([building], await Seen($"apartments/{homes[2]}"));
        Assert.Equal([building], await Seen($"projects/{project}"));
        Assert.Equal(building, List(await visitor.GetAsync("public/companies/galeria"), "projects")[0]!["photo"]!.GetValue<Guid>());
        var listed = (await visitor.GetAsync("public/apartments")).AsArray().Where(a => homes.Contains(a!["id"]!.GetValue<Guid>())).ToDictionary(a => a!["id"]!.GetValue<Guid>(), a => (a!["photo"]?.GetValue<Guid>(), a["photos"]!.GetValue<int>()));
        Assert.Equal((second, 3), listed[homes[0]]);
        Assert.Equal((null, 1), listed[homes[2]]);
        Assert.Equal(3, (await visitor.FileAsync($"public/photos/{second}")).Bytes[^1]);

        // A sold home is somebody's: its own photos go, those of another with the same plan stay.
        await owner.PutAsync($"projects/{project}/apartments/{homes[0]}/sale", new { status = "sold", price = 1 });
        await visitor.RefusedAsync(HttpMethod.Get, $"public/photos/{second}");
        await visitor.FileAsync($"public/photos/{first}");
        await owner.PutAsync($"projects/{project}/photos/{first}", new { caption = "", apartmentIds = Array.Empty<Guid>() });
        Assert.Equal([first, building], await Seen($"projects/{project}"));
        await owner.DeleteAsync($"projects/{project}/photos/{first}");
        Assert.Equal([building], await Seen($"apartments/{homes[1]}"));
    }

    [Fact]
    public async Task A_client_reserves_an_apartment_and_the_company_confirms_it_once()
    {
        var owner = await Service.CompanyAsync("Rezervimi");
        var project = await owner.PublishedAsync();
        var home = List(await owner.GetAsync($"projects/{project}"), "apartments")[0]!["id"]!.GetValue<Guid>();
        var visitor = Service.Visitor();
        var ask = $"public/companies/rezervimi/apartments/{home}/requests";
        async Task<string> Want(string kind) => (await visitor.PostAsync(ask, new { name = "Arta", contact = "044 111 222", kind }))!["token"]!.GetValue<string>();
        await visitor.RefusedAsync(HttpMethod.Post, ask, new { name = "Arta", contact = "044 111 222", kind = "rent" });
        await visitor.RefusedAsync(HttpMethod.Post, ask, new { name = "Arta", contact = "044 111 222", kind = "question" });
        var (first, second) = (await Want("reserve"), await Want("buy"));

        // The words are written for the client; nothing is kept until the company says so.
        var asked = (await owner.GetAsync($"projects/{project}/requests")).AsArray();
        Guid Id(string kind) => asked.First(q => q!["kind"]!.GetValue<string>() == kind)!["id"]!.GetValue<Guid>();
        Assert.Equal("available", asked[0]!["apartmentStatus"]!.GetValue<string>());
        Assert.Contains("rezervoj", (await visitor.GetAsync($"public/requests/{first}"))["messages"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);

        var at = $"projects/{project}/requests";
        var other = await Service.CompanyAsync("Kureshtari");
        await other.RefusedAsync(HttpMethod.Post, $"{at}/{Id("reserve")}/reservation", new { yes = true });
        await owner.RefusedAsync(HttpMethod.Post, $"{at}/{Id("reserve")}/reservation", new { yes = true, until = "2001-01-01" });
        await owner.PostAsync($"{at}/{Id("reserve")}/reservation", new { yes = true, until = "2999-01-31", message = "Ejani të hënën." });
        var kept = List(await owner.GetAsync($"projects/{project}"), "apartments").Single(a => a!["id"]!.GetValue<Guid>() == home)!;
        Assert.Equal(("reserved", "Arta, 044 111 222", "2999-01-31"), (kept["status"]!.GetValue<string>(), kept["buyer"]!.GetValue<string>(), kept["reservedUntil"]!.GetValue<string>()));
        var told = (await visitor.GetAsync($"public/requests/{first}"))["request"]!;
        Assert.Equal(("accepted", "2999-01-31"), (told["status"]!.GetValue<string>(), told["until"]!.GetValue<string>()));

        // The second client can only be told no, and nobody new can reserve it.
        Assert.Equal(HttpStatusCode.Conflict, (await owner.RefusedAsync(HttpMethod.Post, $"{at}/{Id("buy")}/reservation", new { yes = true })).Status);
        await owner.PostAsync($"{at}/{Id("buy")}/reservation", new { yes = false, message = "Sapo u rezervua." });
        Assert.Equal("declined", (await visitor.GetAsync($"public/requests/{second}"))["request"]!["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await visitor.RefusedAsync(HttpMethod.Post, ask, new { name = "Beni", contact = "044 333 444", kind = "reserve" })).Status);
    }

    [Fact]
    public async Task A_person_sells_their_own_home_and_nothing_else()
    {
        async Task<User> Person(string name)
        {
            var user = Service.Visitor();
            await user.PostAsync("account/register", new { person = true, name, email = $"{name}@example.com", password = "fjalekalim1" });
            return user;
        }

        static object Home(string status = "available", int level = 3) => new { title = "Banesë me ballkon", location = "Prishtinë", description = "", price = 82000, area = 71.5, bedrooms = 2, bathrooms = 1, level, floors = 6, contact = "044 555 666", status };
        var (dona, other, visitor) = (await Person("dona"), await Person("genti"), Service.Visitor());
        Assert.True((await dona.GetAsync("account/me"))["person"]!.GetValue<bool>());
        await dona.RefusedAsync(HttpMethod.Post, "ads", Home(level: 9));
        var ad = (await dona.PostAsync("ads", Home()))!["id"]!.GetValue<Guid>();
        using var answer = await dona.PhotoAsync($"ads/{ad}", [0xFF, 0xD8, 0xFF, 1], null);
        var photo = JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["id"]!.GetValue<Guid>();

        // The search shows it without the telephone, its own page with it.
        var listed = (await visitor.GetAsync("public/ads")).AsArray().Single(a => a!["id"]!.GetValue<Guid>() == ad)!;
        Assert.Equal((photo, "dona", true), (listed["photo"]!.GetValue<Guid>(), listed["seller"]!.GetValue<string>(), listed["contact"] is null));
        Assert.Equal("044 555 666", (await visitor.GetAsync($"public/ads/{ad}"))["contact"]!.GetValue<string>());
        await visitor.FileAsync($"public/photos/{photo}");

        // Nobody else touches it; a person is no company, and a company posts no ads.
        await other.RefusedAsync(HttpMethod.Put, $"ads/{ad}", Home());
        await other.RefusedAsync(HttpMethod.Delete, $"ads/{ad}/photos/{photo}");
        await other.RefusedAsync(HttpMethod.Get, $"ads/{ad}/photos/{photo}");
        Assert.Equal(HttpStatusCode.Forbidden, (await dona.RefusedAsync(HttpMethod.Post, "projects", new { name = "Imja" })).Status);
        await visitor.RefusedAsync(HttpMethod.Get, $"public/companies/{(await dona.GetAsync("account/me"))["slug"]}");
        Assert.Equal(HttpStatusCode.Forbidden, (await (await Service.CompanyAsync("Shpallësi")).RefusedAsync(HttpMethod.Post, "ads", Home())).Status);

        await dona.PutAsync($"ads/{ad}", Home("sold"));
        Assert.Equal("", (await visitor.GetAsync($"public/ads/{ad}"))["contact"]!.GetValue<string>());
        await dona.PutAsync($"ads/{ad}", Home("hidden"));
        await visitor.RefusedAsync(HttpMethod.Get, $"public/ads/{ad}");
        await visitor.RefusedAsync(HttpMethod.Get, $"public/photos/{photo}");
        await dona.FileAsync($"ads/{ad}/photos/{photo}");
        await dona.DeleteAsync($"ads/{ad}");
        Assert.Empty((await dona.GetAsync("ads")).AsArray());
    }

    [Fact]
    public async Task One_company_reaches_nothing_of_another()
    {
        var owner = await Service.CompanyAsync("Pronarja");
        var project = await owner.ProjectAsync();
        var floor = await owner.FloorAsync(project, 1);
        var seen = await owner.GetAsync($"projects/{project}");
        var plan = List(seen, "floors")[0]!["planId"]!.GetValue<Guid>();
        var home = List(seen, "apartments")[0]!["id"]!.GetValue<Guid>();
        var item = (await owner.GetAsync("catalog"))[0]!;
        var member = await Service.InviteAsync(owner, "Arkitekt");
        var user = (await member.GetAsync("account/me"))["userId"]!.GetValue<Guid>();

        var other = await Service.CompanyAsync("Tjetra");
        var role = List(await other.GetAsync("team"), "roles")[1]!["id"]!.GetValue<Guid>();
        (HttpMethod, string, object?)[] calls =
        [
            (HttpMethod.Get, $"projects/{project}", null),
            (HttpMethod.Post, $"projects/{project}/stage", new { to = "review" }),
            (HttpMethod.Delete, $"projects/{project}/floors/{floor}", null),
            (HttpMethod.Put, $"projects/{project}/apartments/{home}/sale", new { status = "sold", price = 1 }),
            (HttpMethod.Get, $"projects/{project}/requests", null),
            (HttpMethod.Get, $"projects/{project}/cost.pdf", null),
            (HttpMethod.Get, $"projects/{project}/shopping.xlsx", null),
            (HttpMethod.Get, $"projects/{project}/packages", null),
            (HttpMethod.Put, $"projects/{project}/rates", new { overhead = 1, contingency = 1, vat = 18 }),
            (HttpMethod.Put, $"projects/{project}/place", new { lat = 42.6, lng = 21.1 }),
            (HttpMethod.Put, $"catalog/{item["id"]}", item),
            (HttpMethod.Put, $"team/users/{user}", new { roleId = role, active = true }),
            (HttpMethod.Post, $"team/users/{user}/invitation", new { }),
            (HttpMethod.Get, $"plans/{plan}", null),
            (HttpMethod.Get, $"plans/{plan}/project", null),
            (HttpMethod.Get, $"plans/{plan}/model.glb", null),
            (HttpMethod.Put, $"plans/{plan}/walls", new { walls = Array.Empty<object>() }),
        ];
        engine.Calls.Clear();
        foreach (var (method, path, body) in calls)
        {
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await other.RefusedAsync(method, path, body)).Status));
        }

        Assert.Empty(engine.Calls);
        Assert.Empty((await other.GetAsync("plans")).AsArray());
        Assert.Single((await owner.GetAsync("plans")).AsArray());

        // Nor can an own project take in another company's people or prices.
        var mine = await other.ProjectAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await other.RefusedAsync(HttpMethod.Post, "packages", new { name = "X", markup = 0, swaps = new[] { new { from = item["id"]!.GetValue<Guid>(), to = item["id"]!.GetValue<Guid>() } } })).Status);
        await other.RefusedAsync(HttpMethod.Put, $"projects/{mine}/members/{user}", new { task = "" });
        await other.RefusedAsync(HttpMethod.Post, $"projects/{mine}/extras", new { itemId = item["id"]!.GetValue<Guid>(), quantity = 1 });
        // And someone not signed in sees none of it.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Service.Visitor().RefusedAsync(HttpMethod.Get, $"plans/{plan}")).Status);
    }

    [Fact]
    public async Task Each_role_does_its_own_part_and_only_on_its_projects()
    {
        var owner = await Service.CompanyAsync("Rolet");
        var project = await owner.ProjectAsync();
        var architect = await Service.InviteAsync(owner, "Arkitekt");
        Assert.Equal(HttpStatusCode.NotFound, (await architect.RefusedAsync(HttpMethod.Get, $"projects/{project}")).Status);

        var id = (await architect.GetAsync("account/me"))["userId"]!.GetValue<Guid>();
        await owner.PutAsync($"projects/{project}/members/{id}", new { task = "Kontrollo planin" });
        Assert.Equal("Kontrollo planin", (await architect.GetAsync("projects"))[0]!["task"]!.GetValue<string>());
        await architect.FloorAsync(project, 1);
        await architect.NameAllAsync(project);
        await architect.MoveAsync(project, "review");
        Assert.Null((await architect.GetAsync($"projects/{project}"))["cost"]);

        foreach (var (method, path, body) in new (HttpMethod, string, object)[]
        {
            (HttpMethod.Post, $"projects/{project}/stage", new { to = "costing" }),
            (HttpMethod.Post, "projects", new { name = "X" }),
            (HttpMethod.Post, "catalog", new { category = "a", name = "b", unit = "c", basis = "manual", waste = 0, active = true }),
            (HttpMethod.Post, "team/roles", new { name = "Shef", permissions = new[] { "users.manage" } }),
            (HttpMethod.Post, $"projects/{project}/prices", new { perSquareMeter = 1000, floorPremiumPercent = 0 }),
        })
        {
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, (await architect.RefusedAsync(method, path, body)).Status));
        }

        // The owner takes the access back, and the open session ends with it.
        var role = List(await owner.GetAsync("team"), "users").First(u => u!["id"]!.GetValue<Guid>() == id)!["roleId"]!.GetValue<Guid>();
        await owner.PutAsync($"team/users/{id}", new { roleId = role, active = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await architect.RefusedAsync(HttpMethod.Get, "account/me")).Status);
    }

    [Fact]
    public async Task A_project_goes_from_plan_to_sale_and_a_client_gets_a_price_for_a_change()
    {
        var owner = await Service.CompanyAsync("Antoni Commerce");
        var project = await owner.ProjectAsync("Rezidenca Dielli");
        var at = $"projects/{project}";
        Assert.Contains("kat", (await owner.RefusedAsync(HttpMethod.Post, $"{at}/stage", new { to = "review" })).Why, StringComparison.Ordinal);
        var floor = await owner.FloorAsync(project, 1);
        Assert.Contains("\"BOJ\":\"water_heater\"", engine.Uploads[^1], StringComparison.Ordinal);
        await owner.PostAsync($"{at}/floors/{floor}/copies", new { name = "Kati 2", level = 2 });

        var read = await owner.GetAsync(at);
        Assert.Equal(["1A", "1B", "1C", "2A", "2B", "2C"], List(read, "apartments").Select(a => a!["code"]!.GetValue<string>()));
        Assert.InRange(List(read, "apartments")[0]!["area"]!.GetValue<double>(), 77, 78);
        Assert.Equal(6, List(read, "components").Count(c => c!["name"]!.GetValue<string>() == "Bojler"));
        // Walls are listed with the apartment they stand in, though the building's own run past several.
        Assert.Contains(List(read, "components"), c => c!["kind"]!.GetValue<string>() == "wall" && c["apartmentId"] is not null);

        await owner.NameAllAsync(project);
        await owner.MoveAsync(project, "review");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.RefusedAsync(HttpMethod.Put, $"plans/{List(read, "floors")[0]!["planId"]}/walls", new { walls = Array.Empty<object>() })).Status);
        await owner.MoveAsync(project, "plan");
        Assert.Equal("Kontrollo derën.", List(await owner.GetAsync(at), "events")[0]!["note"]!.GetValue<string>());
        await owner.MoveAsync(project, "review");
        await owner.MoveAsync(project, "costing");

        // Nothing is assumed: without prices and the engineer's norms the cost is not approved.
        Assert.Contains("Beton", (await owner.RefusedAsync(HttpMethod.Post, $"{at}/stage", new { to = "pricing" })).Why, StringComparison.Ordinal);
        await owner.PriceAllAsync();
        var cost = (await owner.GetAsync(at))["cost"]!;
        Assert.Empty(List(cost, "missing"));
        var boilers = List(cost, "lines").First(l => l!["name"]!.GetValue<string>() == "Bojler")!;
        Assert.Equal((6m, 60m), (boilers["quantity"]!.GetValue<decimal>(), boilers["total"]!.GetValue<decimal>()));
        var total = cost["total"]!.GetValue<decimal>();
        // Each apartment's share is in whole euros.
        Assert.Equal((double)cost["gross"]!.GetValue<decimal>(), List(cost, "apartments").Sum(a => a!["cost"]!.GetValue<double>()), 3.0);
        await owner.MoveAsync(project, "pricing");

        // What was approved stays, whatever happens to the prices afterwards.
        var item = (await owner.GetAsync("catalog"))[0]!.DeepClone();
        item["price"] = 9999;
        await owner.PutAsync($"catalog/{item["id"]}", item);
        Assert.Equal(total, (await owner.GetAsync(at))["cost"]!["total"]!.GetValue<decimal>());

        var visitor = Service.Visitor();
        Assert.Empty(List(await visitor.GetAsync("public/companies/antonicommerce"), "projects"));
        await owner.PostAsync($"{at}/prices", new { perSquareMeter = 1000, floorPremiumPercent = 10 });
        var homes = List(await owner.GetAsync(at), "apartments");
        Guid free = homes[1]!["id"]!.GetValue<Guid>(), sold = homes[0]!["id"]!.GetValue<Guid>(), hidden = homes[2]!["id"]!.GetValue<Guid>();
        Assert.True(homes[4]!["price"]!.GetValue<decimal>() > homes[1]!["price"]!.GetValue<decimal>());
        await owner.PutAsync($"{at}/apartments/{sold}/sale", new { status = "sold", price = 70000 });
        await owner.PutAsync($"{at}/apartments/{hidden}/sale", new { status = "hidden", price = 1 });
        await owner.MoveAsync(project, "published");

        var shop = "public/companies/AntoniCommerce";
        var building = await visitor.GetAsync($"{shop}/projects/{project}");
        Assert.Equal(5, List(building, "apartments").Count);
        var shown = List(building, "apartments").First(a => a!["id"]!.GetValue<Guid>() == sold)!;
        Assert.Equal("sold", shown["status"]!.GetValue<string>());
        Assert.Null(shown["price"]);
        Assert.DoesNotContain("cost", building.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.RefusedAsync(HttpMethod.Get, $"{shop}/apartments/{sold}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.RefusedAsync(HttpMethod.Get, $"{shop}/apartments/{hidden}")).Status);

        // The apartment ends where its rooms end, and only walls inside it may be changed.
        var home = await visitor.GetAsync($"{shop}/apartments/{free}");
        var walls = home["model"]!["floors"]![0]!["walls"]!.AsArray();
        var rooms = home["model"]!["floors"]![0]!["rooms"]!.AsArray();
        double Lowest(string end) => walls.Min(w => w![end]!["x"]!.GetValue<double>());
        Assert.True(Math.Min(Lowest("start"), Lowest("end")) > rooms.SelectMany(r => r!["outline"]!.AsArray()).Min(p => p!["x"]!.GetValue<double>()) - 0.4);
        var inner = List(home, "inner").Select(i => i!.GetValue<int>()).ToHashSet();
        Assert.InRange(inner.Count, 1, walls.Count - 1);

        await visitor.RefusedAsync(HttpMethod.Post, $"{shop}/apartments/{free}/requests", new { name = "Drita", contact = "044", message = "Sa?", layout = new { walls = "x" } });
        var kept = walls.Where(w => w!["id"]!.GetValue<int>() != inner.First()).Select(w => new { id = w!["id"]!.GetValue<int>(), start = w["start"], end = w["end"], thickness = w["thickness"], openings = Array.Empty<object>() });
        var token = (await visitor.PostAsync($"{shop}/apartments/{free}/requests", new { name = "Drita", contact = "044", message = "Sa kushton pa këtë mur?", layout = new { walls = kept } }))!["token"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Conflict, (await visitor.RefusedAsync(HttpMethod.Post, $"public/requests/{token}", new { decision = "accepted" })).Status);

        var request = (await owner.GetAsync($"{at}/requests"))[0]!;
        Assert.Equal(walls.Count - 1, request["layout"]!["walls"]!.AsArray().Count);
        Assert.Equal(walls.Count, request["before"]!["floors"]![0]!["walls"]!.AsArray().Count);
        await owner.PostAsync($"{at}/requests/{request["id"]}/answer", new { message = "Me suvatim.", price = 850 });
        Assert.Equal(850, (await visitor.GetAsync($"public/requests/{token}"))["request"]!["price"]!.GetValue<decimal>());
        await visitor.PostAsync($"public/requests/{token}", new { decision = "accepted" });
        Assert.Equal("accepted", (await owner.GetAsync($"{at}/requests"))[0]!["status"]!.GetValue<string>());
        await Service.Visitor().RefusedAsync(HttpMethod.Get, "public/requests/nuk-ekziston-ky-link");
    }

    [Fact]
    public async Task A_project_can_be_shown_without_cost_or_prices()
    {
        var owner = await Service.CompanyAsync("Vetëm Shikim");
        var project = await owner.ProjectAsync();
        await owner.FloorAsync(project, 0);
        await owner.NameAllAsync(project);
        await owner.MoveAsync(project, "review");
        await owner.MoveAsync(project, "costing");
        await owner.MoveAsync(project, "pricing", withoutCost: true);
        await owner.PostAsync($"projects/{project}/prices", new { perSquareMeter = 900, floorPremiumPercent = 0 });
        await owner.PutAsync($"projects/{project}", new { name = "Pamje", listing = "preview" });
        await owner.MoveAsync(project, "published");

        var building = await Service.Visitor().GetAsync($"public/companies/VetemShikim/projects/{project}");
        Assert.Equal("preview", building["project"]!["listing"]!.GetValue<string>());
        Assert.All(List(building, "apartments"), a => Assert.Null(a!["price"]));
    }

    [Fact]
    public async Task Apartments_and_names_stay_in_place_when_the_plans_rooms_are_numbered_again()
    {
        var owner = await Service.CompanyAsync("Rinumërimi");
        var project = await owner.ProjectAsync();
        await owner.FloorAsync(project, 1);
        var before = List(await owner.GetAsync($"projects/{project}"), "apartments").Select(a => (Code: a!["code"]!.GetValue<string>(), Area: a["area"]!.GetValue<double>())).ToList();

        // The architect saved a wall in the editor: the Platform numbers every room again.
        var plan = engine.Plans.Values.Single();
        foreach (var room in plan["model"]!["floors"]![0]!["rooms"]!.AsArray())
        {
            room!["id"] = 100 - room["id"]!.GetValue<int>();
        }

        plan["updatedAt"] = "2027-01-01T00:00:00Z";
        var after = List(await owner.GetAsync($"projects/{project}"), "apartments");
        Assert.Equal(before, after.Select(a => (a!["code"]!.GetValue<string>(), a["area"]!.GetValue<double>())));
        Assert.All(after, a => Assert.All(List(a!, "roomIds"), r => Assert.True(r!.GetValue<int>() > 50)));
    }

    [Fact]
    public async Task What_is_bought_is_whole_packs_from_its_supplier_and_the_rates_come_on_top()
    {
        var owner = await Service.CompanyAsync("Blerja");
        var project = await owner.ProjectAsync();
        await owner.FloorAsync(project, 1);
        await owner.NameAllAsync(project);
        await owner.PriceAllAsync();
        var item = (await owner.GetAsync("catalog")).AsArray().First(i => i!["name"]!.GetValue<string>() == "Bojler")!.DeepClone();
        (item["pack"], item["supplier"], item["waste"]) = (4, "Ndërtimtari Alba", 0);
        await owner.PutAsync($"catalog/{item["id"]}", item);
        await owner.MoveAsync(project, "review");
        await owner.MoveAsync(project, "costing");
        await owner.PutAsync($"projects/{project}/rates", new { overhead = 10, contingency = 5, vat = 18 });

        var cost = (await owner.GetAsync($"projects/{project}"))["cost"]!;
        var boilers = List(cost, "lines").First(l => l!["name"]!.GetValue<string>() == "Bojler")!;
        Assert.Equal((3m, 4m, 40m), (boilers["needed"]!.GetValue<decimal>(), boilers["quantity"]!.GetValue<decimal>(), boilers["total"]!.GetValue<decimal>()));
        decimal Of(string name) => cost[name]!.GetValue<decimal>();
        Assert.Equal((double)Of("total") * 1.15, (double)Of("net"), 0.02);
        Assert.Equal((double)Of("net") * 1.18, (double)Of("gross"), 0.02);
        Assert.Equal((double)Of("gross"), List(cost, "apartments").Sum(a => a!["cost"]!.GetValue<double>()), 3.0);

        Assert.True((await owner.FileAsync($"projects/{project}/cost.pdf")).Bytes.AsSpan().StartsWith("%PDF"u8));
        Assert.True((await owner.FileAsync($"projects/{project}/cost.xlsx")).Bytes.AsSpan().StartsWith("PK"u8));
        using var file = new MemoryStream((await owner.FileAsync($"projects/{project}/shopping.xlsx?supplier=Nd%C3%ABrtimtari%20Alba")).Bytes);
        using var book = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Open(file, false);
        var text = book.WorkbookPart!.WorksheetParts.Single().Worksheet!.InnerText;
        Assert.Contains("Bojler", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Beton", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_chooses_a_package_and_the_team_answers_each_change()
    {
        var owner = await Service.CompanyAsync("Paketat");
        var project = await owner.PublishedAsync();
        var catalog = (await owner.GetAsync("catalog")).AsArray();
        var from = catalog.First(i => i!["name"]!.GetValue<string>() == "Bojler")!;
        var better = from.DeepClone();
        (better["name"], better["price"], better["basis"], better["match"], better["symbol"]) = ("Bojler i madh", 110, "manual", "", "");
        var to = (await owner.PostAsync("catalog", better))!["id"]!.GetValue<Guid>();
        var concrete = catalog.First(i => i!["basis"]!.GetValue<string>().StartsWith("gross", StringComparison.Ordinal))!["id"]!.GetValue<Guid>();
        await owner.RefusedAsync(HttpMethod.Post, "packages", new { name = "X", markup = 0, swaps = new[] { new { from = concrete, to } } });
        await owner.PostAsync("packages", new { name = "Plus", description = "", markup = 20, swaps = new[] { new { from = from["id"]!.GetValue<Guid>(), to } } });

        var visitor = Service.Visitor();
        var found = List(new System.Text.Json.Nodes.JsonObject { ["all"] = await visitor.GetAsync("public/apartments") }, "all").Where(a => a!["slug"]!.GetValue<string>() == "Paketat").ToList();
        Assert.Equal(3, found.Count);
        Assert.All(found, a => Assert.True(a!["area"]!.GetValue<double>() > 20));
        await owner.PutAsync($"projects/{project}/place", new { lat = 42.6, lng = 21.1 });
        var id = found[0]!["id"]!.GetValue<Guid>();
        await owner.PutAsync($"projects/{project}/apartments/{id}/sale", new { status = "reserved", price = 70000, buyer = "Arta Fetahu", reservedUntil = "2027-02-01" });
        var home = await visitor.GetAsync($"public/companies/Paketat/apartments/{id}");
        Assert.DoesNotContain("Fetahu", home.ToJsonString(), StringComparison.Ordinal);
        var plus = List(home, "packages")[0]!;
        // One boiler, 100 more, with the markup; the item's own waste of nothing.
        Assert.Equal(120m, plus["price"]!.GetValue<decimal>());
        Assert.Equal("application/pdf", (await visitor.FileAsync($"public/companies/Paketat/apartments/{id}/sheet.pdf?page=/Paketat")).Type);

        var walls = home["model"]!["floors"]![0]!["walls"]!.AsArray().Select(w => new { id = w!["id"]!.GetValue<int>(), start = w["start"], end = w["end"], thickness = w["thickness"], openings = Array.Empty<object>() });
        object Layout(string floor) => new { walls, windows = Array.Empty<int>(), rooms = new[] { new { id = 1, floor, paint = "sage" } }, furniture = new[] { new { type = "sofa", x = 1.5, y = 2.5, rotation = 90 } }, fixtures = new[] { new { id = 1, x = 1.5, y = 2.5, rotation = 90, gone = false } } };
        var ask = $"public/companies/Paketat/apartments/{id}/requests";
        await visitor.RefusedAsync(HttpMethod.Post, ask, new { name = "Arta", contact = "044", message = "A bëhet kështu?", layout = Layout(new string('x', 41)) });
        var token = (await visitor.PostAsync(ask, new { name = "Arta", contact = "044", message = "A bëhet kështu?", layout = Layout("dark"), packageId = plus["id"]!.GetValue<Guid>() }))!["token"]!.GetValue<string>();
        Assert.Equal(1, (await owner.GetAsync("requests/waiting")).GetValue<int>());
        var request = (await owner.GetAsync("requests"))[0]!;
        Assert.Equal(("Plus", 120m), (request["package"]!["name"]!.GetValue<string>(), request["package"]!["price"]!.GetValue<decimal>()));

        var answer = $"projects/{project}/requests/{request["id"]}/answer";
        object Reply(string floor, decimal? price) => new { message = "", days = 4, answers = new object[] { new { key = "w1", text = "Hiqet muri", verdict = "yes", price = 500 }, new { key = "f1", text = "Dysheme e re", verdict = floor, price }, new { key = "p1", text = "Bojë", verdict = "no" } } };
        await owner.RefusedAsync(HttpMethod.Post, answer, Reply("yes", null));
        await owner.PostAsync(answer, Reply("ask", null));
        Assert.Null((await visitor.GetAsync($"public/requests/{token}"))["request"]!["price"]);
        await visitor.RefusedAsync(HttpMethod.Post, $"public/requests/{token}", new { decision = "accepted" });
        await owner.PostAsync(answer, Reply("yes", 250));
        var seen = (await visitor.GetAsync($"public/requests/{token}"))["request"]!;
        Assert.Equal((750m, 4, 3), (seen["price"]!.GetValue<decimal>(), seen["days"]!.GetValue<int>(), List(seen, "answers").Count));
        await visitor.PostAsync($"public/requests/{token}", new { decision = "accepted" });
    }
}
