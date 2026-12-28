using System.Text.Json;
using System.Text.Json.Nodes;

namespace BuildingEngine.Platform.Plans;

public sealed record FixturePoint(double X, double Y);

/// <summary>
/// One fixture as the editor sends it back, in the page frame of fixture-candidates v1. <see cref="Id"/> is null for a
/// fixture the architect added. <see cref="Confirmed"/> marks a proposal the architect checked and kept as it is.
/// Size, heights and mount left out keep the detected ones, or take the type's usual ones when the type changes.
/// <see cref="ObjectId"/> is the company's own object it is, which only the company's service knows; left out, it is none.
/// </summary>
public sealed record EditedFixture(int? Id, string? Type, FixturePoint? Position, double? Facing, double? Width, double? Depth, double? Height,
    double? Elevation, int? RoomId, bool? Confirmed, string? Mount = null, string? ObjectId = null);

/// <summary>Body of <c>PUT /api/v1/plans/{id}/fixtures</c>: every fixture of the plan as the architect left it.</summary>
public sealed record SetFixturesRequest(IReadOnlyList<EditedFixture>? Fixtures);

/// <summary>A lesson for the Fixtures step: a drawing's signature or a code is this type ("none": not a fixture).</summary>
public sealed record FixtureTeaching(string? Signature, string? Code, string Type);

/// <summary>
/// The architect's fixtures replace the Fixtures answer. What they changed becomes the step's lessons: a detected
/// fixture whose type changed (or that the architect confirmed) teaches its drawing's signature, or the code that named
/// it, that type; a detected fixture they deleted teaches that it is not a fixture. Moves and turns are kept for this
/// plan only.
/// </summary>
public static class FixtureCorrection
{
    public const string NotAFixture = "none";

    private static readonly string[] Sizes = ["width", "depth", "height", "elevation"];

    private static readonly string[] Names = ["mount", "objectId"];

