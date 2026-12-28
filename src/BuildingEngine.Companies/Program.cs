using System.Text.Json;
using System.Threading.RateLimiting;
using BuildingEngine;
using BuildingEngine.Companies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Companies") ?? throw new InvalidOperationException("ConnectionStrings:Companies is required.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Db>();
builder.Services.AddScoped<Accounts>();
builder.Services.AddScoped<Catalog>();
builder.Services.AddScoped<Projects>();
builder.Services.AddScoped<Packages>();
builder.Services.AddScoped<Ads>();
builder.Services.AddScoped<Photos>();
builder.Services.AddScoped<Storefront>();
builder.Services.AddHttpClient<PlatformClient>(c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Services:PlatformUrl"] ?? "http://localhost:5100/");
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<BuildingClient>(c => c.BaseAddress = new Uri(builder.Configuration["Services:BuildingUrl"] ?? "http://localhost:5107/"));
builder.Services.AddProblemDetails();

// Behind the web server's proxy the client's address is in X-Forwarded-For; only the last hop is believed.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});
const string SignIn = "sign-in", Ask = "ask";
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    void PerAddress(string name, string setting) => o.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue(setting, 10), Window = TimeSpan.FromMinutes(1) }));
    PerAddress(SignIn, "RateLimits:SignInPerMinute");
    PerAddress(Ask, "RateLimits:PublicPostsPerMinute");
});
var maxUpload = builder.Configuration.GetValue("Uploads:MaxBytes", 100L * 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUpload);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxUpload + (1024 * 1024));

var app = builder.Build();
await DatabaseStart.RunAsync(() => app.Services.GetRequiredService<Db>().MigrateAsync(CancellationToken.None), app.Logger);
await new Catalog(app.Services.GetRequiredService<Db>()).UpgradeAsync(CancellationToken.None);

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (RefusedException e) when (!context.Response.HasStarted)
    {
        await Results.Problem(e.Message, statusCode: e.Status).ExecuteAsync(context);
    }
});
app.UseRateLimiter();
app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "companies" }));

const string CallerKey = "caller", Pdf = "application/pdf", Excel = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
var api = app.MapGroup("/api/v1");

// ---- For anyone ----
var account = api.MapGroup("/account");
account.MapPost("/register", async (RegisterRequest request, Accounts accounts, HttpContext context, CancellationToken ct) => Started(context, await accounts.RegisterAsync(request, ct))).RequireRateLimiting(SignIn);
account.MapPost("/sign-in", async (SignInRequest request, Accounts accounts, HttpContext context, CancellationToken ct) => Started(context, await accounts.SignInAsync(request, ct))).RequireRateLimiting(SignIn);
account.MapGet("/invitations/{token}", (string token, Accounts accounts, CancellationToken ct) => accounts.InvitationAsync(token, ct)).RequireRateLimiting(SignIn);
account.MapPost("/invitations/{token}", async (string token, AcceptRequest request, Accounts accounts, HttpContext context, CancellationToken ct) => Started(context, await accounts.AcceptAsync(token, request, ct))).RequireRateLimiting(SignIn);
account.MapPost("/sign-out", async (Accounts accounts, HttpContext context, CancellationToken ct) =>
{
    if (context.Request.Cookies[Accounts.Cookie] is { } token)
    {
        await accounts.SignOutAsync(token, ct);
    }

    context.Response.Cookies.Delete(Accounts.Cookie);
    return Results.NoContent();
});

