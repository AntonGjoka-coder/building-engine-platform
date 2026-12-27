using System.Text.Json;
using System.Text.Json.Nodes;
using BuildingEngine.Platform.Jobs;

namespace BuildingEngine.Platform.Plans;

/// <summary>
/// What the architect did to a plan that must outlive an edit of its walls. A wall edit reads the rooms, their types
/// and the fixtures again; without this the fixtures they placed and the types they chose would be thrown away with
/// the old answers. Kept as <c>{ fixtures, roomTypes: [{ x, y, type }] }</c>: the whole fixtures answer once they
/// edited it, and each room type they gave at a point inside its room, because the rooms are numbered again.
/// </summary>
public static class ArchitectWork
{
    /// <summary>The note a fixtures answer carries once the architect edited it (a deletion leaves no other trace).</summary>
    public const string FixturesNote = "The architect edited the fixtures.";

    /// <summary>
    /// The architect's work on the job as it stands, or null when there is none. Where an answer is missing (the job
    /// failed after an earlier wall edit) what that edit kept is kept on.
    /// </summary>
    public static JsonElement? Keep(PlanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var before = job.Kept is { } k ? JsonNode.Parse(k.GetRawText())!.AsObject() : null;
        var fixtures = job.Fixtures is { } f ? (Edited(f) ? JsonNode.Parse(f.GetRawText()) : null) : before?["fixtures"]?.DeepClone();
        var types = job.Rooms is { } rooms && job.RoomTypes is { } roomTypes ? TypesGiven(rooms, roomTypes) : before?["roomTypes"]?.DeepClone() as JsonArray ?? [];
        return fixtures is null && types.Count == 0
            ? null
            : JsonSerializer.SerializeToElement(new JsonObject { ["fixtures"] = fixtures, ["roomTypes"] = types });
    }

    /// <summary>The kept fixtures, each in the room it now stands in, or null when none were kept.</summary>
    public static JsonElement? Fixtures(JsonElement? kept, JsonElement rooms)
    {
        if (kept is not { } k || !k.TryGetProperty("fixtures", out var stored) || stored.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var answer = JsonNode.Parse(stored.GetRawText())!.AsObject();
        foreach (var fixture in answer["fixtures"]!.AsArray())
        {
            var at = fixture!["position"]!;
            fixture["roomId"] = RoomAt(rooms, at["x"]!.GetValue<double>(), at["y"]!.GetValue<double>());
        }

        return JsonSerializer.SerializeToElement(answer);
    }

    /// <summary>The room types with the ones the architect had given put back on the rooms that hold their points.</summary>
    public static JsonElement RoomTypes(JsonElement? kept, JsonElement rooms, JsonElement roomTypes)
    {
        if (kept is not { } k || !k.TryGetProperty("roomTypes", out var given))
        {
            return roomTypes;
        }

        foreach (var g in given.EnumerateArray())
        {
            if (RoomAt(rooms, g.GetProperty("x").GetDouble(), g.GetProperty("y").GetDouble()) is { } id
                && RoomTypeCorrection.Apply(roomTypes, rooms, id, g.GetProperty("type").GetString()!) is { } corrected)
            {
                roomTypes = corrected.RoomTypes;
            }
        }

        return roomTypes;
    }

    private static bool Edited(JsonElement fixtures) =>
        fixtures.TryGetProperty("notes", out var notes) && notes.EnumerateArray().Any(n => n.GetString() == FixturesNote)
        || fixtures.GetProperty("fixtures").EnumerateArray().Any(f => IsArchitects(f));

    private static bool IsArchitects(JsonElement e) => e.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() == "architect";

    private static JsonArray TypesGiven(JsonElement rooms, JsonElement roomTypes)
    {
        var given = new JsonArray();
        foreach (var typed in roomTypes.GetProperty("rooms").EnumerateArray().Where(IsArchitects))
        {
            var id = typed.GetProperty("roomId").GetInt32();
            var room = rooms.GetProperty("rooms").EnumerateArray().FirstOrDefault(r => r.GetProperty("id").GetInt32() == id);
            if (room.ValueKind == JsonValueKind.Object && PointInside(Outline(room)) is { } p)
            {
                given.Add(new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["type"] = typed.GetProperty("type").GetString() });
            }
        }

        return given;
    }

    /// <summary>The room along the walls' centrelines, so that a fixture mounted on a wall is still in its room.</summary>
    internal static List<(double X, double Y)> Outline(JsonElement room) =>
        room.TryGetProperty("centerline", out var line)
            ? [.. line.EnumerateArray().Select(p => (p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble()))]
            : [];

    internal static int? RoomAt(JsonElement rooms, double x, double y)
    {
        foreach (var room in rooms.GetProperty("rooms").EnumerateArray())
        {
            if (Inside(Outline(room), x, y))
            {
                return room.GetProperty("id").GetInt32();
            }
        }

        return null;
    }

    private static bool Inside(List<(double X, double Y)> outline, double x, double y)
    {
        var hit = false;
        for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
        {
            var (a, b) = (outline[i], outline[j]);
            if ((a.Y > y) != (b.Y > y) && x < ((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                hit = !hit;
            }
        }

        return hit;
    }

    /// <summary>The outline's centroid, or for a room whose centroid is outside it (an L), the middle of a corner's triangle that is inside.</summary>
    internal static (double X, double Y)? PointInside(List<(double X, double Y)> outline)
    {
        double area = 0, cx = 0, cy = 0;
        for (var i = 0; i < outline.Count; i++)
        {
            var (p, q) = (outline[i], outline[(i + 1) % outline.Count]);
            var cross = (p.X * q.Y) - (q.X * p.Y);
            area += cross;
            cx += (p.X + q.X) * cross;
            cy += (p.Y + q.Y) * cross;
        }

        if (Math.Abs(area) > 1e-9 && Inside(outline, cx / (3 * area), cy / (3 * area)))
        {
            return (cx / (3 * area), cy / (3 * area));
        }

        for (var i = 0; i < outline.Count; i++)
        {
            var (a, b, c) = (outline[i], outline[(i + 1) % outline.Count], outline[(i + 2) % outline.Count]);
            var middle = (X: (a.X + b.X + c.X) / 3, Y: (a.Y + b.Y + c.Y) / 3);
            if (Inside(outline, middle.X, middle.Y))
            {
                return middle;
            }
        }

        return null;
    }
}
