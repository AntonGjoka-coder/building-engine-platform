using System.Text.Json;
using System.Text.Json.Nodes;

namespace BuildingEngine.Platform.Plans;

public sealed record WallPoint(double X, double Y);

/// <summary>
/// An opening as the editor sends it back: its jambs in the page frame (projected onto its wall), its kind, and the
/// detected opening's id when it is one. <see cref="Confirmed"/> marks a detected opening the architect checked.
/// <see cref="Material"/> is what it is made of: left out it stays as it was, empty takes it away.
/// <see cref="Sill"/> and <see cref="Head"/> are how high above the floor it begins and ends, in metres: left out they
/// stay as they were given, or as the plan and the usual heights say. <see cref="Option"/> is the company's catalog item
/// chosen for it, which only the company's service knows; it is left out and taken away as the material is.
/// </summary>
public sealed record EditedOpening(int? Id, string? Kind, WallPoint? Start, WallPoint? End, bool? Confirmed, string? Material = null, double? Sill = null, double? Head = null, string? Option = null);

/// <summary>
/// A wall as the editor sends it back, in the page frame of wall-candidates v1 (points). <see cref="Id"/> is the
/// detected wall's id, or null for a wall the architect drew. A thickness left out keeps the detected one.
/// <see cref="Build"/> is its layers from the left face (looking from start to end) to the right, which add up to its
/// thickness: left out they stay as they were, empty takes them away. <see cref="HeightMeters"/> left out stays as it was
/// given, or is the storey's.
/// </summary>
public sealed record EditedWall(int? Id, WallPoint? Start, WallPoint? End, double? ThicknessMeters, IReadOnlyList<EditedOpening>? Openings, IReadOnlyList<BuildLayer>? Build = null, double? HeightMeters = null);

/// <summary>Body of <c>PUT /api/v1/plans/{id}/walls</c>: every wall of the plan, with its openings, as the architect left it.</summary>
public sealed record SetWallsRequest(IReadOnlyList<EditedWall>? Walls);

/// <summary>Lessons from an edit: opening kinds by gap signature, and layers whose lines are not walls.</summary>
public sealed record WallTeachings(IReadOnlyList<(string Signature, string Kind)> Openings, IReadOnlyList<string> NotWallLayers);

/// <summary>
/// The architect's walls and openings replace the Walls and Openings answers: walls moved, added, deleted or made
/// thicker, openings added, deleted, moved or given another kind. What can be learned becomes lessons:
/// <list type="bullet">
/// <item>A detected opening the architect gave another kind (or confirmed) teaches its gap signature that kind.</item>
/// <item>A detected wall the architect deleted teaches that its layers are not walls, but only layers no kept wall is
/// drawn on and whose name does not say wall: deleting one wrong wall on the walls layer must not unlearn every wall.</item>
/// </list>
/// Moves, new walls and new openings are kept for this plan only.
/// </summary>
public static class WallCorrection
{
    public static readonly string[] Kinds = ["door", "window", "passage"];

    private const double MinThickness = 0.02;
    private const double MaxThickness = 2.0;
    private const double MinHeight = 0.2;
    private const double MaxHeight = 10;

    /// <summary>The lowest an opening may be, between its sill and its head.</summary>
    private const double MinOpeningHeight = 0.1;

    /// <summary>How far a wall's layers may be from its thickness: rounding, no more.</summary>
    private const double BuildTolerance = 0.0015;

