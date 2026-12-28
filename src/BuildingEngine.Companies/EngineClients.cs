using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BuildingEngine.Companies;

/// <summary>The Platform, which reads the plans. It has no sign-in of its own: only this service may reach it.</summary>
public sealed class PlatformClient(HttpClient http)
{
    public async Task<JsonElement> UploadAsync(IFormFile file, string? scale, int page, IReadOnlyDictionary<string, string> symbols, CancellationToken ct, double? areaM2 = null, double? widthM = null)
    {
        await using var stream = file.OpenReadStream();
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { content, "file", file.FileName }, { new StringContent(page.ToString(System.Globalization.CultureInfo.InvariantCulture)), "page" } };
        if (symbols.Count > 0)
        {
            form.Add(new StringContent(JsonSerializer.Serialize(symbols)), "symbols");
        }

        if (!string.IsNullOrWhiteSpace(scale))
        {
            form.Add(new StringContent(scale.Trim()), "scale");
        }

        foreach (var (name, value) in new[] { ("areaM2", areaM2), ("widthM", widthM) })
        {
            if (value is { } given)
            {
                form.Add(new StringContent(given.ToString(System.Globalization.CultureInfo.InvariantCulture)), name);
            }
        }

        using var response = await http.PostAsync(new Uri("api/v1/plans", UriKind.Relative), form, ct);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await response.Content.ReadAsStringAsync(ct);
            throw new RefusedException((int)response.StatusCode is >= 400 and < 500 ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status503ServiceUnavailable,
                $"Plani nuk u pranua: {Detail(problem)}");
        }

        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<JsonElement?> PlanAsync(Guid id, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri($"api/v1/plans/{id}", UriKind.Relative), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<JsonElement> GetAsync(string path, CancellationToken ct) => await http.GetFromJsonAsync<JsonElement>(new Uri(path, UriKind.Relative), ct);

    /// <summary>Passes a request on and its answer back, without the caller's cookies.</summary>
    public async Task ForwardAsync(HttpContext context, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), new Uri(path, UriKind.Relative));
        if (HttpMethods.IsPut(context.Request.Method))
        {
            request.Content = new StreamContent(context.Request.Body);
            if (MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type))
            {
                request.Content.Headers.ContentType = type;
            }
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        await response.Content.CopyToAsync(context.Response.Body, ct);
    }

    /// <summary>What the Documents service says of a picture it cannot use, as people here read it.</summary>
    private static readonly (string Said, string Shown)[] PictureProblems =
    [
        ("No walls were found", "në foto nuk u gjetën mure. Fotoja duhet ta tregojë planin drejt nga lart, me muret e mbushura me një ngjyrë të errët ose gri."),
        ("A picture has no scale", "për një foto jepni sipërfaqen e përgjithshme ose gjerësinë e planit."),
        ("The area has to be", "sipërfaqja duhet të jetë nga 10 deri në 5000 m² dhe gjerësia nga 2 deri në 200 m."),
        ("The picture ", "fotoja është tepër e madhe ose nuk lexohet."),
    ];

    private static string Detail(string problem)
    {
        try
        {
            using var json = JsonDocument.Parse(problem);
            var detail = json.RootElement.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
            return PictureProblems.FirstOrDefault(p => detail.Contains(p.Said, StringComparison.Ordinal)).Shown ?? detail;
        }
        catch (JsonException)
        {
            return "";
        }
    }
}

/// <summary>The Building service, which makes the 3D file of one apartment.</summary>
public sealed class BuildingClient(HttpClient http)
{
    public async Task<byte[]> GlbAsync(Snapshot part, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(new Uri("api/v1/building/glb", UriKind.Relative), new { model = part.ToModel() }, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
}
