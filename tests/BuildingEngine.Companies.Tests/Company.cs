using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace BuildingEngine.Companies.Tests;

/// <summary>Stands in for the Platform and the Building service: every uploaded plan is the recorded typical floor.</summary>
public sealed class FakeEngine : HttpMessageHandler
{
    public Dictionary<Guid, JsonObject> Plans { get; } = [];

    public List<string> Calls { get; } = [];

    /// <summary>The symbols each upload carried.</summary>
    public List<string> Uploads { get; } = [];

    /// <summary>Why the Platform refuses uploads, or null when it takes them.</summary>
    public string? Refusal { get; set; }

    /// <summary>What an architect did to a plan before the company reads it.</summary>
    public Action<JsonObject>? Edit { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Calls)
        {
            Calls.Add($"{request.Method} {path}");
        }

        if (path == "/api/v1/building/glb")
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("glTF"u8.ToArray()) };
        }

        if (request.Method == HttpMethod.Post && path == "/api/v1/plans")
        {
            Uploads.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (Refusal is not null)
            {
                return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent(new JsonObject { ["detail"] = Refusal }.ToJsonString(), new MediaTypeHeaderValue("application/problem+json")) };
            }

            var plan = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Data", "floor.plan.json"), cancellationToken))!.AsObject();
            var id = Guid.NewGuid();
            plan["id"] = id;
            Edit?.Invoke(plan);
            Plans[id] = plan;
            return Json(plan);
        }

        if (path == "/api/v1/plans")
        {
            return Json(new JsonArray([.. Plans.Values.Select(p => (JsonNode)new JsonObject { ["id"] = p["id"]!.DeepClone() })]));
        }

        return path.Split('/') is [_, _, _, "plans", var plans, ..] && Plans.TryGetValue(Guid.Parse(plans), out var known) ? Json(known) : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), new MediaTypeHeaderValue("application/json")) };
}

public sealed class Service : IDisposable
{
    private readonly WebApplicationFactory<Program> factory;

    public Service(TestDatabase database, FakeEngine engine) => factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("ConnectionStrings:Companies", database.ConnectionString);
        b.UseSetting("RateLimits:SignInPerMinute", "1000");
        b.UseSetting("RateLimits:PublicPostsPerMinute", "1000");
        b.ConfigureServices(s => s.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(h => h.PrimaryHandler = engine)));
    });

    public User Visitor() => new(factory.CreateClient());

    public async Task<User> CompanyAsync(string name)
    {
        var owner = Visitor();
        await owner.PostAsync("account/register", new { company = name, name = "Pronari", email = $"{Guid.NewGuid():N}@example.com", password = "fjalekalim-prove" });
        return owner;
    }

    /// <summary>Someone the owner invited with a role, signed in.</summary>
    public async Task<User> InviteAsync(User owner, string role)
    {
        var roleId = (await owner.GetAsync("team"))["roles"]!.AsArray().First(r => r!["name"]!.GetValue<string>() == role)!["id"]!.GetValue<Guid>();
        var token = (await owner.PostAsync("team/users", new { name = role, email = $"{Guid.NewGuid():N}@example.com", roleId }))!["token"]!.GetValue<string>();
        var user = Visitor();
        await user.PostAsync($"account/invitations/{token}", new { password = "fjalekalim-prove" });
        return user;
    }

    public void Dispose() => factory.Dispose();
}

/// <summary>One browser, with its cookie.</summary>
public sealed class User(HttpClient http)
{
    public async Task<JsonNode> GetAsync(string path) => (await SendAsync(HttpMethod.Get, path, null))!;

    public async Task<(string Type, byte[] Bytes)> FileAsync(string path)
    {
        using var response = await CallAsync(HttpMethod.Get, path, null);
        response.EnsureSuccessStatusCode();
        return (response.Content.Headers.ContentType!.MediaType!, await response.Content.ReadAsByteArrayAsync());
    }

    public Task<JsonNode?> PostAsync(string path, object body) => SendAsync(HttpMethod.Post, path, body);

    public Task<JsonNode?> PutAsync(string path, object body) => SendAsync(HttpMethod.Put, path, body);

