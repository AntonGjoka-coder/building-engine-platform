using BuildingEngine;
using BuildingEngine.Platform.Jobs;
using BuildingEngine.Platform.Plans;
using BuildingEngine.Platform.Steps;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Platform")
    ?? throw new InvalidOperationException("ConnectionStrings:Platform is required.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddOptions<JobOptions>().Bind(builder.Configuration.GetSection("Jobs"));
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<JobOptions>>().Value);
builder.Services.AddOptions<ServiceOptions>().Bind(builder.Configuration.GetSection("Services"));
builder.Services.AddScoped<PlanJobStore>();
builder.Services.AddScoped<LessonStore>();
builder.Services.AddScoped<FixtureLessonStore>();
builder.Services.AddScoped<WallLessonStore>();
builder.Services.AddSingleton<PlanJobWorker>();
if (builder.Configuration.GetValue("Jobs:RunWorker", true))
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PlanJobWorker>());
}

builder.Services.AddHttpClient<DocumentsClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.DocumentsUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<WallsClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.WallsUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});

builder.Services.AddHttpClient<OpeningsClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.OpeningsUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<RoomsClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.RoomsUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<ScaleClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.ScaleUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<RoomTypesClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.RoomTypesUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<FixturesClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.FixturesUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<HeightsClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.HeightsUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient<BuildingClient>((sp, c) =>
{
    c.BaseAddress = sp.GetRequiredService<IOptions<ServiceOptions>>().Value.BuildingUrl;
    c.Timeout = TimeSpan.FromMinutes(5);
});

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
var maxUpload = builder.Configuration.GetValue("Uploads:MaxBytes", 100L * 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUpload);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxUpload + (1024 * 1024));

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var store = scope.ServiceProvider.GetRequiredService<PlanJobStore>();
    await DatabaseStart.RunAsync(() => store.MigrateAsync(CancellationToken.None), app.Logger);
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapOpenApi();
app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "platform" }));

var plans = app.MapGroup("/api/v1/plans");

// Upload a plan and queue its reading (scale, walls, openings, rooms). The scale is optional: without it the page's own is used. A picture
// (JPEG or PNG) needs its total area or its width instead, and is drawn at a scale of its own.
plans.MapPost("/", async (IFormFile file, [Microsoft.AspNetCore.Mvc.FromForm] string? scale, [Microsoft.AspNetCore.Mvc.FromForm] int? page,
    [Microsoft.AspNetCore.Mvc.FromForm] string? symbols,
    [Microsoft.AspNetCore.Mvc.FromForm] double? areaM2, [Microsoft.AspNetCore.Mvc.FromForm] double? widthM,
    DocumentsClient documents, PlanJobStore jobs, CancellationToken ct) =>
{
    Scale? given = null;
    if (!string.IsNullOrWhiteSpace(scale))
    {
        if (!Scale.TryParse(scale, out var s))
        {
            return Results.Problem("scale must be written as 1:N, for example 1:100.", statusCode: StatusCodes.Status400BadRequest);
        }

        given = s;
    }

    // The codes the uploader draws things with, as {"BOJ": "water_heater"}.
    Dictionary<string, string>? codes = null;
    if (!string.IsNullOrWhiteSpace(symbols))
    {
        try
        {
            codes = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(symbols);
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.Problem("symbols must be a JSON object of fixture types by code.", statusCode: StatusCodes.Status400BadRequest);
        }
    }

    UploadedDocument document;
    try
    {
        await using var content = file.OpenReadStream();
        document = await documents.UploadAsync(content, file.FileName, ct, areaM2, widthM);
    }
    catch (StepFailedException e) when (e.Permanent)
    {
        return Results.Problem(e.Message, statusCode: StatusCodes.Status422UnprocessableEntity, title: "Document rejected");
    }
    catch (Exception e) when (e is StepFailedException or HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
    {
        // The Documents service is down or failed: nothing was queued, the upload can be sent again.
        return Results.Problem($"The plan could not be stored: {e.Message}", statusCode: StatusCodes.Status503ServiceUnavailable, title: "Documents service unavailable");
    }

    if (document.ScaleRatio is { } ratio && Scale.TryParse($"1:{ratio}", out var drawnAt))
    {
        given = drawnAt;
    }

    var pageNumber = page ?? 1;
    if (pageNumber < 1 || pageNumber > document.PageCount)
    {
        return Results.Problem($"The document has {document.PageCount} page(s); page {pageNumber} does not exist.", statusCode: StatusCodes.Status400BadRequest);
    }

    // The name it was uploaded with now: Documents keeps one copy of a file, under the name it first came with.
    var fileName = Path.GetFileName(file.FileName) is { Length: > 0 } name ? name : document.FileName;
    var job = await jobs.EnqueueAsync(document.Id, fileName, pageNumber, given?.Denominator, given?.MetersPerPoint, ct, codes);
    return Results.Accepted($"/api/v1/plans/{job.Id}", PlanResponse.From(job));
}).DisableAntiforgery();

// The architect gives the scale the page did not show, or corrects the one used: the plan is read again with it.
plans.MapPut("/{id:guid}/scale", async (Guid id, SetScaleRequest request, PlanJobStore jobs, CancellationToken ct) =>
{
    if (!Scale.TryParse(request.Scale, out var s))
    {
        return Results.Problem("scale must be written as 1:N, for example 1:100.", statusCode: StatusCodes.Status400BadRequest);
    }

    if (await jobs.SetScaleAsync(id, s.Denominator, s.MetersPerPoint, ct) is { } job)
    {
        return Results.Ok(PlanResponse.From(job));
    }

    return await jobs.GetAsync(id, ct) is null
        ? Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound)
        : Results.Problem("The plan is being read now; give the scale once it stops.", statusCode: StatusCodes.Status409Conflict);
});

