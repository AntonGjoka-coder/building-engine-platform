using System.Text.Json;
using System.Text.Json.Nodes;

namespace BuildingEngine.Platform.Plans;

/// <summary>One layer of a wall, a floor or a ceiling: what it is made of, in the builder's words, and how thick it is.</summary>
public sealed record BuildLayer(string? Material, double? ThicknessMeters);

/// <summary>
/// What a room's floor and ceiling are built of, each from the top down, and the company's catalog items chosen to finish
/// its floor and its walls, which only the company's service knows.
/// </summary>
public sealed record EditedRoomBuild(int RoomId, IReadOnlyList<BuildLayer>? Floor, IReadOnlyList<BuildLayer>? Ceiling, string? FloorOption = null, string? WallOption = null);

/// <summary>Body of <c>PUT /api/v1/plans/{id}/room-builds</c>: every room whose floor or ceiling the builder described.</summary>
public sealed record SetRoomBuildsRequest(IReadOnlyList<EditedRoomBuild>? Rooms);

/// <summary>
/// The materials the builder gives the plan. A wall's layers are kept on the wall (<c>build</c>) and a door's or
/// window's material on the opening (<c>material</c>), because walls and openings go through every edit by their ids.
/// Rooms are numbered again whenever a wall changes, so theirs are kept apart, each at a point inside its room.
/// </summary>
public static class Build
{
    public const int MaxLayers = 12;
    public const int MaxMaterialLength = 80;
    public const int MaxOptionLength = 64;
    private const double MaxThickness = 2.0;

    /// <summary>What is wrong with the layers, or null when they can be kept.</summary>
    public static string? Problem(IReadOnlyList<BuildLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        return layers.Count > MaxLayers ? $"At most {MaxLayers} layers."
            : layers.Any(l => l is null || !IsMaterial(l.Material)) ? $"Each layer needs a material of at most {MaxMaterialLength} characters."
            : layers.Any(l => l.ThicknessMeters is not { } t || !double.IsFinite(t) || t <= 0 || t > MaxThickness) ? $"Each layer needs a thickness above 0 and at most {MaxThickness} m."
            : null;
    }

    public static bool IsMaterial(string? material) => !string.IsNullOrWhiteSpace(material) && material.Trim().Length <= MaxMaterialLength;

    public static JsonArray ToJson(IReadOnlyList<BuildLayer> layers) =>
        new([.. layers.Select(l => new JsonObject { ["material"] = l.Material!.Trim(), ["thicknessMeters"] = Math.Round(l.ThicknessMeters!.Value, 4) })]);

    /// <summary>The rooms' layers as they are stored: <c>[{ x, y, floor, ceiling, floorOption, wallOption }]</c>, at a point inside each room.</summary>
    public static JsonElement? Store(JsonElement rooms, IReadOnlyList<EditedRoomBuild> edited, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(edited);
        problem = null;
        var stored = new JsonArray();
        var seen = new HashSet<int>();
        foreach (var e in edited)
        {
            var room = rooms.GetProperty("rooms").EnumerateArray().FirstOrDefault(r => r.GetProperty("id").GetInt32() == e.RoomId);
            if (room.ValueKind != JsonValueKind.Object || !seen.Add(e.RoomId) || ArchitectWork.PointInside(ArchitectWork.Outline(room)) is not { } at)
            {
                problem = $"The plan has no room {e.RoomId}, or it is sent twice.";
                return null;
            }

            var (floor, ceiling) = (e.Floor ?? [], e.Ceiling ?? []);
            if ((Problem(floor) ?? Problem(ceiling)) is { } wrong)
            {
                problem = wrong;
                return null;
            }

            if (e.FloorOption is { Length: > MaxOptionLength } || e.WallOption is { Length: > MaxOptionLength })
            {
                problem = $"A room's options are named in at most {MaxOptionLength} characters.";
                return null;
            }

            var (floorOption, wallOption) = (Chosen(e.FloorOption), Chosen(e.WallOption));
            if (floor.Count + ceiling.Count > 0 || floorOption is not null || wallOption is not null)
            {
                stored.Add(new JsonObject { ["x"] = at.X, ["y"] = at.Y, ["floor"] = ToJson(floor), ["ceiling"] = ToJson(ceiling), ["floorOption"] = floorOption, ["wallOption"] = wallOption });
            }
        }

        return JsonSerializer.SerializeToElement(stored);
    }

    /// <summary>
    /// The stored layers by the rooms as they are numbered now: <c>[{ roomId, floor, ceiling, floorOption, wallOption }]</c>. Where a wall was
    /// taken out and two rooms became one, the first one's layers are shown. Null until the rooms are read.
    /// </summary>
    public static JsonElement? ByRoom(JsonElement? stored, JsonElement? rooms)
    {
        if (rooms is not { } r)
        {
            return null;
        }

        var shown = new JsonArray();
        var seen = new HashSet<int>();
        foreach (var b in stored?.EnumerateArray() ?? default)
        {
            if (ArchitectWork.RoomAt(r, b.GetProperty("x").GetDouble(), b.GetProperty("y").GetDouble()) is { } id && seen.Add(id))
            {
                shown.Add(new JsonObject { ["roomId"] = id, ["floor"] = JsonNode.Parse(b.GetProperty("floor").GetRawText()), ["ceiling"] = JsonNode.Parse(b.GetProperty("ceiling").GetRawText()), ["floorOption"] = Option(b, "floorOption"), ["wallOption"] = Option(b, "wallOption") });
            }
        }

        return JsonSerializer.SerializeToElement(shown);
    }

    private static string? Chosen(string? option) => string.IsNullOrWhiteSpace(option) ? null : option.Trim();

    /// <summary>Rooms stored before there were options have none.</summary>
    private static string? Option(JsonElement stored, string name) => stored.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
}