    public Task<JsonNode?> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path, null);

    /// <summary>The status of a call that should be refused, and why.</summary>
    public async Task<(HttpStatusCode Status, string Why)> RefusedAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await CallAsync(method, path, body);
        Assert.False(response.IsSuccessStatusCode, $"{method} {path} was allowed");
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonNode.Parse(text)!["detail"]?.GetValue<string>() ?? "" : "");
    }

    public async Task<Guid> ProjectAsync(string name = "Rezidenca") => (await PostAsync("projects", new { name }))!["id"]!.GetValue<Guid>();

    public async Task<Guid> FloorAsync(Guid project, int level)
    {
        using var file = new ByteArrayContent("%PDF"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var form = new MultipartFormDataContent { { file, "file", "kati.pdf" }, { new StringContent($"Kati {level}"), "name" }, { new StringContent($"{level}"), "level" }, { new StringContent("1:100"), "scale" } };
        using var response = await http.PostAsync(new Uri($"api/v1/projects/{project}/floors", UriKind.Relative), form);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!["id"]!.GetValue<Guid>();
    }

    /// <summary>Adds a floor from a picture of its plan.</summary>
    public async Task<HttpResponseMessage> PictureAsync(Guid project, string measure, string value)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent([0xFF, 0xD8, 0xFF]), "file", "banesa.jpg" }, { new StringContent("Kati 1"), "name" }, { new StringContent("1"), "level" }, { new StringContent(value), measure } };
        return await http.PostAsync(new Uri($"api/v1/projects/{project}/floors", UriKind.Relative), form);
    }

    public async Task<HttpResponseMessage> UploadAsync(string path, byte[] bytes)
    {
        using var file = new ByteArrayContent(bytes);
        using var form = new MultipartFormDataContent { { file, "file", "modeli.glb" } };
        return await http.PutAsync(new Uri($"api/v1/{path}", UriKind.Relative), form);
    }

    /// <summary>Sends a picture to a project, for these apartments or the whole building, or to an ad.</summary>
    public async Task<HttpResponseMessage> PhotoAsync(string of, byte[] file, byte[]? small, params Guid[] apartments)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(file), "file", "foto.jpg" }, { new StringContent("Salloni"), "caption" } };
        if (small is not null)
        {
            form.Add(new ByteArrayContent(small), "small", "foto.jpg");
        }

        foreach (var a in apartments)
        {
            form.Add(new StringContent(a.ToString()), "apartmentIds");
        }

        return await http.PostAsync(new Uri($"api/v1/{of}/photos", UriKind.Relative), form);
    }

    /// <summary>Confirms every drawing the reading was not sure of or did not know.</summary>
    public async Task NameAllAsync(Guid project)
    {
        var item = (await GetAsync("catalog")).AsArray().First(i => i!["match"]!.GetValue<string>() == "toilet")!["id"]!.GetValue<Guid>();
        while ((await GetAsync($"projects/{project}"))["components"]!.AsArray().FirstOrDefault(c => c!["unknown"]!.GetValue<bool>()) is { } c)
        {
            await PutAsync($"projects/{project}/floors/{c["floorId"]}/fixtures/{c["fixtureId"]}", new { itemId = item });
        }
    }

    /// <summary>A project of one floor, with a cost and prices, that clients see.</summary>
    public async Task<Guid> PublishedAsync(string name = "Rezidenca")
    {
        var project = await ProjectAsync(name);
        await FloorAsync(project, 1);
        await NameAllAsync(project);
        await PriceAllAsync();
        foreach (var stage in new[] { "review", "costing", "pricing" })
        {
            await MoveAsync(project, stage);
        }

        await PostAsync($"projects/{project}/prices", new { perSquareMeter = 1000, floorPremiumPercent = 0 });
        await MoveAsync(project, "published");
        return project;
    }

    /// <summary>Gives every catalog item a price of 10 and, where there is none, a norm of 2.</summary>
    public async Task PriceAllAsync()
    {
        foreach (var i in (await GetAsync("catalog")).AsArray())
        {
            var item = i!.AsObject().DeepClone().AsObject();
            item["price"] = 10;
            item["norm"] ??= 2;
            await PutAsync($"catalog/{i["id"]}", item);
        }
    }

    public Task MoveAsync(Guid project, string to, bool withoutCost = false) => PostAsync($"projects/{project}/stage", new { to, note = "Kontrollo derën.", withoutCost });

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body)
    {
        using var response = await CallAsync(method, path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }

    private async Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri($"api/v1/{path}", UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web) };
        return await http.SendAsync(request);
    }
}