    public static (JsonElement Fixtures, IReadOnlyList<FixtureTeaching> Lessons)? Apply(JsonElement stored, IReadOnlyList<EditedFixture> edited, JsonElement catalog, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(edited);
        problem = null;
        var kinds = catalog.EnumerateArray().ToDictionary(k => k.GetProperty("type").GetString()!, k => k, StringComparer.Ordinal);
        var answer = JsonNode.Parse(stored.GetRawText())!.AsObject();
        var before = answer["fixtures"]!.AsArray().Select(f => f!.AsObject()).ToDictionary(f => f["id"]!.GetValue<int>());
        var lessons = new List<FixtureTeaching>();
        var result = new JsonArray();
        var seen = new HashSet<int>();
        var nextId = before.Count == 0 ? 1 : before.Keys.Max() + 1;

        foreach (var e in edited)
        {
            if (e.Type is not { } type || !kinds.TryGetValue(type, out var kind))
            {
                problem = $"Each fixture needs a type, one of: {string.Join(", ", kinds.Keys)}.";
                return null;
            }

            if (e.Position is not { } position || !double.IsFinite(position.X) || !double.IsFinite(position.Y))
            {
                problem = "Each fixture needs a position.";
                return null;
            }

            if (e.Width is <= 0 or > 20 || e.Depth is <= 0 or > 20 || e.Height is <= 0 or > 10 || e.Elevation is < 0 or > 10 || e.Facing is { } f && !double.IsFinite(f))
            {
                problem = "Width, depth and height are above 0 m; elevation is 0 m or more.";
                return null;
            }

            if (e.Mount is not (null or "floor" or "wall" or "ceiling") || e.ObjectId is { Length: 0 or > 64 })
            {
                problem = "A fixture is mounted on the floor, a wall or the ceiling, and its object is named in 1 to 64 characters.";
                return null;
            }

            JsonObject fixture;
            JsonObject? old = null;
            if (e.Id is { } id)
            {
                if (!before.TryGetValue(id, out old) || !seen.Add(id))
                {
                    problem = $"The plan has no fixture {id}, or it is sent twice.";
                    return null;
                }

                fixture = (JsonObject)old.DeepClone();
            }
            else
            {
                fixture = new JsonObject
                {
                    ["id"] = nextId++, ["signature"] = null, ["label"] = null, ["roomId"] = null, ["facing"] = 0.0,
                    ["width"] = kind.GetProperty("width").GetDouble(), ["depth"] = kind.GetProperty("depth").GetDouble(),
                };
            }

            var oldType = old?["type"]?.GetValue<string>();
            var typeChanged = old is null || oldType != type;
            if (typeChanged)
            {
                fixture["height"] = kind.GetProperty("height").GetDouble();
                fixture["elevation"] = kind.GetProperty("elevation").GetDouble();
                fixture["mount"] = kind.GetProperty("mount").GetString();
                if (old is not null && old["signature"] is null)
                {
                    // A fixture placed at a code keeps its place but takes the new type's usual size.
                    fixture["width"] = kind.GetProperty("width").GetDouble();
                    fixture["depth"] = kind.GetProperty("depth").GetDouble();
                }
            }

            fixture["type"] = type;
            fixture["category"] = kind.GetProperty("category").GetString();
            fixture["position"] = new JsonObject { ["x"] = Math.Round(position.X, 3), ["y"] = Math.Round(position.Y, 3) };
            if (e.Facing is { } facing)
            {
                fixture["facing"] = Math.Round(((facing % 360) + 360) % 360, 3) % 360;
            }

            fixture["width"] = e.Width ?? fixture["width"]!.GetValue<double>();
            fixture["depth"] = e.Depth ?? fixture["depth"]!.GetValue<double>();
            fixture["height"] = e.Height ?? fixture["height"]!.GetValue<double>();
            fixture["elevation"] = e.Elevation ?? fixture["elevation"]!.GetValue<double>();
            fixture["mount"] = e.Mount ?? fixture["mount"]!.GetValue<string>();
            fixture["objectId"] = e.ObjectId;
            if (e.RoomId is { } room)
            {
                fixture["roomId"] = room;
            }

            var changed = old is null || typeChanged || e.Confirmed == true || Moved(old, fixture);
            if (changed)
            {
                fixture["source"] = "architect";
                fixture["confidence"] = 1.0;
                fixture["needsReview"] = false;
                fixture["evidence"] = old is null ? "The architect added it." : typeChanged ? $"The architect made it a {type}." : "The architect checked it.";
            }

            // Learn from detected fixtures the architect named: by drawing, or by the code written for it.
            if (old is not null && (typeChanged || e.Confirmed == true) && Teach(old, type) is { } lesson)
            {
                lessons.Add(lesson);
            }

            result.Add(fixture);
        }

        foreach (var (id, old) in before)
        {
            if (!seen.Contains(id) && old["source"]?.GetValue<string>() != "architect" && Teach(old, NotAFixture) is { } lesson)
            {
                lessons.Add(lesson);
            }
        }

        answer["fixtures"] = result;
        var notes = answer["notes"] as JsonArray ?? [];
        if (!notes.Any(n => n?.GetValue<string>() == ArchitectWork.FixturesNote))
        {
            notes.Add(ArchitectWork.FixturesNote);
        }

        answer["notes"] = notes.DeepClone();
        return (JsonSerializer.SerializeToElement(answer), lessons);
    }

    /// <summary>True when the architect moved, turned, resized or re-roomed a fixture (beyond rounding).</summary>
    private static bool Moved(JsonObject a, JsonObject b)
    {
        static double N(JsonObject o, string key) => o[key]?.GetValue<double>() ?? double.NaN;
        static double P(JsonObject o, string axis) => o["position"]![axis]!.GetValue<double>();
        var turn = Math.Abs(N(a, "facing") - N(b, "facing")) % 360;
        return Math.Abs(P(a, "x") - P(b, "x")) > 0.01 || Math.Abs(P(a, "y") - P(b, "y")) > 0.01 || Math.Min(turn, 360 - turn) > 0.01
            || Sizes.Any(k => Math.Abs(N(a, k) - N(b, k)) > 1e-4)
            || a["roomId"]?.GetValue<int>() != b["roomId"]?.GetValue<int>()
            || Names.Any(k => a[k]?.GetValue<string>() != b[k]?.GetValue<string>());
    }

    private static FixtureTeaching? Teach(JsonObject detected, string type) =>
        detected["signature"]?.GetValue<string>() is { Length: > 0 } signature ? new FixtureTeaching(signature, null, type)
        : detected["label"]?.GetValue<string>() is { Length: > 0 } code ? new FixtureTeaching(null, code, type)
        : null;
}
