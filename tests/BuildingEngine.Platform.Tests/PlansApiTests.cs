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

        public int PageCount { get; set; } = 1;

        /// <summary>The scale the page shows, or null when the Scale service cannot read one.</summary>
        public int? PageScale { get; set; } = 50;

        public bool DocumentsDown { get; set; }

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
                return Json(Upload, Upload == HttpStatusCode.Created
                    ? new { id = DocumentId, fileName = "flat.pdf", sha256 = "ab", pageCount = PageCount, duplicate = false }
                    : new { title = "Document rejected", detail = "The file is not a PDF." });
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
                    return Json(Openings, Openings == HttpStatusCode.OK
                        ? new { metersPerPoint = 0.035, openings = Array.Empty<object>(), notes = new[] { "canned openings" } }
                        : new { detail = "openings is down" });
                case "rooms":
                    // Rooms gets the walls and the openings.
                    Assert.Equal("canned", body!["walls"]!["notes"]![0]!.GetValue<string>());
                    Assert.Equal("canned openings", body["openings"]!["notes"]![0]!.GetValue<string>());
                    return Json(Rooms, Rooms == HttpStatusCode.OK
                        ? new { metersPerPoint = 0.035, rooms = Array.Empty<object>(), notes = new[] { "canned rooms" } }
                        : new { detail = "rooms is down" });
                default:
                    return Json(Walls, Walls == HttpStatusCode.OK
                        ? new { metersPerPoint = body!["metersPerPoint"]!.GetValue<double>(), walls = Array.Empty<object>(), notes = new[] { "canned" } }
                        : new { detail = "walls is down" });
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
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
        b.ConfigureServices(s =>
        {
            s.AddHttpClient<DocumentsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<WallsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<OpeningsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<RoomsClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
            s.AddHttpClient<ScaleClient>().ConfigurePrimaryHttpMessageHandler(() => steps);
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

        Assert.True(await platform.Services.GetRequiredService<PlanJobWorker>().RunOneAsync(CancellationToken.None));

        var plan = await client.GetFromJsonAsync<JsonObject>($"/api/v1/plans/{queued["id"]}");
        Assert.Equal("succeeded", plan!["status"]!.GetValue<string>());
        Assert.Equal("canned", plan["walls"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal(0.035278, plan["walls"]!["metersPerPoint"]!.GetValue<double>(), 6);
        Assert.Equal("given", plan["scaleSource"]!.GetValue<string>());
        Assert.Equal("1:50", plan["scaleReading"]!["scale"]!.GetValue<string>());
        Assert.Equal("canned openings", plan["openings"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal("canned rooms", plan["rooms"]!["notes"]![0]!.GetValue<string>());
        Assert.Equal(
            [
                "POST documents/api/v1/documents", $"GET documents/api/v1/documents/{DocumentId}/pages/1/vector", "POST scale/api/v1/scale/resolve",
                "POST walls/api/v1/walls/detect",
                "POST openings/api/v1/openings/classify", "POST rooms/api/v1/rooms/detect",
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
}