var open = api.MapGroup("/public");
open.MapGet("/apartments", (Storefront store, CancellationToken ct) => store.SearchAsync(ct));
open.MapGet("/ads", (Ads ads, CancellationToken ct) => ads.SearchAsync(ct));
open.MapGet("/ads/{id:guid}", (Guid id, Ads ads, CancellationToken ct) => ads.OneAsync(id, ct));
open.MapGet("/companies/{slug}", (string slug, Storefront store, CancellationToken ct) => store.CompanyAsync(slug, ct));
open.MapGet("/companies/{slug}/projects/{id:guid}", (string slug, Guid id, Storefront store, CancellationToken ct) => store.ProjectAsync(slug, id, ct));
open.MapGet("/companies/{slug}/apartments/{id:guid}", (string slug, Guid id, Storefront store, CancellationToken ct) => store.ApartmentAsync(slug, id, ct));
open.MapGet("/companies/{slug}/apartments/{id:guid}/model.glb", async (string slug, Guid id, Storefront store, CancellationToken ct) => Results.File(await store.GlbAsync(slug, id, ct), "model/gltf-binary"));
open.MapGet("/companies/{slug}/apartments/{id:guid}/sheet.pdf", async (string slug, Guid id, string? page, HttpContext c, Storefront store, CancellationToken ct) =>
    Results.File(await store.SheetAsync(slug, id, $"{c.Request.Scheme}://{c.Request.Host}{(page is { Length: < 200 } && page.StartsWith('/') ? page : "")}", ct), Pdf, "banesa.pdf"));
open.MapPost("/companies/{slug}/apartments/{id:guid}/requests", async (string slug, Guid id, ClientRequest request, Storefront store, CancellationToken ct) =>
    Results.Ok(new { token = await store.AskAsync(slug, id, request, ct) })).RequireRateLimiting(Ask);
// A company's own object in 3D. Its address changes with the file, so it may be kept for good.
open.MapGet("/objects/{id:guid}/model.glb", async (Guid id, HttpContext c, Catalog catalog, CancellationToken ct) =>
{
    var glb = await catalog.ModelAsync(id, ct);
    c.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    return Results.File(glb, "model/gltf-binary");
});
open.MapGet("/photos/{id:guid}", async (Guid id, string? size, HttpContext c, Photos photos, CancellationToken ct) => Picture(c, await photos.PublicFileAsync(id, size == "small", ct), "public"));
open.MapGet("/requests/{token}", (string token, Storefront store, CancellationToken ct) => store.FollowAsync(token, ct));
open.MapPost("/requests/{token}", async (string token, ClientReply reply, Storefront store, CancellationToken ct) =>
{
    await store.ClientReplyAsync(token, reply, ct);
    return Results.NoContent();
}).RequireRateLimiting(Ask);

// ---- For the signed in ----
var team = api.MapGroup("").AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    var caller = http.Request.Cookies[Accounts.Cookie] is { } token ? await http.RequestServices.GetRequiredService<Accounts>().CallerAsync(token, http.RequestAborted) : null;
    if (caller is null)
    {
        return Results.Problem("Hyni në llogari.", statusCode: StatusCodes.Status401Unauthorized);
    }

    http.Items[CallerKey] = caller;
    return await next(context);
});
team.MapGet("/account/me", (HttpContext c) => Me(c));
team.MapGet("/team", (HttpContext c, Accounts accounts, CancellationToken ct) => accounts.TeamAsync(Me(c), ct));
team.MapPost("/team/users", async (InviteRequest r, HttpContext c, Accounts accounts, CancellationToken ct) => new { token = await accounts.InviteAsync(Me(c), r, ct) });
team.MapPost("/team/users/{id:guid}/invitation", async (Guid id, HttpContext c, Accounts accounts, CancellationToken ct) => new { token = await accounts.RenewInviteAsync(Me(c), id, ct) });
team.MapPut("/team/users/{id:guid}", (Guid id, UserRequest r, HttpContext c, Accounts accounts, CancellationToken ct) => Done(accounts.ChangeUserAsync(Me(c), id, r, ct)));
team.MapPost("/team/roles", (RoleRequest r, HttpContext c, Accounts accounts, CancellationToken ct) => Done(accounts.SaveRoleAsync(Me(c), null, r, ct)));
team.MapPut("/team/roles/{id:guid}", (Guid id, RoleRequest r, HttpContext c, Accounts accounts, CancellationToken ct) => Done(accounts.SaveRoleAsync(Me(c), id, r, ct)));

