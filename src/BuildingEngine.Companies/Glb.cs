using System.Buffers.Binary;
using System.Text.Json;

namespace BuildingEngine.Companies;

/// <summary>A look at an uploaded 3D file before it is kept: a whole GLB that the pages can show without fetching anything else.</summary>
public static class Glb
{
    public const int MaxBytes = 15 * 1024 * 1024;

    private const uint Magic = 0x46546C67, JsonChunk = 0x4E4F534A;

    /// <summary>Extensions the pages cannot show the file without. Those it only uses, and does not require, are left out quietly.</summary>
    private static readonly HashSet<string> Known = new(["KHR_materials_unlit", "KHR_materials_emissive_strength", "KHR_materials_ior", "KHR_materials_specular", "KHR_materials_transmission",
        "KHR_materials_clearcoat", "KHR_materials_sheen", "KHR_materials_volume", "KHR_texture_transform", "KHR_mesh_quantization", "KHR_lights_punctual", "EXT_texture_webp"], StringComparer.Ordinal);

    /// <summary>Why the file cannot be taken; null when it can.</summary>
    public static string? Problem(byte[] file)
    {
        const string NotGlb = "Skedari nuk është model 3D në formatin GLB.";
        if (file.Length > MaxBytes)
        {
            return $"Modeli është më i madh se {MaxBytes / 1024 / 1024} MB.";
        }

        uint At(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(offset));
        if (file.Length < 20 || At(0) != Magic || At(4) != 2 || At(8) != file.Length || At(16) != JsonChunk || At(12) > file.Length - 20)
        {
            return NotGlb;
        }

        try
        {
            using var document = JsonDocument.Parse(file.AsMemory(20, (int)At(12)));
            var root = document.RootElement;
            IEnumerable<JsonElement> All(string name) => root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
            if (!All("meshes").Any())
            {
                return "Modeli është i zbrazët: nuk ka asnjë formë.";
            }

            if (All("buffers").Concat(All("images")).Any(x => x.TryGetProperty("uri", out var uri) && uri.GetString()?.StartsWith("data:", StringComparison.Ordinal) != true))
            {
                return "Modeli kërkon skedarë të tjerë. Ruajeni si një GLB të vetëm, me ngjyrat brenda.";
            }

            return All("extensionsRequired").Select(e => e.GetString() ?? "").FirstOrDefault(e => !Known.Contains(e)) is { } unknown
                ? $"Modeli është i ngjeshur me {unknown}, që nuk hapet këtu. Ruajeni pa ngjeshje." : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return NotGlb;
        }
    }
}
