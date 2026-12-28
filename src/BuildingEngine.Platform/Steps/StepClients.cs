using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BuildingEngine.Platform.Steps;

public sealed class ServiceOptions
{
    public Uri DocumentsUrl { get; set; } = new("http://localhost:5101");

    public Uri WallsUrl { get; set; } = new("http://localhost:5102");

    public Uri OpeningsUrl { get; set; } = new("http://localhost:5103");

    public Uri RoomsUrl { get; set; } = new("http://localhost:5104");

    public Uri ScaleUrl { get; set; } = new("http://localhost:5105");

    public Uri RoomTypesUrl { get; set; } = new("http://localhost:5106");

    public Uri BuildingUrl { get; set; } = new("http://localhost:5107");

    public Uri FixturesUrl { get; set; } = new("http://localhost:5108");

    public Uri HeightsUrl { get; set; } = new("http://localhost:5109");
}

/// <summary>A step service answered. <see cref="Permanent"/> when it refused the input (4xx): trying again will not help.</summary>
public sealed class StepFailedException(string message, bool permanent, Exception? inner = null) : Exception(message, inner)
{
    public bool Permanent { get; } = permanent;
}

/// <param name="ScaleRatio">The N of the 1:N a page made from a picture is drawn at; null for a PDF.</param>
public sealed record UploadedDocument(Guid Id, string FileName, string Sha256, int PageCount, bool Duplicate, int? ScaleRatio = null);

/// <summary>The Documents service: stores uploads and serves their pages as vector-page v1.</summary>
public sealed class DocumentsClient(HttpClient http)
{
    public async Task<UploadedDocument> UploadAsync(Stream content, string fileName, CancellationToken ct, double? areaM2 = null, double? widthM = null)
    {
        using var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { file, "file", fileName } };
        foreach (var (name, value) in new[] { ("areaM2", areaM2), ("widthM", widthM) })
        {
            if (value is { } given)
            {
                form.Add(new StringContent(given.ToString(System.Globalization.CultureInfo.InvariantCulture)), name);
            }
        }

        using var response = await http.PostAsync(new Uri("api/v1/documents", UriKind.Relative), form, ct);
        await StepClient.EnsureSuccessAsync(response, "documents", ct);
        return (await response.Content.ReadFromJsonAsync<UploadedDocument>(StepClient.Json, ct))!;
    }

    /// <summary>The page as the Documents service sends it; the platform passes it on without reading it.</summary>
    public async Task<JsonElement> GetVectorPageAsync(Guid documentId, int page, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri($"api/v1/documents/{documentId}/pages/{page}/vector", UriKind.Relative), ct);
        await StepClient.EnsureSuccessAsync(response, "documents", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Scale service: vector page in, scale-resolution v1 out.</summary>
public sealed class ScaleClient(HttpClient http)
{
    public async Task<JsonElement> ResolveAsync(JsonElement vectorPage, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/scale/resolve", UriKind.Relative), new { page = vectorPage }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "scale", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Walls service: vector page in, wall-candidates v1 out.</summary>
public sealed class WallsClient(HttpClient http)
{
    /// <param name="lessons">Layers the architect showed are not walls, as <c>{ layer }</c>, oldest first.</param>
    public async Task<JsonElement> DetectAsync(JsonElement vectorPage, double metersPerPoint, IEnumerable<object> lessons, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/walls/detect", UriKind.Relative), new { page = vectorPage, metersPerPoint, lessons }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "walls", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Openings service: vector page and wall-candidates v1 in, opening-candidates v1 out.</summary>
public sealed class OpeningsClient(HttpClient http)
{
    /// <param name="lessons">Opening kinds the architect gave gap signatures, as <c>{ signature, kind }</c>, oldest first.</param>
    public async Task<JsonElement> ClassifyAsync(JsonElement vectorPage, JsonElement walls, IEnumerable<object> lessons, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/openings/classify", UriKind.Relative), new { page = vectorPage, walls, lessons }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "openings", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Rooms service: vector page, wall-candidates v1 and opening-candidates v1 in, room-candidates v1 out.</summary>
public sealed class RoomsClient(HttpClient http)
{
    public async Task<JsonElement> DetectAsync(JsonElement vectorPage, JsonElement walls, JsonElement openings, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/rooms/detect", UriKind.Relative), new { page = vectorPage, walls, openings }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "rooms", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The RoomTypes service: room-candidates v1 and the architect's lessons in, room-types v1 out.</summary>
public sealed class RoomTypesClient(HttpClient http)
{
    public async Task<JsonElement> ClassifyAsync(JsonElement rooms, IEnumerable<object> lessons, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/room-types/classify", UriKind.Relative), new { rooms, lessons }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "room types", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Fixtures service: page, rooms, walls, room types and the architect's lessons in, fixture-candidates v1 out.</summary>
public sealed class FixturesClient(HttpClient http)
{
    public async Task<JsonElement> DetectAsync(JsonElement vectorPage, JsonElement rooms, JsonElement walls, JsonElement roomTypes, IEnumerable<object> lessons, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/fixtures/detect", UriKind.Relative), new { page = vectorPage, rooms, walls, roomTypes, lessons }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "fixtures", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }

    /// <summary>The fixture types with their category and usual size.</summary>
    public async Task<JsonElement> CatalogAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri("api/v1/fixtures/catalog", UriKind.Relative), ct);
        await StepClient.EnsureSuccessAsync(response, "fixtures", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Heights service: page, walls and rooms in, plan-heights v1 (the heights the plan writes down) out.</summary>
public sealed class HeightsClient(HttpClient http)
{
    public async Task<JsonElement> ReadAsync(JsonElement vectorPage, JsonElement walls, JsonElement rooms, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/heights/read", UriKind.Relative), new { page = vectorPage, walls, rooms }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "heights", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }
}

/// <summary>The Building service: the steps' answers in, building-model v1 out; a model in, a 3D file (binary glTF) out.</summary>
public sealed class BuildingClient(HttpClient http)
{
    public async Task<JsonElement> AssembleAsync(JsonElement walls, JsonElement openings, JsonElement rooms, JsonElement roomTypes, JsonElement? fixtures, JsonElement? planHeights, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/building/assemble", UriKind.Relative), new { walls, openings, rooms, roomTypes, fixtures, planHeights }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "building", ct);
        return await response.Content.ReadFromJsonAsync<JsonElement>(StepClient.Json, ct);
    }

    public async Task<byte[]> GlbAsync(JsonElement model, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/building/glb", UriKind.Relative), new { model }, StepClient.Json, ct);
        await StepClient.EnsureSuccessAsync(response, "building", ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
}

internal static class StepClient
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, string service, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var detail = await ReadDetailAsync(response, ct);
        var permanent = (int)response.StatusCode is >= 400 and < 500
            && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
        throw new StepFailedException($"The {service} service answered {(int)response.StatusCode}: {detail}", permanent);
    }

    private static async Task<string> ReadDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return problem.RootElement.TryGetProperty("detail", out var d) && d.GetString() is { Length: > 0 } detail ? detail : response.ReasonPhrase ?? "error";
        }
        catch (JsonException)
        {
            return response.ReasonPhrase ?? "error";
        }
    }
}