// ---- Homes people sell themselves ----
var own = team.MapGroup("/ads");
own.MapGet("", (HttpContext c, Ads ads, CancellationToken ct) => ads.MineAsync(Me(c), ct));
own.MapPost("", async (AdRequest r, HttpContext c, Ads ads, CancellationToken ct) => new { id = await ads.SaveAsync(Me(c), null, r, ct) });
own.MapPut("/{id:guid}", (Guid id, AdRequest r, HttpContext c, Ads ads, CancellationToken ct) => Done(ads.SaveAsync(Me(c), id, r, ct)));
own.MapDelete("/{id:guid}", (Guid id, HttpContext c, Ads ads, CancellationToken ct) => Done(ads.RemoveAsync(Me(c), id, ct)));
own.MapPost("/{id:guid}/photos", async (Guid id, IFormFile file, IFormFile? small, HttpContext c, Ads ads, CancellationToken ct) =>
{
    var bytes = await BytesAsync(file, Photos.MaxBytes, "Skedari i fotos", ct);
    return new { id = await ads.AddPhotoAsync(Me(c), id, bytes, small is null ? bytes : await BytesAsync(small, Photos.MaxBytes, "Skedari i fotos", ct), ct) };
}).DisableAntiforgery();
own.MapGet("/{id:guid}/photos/{photoId:guid}", async (Guid id, Guid photoId, HttpContext c, Ads ads, CancellationToken ct) => Picture(c, await ads.PhotoAsync(Me(c), id, photoId, ct), "private"));
own.MapPost("/{id:guid}/photos/{photoId:guid}/first", (Guid id, Guid photoId, HttpContext c, Ads ads, CancellationToken ct) => Done(ads.FirstPhotoAsync(Me(c), id, photoId, ct)));
own.MapDelete("/{id:guid}/photos/{photoId:guid}", (Guid id, Guid photoId, HttpContext c, Ads ads, CancellationToken ct) => Done(ads.RemovePhotoAsync(Me(c), id, photoId, ct)));

team.MapGet("/catalog", (HttpContext c, Catalog catalog, CancellationToken ct) => catalog.ItemsAsync(Me(c).CompanyId, ct));
team.MapPost("/catalog", (ItemRequest r, HttpContext c, Catalog catalog, CancellationToken ct) => catalog.SaveAsync(Me(c), null, r, ct));
team.MapPost("/catalog/options", (HttpContext c, Catalog catalog, CancellationToken ct) => Done(catalog.UsualOptionsAsync(Me(c), ct)));
team.MapDelete("/catalog/{id:guid}", (Guid id, HttpContext c, Catalog catalog, CancellationToken ct) => Done(catalog.RemoveAsync(Me(c), id, ct)));
team.MapPut("/catalog/{id:guid}/model", async (Guid id, IFormFile file, HttpContext c, Catalog catalog, CancellationToken ct) =>
{
    var glb = await BytesAsync(file, Glb.MaxBytes, "Modeli", ct);
    return await Done(catalog.SetModelAsync(Me(c), id, glb, ct));
}).DisableAntiforgery();
team.MapDelete("/catalog/{id:guid}/model", (Guid id, HttpContext c, Catalog catalog, CancellationToken ct) => Done(catalog.SetModelAsync(Me(c), id, null, ct)));
team.MapPut("/catalog/{id:guid}", (Guid id, ItemRequest r, HttpContext c, Catalog catalog, CancellationToken ct) => catalog.SaveAsync(Me(c), id, r, ct));

team.MapGet("/packages", (HttpContext c, Packages packages, CancellationToken ct) => packages.ListAsync(Me(c).CompanyId, ct));
team.MapPost("/packages", (PackageRequest r, HttpContext c, Packages packages, CancellationToken ct) => Done(packages.SaveAsync(Me(c), null, r, ct)));
team.MapPut("/packages/{id:guid}", (Guid id, PackageRequest r, HttpContext c, Packages packages, CancellationToken ct) => Done(packages.SaveAsync(Me(c), id, r, ct)));
team.MapDelete("/packages/{id:guid}", (Guid id, HttpContext c, Packages packages, CancellationToken ct) => Done(packages.RemoveAsync(Me(c), id, ct)));
team.MapGet("/requests/waiting", (HttpContext c, Storefront store, CancellationToken ct) => store.WaitingAsync(Me(c), ct));
team.MapGet("/requests", (HttpContext c, Storefront store, CancellationToken ct) => store.RequestsAsync(Me(c), null, ct));