plans.MapGet("/", async (PlanJobStore jobs, CancellationToken ct) =>
    Results.Ok((await jobs.ListAsync(100, ct)).Select(PlanSummary.From)));

// The architect gives a room its type. The room's labels become lessons for every later plan, and the model is
// built again with the type.
plans.MapPut("/{id:guid}/rooms/{roomId:int}/type", async (Guid id, int roomId, SetRoomTypeRequest request, PlanJobStore jobs, LessonStore lessons, CancellationToken ct) =>
{
    if (request.Type is not { } type || !RoomTypeCorrection.Types.Contains(type))
    {
        return Results.Problem($"type must be one of: {string.Join(", ", RoomTypeCorrection.Types)}.", statusCode: StatusCodes.Status400BadRequest);
    }

    if (await jobs.GetAsync(id, ct) is not { } job)
    {
        return Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound);
    }

    if (job.Rooms is not { } rooms || job.RoomTypes is not { } roomTypes || job.Status is not (PlanJobStatus.Succeeded or PlanJobStatus.Failed))
    {
        return Results.Problem("The plan's rooms are not read yet; type them once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    if (RoomTypeCorrection.Apply(roomTypes, rooms, roomId, type) is not { } corrected)
    {
        return Results.Problem($"The plan has no room {roomId}.", statusCode: StatusCodes.Status404NotFound);
    }

    if (await jobs.CorrectRoomTypesAsync(id, corrected.RoomTypes, ct) is not { } updated)
    {
        return Results.Problem("The plan is being read now; type the room once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    await lessons.AddAsync(corrected.Labels, type, id, ct);
    return Results.Ok(PlanResponse.From(updated));
});

// The architect's fixtures: every fixture of the plan as they left it (added, moved, turned, retyped, deleted). The
// model is built again with them; detected fixtures they retyped, confirmed or deleted become lessons for later plans.
plans.MapPut("/{id:guid}/fixtures", async (Guid id, SetFixturesRequest request, PlanJobStore jobs, FixtureLessonStore lessons, FixturesClient fixturesService, CancellationToken ct) =>
{
    if (await jobs.GetAsync(id, ct) is not { } job)
    {
        return Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound);
    }

    if (job.Fixtures is not { } stored || job.Status is not (PlanJobStatus.Succeeded or PlanJobStatus.Failed))
    {
        return Results.Problem("The plan's fixtures are not read yet; edit them once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    var catalog = await fixturesService.CatalogAsync(ct);
    if (FixtureCorrection.Apply(stored, request.Fixtures ?? [], catalog, out var problem) is not { } corrected)
    {
        return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
    }

    if (await jobs.CorrectFixturesAsync(id, corrected.Fixtures, ct) is not { } updated)
    {
        return Results.Problem("The plan is being read now; edit the fixtures once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    await lessons.AddAsync(corrected.Lessons.Select(l => (l.Signature, l.Code, l.Type)), id, ct);
    return Results.Ok(PlanResponse.From(updated));
});

// The architect's walls and openings: every wall of the plan as they left it (moved, added, deleted, thicker) with its
// openings (added, deleted, moved, another kind). Rooms and everything after them are read again, keeping the fixtures
// the architect edited and the room types they gave; opening kinds they
// changed and layers of walls they deleted become lessons for later plans.
plans.MapPut("/{id:guid}/walls", async (Guid id, SetWallsRequest request, PlanJobStore jobs, WallLessonStore lessons, CancellationToken ct) =>
{
    if (await jobs.GetAsync(id, ct) is not { } job)
    {
        return Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound);
    }

    if (job.Walls is not { } walls || job.Openings is not { } openings || job.Status is not (PlanJobStatus.Succeeded or PlanJobStatus.Failed))
    {
        return Results.Problem("The plan's walls are not read yet; edit them once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    if (WallCorrection.Apply(walls, openings, request.Walls ?? [], out var problem) is not { } corrected)
    {
        return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
    }

    if (await jobs.CorrectWallsAsync(id, corrected.Walls, corrected.Openings, ArchitectWork.Keep(job), ct) is not { } updated)
    {
        return Results.Problem("The plan is being read now; edit the walls once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    await lessons.AddAsync(corrected.Lessons.Openings, corrected.Lessons.NotWallLayers, id, ct);
    return Results.Ok(PlanResponse.From(updated));
});

// What the builder says each room's floor and ceiling are made of. Nothing is read again: they do not change the model.
plans.MapPut("/{id:guid}/room-builds", async (Guid id, SetRoomBuildsRequest request, PlanJobStore jobs, CancellationToken ct) =>
{
    if (await jobs.GetAsync(id, ct) is not { } job)
    {
        return Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound);
    }

    if (job.Rooms is not { } rooms || job.Status is not (PlanJobStatus.Succeeded or PlanJobStatus.Failed))
    {
        return Results.Problem("The plan's rooms are not read yet; give their materials once it stops.", statusCode: StatusCodes.Status409Conflict);
    }

    if (Build.Store(rooms, request.Rooms ?? [], out var problem) is not { } builds)
    {
        return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
    }

    return await jobs.SetRoomBuildsAsync(id, builds, ct) is { } updated
        ? Results.Ok(PlanResponse.From(updated))
        : Results.Problem("The plan is being read now; give the materials once it stops.", statusCode: StatusCodes.Status409Conflict);
});

// The plan's model as a 3D file (binary glTF), made by the Building service from the stored model.
plans.MapGet("/{id:guid}/model.glb", async (Guid id, PlanJobStore jobs, BuildingClient building, CancellationToken ct) =>
{
    if (await jobs.GetAsync(id, ct) is not { } job)
    {
        return Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound);
    }

    if (job.Model is not { } model)
    {
        return Results.Problem("The plan's model is not built yet.", statusCode: StatusCodes.Status409Conflict);
    }

    return Results.File(await building.GlbAsync(model, ct), "model/gltf-binary", $"{Path.GetFileNameWithoutExtension(job.FileName)}.glb");
});

plans.MapGet("/{id:guid}", async (Guid id, PlanJobStore jobs, CancellationToken ct) =>
    await jobs.GetAsync(id, ct) is { } job ? Results.Ok(PlanResponse.From(job)) : Results.Problem("No such plan.", statusCode: StatusCodes.Status404NotFound));

// What the room-type step has learned from the architect, newest first.
app.MapGet("/api/v1/lessons", async (LessonStore lessons, CancellationToken ct) =>
    Results.Ok((await lessons.ListAsync(ct)).Reverse()));

// What the Fixtures step has learned from the architect, newest first.
app.MapGet("/api/v1/fixture-lessons", async (FixtureLessonStore lessons, CancellationToken ct) =>
    Results.Ok((await lessons.ListAsync(ct)).Reverse()));

// What the Walls and Openings steps have learned from the architect, newest first.
app.MapGet("/api/v1/wall-lessons", async (WallLessonStore lessons, CancellationToken ct) => Results.Ok(new
{
    walls = (await lessons.WallsAsync(ct)).Reverse(),
    openings = (await lessons.OpeningsAsync(ct)).Reverse(),
}));

// The fixture types with their category and usual size, from the Fixtures service.
app.MapGet("/api/v1/fixture-types", async (FixturesClient fixtures, CancellationToken ct) => Results.Ok(await fixtures.CatalogAsync(ct)));

app.Run();

/// <summary>Entry point, visible to the test projects' WebApplicationFactory.</summary>
public partial class Program;

namespace BuildingEngine.Platform
{
    /// <summary>Names this service's assembly for tests that host several services at once (every service has a Program).</summary>
    public sealed class PlatformService;
}