    public static (JsonElement Walls, JsonElement Openings, WallTeachings Lessons)? Apply(
        JsonElement storedWalls, JsonElement storedOpenings, IReadOnlyList<EditedWall> edited, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(edited);
        problem = null;
        var metersPerPoint = storedWalls.GetProperty("metersPerPoint").GetDouble();
        var wallsAnswer = JsonNode.Parse(storedWalls.GetRawText())!.AsObject();
        var openingsAnswer = JsonNode.Parse(storedOpenings.GetRawText())!.AsObject();
        var wallsBefore = wallsAnswer["walls"]!.AsArray().Select(w => w!.AsObject()).ToDictionary(w => w["id"]!.GetValue<int>());
        var openingsBefore = openingsAnswer["openings"]!.AsArray().Select(o => o!.AsObject()).ToDictionary(o => o["id"]!.GetValue<int>());
        var seenWalls = new HashSet<int>();
        var seenOpenings = new HashSet<int>();
        var walls = new JsonArray();
        var openings = new JsonArray();
        var openingLessons = new List<(string, string)>();
        int segmentIds = 0, gapIds = 0;

        foreach (var e in edited)
        {
            if (e.Start is not { } start || e.End is not { } end || !Finite(start) || !Finite(end))
            {
                problem = "Each wall needs a start and an end.";
                return null;
            }

            var length = Distance(start, end);
            if (length * metersPerPoint < 0.05)
            {
                problem = "A wall is at least 5 cm long.";
                return null;
            }

            JsonObject? old = null;
            if (e.Id is { } wallId && (!wallsBefore.TryGetValue(wallId, out old) || !seenWalls.Add(wallId)))
            {
                problem = $"The plan has no wall {wallId}, or it is sent twice.";
                return null;
            }

            var thicknessMeters = e.ThicknessMeters ?? old?["thicknessMeters"]?.GetValue<double>();
            if (thicknessMeters is not { } t || !double.IsFinite(t) || t < MinThickness || t > MaxThickness)
            {
                problem = $"Each new wall needs a thickness from {MinThickness} m to {MaxThickness} m.";
                return null;
            }

            if (e.HeightMeters is { } h && !(h >= MinHeight && h <= MaxHeight))
            {
                problem = $"A wall is from {MinHeight} m to {MaxHeight} m high.";
                return null;
            }

            if (e.Build is { Count: > 0 } layers)
            {
                problem = Build.Problem(layers)
                    ?? (Math.Abs(layers.Sum(l => l.ThicknessMeters!.Value) - t) > BuildTolerance ? "A wall's layers must add up to its thickness." : null);
                if (problem is not null)
                {
                    return null;
                }
            }

            // The openings along the wall, as distances from its start, in order and apart.
            var (ux, uy) = ((end.X - start.X) / length, (end.Y - start.Y) / length);
            var gaps = new List<(double From, double To, EditedOpening Opening, JsonObject? Old)>();
            foreach (var o in e.Openings ?? [])
            {
                if (o.Kind is not { } kind || !Kinds.Contains(kind) || o.Start is not { } a || o.End is not { } b || !Finite(a) || !Finite(b))
                {
                    problem = $"Each opening needs a start, an end and a kind ({string.Join(", ", Kinds)}).";
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(o.Material) && !Build.IsMaterial(o.Material))
                {
                    problem = $"An opening's material is at most {Build.MaxMaterialLength} characters.";
                    return null;
                }

                if (o.Option is { Length: > Build.MaxOptionLength })
                {
                    problem = $"An opening's option is named in at most {Build.MaxOptionLength} characters.";
                    return null;
                }

                if ((o.Sill is null) != (o.Head is null) || (o.Sill is { } low && !(low >= 0 && o.Head - low >= MinOpeningHeight && o.Head <= MaxHeight)))
                {
                    problem = $"An opening's sill and head are given together, the head at least {MinOpeningHeight} m above the sill.";
                    return null;
                }

                JsonObject? detected = null;
                if (o.Id is { } openingId && (!openingsBefore.TryGetValue(openingId, out detected) || !seenOpenings.Add(openingId)))
                {
                    problem = $"The plan has no opening {openingId}, or it is sent twice.";
                    return null;
                }

                double Along(WallPoint p) => Math.Clamp(((p.X - start.X) * ux) + ((p.Y - start.Y) * uy), 0, length);
                var (from, to) = (Math.Min(Along(a), Along(b)), Math.Max(Along(a), Along(b)));
                if ((to - from) * metersPerPoint < 0.1)
                {
                    problem = "An opening is at least 10 cm wide and lies on its wall.";
                    return null;
                }

                gaps.Add((from, to, o, detected));
            }

            gaps.Sort((p, q) => p.From.CompareTo(q.From));
            for (var i = 1; i < gaps.Count; i++)
            {
                if (gaps[i].From < gaps[i - 1].To - 1e-6)
                {
                    problem = "Openings on one wall must not overlap.";
                    return null;
                }
            }

            var id = walls.Count + 1;
            JsonObject Point(double along) => new() { ["x"] = Math.Round(start.X + (ux * along), 2), ["y"] = Math.Round(start.Y + (uy * along), 2) };
            var segments = new JsonArray();
            var wallGaps = new JsonArray();
            var cursor = 0.0;
            foreach (var (from, to, o, detected) in gaps)
            {
                if (from - cursor > 1e-6)
                {
                    segments.Add(new JsonObject { ["id"] = ++segmentIds, ["start"] = Point(cursor), ["end"] = Point(from), ["lengthMeters"] = Meters(from - cursor) });
                }

                var gapId = ++gapIds;
                wallGaps.Add(new JsonObject { ["id"] = gapId, ["start"] = Point(from), ["end"] = Point(to), ["widthMeters"] = Meters(to - from) });

                var kind = o.Kind!;
                var oldKind = detected?["kind"]?.GetValue<string>();
                var opening = detected is null
                    ? new JsonObject { ["swing"] = null }
                    : (JsonObject)detected.DeepClone();
                opening["id"] = openings.Count + 1;
                opening["wallId"] = id;
                opening["gapId"] = gapId;
                opening["kind"] = kind;
                opening["start"] = Point(from);
                opening["end"] = Point(to);
                opening["widthMeters"] = Meters(to - from);
                opening["wallThicknessMeters"] = Math.Round(t, 4);
                Name(opening, "material", o.Material);
                Name(opening, "option", o.Option);
                if (o.Sill is { } sill && o.Head is { } head)
                {
                    opening["sill"] = Math.Round(sill, 4);
                    opening["head"] = Math.Round(head, 4);
                }
                else if (oldKind is not null && kind != oldKind)
                {
                    // A door made a window is as high as windows usually are.
                    opening.Remove("sill");
                    opening.Remove("head");
                }

                if (kind != "door")
                {
                    opening["swing"] = null;
                }

                if (detected is null || kind != oldKind || o.Confirmed == true)
                {
                    opening["source"] = "architect";
                    opening["confidence"] = 1.0;
                    opening["evidence"] = detected is null ? "The architect added it." : kind != oldKind ? $"The architect made it a {kind}." : "The architect checked it.";
                    if (detected is not null && detected["source"]?.GetValue<string>() != "architect"
                        && detected["signature"]?.GetValue<string>() is { Length: > 0 } signature)
                    {
                        openingLessons.Add((signature, kind));
                    }
                }

                openings.Add(opening);
                cursor = to;
            }

            if (length - cursor > 1e-6)
            {
                segments.Add(new JsonObject { ["id"] = ++segmentIds, ["start"] = Point(cursor), ["end"] = Point(length), ["lengthMeters"] = Meters(length - cursor) });
            }

            var thickness = t / metersPerPoint;
            var wall = new JsonObject
            {
                ["id"] = id,
                ["start"] = Point(0),
                ["end"] = Point(length),
                ["thickness"] = Math.Round(thickness, 2),
                ["thicknessMeters"] = Math.Round(t, 4),
                ["lengthMeters"] = Meters(length),
                ["glazed"] = old?["glazed"]?.GetValue<bool>() == true && segments.Count == 0,
                ["segments"] = segments,
                ["gaps"] = wallGaps,
            };
            if (old?["layers"] is JsonArray drawnOn)
            {
                wall["layers"] = drawnOn.DeepClone();
            }

            if ((e.HeightMeters ?? old?["heightMeters"]?.GetValue<double>()) is { } height)
            {
                wall["heightMeters"] = Math.Round(height, 4);
            }

            // Layers that were not sent stay only while they still add up to the wall.
            var build = e.Build is { } given ? Build.ToJson(given) : old?["build"]?.DeepClone() as JsonArray;
            if (build is { Count: > 0 } && Math.Abs(build.Sum(l => l!["thicknessMeters"]!.GetValue<double>()) - t) <= BuildTolerance)
            {
                wall["build"] = build;
            }

            walls.Add(wall);
        }

        // Layers of deleted walls that no kept wall is drawn on, and whose name does not say wall.
        var keptLayers = walls.SelectMany(w => w!["layers"]?.AsArray().Select(l => l!.GetValue<string>()) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notWallLayers = wallsBefore.Where(w => !seenWalls.Contains(w.Key))
            .SelectMany(w => w.Value["layers"]?.AsArray().Select(l => l!.GetValue<string>()) ?? [])
            .Where(l => !keptLayers.Contains(l) && !l.Contains("wall", StringComparison.OrdinalIgnoreCase) && !l.Contains("mur", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        wallsAnswer["walls"] = walls;
        AddNote(wallsAnswer, "The architect edited the walls.");
        openingsAnswer["openings"] = openings;
        AddNote(openingsAnswer, "The architect edited the openings.");
        return (JsonSerializer.SerializeToElement(wallsAnswer), JsonSerializer.SerializeToElement(openingsAnswer), new WallTeachings(openingLessons, notWallLayers));

        double Meters(double points) => Math.Round(points * metersPerPoint, 4);
    }

    /// <summary>What the builder named: left out it stays, empty takes it away.</summary>
    private static void Name(JsonObject opening, string name, string? given)
    {
        if (given is null)
        {
            return;
        }

        opening.Remove(name);
        if (given.Trim() is { Length: > 0 } text)
        {
            opening[name] = text;
        }
    }

    private static void AddNote(JsonObject answer, string note)
    {
        var notes = answer["notes"] as JsonArray ?? [];
        if (!notes.Any(n => n?.GetValue<string>() == note))
        {
            notes.Add(note);
        }

        answer["notes"] = notes.DeepClone();
    }

    private static bool Finite(WallPoint p) => double.IsFinite(p.X) && double.IsFinite(p.Y);

    private static double Distance(WallPoint a, WallPoint b) => Math.Sqrt(((b.X - a.X) * (b.X - a.X)) + ((b.Y - a.Y) * (b.Y - a.Y)));
}