team.MapGet("/projects", (HttpContext c, Projects projects, CancellationToken ct) => projects.ListAsync(Me(c), ct));
team.MapPost("/projects", async (ProjectRequest r, HttpContext c, Projects projects, CancellationToken ct) => new { id = await projects.CreateAsync(Me(c), r, ct) });
var one = team.MapGroup("/projects/{id:guid}");
one.MapGet("", (Guid id, HttpContext c, Projects projects, CancellationToken ct) => projects.GetAsync(Me(c), id, ct));
one.MapPut("", (Guid id, ProjectRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.ChangeAsync(Me(c), id, r, ct)));
one.MapPost("/stage", (Guid id, StageRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.MoveAsync(Me(c), id, r, ct)));
one.MapPut("/members/{userId:guid}", (Guid id, Guid userId, MemberRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.SetMemberAsync(Me(c), id, userId, r, ct)));
one.MapDelete("/members/{userId:guid}", (Guid id, Guid userId, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.RemoveMemberAsync(Me(c), id, userId, ct)));
one.MapPost("/floors", async (Guid id, IFormFile file, [FromForm] string? name, [FromForm] int level, [FromForm] string? scale, [FromForm] int? page, [FromForm] double? areaM2, [FromForm] double? widthM, HttpContext c, Projects projects, CancellationToken ct) =>
    new { id = await projects.AddFloorAsync(Me(c), id, file, name, level, scale, page ?? 1, areaM2, widthM, ct) }).DisableAntiforgery();
one.MapPost("/floors/{floorId:guid}/copies", (Guid id, Guid floorId, FloorRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.CopyFloorAsync(Me(c), id, floorId, r, ct)));
one.MapPut("/floors/{floorId:guid}", (Guid id, Guid floorId, FloorRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.ChangeFloorAsync(Me(c), id, floorId, r, ct)));
one.MapDelete("/floors/{floorId:guid}", (Guid id, Guid floorId, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.RemoveFloorAsync(Me(c), id, floorId, ct)));
one.MapPut("/floors/{floorId:guid}/fixtures/{fixtureId:int}", (Guid id, Guid floorId, int fixtureId, FixtureItemRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.NameFixtureAsync(Me(c), id, floorId, fixtureId, r, ct)));
one.MapPost("/floors/{floorId:guid}/apartments", (Guid id, Guid floorId, ApartmentRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.SaveApartmentAsync(Me(c), id, floorId, null, r, ct)));
one.MapPut("/floors/{floorId:guid}/apartments/{apartmentId:guid}", (Guid id, Guid floorId, Guid apartmentId, ApartmentRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.SaveApartmentAsync(Me(c), id, floorId, apartmentId, r, ct)));
one.MapDelete("/apartments/{apartmentId:guid}", (Guid id, Guid apartmentId, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.RemoveApartmentAsync(Me(c), id, apartmentId, ct)));
one.MapPut("/apartments/{apartmentId:guid}/sale", (Guid id, Guid apartmentId, SaleRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.SetSaleAsync(Me(c), id, apartmentId, r, ct)));
one.MapPost("/prices", (Guid id, PriceByAreaRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.PriceByAreaAsync(Me(c), id, r, ct)));
one.MapPost("/extras", (Guid id, ExtraRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.AddExtraAsync(Me(c), id, r, ct)));
one.MapDelete("/extras/{extraId:guid}", (Guid id, Guid extraId, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.RemoveExtraAsync(Me(c), id, extraId, ct)));
one.MapPut("/place", (Guid id, PlaceRequest r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.PlaceAsync(Me(c), id, r, ct)));
one.MapPut("/rates", (Guid id, Rates r, HttpContext c, Projects projects, CancellationToken ct) => Done(projects.SetRatesAsync(Me(c), id, r, ct)));
one.MapGet("/packages", (Guid id, HttpContext c, Packages packages, CancellationToken ct) => packages.PricesAsync(Me(c), id, ct));
one.MapGet("/cost.pdf", async (Guid id, HttpContext c, Projects projects, CancellationToken ct) =>
    await projects.CostOfAsync(Me(c), id, ct) is var (project, cost) ? Results.File(Files.CostPdf(Me(c).CompanyName, project, cost), Pdf, "kostoja.pdf") : null);
