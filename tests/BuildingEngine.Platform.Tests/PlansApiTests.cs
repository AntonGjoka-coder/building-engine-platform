using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildingEngine.Platform.Jobs;
using BuildingEngine.Platform.Steps;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingEngine.Platform.Tests;

/// <summary>The platform with the step services replaced by canned answers.</summary>
public sealed class PlansApiTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private static readonly Guid DocumentId = Guid.NewGuid();

    private sealed class FakeSteps : HttpMessageHandler
    {
        public HttpStatusCode Upload { get; set; } = HttpStatusCode.Created;

        public HttpStatusCode Walls { get; set; } = HttpStatusCode.OK;

        public HttpStatusCode Openings { get; set; } = HttpStatusCode.OK;

        public HttpStatusCode Rooms { get; set; } = HttpStatusCode.OK;

        /// <summary>The lessons each RoomTypes request carried.</summary>
        public List<JsonArray> LessonsSent { get; } = [];

        /// <summary>The lessons each Fixtures request carried.</summary>
        public List<JsonArray> FixtureLessonsSent { get; } = [];

        /// <summary>The lessons each Walls and Openings request carried.</summary>
        public List<JsonArray> WallLessonsSent { get; } = [];

        public List<JsonArray> OpeningLessonsSent { get; } = [];

        /// <summary>What Walls and Openings answer for walls and openings (none by default).</summary>
        public object[] CannedWalls { get; set; } = [];

        public object[] CannedOpenings { get; set; } = [];

        /// <summary>What Rooms answers for rooms: one named room without an outline by default.</summary>
        public object[] CannedRooms { get; set; } = [new { id = 1, labels = new[] { "Dhoma prindërve", "12.5 m²" } }];

        public int PageCount { get; set; } = 1;

        /// <summary>The scale the page shows, or null when the Scale service cannot read one.</summary>
        public int? PageScale { get; set; } = 50;

        public bool DocumentsDown { get; set; }

        /// <summary>The scale Documents drew a picture at, and the form it was sent.</summary>
        public int? DrawnAt { get; set; }

        public string UploadedForm { get; private set; } = "";

        public List<string> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Calls)
            {
                Calls.Add($"{request.Method} {request.RequestUri.Host}{path}");
            }

            if (DocumentsDown && request.RequestUri.Host == "documents")
            {
                throw new HttpRequestException("Connection refused (documents:80)");
            }
            if (path == "/api/v1/documents")
            {
                UploadedForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                return Json(Upload, Upload == HttpStatusCode.Created
                    ? new { id = DocumentId, fileName = "first-name.pdf", sha256 = "ab", pageCount = PageCount, duplicate = false, scaleRatio = DrawnAt }
                    : new { title = "Document rejected", detail = "The file is not a PDF." });
            }

            if (path == "/api/v1/building/glb")
            {
                var glbBody = await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken);
                Assert.Equal("canned model", glbBody!["model"]!["notes"]![0]!.GetValue<string>());
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("glTF"u8.ToArray()) };
            }

            if (path == "/api/v1/fixtures/catalog")
            {
                return Json(HttpStatusCode.OK, new object[]
                {
                    new { type = "toilet", category = "sanitary", width = 0.38, depth = 0.65, height = 0.8, elevation = 0.0, mount = "floor" },
                    new { type = "bidet", category = "sanitary", width = 0.38, depth = 0.55, height = 0.4, elevation = 0.0, mount = "floor" },
                    new { type = "fridge", category = "kitchen", width = 0.6, depth = 0.65, height = 1.85, elevation = 0.0, mount = "floor" },
                    new { type = "light", category = "electrical", width = 0.3, depth = 0.3, height = 0.08, elevation = 0.0, mount = "ceiling" },
                });
            }

            if (path.EndsWith("/vector", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, new { number = 1, width = 100, height = 100, rotation = 0, layers = Array.Empty<string>(), segments = Array.Empty<int[]>(), texts = Array.Empty<object[]>() });
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken);
            switch (request.RequestUri.Host)
            {
                case "scale":
                    return Json(HttpStatusCode.OK, PageScale is { } ratio
                        ? new { outcome = "established", ratio, scale = $"1:{ratio}", metersPerPoint = ratio * 0.0254 / 72, issue = (string?)null }
                        : new { outcome = "unresolved", ratio = (int?)null, scale = (string?)null, metersPerPoint = (double?)null, issue = (string?)"No scale note." });
                case "openings":
                    // Openings gets the walls Walls answered.
                    Assert.Equal("canned", body!["walls"]!["notes"]![0]!.GetValue<string>());
                    lock (OpeningLessonsSent)
                    {
                        OpeningLessonsSent.Add(body["lessons"]!.AsArray());
                    }

                    return Json(Openings, Openings == HttpStatusCode.OK
                        ? new { metersPerPoint = 0.035, openings = CannedOpenings, notes = new[] { "canned openings" } }
                        : new { detail = "openings is down" });
                case "roomtypes":
                    lock (LessonsSent)
                    {
                        LessonsSent.Add(body!["lessons"]!.AsArray());
                    }

                    Assert.Equal("canned rooms", body!["rooms"]!["notes"]![0]!.GetValue<string>());
                    return Json(HttpStatusCode.OK, new
                    {
                        rooms = new[] { new { roomId = 1, type = (string?)null, source = (string?)null, label = (string?)null, confidence = 0.0, needsReview = true, evidence = "No name." } },
                        notes = new[] { "canned room types" },
                    });
                case "fixtures":
                    lock (FixtureLessonsSent)
                    {
                        FixtureLessonsSent.Add(body!["lessons"]!.AsArray());
                    }

                    // Fixtures gets the page, the rooms, the walls and the room types.
                    Assert.Equal("canned rooms", body!["rooms"]!["notes"]![0]!.GetValue<string>());
                    Assert.Equal("canned", body["walls"]!["notes"]![0]!.GetValue<string>());
                    Assert.Equal("canned room types", body["roomTypes"]!["notes"]![0]!.GetValue<string>());
                    Assert.NotNull(body["page"]!["segments"]);
                    return Json(HttpStatusCode.OK, new
                    {
                        metersPerPoint = 0.035,
                        fixtures = new object[]
                        {
                            CannedFixture(1, "toilet", "size", "AB12", null, 0.4),
                            CannedFixture(2, "fridge", "dictionary", "CD34", "FRIGO", 0.85),
                            CannedFixture(3, null, null, "EF56", null, 0),
                        },
                        notes = new[] { "canned fixtures" },
                    });
                case "heights":
                    // Heights gets the page, the walls and the rooms.
                    Assert.Equal("canned", body!["walls"]!["notes"]![0]!.GetValue<string>());
                    Assert.Equal("canned rooms", body["rooms"]!["notes"]![0]!.GetValue<string>());
                    Assert.NotNull(body["page"]!["segments"]);
                    return Json(HttpStatusCode.OK, new { metersPerPoint = 0.035, notes = new[] { "canned heights" } });
                case "building":
                    // Building gets every answer, the room types and fixtures as the architect last left them, and the heights.
                    Assert.Equal("canned rooms", body!["rooms"]!["notes"]![0]!.GetValue<string>());
                    Assert.Equal("canned heights", body["planHeights"]!["notes"]![0]!.GetValue<string>());
                    return Json(HttpStatusCode.OK, new { frame = new { }, floors = new[] { new { roomTypes = body["roomTypes"], fixtures = body["fixtures"] } }, notes = new[] { "canned model" } });
                case "rooms":
                    // Rooms gets the walls and the openings.
                    Assert.Equal("canned", body!["walls"]!["notes"]![0]!.GetValue<string>());
                    Assert.Equal("canned openings", body["openings"]!["notes"]![0]!.GetValue<string>());
                    return Json(Rooms, Rooms == HttpStatusCode.OK
                        ? new { metersPerPoint = 0.035, rooms = CannedRooms, notes = new[] { "canned rooms" } }
                        : new { detail = "rooms is down" });
                default:
                    lock (WallLessonsSent)
                    {
                        WallLessonsSent.Add(body!["lessons"]!.AsArray());
                    }

                    return Json(Walls, Walls == HttpStatusCode.OK
                        ? new { metersPerPoint = body["metersPerPoint"]!.GetValue<double>(), walls = CannedWalls, notes = new[] { "canned" } }
                        : new { detail = "walls is down" });
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };

        private static object CannedFixture(int id, string? type, string? source, string signature, string? label, double confidence) => new
        {
            id, type, category = type is null ? null : type == "fridge" ? "kitchen" : "sanitary", roomId = 1, position = new { x = 10.0 * id, y = 20.0 },
            facing = 90.0, width = 0.4, depth = 0.6, height = 0.8, elevation = 0.0, mount = "floor", source, label, signature, confidence,
            needsReview = source != "dictionary", evidence = "canned",
        };
    }

    private WebApplicationFactory<Program> Platform(FakeSteps steps, bool runWorker = false) => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("ConnectionStrings:Platform", database.ConnectionString);
        b.UseSetting("Jobs:RunWorker", runWorker ? "true" : "false");
        b.UseSetting("Jobs:PollInterval", "00:00:00.050");
        b.UseSetting("Jobs:RetryDelay", "00:00:00");
        b.UseSetting("Services:DocumentsUrl", "http://documents/");
        b.UseSetting("Services:WallsUrl", "http://walls/");
        b.UseSetting("Services:OpeningsUrl", "http://openings/");
        b.UseSetting("Services:RoomsUrl", "http://rooms/");
        b.UseSetting("Services:ScaleUrl", "http://scale/");
        b.UseSetting("Services:RoomTypesUrl", "http://roomtypes/");
        b.UseSetting("Services:BuildingUrl", "http://building/");
        b.UseSetting("Services:FixturesUrl", "http://fixtures/");
        b.UseSetting("Services:HeightsUrl", "http://heights/");
        b.ConfigureServices(s =>
        {
            s.AddHttpClient<DocumentsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<WallsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<OpeningsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<RoomsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<ScaleClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<RoomTypesClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<BuildingClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<FixturesClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<HeightsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
        });
    });

    private static MultipartFormDataContent Form(string scale, int? page)
    {
        var file = new ByteArrayContent("%PDF-1.7"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        var form = new MultipartFormDataContent { { file, "file", "flat.pdf" } };
        if (scale.Length > 0)
        {
            form.Add(new StringContent(scale), "scale");
        }

        if (page is { } p)
        {
            form.Add(new StringContent(p.ToString(System.Globalization.CultureInfo.InvariantCulture)), "page");
        }

        return form;
    }

    private static async Task<JsonObject> Post(HttpClient client, string scale, HttpStatusCode expected, int? page = null)
    {
        using var form = Form(scale, page);
        var response = await client.PostAsync("/api/v1/plans", form);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    [Fact]
    public async Task Uploads_a_plan_runs_every_step_in_order_and_returns_each_answer()
    {
        var steps = new FakeSteps();
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();

        var queued = await Post(client, "1:100", HttpStatusCode.Accepted);
        Assert.Equal("queued", queued["status"]!.GetValue<string>());
        Assert.Equal("1:100", queued["scale"]!.GetValue<string>());
        // The name it was sent with, not the one Documents first stored the file under.
        Assert.Equal("flat.pdf", queued["fileName"]!.GetValue<string>());

        Assert.True(await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None));

        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{queued["id"]}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
        Assert.Equal("canned", plan["walls"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal(0.035278, plan["walls"]!["metersPerPoint"]!.GetValue<double>(), 6);
        Assert.Equal("given", plan["scaleSource"]!.GetValue<string>());
        Assert.Equal("1:50", plan["scaleReading"]!["scale"]!.GetValue<string>());
        Assert.Equal("canned openings", plan["openings"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal("canned rooms", plan["rooms"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal("canned room types", plan["roomTypes"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal("canned fixtures", plan["fixtures"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal("canned heights", plan["heights"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal("canned model", plan["model"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal(3, plan["model"]!["floors"]![0]!["fixtures"]!["fixtures"]!.AsArray().Count);
        Assert.Equal(
            [
                "POST documents/api/v1/documents", $"GET documents/api/v1/documents/{DocumentId}/pages/1/vector", "POST scale/api/v1/scale/resolve",
                "POST walls/api/v1/walls/detect",
                "POST openings/api/v1/openings/classify", "POST rooms/api/v1/rooms/detect", "POST heights/api/v1/heights/read",
                "POST roomtypes/api/v1/room-types/classify", "POST fixtures/api/v1/fixtures/detect", "POST building/api/v1/building/assemble",
            ],
            steps.Calls);
    }

    [Fact]
    public async Task A_retry_starts_at_the_step_that_failed_and_shows_the_answers_so_far()
    {
        var steps = new FakeSteps { Rooms = HttpStatusCode.ServiceUnavailable };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var id = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();

        await worker.RunOneAsync(CancellationToken.None);
        var retrying = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("queued", retrying!["status"]!.GetValue<string>());
        Assert.Contains("rooms is down", retrying["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(retrying["walls"]);
        Assert.NotNull(retrying["openings"]);
        Assert.Null(retrying["rooms"]);

        steps.Rooms = HttpStatusCode.OK;
        await worker.RunOneAsync(CancellationToken.None);
        var done = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("succeeded", done!["status"]!.GetValue<string>());
        Assert.Null(done["error"]);
        Assert.Single(steps.Calls, c => c.StartsWith("POST walls", StringComparison.Ordinal));
        Assert.Single(steps.Calls, c => c.StartsWith("POST openings", StringComparison.Ordinal));
        Assert.Equal(2, steps.Calls.Count(c => c.StartsWith("POST rooms", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_step_that_is_down_is_retried_and_one_that_refuses_fails_the_plan()
    {
        var steps = new FakeSteps { Walls = HttpStatusCode.ServiceUnavailable };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var id = (await Post(client, "1:50", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();

        await worker.RunOneAsync(CancellationToken.None);
        var retrying = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("queued", retrying!["status"]!.GetValue<string>());
        Assert.Contains("walls is down", retrying["error"]!.GetValue<string>(), StringComparison.Ordinal);

        steps.Walls = HttpStatusCode.BadRequest;
        await worker.RunOneAsync(CancellationToken.None);
        var failed = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("failed", failed!["status"]!.GetValue<string>());
        Assert.Equal(2, failed["attempts"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_picture_is_sent_with_its_measure_and_read_at_the_scale_it_was_drawn_at()
    {
        var steps = new FakeSteps { DrawnAt = 100, PageScale = null };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        using var form = new MultipartFormDataContent { { new ByteArrayContent([0xFF, 0xD8, 0xFF]), "file", "flat.jpg" }, { new StringContent("89.992"), "areaM2" } };

        var response = await client.PostAsync("/api/v1/plans", form);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var queued = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("1:100", queued!["scale"]!.GetValue<string>());
        Assert.Contains("89.992", steps.UploadedForm, StringComparison.Ordinal);
        Assert.DoesNotContain("widthM", steps.UploadedForm, StringComparison.Ordinal);
        Assert.True(await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None));
        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{queued["id"]}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Refuses_a_bad_scale_and_passes_on_a_rejected_document()
    {
        var steps = new FakeSteps { Upload = HttpStatusCode.UnprocessableEntity };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();

        await Post(client, "100:1", HttpStatusCode.BadRequest);
        var rejected = await Post(client, "1:100", HttpStatusCode.UnprocessableEntity);

        Assert.Contains("not a PDF", rejected["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Single(steps.Calls);
    }

    [Fact]
    public async Task Unknown_plans_are_not_found()
    {
        await using var platform = Platform(new FakeSteps());
        using var client = platform.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/plans/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Reads_the_page_asked_for_and_refuses_one_the_document_does_not_have()
    {
        var steps = new FakeSteps { PageCount = 3 };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();

        await Post(client, "1:100", HttpStatusCode.BadRequest, page: 4);
        await Post(client, "1:100", HttpStatusCode.BadRequest, page: 0);
        var queued = await Post(client, "1:100", HttpStatusCode.Accepted, page: 2);
        await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None);

        Assert.Equal(2, queued["page"]!.GetValue<int>());
        Assert.Contains($"GET documents/api/v1/documents/{DocumentId}/pages/2/vector", steps.Calls);
    }

    [Fact]
    public async Task An_upload_while_documents_is_down_is_refused_and_nothing_is_queued()
    {
        var steps = new FakeSteps { DocumentsDown = true };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();

        var refused = await Post(client, "1:100", HttpStatusCode.ServiceUnavailable);

        Assert.Contains("Connection refused", refused["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_background_worker_finishes_a_plan_without_help()
    {
        await using var platform = Platform(new FakeSteps(), runWorker: true);
        using var client = platform.CreateClient();
        var id = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();

        var status = "queued";
        for (var i = 0; i < 100 && status != "succeeded"; i++)
        {
            await Task.Delay(50);
            status = (await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}"))!["status"]!.GetValue<string>();
        }

        Assert.Equal("succeeded", status);
    }

    [Fact]
    public async Task Workers_running_side_by_side_read_each_plan_once()
    {
        var steps = new FakeSteps();
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add((await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>());
        }

        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var ran = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => worker.RunOneAsync(CancellationToken.None)));

        foreach (var id in ids)
        {
            Assert.Equal("succeeded", (await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}"))!["status"]!.GetValue<string>());
        }

        Assert.Equal(6, ran.Count(r => r));
        Assert.Equal(6, steps.Calls.Count(c => c.StartsWith("POST walls", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Without_a_scale_the_pages_own_is_used()
    {
        var steps = new FakeSteps { PageScale = 50 };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();

        var queued = await Post(client, string.Empty, HttpStatusCode.Accepted);
        Assert.Null(queued["scale"]);
        await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None);

        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{queued["id"]}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
        Assert.Equal("1:50", plan["scale"]!.GetValue<string>());
        Assert.Equal("page", plan["scaleSource"]!.GetValue<string>());
        Assert.Equal(0.017639, plan["walls"]!["metersPerPoint"]!.GetValue<double>(), 6);
    }

    [Fact]
    public async Task A_page_without_a_readable_scale_waits_for_the_architect_and_goes_on_with_theirs()
    {
        var steps = new FakeSteps { PageScale = null };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var id = (await Post(client, string.Empty, HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();

        await worker.RunOneAsync(CancellationToken.None);
        var waiting = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("needs_scale", waiting!["status"]!.GetValue<string>());
        Assert.Contains("No scale note.", waiting["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(waiting["walls"]);
        Assert.False(await worker.RunOneAsync(CancellationToken.None));

        var bad = await client.PutAsJsonAsync($"/api/v1/plans/{id}/scale", new { scale = "2:1" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var given = await client.PutAsJsonAsync($"/api/v1/plans/{id}/scale", new { scale = "1:100" });
        Assert.Equal(HttpStatusCode.OK, given.StatusCode);

        Assert.True(await worker.RunOneAsync(CancellationToken.None));
        var done = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("succeeded", done!["status"]!.GetValue<string>());
        Assert.Equal("architect", done["scaleSource"]!.GetValue<string>());
        Assert.Equal(0.035278, done["walls"]!["metersPerPoint"]!.GetValue<double>(), 6);
        Assert.Single(steps.Calls, c => c.StartsWith("POST scale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Correcting_the_scale_reads_the_plan_again_with_it()
    {
        var steps = new FakeSteps { PageScale = 50 };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var id = (await Post(client, string.Empty, HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();
        await worker.RunOneAsync(CancellationToken.None);

        var corrected = await client.PutAsJsonAsync($"/api/v1/plans/{id}/scale", new { scale = "1:20" });
        var requeued = await corrected.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("queued", requeued!["status"]!.GetValue<string>());
        Assert.Null(requeued["walls"]);
        await worker.RunOneAsync(CancellationToken.None);

        var done = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal("1:20", done!["scale"]!.GetValue<string>());
        Assert.Equal(0.007056, done["walls"]!["metersPerPoint"]!.GetValue<double>(), 6);
        Assert.Equal(2, steps.Calls.Count(c => c.StartsWith("POST walls", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/v1/plans/{Guid.NewGuid()}/scale", new { scale = "1:20" })).StatusCode);
    }

    [Fact]
    public async Task The_architect_types_a_room_the_model_is_built_again_and_later_plans_learn_it()
    {
        var steps = new FakeSteps();
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var first = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();

        // Not while the plan is being read.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/rooms/1/type", new { type = "bedroom" })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/rooms/1/type", new { type = "ballroom" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/rooms/9/type", new { type = "bedroom" })).StatusCode);

        var typed = await client.PutAsJsonAsync($"/api/v1/plans/{first}/rooms/1/type", new { type = "bedroom" });
        Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
        await worker.RunOneAsync(CancellationToken.None);

        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{first}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
        var room = plan["roomTypes"]!["rooms"]![0]!;
        Assert.Equal(("bedroom", "architect", false), (room["type"]!.GetValue<string>(), room["source"]!.GetValue<string>(), room["needsReview"]!.GetValue<bool>()));
        Assert.Equal("architect", plan["model"]!["floors"]![0]!["roomTypes"]!["rooms"]![0]!["source"]!.GetValue<string>());

        // Only the model was built again; RoomTypes was not asked a second time for this plan.
        Assert.Single(steps.Calls, c => c.StartsWith("POST roomtypes", StringComparison.Ordinal));
        Assert.Equal(2, steps.Calls.Count(c => c.StartsWith("POST building", StringComparison.Ordinal)));

        // The next plan sends the lessons: each label of the room.
        await Post(client, "1:100", HttpStatusCode.Accepted);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Empty(steps.LessonsSent[0]);
        Assert.Equal(["Dhoma prindërve", "12.5 m²"], steps.LessonsSent[1].Select(l => l!["label"]!.GetValue<string>()));
        Assert.All(steps.LessonsSent[1], l => Assert.Equal("bedroom", l!["type"]!.GetValue<string>()));

        var lessons = await client.GetFromJsonAsync<JsonArray>("/api/v1/lessons");
        Assert.Contains(lessons!, l => l!["label"]!.GetValue<string>() == "Dhoma prindërve" && l["planId"]!.GetValue<Guid>() == first);
    }

    [Fact]
    public async Task What_the_uploader_says_the_symbols_stand_for_reaches_the_fixtures_step_for_that_plan_only()
    {
        var steps = new FakeSteps();
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        async Task<HttpStatusCode> Upload(string? symbols)
        {
            using var file = new ByteArrayContent("%PDF"u8.ToArray());
            using var form = new MultipartFormDataContent { { file, "file", "plan.pdf" }, { new StringContent("1:100"), "scale" } };
            if (symbols is not null)
            {
                form.Add(new StringContent(symbols), "symbols");
            }

            using var response = await client.PostAsync("/api/v1/plans", form);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Upload("[1]"));
        Assert.Equal(HttpStatusCode.Accepted, await Upload("""{"BOJ-X":"water_heater"}"""));
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Equal(HttpStatusCode.Accepted, await Upload(null));
        await worker.RunOneAsync(CancellationToken.None);

        var last = steps.FixtureLessonsSent[^2][^1]!;
        Assert.Equal(("BOJ-X", "water_heater"), (last["code"]!.GetValue<string>(), last["type"]!.GetValue<string>()));
        Assert.DoesNotContain(steps.FixtureLessonsSent[^1], l => l!["code"]?.GetValue<string>() == "BOJ-X");
    }

    [Fact]
    public async Task The_architect_edits_the_fixtures_the_model_is_built_again_and_later_plans_learn_from_it()
    {
        var steps = new FakeSteps();
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var first = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();
        object[] Edit(params object[] fixtures) => fixtures;

        // Not while the plan is being read.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/fixtures", new { fixtures = Edit() })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/fixtures",
            new { fixtures = Edit(new { id = 1, type = "spaceship", position = new { x = 1, y = 1 } }) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/fixtures",
            new { fixtures = Edit(new { id = 9, type = "toilet", position = new { x = 1, y = 1 } }) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/v1/plans/{Guid.NewGuid()}/fixtures", new { fixtures = Edit() })).StatusCode);

        // The toilet becomes a bidet, the fridge is moved and turned, the unnamed drawing is deleted, a light is added.
        var edited = await client.PutAsJsonAsync($"/api/v1/plans/{first}/fixtures", new
        {
            fixtures = Edit(
                new { id = 1, type = "bidet", position = new { x = 10, y = 20 } },
                new { id = 2, type = "fridge", position = new { x = 55, y = 25 }, facing = -90, objectId = "frigo-1" },
                new { type = "light", position = new { x = 70, y = 70 }, roomId = 1 }),
        });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        await worker.RunOneAsync(CancellationToken.None);

        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{first}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
        var fixtures = plan["fixtures"]!["fixtures"]!.AsArray();
        Assert.Equal([1, 2, 4], fixtures.Select(f => f!["id"]!.GetValue<int>()));
        var bidet = fixtures[0]!;
        Assert.Equal(("bidet", "architect", false, 0.4), (bidet["type"]!.GetValue<string>(), bidet["source"]!.GetValue<string>(), bidet["needsReview"]!.GetValue<bool>(), bidet["height"]!.GetValue<double>()));
        Assert.Equal((55.0, 270.0, "architect"), (fixtures[1]!["position"]!["x"]!.GetValue<double>(), fixtures[1]!["facing"]!.GetValue<double>(), fixtures[1]!["source"]!.GetValue<string>()));
        Assert.Equal("frigo-1", fixtures[1]!["objectId"]!.GetValue<string>());
        Assert.Equal(("light", "ceiling", 0.3, 1), (fixtures[2]!["type"]!.GetValue<string>(), fixtures[2]!["mount"]!.GetValue<string>(), fixtures[2]!["width"]!.GetValue<double>(), fixtures[2]!["roomId"]!.GetValue<int>()));
        Assert.Equal(3, plan["model"]!["floors"]![0]!["fixtures"]!["fixtures"]!.AsArray().Count);

        // Only the model was built again.
        Assert.Single(steps.Calls, c => c.StartsWith("POST fixtures", StringComparison.Ordinal));
        Assert.Equal(2, steps.Calls.Count(c => c.StartsWith("POST building", StringComparison.Ordinal)));

        // Sending the list back unchanged changes nothing; the fridge stays as the architect left it.
        var again = await client.PutAsJsonAsync($"/api/v1/plans/{first}/fixtures", new { fixtures = fixtures.Select(f => new { id = f!["id"]!.GetValue<int>(), type = f["type"]!.GetValue<string>(), position = f["position"] }).ToArray() });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        // The next plan sends what was learned: the retyped drawing and the deleted one, by signature. The moved fridge teaches nothing.
        await worker.RunOneAsync(CancellationToken.None);
        await Post(client, "1:100", HttpStatusCode.Accepted);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Empty(steps.FixtureLessonsSent[0]);
        Assert.Equal([("AB12", "bidet"), ("EF56", "none")], steps.FixtureLessonsSent[1].Select(l => (l!["signature"]!.GetValue<string>(), l["type"]!.GetValue<string>())).Order());

        var lessons = await client.GetFromJsonAsync<JsonArray>("/api/v1/fixture-lessons");
        Assert.Equal(2, lessons!.Count);
        var types = await client.GetFromJsonAsync<JsonArray>("/api/v1/fixture-types");
        Assert.Equal(4, types!.Count);
    }

    private static object CannedWall(int id, double y, string[] layers, params object[] gaps) => new
    {
        id, start = new { x = 0.0, y }, end = new { x = 100.0, y }, thickness = 5.0, thicknessMeters = 0.18, lengthMeters = 3.53, glazed = false,
        segments = new[] { new { id, start = new { x = 0.0, y }, end = new { x = 100.0, y }, lengthMeters = 3.53 } }, gaps, layers,
    };

    private static object CannedOpening(int id, int wallId, string kind, string signature) => new
    {
        id, wallId, gapId = id, kind, start = new { x = 40.0, y = 0.0 }, end = new { x = 65.0, y = 0.0 }, widthMeters = 0.88, wallThicknessMeters = 0.18,
        confidence = 0.5, evidence = "canned", swing = (object?)null, signature, source = "drawing",
    };

    [Fact]
    public async Task The_architect_edits_walls_and_openings_the_plan_is_read_again_and_later_plans_learn_from_it()
    {
        var steps = new FakeSteps
        {
            CannedWalls =
            [
                CannedWall(1, 0, ["A-WALL"], new { id = 1, start = new { x = 40.0, y = 0.0 }, end = new { x = 65.0, y = 0.0 }, widthMeters = 0.88 }),
                CannedWall(2, 50, ["A-WALL"]),
                CannedWall(3, 90, ["0-FRAME", "A-WALL"]),
                CannedWall(4, 95, ["0-BOX"]),
            ],
            CannedOpenings = [CannedOpening(1, 1, "passage", "w90-t18-arc0-g0-dl0-wl0")],
        };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var first = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();
        object[] Edit(params object[] walls) => walls;
        var p = (double x, double y) => new { x, y };

        // Not while the plan is being read; not with walls it does not have or without a thickness for a new wall.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/walls", new { walls = Edit() })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/walls",
            new { walls = Edit(new { id = 9, start = p(0, 0), end = p(100, 0) }) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/walls",
            new { walls = Edit(new { start = p(0, 0), end = p(100, 0) }) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/plans/{first}/walls", new
        {
            walls = Edit(new
            {
                id = 1, start = p(0, 0), end = p(100, 0),
                openings = new object[] { new { kind = "door", start = p(10, 0), end = p(40, 0) }, new { kind = "window", start = p(30, 0), end = p(50, 0) } },
            }),
        })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/v1/plans/{Guid.NewGuid()}/walls", new { walls = Edit() })).StatusCode);

        // The passage becomes a door and a window is added on wall 1; wall 2 is moved; walls 3 and 4 are deleted; a wall is drawn.
        var edited = await client.PutAsJsonAsync($"/api/v1/plans/{first}/walls", new
        {
            walls = Edit(
                new
                {
                    id = 1, start = p(0, 0), end = p(100, 0),
                    openings = new object[] { new { id = 1, kind = "door", start = p(40, 3), end = p(65, -3) }, new { kind = "window", start = p(75, 0), end = p(95, 0) } },
                },
                new { id = 2, start = p(0, 55), end = p(100, 55) },
                new { start = p(0, 0), end = p(0, 55), thicknessMeters = 0.25 }),
        });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var queued = await edited.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("queued", queued!["status"]!.GetValue<string>());
        Assert.Null(queued["rooms"]);
        await worker.RunOneAsync(CancellationToken.None);

        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{first}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
        var walls = plan["walls"]!["walls"]!.AsArray();
        Assert.Equal([1, 2, 3], walls.Select(w => w!["id"]!.GetValue<int>()));
        Assert.Equal(3, walls[0]!["segments"]!.AsArray().Count);
        Assert.Equal(2, walls[0]!["gaps"]!.AsArray().Count);
        Assert.Equal(55.0, walls[1]!["start"]!["y"]!.GetValue<double>());
        Assert.Equal((0.25, 1), (walls[2]!["thicknessMeters"]!.GetValue<double>(), walls[2]!["segments"]!.AsArray().Count));
        var openings = plan["openings"]!["openings"]!.AsArray();
        Assert.Equal([("door", "architect", 1), ("window", "architect", 1)],
            openings.Select(o => (o!["kind"]!.GetValue<string>(), o["source"]!.GetValue<string>(), o["wallId"]!.GetValue<int>())));
        Assert.Equal(0.0, openings[0]!["start"]!["y"]!.GetValue<double>());

        // Walls and Openings were not asked again; Rooms and the steps after it were.
        Assert.Single(steps.Calls, c => c.StartsWith("POST walls", StringComparison.Ordinal));
        Assert.Single(steps.Calls, c => c.StartsWith("POST openings", StringComparison.Ordinal));
        Assert.Equal(2, steps.Calls.Count(c => c.StartsWith("POST rooms", StringComparison.Ordinal)));
        Assert.Equal(2, steps.Calls.Count(c => c.StartsWith("POST building", StringComparison.Ordinal)));

        // The next plan sends what was learned: the passage's signature is a door; the deleted walls' 0-BOX and 0-FRAME
        // layers are not walls (no kept wall is drawn on them). A-WALL is never learned.
        await Post(client, "1:100", HttpStatusCode.Accepted);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Empty(steps.WallLessonsSent[0]);
        Assert.Equal(["0-BOX", "0-FRAME"], steps.WallLessonsSent[1].Select(l => l!["layer"]!.GetValue<string>()).Order());
        Assert.Equal([("w90-t18-arc0-g0-dl0-wl0", "door")], steps.OpeningLessonsSent[1].Select(l => (l!["signature"]!.GetValue<string>(), l["kind"]!.GetValue<string>())));

        var lessons = await client.GetFromJsonAsync<JsonObject>("/api/v1/wall-lessons");
        Assert.Equal(2, lessons!["walls"]!.AsArray().Count);
        Assert.Single(lessons["openings"]!.AsArray());
    }

    /// <summary>Run by <see cref="MaterialsTests"/> on a database of its own.</summary>
    internal async Task CheckTheBuildersMaterialsAreKept()
    {
        static object Room(int id, double x0, double x1) => new
        {
            id, labels = Array.Empty<string>(),
            centerline = new[] { new { x = x0, y = 0.0 }, new { x = x1, y = 0.0 }, new { x = x1, y = 50.0 }, new { x = x0, y = 50.0 } },
        };
        var steps = new FakeSteps { CannedWalls = [CannedWall(1, 0, ["A-WALL"])], CannedOpenings = [CannedOpening(1, 1, "door", "w90")], CannedRooms = [Room(1, 0, 100)] };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var id = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();
        object floor = new[] { new { material = "Parket", thicknessMeters = 0.014 }, new { material = "Estrih", thicknessMeters = 0.05 } };
        Task<HttpResponseMessage> Rooms(object rooms) => client.PutAsJsonAsync($"/api/v1/plans/{id}/room-builds", new { rooms });
        Task<HttpResponseMessage> Walls(object wall) => client.PutAsJsonAsync($"/api/v1/plans/{id}/walls", new { walls = new[] { wall } });
        var (start, end) = (new { x = 0, y = 0 }, new { x = 100, y = 0 });
        var (from, to) = (new { x = 40, y = 0 }, new { x = 65, y = 0 });
        async Task<JsonObject> Read() => (await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}"))!;

        Assert.Equal(HttpStatusCode.Conflict, (await Rooms(new[] { new { roomId = 1, floor } })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Empty((await Read())["roomBuilds"]!.AsArray());

        // A room it does not have, a layer without a material, and layers that do not add up to the wall are refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await Rooms(new[] { new { roomId = 7, floor } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Rooms(new[] { new { roomId = 1, floor = new[] { new { material = " ", thicknessMeters = 0.01 } } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Walls(new { id = 1, start, end, build = new[] { new { material = "Tulla", thicknessMeters = 0.12 } } })).StatusCode);

        // The floor changes nothing on the model: nothing is read again.
        var calls = steps.Calls.Count;
        Assert.Equal(HttpStatusCode.BadRequest, (await Rooms(new[] { new { roomId = 1, floor, floorOption = new string('x', 65) } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Rooms(new[] { new { roomId = 1, floor, floorOption = "laminat-1" } })).StatusCode);
        Assert.False(await worker.RunOneAsync(CancellationToken.None));
        Assert.Equal(calls, steps.Calls.Count);

        var build = new[] { new { material = "Suva", thicknessMeters = 0.015 }, new { material = "Tulla", thicknessMeters = 0.15 }, new { material = "Suva", thicknessMeters = 0.015 } };
        Assert.Equal(HttpStatusCode.OK, (await Walls(new { id = 1, start, end, build, openings = new[] { new { id = 1, kind = "door", start = from, end = to, material = "Dru", sill = 0.1, head = 2.25, option = "dera-1" } }, heightMeters = 3.1 })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);

        // A sill without a head, or above it, and a wall higher than any storey are refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await Walls(new { id = 1, start, end, openings = new[] { new { id = 1, kind = "door", start = from, end = to, sill = 1.0 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Walls(new { id = 1, start, end, openings = new[] { new { id = 1, kind = "door", start = from, end = to, sill = 1.0, head = 1.05 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Walls(new { id = 1, start, end, heightMeters = 12 })).StatusCode);

        // Another edit that says nothing of them keeps them, and the floor finds its room though it is numbered again.
        steps.CannedRooms = [Room(1, 0, 40), Room(2, 40, 100)];
        Assert.Equal(HttpStatusCode.OK, (await Walls(new { id = 1, start, end, openings = new[] { new { id = 1, kind = "door", start = from, end = to } } })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        var plan = await Read();
        Assert.Equal(["Suva", "Tulla", "Suva"], plan["walls"]!["walls"]![0]!["build"]!.AsArray().Select(l => l!["material"]!.GetValue<string>()));
        Assert.Equal("Dru", plan["openings"]!["openings"]![0]!["material"]!.GetValue<string>());
        var door = plan["openings"]!["openings"]![0]!;
        Assert.Equal((0.1, 2.25, "dera-1", 3.1), (door["sill"]!.GetValue<double>(), door["head"]!.GetValue<double>(), door["option"]!.GetValue<string>(), plan["walls"]!["walls"]![0]!["heightMeters"]!.GetValue<double>()));
        var room = Assert.Single(plan["roomBuilds"]!.AsArray())!;
        Assert.Equal(("laminat-1", null), (room["floorOption"]!.GetValue<string>(), room["wallOption"]?.GetValue<string>()));
        Assert.Equal((2, 2, 0), (room["roomId"]!.GetValue<int>(), room["floor"]!.AsArray().Count, room["ceiling"]!.AsArray().Count));

        // A thickness the layers no longer add up to takes them away; an empty material takes the door's away.
        Assert.Equal(HttpStatusCode.OK, (await Walls(new { id = 1, start, end, thicknessMeters = 0.25, openings = new[] { new { id = 1, kind = "window", start = from, end = to, material = "", option = "" } } })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        plan = await Read();
        Assert.Null(plan["walls"]!["walls"]![0]!["build"]);
        // A door made a window forgets the door's height.
        Assert.All(new[] { "material", "option", "sill", "head" }, name => Assert.Null(plan["openings"]!["openings"]![0]![name]));
    }

    /// <summary>Run by <see cref="WallEditTests"/> on a database of its own: the lessons it leaves would reach the other tests' plans.</summary>
    internal async Task CheckAWallEditKeepsTheArchitectsWork()
    {
        static object Room(int id, double x0, double x1) => new
        {
            id, labels = Array.Empty<string>(),
            centerline = new[] { new { x = x0, y = 0.0 }, new { x = x1, y = 0.0 }, new { x = x1, y = 50.0 }, new { x = x0, y = 50.0 } },
        };
        var steps = new FakeSteps { CannedWalls = [CannedWall(1, 0, ["A-WALL"])], CannedRooms = [Room(1, 0, 100)] };
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var worker = platform.Services.GetRequiredService<PlanJobWorker>();
        var id = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();
        await worker.RunOneAsync(CancellationToken.None);

        // The architect types the unnamed room, deletes two of the three fixtures and moves the fridge.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/v1/plans/{id}/rooms/1/type", new { type = "kitchen" })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/v1/plans/{id}/fixtures",
            new { fixtures = new[] { new { id = 2, type = "fridge", position = new { x = 60, y = 20 } } } })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);

        // A wall edit splits the room; the rooms are numbered again. Twice: what was kept once is kept again.
        steps.CannedRooms = [Room(1, 0, 40), Room(2, 40, 100)];
        for (var round = 0; round < 2; round++)
        {
            var edited = await client.PutAsJsonAsync($"/api/v1/plans/{id}/walls",
                new { walls = new[] { new { id = 1, start = new { x = 0, y = 0 }, end = new { x = 100 + round, y = 0 } } } });
            Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
            await worker.RunOneAsync(CancellationToken.None);

            var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
            Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
            var fridge = Assert.Single(plan["fixtures"]!["fixtures"]!.AsArray())!;
            Assert.Equal(("fridge", 60.0, 2), (fridge["type"]!.GetValue<string>(), fridge["position"]!["x"]!.GetValue<double>(), fridge["roomId"]!.GetValue<int>()));
            var typed = plan["roomTypes"]!["rooms"]!.AsArray().Single(r => r!["roomId"]!.GetValue<int>() == 2)!;
            Assert.Equal(("kitchen", "architect"), (typed["type"]!.GetValue<string>(), typed["source"]!.GetValue<string>()));
        }

        Assert.Single(steps.Calls, c => c.StartsWith("POST fixtures", StringComparison.Ordinal));

        // A new scale reads the plan from the start: nothing is kept.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/v1/plans/{id}/scale", new { scale = "1:50" })).StatusCode);
        await worker.RunOneAsync(CancellationToken.None);
        var fresh = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{id}");
        Assert.Equal(3, fresh!["fixtures"]!["fixtures"]!.AsArray().Count);
    }

    [Fact]
    public async Task Lists_plans_newest_first_and_serves_the_model_as_a_3d_file()
    {
        var steps = new FakeSteps();
        await using var platform = Platform(steps);
        using var client = platform.CreateClient();
        var id = (await Post(client, "1:100", HttpStatusCode.Accepted))["id"]!.GetValue<Guid>();

        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/v1/plans/{id}/model.glb")).StatusCode);
        await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None);

        var glb = await client.GetAsync($"/api/v1/plans/{id}/model.glb");
        Assert.Equal("model/gltf-binary", glb.Content.Headers.ContentType!.MediaType);
        Assert.Equal("glTF"u8.ToArray(), await glb.Content.ReadAsByteArrayAsync());
        var list = await client.GetFromJsonAsync<JsonArray>("/api/v1/plans");
        Assert.Equal(id, list![0]!["id"]!.GetValue<Guid>());
        Assert.Null(list[0]!["walls"]);
    }
}

public sealed class MaterialsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    [Fact]
    public Task The_builders_materials_are_kept_through_later_edits() => new PlansApiTests(database).CheckTheBuildersMaterialsAreKept();
}

public sealed class WallEditTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    [Fact]
    public Task A_wall_edit_keeps_the_fixtures_and_room_types_the_architect_gave() => new PlansApiTests(database).CheckAWallEditKeepsTheArchitectsWork();
}
