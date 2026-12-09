using System.Text.Json;
using System.Text.Json.Nodes;

namespace BuildingEngine.Platform.Plans;

/// <summary>Body of <c>PUT /api/v1/plans/{id}/rooms/{roomId}/type</c>.</summary>
public sealed record SetRoomTypeRequest(string? Type);

/// <summary>The architect gives a room its type: the RoomTypes answer is changed for that room, and its labels become lessons.</summary>
public static class RoomTypeCorrection
{
    /// <summary>The types of room-types v1.</summary>
    public static readonly IReadOnlySet<string> Types = new HashSet<string>(
        ["bedroom", "living_room", "kitchen", "dining", "bathroom", "toilet", "corridor", "storage", "laundry", "balcony", "office", "stair", "garage", "technical", "other"],
        StringComparer.Ordinal);

    /// <summary>
    /// The RoomTypes answer with the room given this type by the architect, and the room's labels (each becomes a
    /// lesson). Null when the room is not in the plan.
    /// </summary>
    public static (JsonElement RoomTypes, IReadOnlyList<string> Labels)? Apply(JsonElement roomTypes, JsonElement rooms, int roomId, string type)
    {
        var room = rooms.GetProperty("rooms").EnumerateArray().FirstOrDefault(r => r.GetProperty("id").GetInt32() == roomId);
        if (room.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var labels = room.GetProperty("labels").EnumerateArray().Select(l => l.GetString() ?? string.Empty).Where(l => l.Length > 0).ToList();
        var answer = JsonNode.Parse(roomTypes.GetRawText())!.AsObject();
        var list = answer["rooms"]!.AsArray();
        var typed = new JsonObject
        {
            ["roomId"] = roomId,
            ["type"] = type,
            ["source"] = "architect",
            ["label"] = labels.FirstOrDefault(),
            ["confidence"] = 1.0,
            ["needsReview"] = false,
            ["evidence"] = "The architect gave this type.",
        };
        var index = list.Select((r, i) => (r, i)).FirstOrDefault(x => x.r!["roomId"]!.GetValue<int>() == roomId, (null, -1)).Item2;
        if (index >= 0)
        {
            list[index] = typed;
        }
        else
        {
            list.Add(typed);
        }

        return (JsonSerializer.SerializeToElement(answer), labels);
    }
}