one.MapGet("/cost.xlsx", async (Guid id, HttpContext c, Projects projects, CancellationToken ct) =>
    await projects.CostOfAsync(Me(c), id, ct) is var (project, cost) ? Results.File(Files.CostExcel(project, cost), Excel, "kostoja.xlsx") : null);
one.MapGet("/shopping.xlsx", async (Guid id, string? supplier, HttpContext c, Projects projects, CancellationToken ct) =>
    Results.File(Files.ShoppingExcel((await projects.CostOfAsync(Me(c), id, ct)).Cost, supplier), Excel, "blerja.xlsx"));
one.MapGet("/photos", (Guid id, HttpContext c, Photos photos, CancellationToken ct) => photos.ListAsync(Me(c), id, ct));
one.MapPost("/photos", async (Guid id, IFormFile file, IFormFile? small, [FromForm] string? caption, [FromForm] Guid[]? apartmentIds, HttpContext c, Photos photos, CancellationToken ct) =>
{
    var bytes = await BytesAsync(file, Photos.MaxBytes, "Skedari i fotos", ct);
    return new { id = await photos.AddAsync(Me(c), id, bytes, small is null ? bytes : await BytesAsync(small, Photos.MaxBytes, "Skedari i fotos", ct), new PhotoRequest(caption, apartmentIds), ct) };
}).DisableAntiforgery();
one.MapPut("/photos/order", (Guid id, PhotoOrder r, HttpContext c, Photos photos, CancellationToken ct) => Done(photos.OrderAsync(Me(c), id, r, ct)));
one.MapPut("/photos/{photoId:guid}", (Guid id, Guid photoId, PhotoRequest r, HttpContext c, Photos photos, CancellationToken ct) => Done(photos.ChangeAsync(Me(c), id, photoId, r, ct)));
one.MapDelete("/photos/{photoId:guid}", (Guid id, Guid photoId, HttpContext c, Photos photos, CancellationToken ct) => Done(photos.RemoveAsync(Me(c), id, photoId, ct)));
one.MapGet("/photos/{photoId:guid}/file", async (Guid id, Guid photoId, string? size, HttpContext c, Photos photos, CancellationToken ct) => Picture(c, await photos.FileAsync(Me(c), id, photoId, size == "small", ct), "private"));
one.MapGet("/requests", (Guid id, HttpContext c, Storefront store, CancellationToken ct) => store.RequestsAsync(Me(c), id, ct));
one.MapPost("/requests/{requestId:guid}/reservation", (Guid id, Guid requestId, ReservationReply r, HttpContext c, Storefront store, CancellationToken ct) => Done(store.ReserveAsync(Me(c), id, requestId, r, ct)));
one.MapPost("/requests/{requestId:guid}/answer", (Guid id, Guid requestId, TeamReply r, HttpContext c, Storefront store, CancellationToken ct) => Done(store.AnswerAsync(Me(c), id, requestId, r, ct)));

// ---- The editor's calls to the Platform, each checked against the caller's projects ----
team.MapGet("/plans", async (HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) => Own(await platform.GetAsync("api/v1/plans", ct), "id", await projects.PlanIdsAsync(Me(c), ct)));
team.MapGet("/plans/{planId:guid}/project", (Guid planId, HttpContext c, Projects projects, CancellationToken ct) => projects.OfPlanAsync(Me(c), planId, ct));
team.MapGet("/plans/{planId:guid}/{**rest}", async (Guid planId, string? rest, HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) =>
{
    await projects.OfPlanAsync(Me(c), planId, ct);
    if (rest is not (null or "" or "model.glb"))
    {
        throw RefusedException.Missing("Faqja");
    }

    await platform.ForwardAsync(c, $"api/v1/plans/{planId}{(rest is "model.glb" ? "/model.glb" : "")}", ct);
});
team.MapPut("/plans/{planId:guid}/{what}", (Guid planId, string what, HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) =>
    what is "scale" or "walls" or "fixtures" or "room-builds" ? EditAsync(planId, what, c, projects, platform, ct) : throw RefusedException.Missing("Faqja"));
team.MapPut("/plans/{planId:guid}/rooms/{roomId:int}/type", (Guid planId, int roomId, HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) =>
    EditAsync(planId, $"rooms/{roomId}/type", c, projects, platform, ct));
team.MapGet("/fixture-types", (PlatformClient platform, CancellationToken ct) => platform.GetAsync("api/v1/fixture-types", ct));
// The Platform learns from every company's corrections; each company sees only its own.
team.MapGet("/lessons", async (HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) => Own(await platform.GetAsync("api/v1/lessons", ct), "planId", await projects.PlanIdsAsync(Me(c), ct)));
team.MapGet("/fixture-lessons", async (HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) => Own(await platform.GetAsync("api/v1/fixture-lessons", ct), "planId", await projects.PlanIdsAsync(Me(c), ct)));
team.MapGet("/wall-lessons", async (HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct) =>
{
    var lessons = await platform.GetAsync("api/v1/wall-lessons", ct);
    var own = await projects.PlanIdsAsync(Me(c), ct);
    return new { walls = Own(lessons.GetProperty("walls"), "planId", own), openings = Own(lessons.GetProperty("openings"), "planId", own) };
});

app.Run();

static Caller Me(HttpContext context) => (Caller)context.Items[CallerKey]!;

static async Task<IResult> Done(Task work)
{
    await work;
    return Results.NoContent();
}

static async Task<byte[]> BytesAsync(IFormFile file, int most, string what, CancellationToken ct)
{
    if (file.Length > most)
    {
        throw RefusedException.Invalid($"{what} është më i madh se {most / 1024 / 1024} MB.");
    }

    using var memory = new MemoryStream();
    await file.CopyToAsync(memory, ct);
    return memory.ToArray();
}

// A picture never changes under its address, but it goes when the building is taken off the page: kept for a day at most.
static IResult Picture(HttpContext c, (byte[] Bytes, string Type) picture, string kept)
{
    c.Response.Headers.CacheControl = $"{kept}, max-age=86400";
    c.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(picture.Bytes, picture.Type);
}

static async Task EditAsync(Guid planId, string what, HttpContext c, Projects projects, PlatformClient platform, CancellationToken ct)
{
    Me(c).Require(Can.EditPlans);
    Projects.RequireOpen(await projects.OfPlanAsync(Me(c), planId, ct));
    await platform.ForwardAsync(c, $"api/v1/plans/{planId}/{what}", ct);
}

static List<JsonElement> Own(JsonElement list, string idName, HashSet<Guid> plans) =>
    [.. list.EnumerateArray().Where(e => e.TryGetProperty(idName, out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var plan) && plans.Contains(plan))];

static IResult Started(HttpContext context, string token)
{
    // Lax: another site's form cannot send it with a POST.
    context.Response.Cookies.Append(Accounts.Cookie, token, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, MaxAge = TimeSpan.FromDays(14), Path = "/",
    });
    return Results.NoContent();
}

/// <summary>Entry point, visible to the test projects' WebApplicationFactory.</summary>
public partial class Program;

namespace BuildingEngine.Companies
{
    /// <summary>Names this service's assembly for tests that host several services at once (every service has a Program).</summary>
    public sealed class CompaniesService;
}
