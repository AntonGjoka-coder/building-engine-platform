using System.Text.Json;

namespace BuildingEngine.Companies;

public sealed record Point(double X, double Y);

public sealed record Layer(string Material, double ThicknessMeters);

/// <summary>A room. <paramref name="FloorOption"/> and <paramref name="WallOption"/> are the catalog items chosen to finish it, in place of the standard ones.</summary>
public sealed record Room(int Id, string? Name, string? Type, IReadOnlyList<Point> Outline, double Area, IReadOnlyList<Layer> Floor, IReadOnlyList<Layer> Ceiling,
    string? FloorOption = null, string? WallOption = null);

public sealed record Opening(int Id, string Kind, double Offset, double Width, double Sill, double Head, string Material, string? Option = null);

public sealed record Wall(int Id, Point Start, Point End, double Thickness, double Height, IReadOnlyList<Opening> Openings, IReadOnlyList<Layer> Build)
{
    public double Length => Math.Sqrt(Math.Pow(End.X - Start.X, 2) + Math.Pow(End.Y - Start.Y, 2));

    /// <summary>The wall's face without its openings, m².</summary>
    public double NetArea => Math.Max(0, (Length * Height) - Openings.Sum(o => o.Width * Math.Max(0, o.Head - o.Sill)));

    /// <summary>The rooms at a place along the wall: on its left (looking from start to end) and on its right.</summary>
    public (Room? Left, Room? Right) Beside(IReadOnlyList<Room> rooms, double along)
    {
        var length = Length;
        if (length < 1e-6)
        {
            return (null, null);
        }

        double ux = (End.X - Start.X) / length, uy = (End.Y - Start.Y) / length;
        double x = Start.X + (ux * along), y = Start.Y + (uy * along), reach = (Thickness / 2) + 0.12;
        return (Geometry.RoomAt(rooms, x - (uy * reach), y + (ux * reach)), Geometry.RoomAt(rooms, x + (uy * reach), y - (ux * reach)));
    }
}

public sealed record Fixture(int Id, string? Type, string? Category, int? RoomId, Point Position, double Rotation, double Width, double Depth, double Height, double Elevation, string Mount, string? Label, string? Signature, bool Guessed = false, string? ObjectId = null);

/// <summary>
/// What a floor holds, in metres, taken from its plan when the Platform has read it. Kept here, so what was approved
/// and priced stays as it was. Ids are the plan's own and change when its walls are edited.
/// </summary>
public sealed record Snapshot(double Height, IReadOnlyList<Room> Rooms, IReadOnlyList<Wall> Walls, IReadOnlyList<Fixture> Fixtures)
{
    /// <summary>The snapshot of the Platform's answer for a plan; null while it has no model.</summary>
    /// <param name="symbols">The company's codes for fixtures: written in a room, they are not part of its name.</param>
    public static Snapshot? From(JsonElement plan, IReadOnlySet<string> symbols)
    {
        if (Object(plan, "model") is not { } model || model.GetProperty("floors").EnumerateArray().FirstOrDefault() is not { ValueKind: JsonValueKind.Object } floor)
        {
            return null;
        }

        var builds = List(Object(plan, "walls"), "walls").ToDictionary(w => w.GetProperty("id").GetInt32(), w => Layers(w, "build"));
        var materials = List(Object(plan, "openings"), "openings").ToDictionary(o => o.GetProperty("id").GetInt32(), o => (Material: Text(o, "material") ?? "", Option: Text(o, "option")));
        var codes = List(Object(plan, "fixtures"), "fixtures").ToDictionary(f => f.GetProperty("id").GetInt32(), f => (Label: Text(f, "label"), Signature: Text(f, "signature")));
        var surfaces = List(plan, "roomBuilds").ToDictionary(r => r.GetProperty("roomId").GetInt32(), r => (Floor: Layers(r, "floor"), Ceiling: Layers(r, "ceiling"), FloorOption: Text(r, "floorOption"), WallOption: Text(r, "wallOption")));
        return new Snapshot(
            Number(floor, "height"),
            [.. List(floor, "rooms").Select(r =>
            {
                var id = r.GetProperty("id").GetInt32();
                var (top, bottom, floorOption, wallOption) = surfaces.GetValueOrDefault(id, ([], [], null, null));
                return new Room(id, RoomName(Text(r, "name"), symbols), Text(r, "type"), [.. r.GetProperty("outline").EnumerateArray().Select(At)], Number(r, "area"), top, bottom, floorOption, wallOption);
            })],
            [.. List(floor, "walls").Select(w =>
            {
                var id = w.GetProperty("id").GetInt32();
                return new Wall(id, At(w.GetProperty("start")), At(w.GetProperty("end")), Number(w, "thickness"), Number(w, "height"),
                    [.. List(w, "openings").Select(o =>
                    {
                        var (material, option) = materials.GetValueOrDefault(o.GetProperty("id").GetInt32(), ("", null));
                        return new Opening(o.GetProperty("id").GetInt32(), Text(o, "kind")!, Number(o, "offset"), Number(o, "width"), Number(o, "sill"), Number(o, "head"), material, option);
                    })],
                    builds.GetValueOrDefault(id, []));
            })],
            [.. List(floor, "fixtures").Select(f =>
            {
                var id = f.GetProperty("id").GetInt32();
                var (label, signature) = codes.GetValueOrDefault(id);
                return new Fixture(id, Text(f, "type"), Text(f, "category"), f.GetProperty("roomId") is { ValueKind: JsonValueKind.Number } r ? r.GetInt32() : null, At(f.GetProperty("position")),
                    Number(f, "rotation"), Number(f, "width"), Number(f, "depth"), Number(f, "height"), Number(f, "elevation"), Text(f, "mount")!, label, signature, f.TryGetProperty("needsReview", out var q) && q.ValueKind == JsonValueKind.True,
                    f.TryGetProperty("objectId", out _) ? Text(f, "objectId") : null);
            })]);
    }

    /// <summary>
    /// One apartment's part: its rooms, the walls around and between them, and what stands in them. A wall of the building
    /// runs past its neighbours: only this apartment's stretch of it. Inside, each wall stands between two rooms and no
    /// more, so that the one to the living room can go while the one to the bathroom stays.
    /// </summary>
    public Snapshot Part(IReadOnlyCollection<int> roomIds)
    {
        bool Own(Room? room) => room is not null && roomIds.Contains(room.Id);
        return this with
        {
            Rooms = [.. Rooms.Where(r => roomIds.Contains(r.Id))],
            Walls = [.. Walls.SelectMany(w => Geometry.Split(w, Rooms, (left, right) => Own(left) && Own(right) ? (Side.Inside, left!.Id, right!.Id) : (Own(left) || Own(right) ? Side.Edge : Side.Elsewhere, 0, 0),
                    (before, here, after) => before.Item1 == Side.Inside && here.Item1 == Side.Edge && after.Item1 == Side.Inside)
                .Where(p => p.Kind.Item1 != Side.Elsewhere).Select((p, i) => p.Part with { Id = (w.Id * 100) + i }))],
            Fixtures = [.. Fixtures.Where(f => f.RoomId is { } room && roomIds.Contains(room))],
        };
    }

    /// <summary>The apartment's part as a client may see it: what it is built of is the builder's business.</summary>
    public Snapshot Cut(IReadOnlyCollection<int> roomIds) => Part(roomIds) is var part ? part with
    {
        Rooms = [.. part.Rooms.Select(r => r with { Floor = [], Ceiling = [] })],
        Walls = [.. part.Walls.Select(w => w with { Build = [] })],
        Fixtures = [.. part.Fixtures.Where(f => f.Type is not null).Select(f => f with { Label = null, Signature = null })],
    } : part;

    /// <summary>The model the Building service makes a 3D file from (building-model v1).</summary>
    public object ToModel() => new
    {
        frame = new { metersPerPoint = 1, originX = 0, originY = 0 },
        floors = new[]
        {
            new
            {
                level = 0, elevation = 0, height = Height,
                walls = Walls.Select(w => new
                {
                    w.Id, w.Start, w.End, w.Thickness, w.Height,
                    openings = w.Openings.Select(o => new { o.Id, o.Kind, o.Offset, o.Width, o.Sill, o.Head, confidence = 1, assumed = false, o.Option }),
                }),
                rooms = Rooms.Select(r => new { r.Id, r.Name, r.Type, r.Outline, r.Area, needsReview = false, r.FloorOption, r.WallOption }),
                fixtures = Fixtures.Select(f => new
                {
                    f.Id, f.Type, f.Category, f.RoomId, f.Position, f.Rotation, f.Width, f.Depth, f.Height, f.Elevation, f.Mount, source = "architect", needsReview = false, f.ObjectId,
                }),
            },
        },
        notes = Array.Empty<string>(),
    };

    private static string? RoomName(string? name, IReadOnlySet<string> symbols) =>
        name is not null && string.Join(' ', name.Split(' ').Where(word => !symbols.Contains(word))) is { Length: > 0 } left ? left : null;

    private static JsonElement? Object(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static JsonElement.ArrayEnumerator List(JsonElement? e, string name) =>
        e is { } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : default;

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Number(JsonElement e, string name) => e.GetProperty(name).GetDouble();

    private static Point At(JsonElement e) => new(Number(e, "x"), Number(e, "y"));

    private static Layer[] Layers(JsonElement e, string name) => [.. List(e, name).Select(l => new Layer(Text(l, "material") ?? "", Number(l, "thicknessMeters")))];
}

/// <summary>Where a stretch of wall stands, seen from one apartment.</summary>
public enum Side
{
    Elsewhere,
    Edge,
    Inside,
}

public static class Geometry
{
    private const double Step = 0.05;

    /// <summary>As far as a wall can cross another without a room beside it.</summary>
    private const double Crossing = 0.7;

    /// <summary>As far as the end of a wall that meets another reaches along it.</summary>
    private const double Meeting = 0.35;

    /// <summary>
    /// A wall cut where what is beside it changes, each part with its kind and its openings. Two parts meet in the
    /// middle of the wall that crosses there, as walls of a plan do. <paramref name="meets"/> says of a short stretch,
    /// from its kind and those before and after it, that it is only the end of a wall that meets this one.
    /// </summary>
    public static IReadOnlyList<(Wall Part, T Kind)> Split<T>(Wall wall, IReadOnlyList<Room> rooms, Func<Room?, Room?, T> kind, Func<T, T, T, bool>? meets = null)
    {
        var length = wall.Length;
        var count = Math.Max(1, (int)Math.Ceiling(length / Step));
        var step = length / count;
        var runs = new List<(double From, double To, T Kind, bool Empty)>();
        for (var i = 0; i < count; i++)
        {
            var (left, right) = wall.Beside(rooms, (i + 0.5) * step);
            var (here, empty) = (kind(left, right), left is null && right is null);
            if (runs.Count > 0 && runs[^1] is var last && last.Empty == empty && EqualityComparer<T>.Default.Equals(last.Kind, here))
            {
                runs[^1] = last with { To = (i + 1) * step };
            }
            else
            {
                runs.Add((i * step, (i + 1) * step, here, empty));
            }
        }

        // A crossing wall leaves a short stretch with no room beside it: shared by the parts on its two sides.
        for (var i = 0; i < runs.Count; i++)
        {
            var met = meets is not null && i > 0 && i + 1 < runs.Count && runs[i].To - runs[i].From <= Meeting && meets(runs[i - 1].Kind, runs[i].Kind, runs[i + 1].Kind);
            if (runs.Count == 1 || (!met && (!runs[i].Empty || runs[i].To - runs[i].From > Crossing)))
            {
                continue;
            }

            var middle = i == 0 ? runs[i].From : i == runs.Count - 1 ? runs[i].To : (runs[i].From + runs[i].To) / 2;
            if (i > 0)
            {
                runs[i - 1] = runs[i - 1] with { To = middle };
            }

            if (i + 1 < runs.Count)
            {
                runs[i + 1] = runs[i + 1] with { From = middle };
            }

            runs.RemoveAt(i--);
        }

        for (var i = 1; i < runs.Count; i++)
        {
            if (EqualityComparer<T>.Default.Equals(runs[i - 1].Kind, runs[i].Kind))
            {
                runs[i - 1] = runs[i - 1] with { To = runs[i].To };
                runs.RemoveAt(i--);
            }
        }

        return [.. runs.Select(r => (Stretch(wall, r.From, r.To), r.Kind))];
    }

    private static Wall Stretch(Wall wall, double from, double to)
    {
        Point At(double s) => wall.Length < 1e-6 ? wall.Start : new(wall.Start.X + ((wall.End.X - wall.Start.X) * s / wall.Length), wall.Start.Y + ((wall.End.Y - wall.Start.Y) * s / wall.Length));
        return wall with
        {
            Start = At(from), End = At(to),
            Openings = [.. wall.Openings.Where(o => o.Offset + (o.Width / 2) >= from && o.Offset + (o.Width / 2) < to).Select(o =>
            {
                double start = Math.Max(o.Offset, from), end = Math.Min(o.Offset + o.Width, to);
                return o with { Offset = start - from, Width = end - start };
            })],
        };
    }

    public static Room? RoomAt(IReadOnlyList<Room> rooms, double x, double y) => rooms.FirstOrDefault(r => Inside(r.Outline, x, y));

    public static bool Inside(IReadOnlyList<Point> outline, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
        {
            Point a = outline[i], b = outline[j];
            if (a.Y > y != b.Y > y && x < ((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    /// <summary>Places along a wall about every quarter metre, each standing for an equal part of it.</summary>
    public static IEnumerable<double> Along(Wall wall)
    {
        var parts = Math.Max(1, (int)Math.Ceiling(wall.Length / 0.25));
        return Enumerable.Range(0, parts).Select(i => (i + 0.5) * wall.Length / parts);
    }

    /// <summary>A point inside the outline, near its middle.</summary>
    public static Point Middle(IReadOnlyList<Point> outline)
    {
        double area = 0, x = 0, y = 0;
        for (var i = 0; i < outline.Count; i++)
        {
            Point p = outline[i], q = outline[(i + 1) % outline.Count];
            var f = (p.X * q.Y) - (q.X * p.Y);
            area += f;
            x += (p.X + q.X) * f;
            y += (p.Y + q.Y) * f;
        }

        var middle = Math.Abs(area) < 1e-9 ? outline[0] : new Point(x / (3 * area), y / (3 * area));
        if (Inside(outline, middle.X, middle.Y))
        {
            return middle;
        }

        // An L-shaped room's centre can fall outside it: take the middle of its widest stretch at some height.
        double low = outline.Min(p => p.Y), high = outline.Max(p => p.Y), widest = 0;
        for (var k = 1; k < 8; k++)
        {
            var at = low + ((high - low) * k / 8);
            var crossings = new List<double>();
            for (var i = 0; i < outline.Count; i++)
            {
                Point p = outline[i], q = outline[(i + 1) % outline.Count];
                if (p.Y > at != q.Y > at)
                {
                    crossings.Add(p.X + ((q.X - p.X) * (at - p.Y) / (q.Y - p.Y)));
                }
            }

            crossings.Sort();
            for (var i = 0; i + 1 < crossings.Count; i += 2)
            {
                if (crossings[i + 1] - crossings[i] > widest)
                {
                    widest = crossings[i + 1] - crossings[i];
                    middle = new Point((crossings[i] + crossings[i + 1]) / 2, at);
                }
            }
        }

        return middle;
    }
}

/// <summary>
/// Proposes a floor's apartments: rooms one can walk between without passing through what the building shares. The
/// architect moves rooms afterwards.
/// </summary>
public static class ApartmentFinder
{
    private static readonly string[] SharedNames = ["shkall", "ashensor", "përbashk", "perbashk", "hyrja e nd", "stair", "lift", "elevator"];

    public static IReadOnlyList<int[]> Find(Snapshot floor)
    {
        var doors = Doors(floor);
        var shared = floor.Rooms.Where(IsShared).Select(r => r.Id).ToHashSet();
        var stairs = shared.ToHashSet();

        // A corridor by the stairs (named or not) that alone holds together several homes belongs to the building.
        foreach (var corridor in floor.Rooms.Where(r => r.Type is "corridor" or null && !shared.Contains(r.Id) && (stairs.Count == 0 || doors.Any(d => (d.A == r.Id && stairs.Contains(d.B)) || (d.B == r.Id && stairs.Contains(d.A))))))
        {
            var without = shared.Append(corridor.Id).ToHashSet();
            var touched = Groups(floor, doors, without).Where(g => doors.Any(d => (d.A == corridor.Id && g.Contains(d.B)) || (d.B == corridor.Id && g.Contains(d.A)))).ToList();
            if (touched.Count(g => IsHome(floor, g)) >= 2)
            {
                shared = without;
            }
        }

        return [.. Groups(floor, doors, shared).Where(g => IsHome(floor, g)).OrderByDescending(g => Top(floor, g)).ThenBy(g => Left(floor, g))];
    }

    private static bool IsShared(Room room) =>
        room.Type is "stair" or "technical" or "garage" || SharedNames.Any(n => room.Name?.Contains(n, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>A home has somewhere to wash and somewhere to live; a plan whose rooms are not typed gets the benefit of the doubt.</summary>
    private static bool IsHome(Snapshot floor, int[] rooms)
    {
        var types = floor.Rooms.Where(r => rooms.Contains(r.Id)).Select(r => r.Type).ToList();
        return types.Exists(t => t is null) ? types.Count > 1
            : types.Exists(t => t is "bathroom" or "toilet") && types.Exists(t => t is "bedroom" or "living_room" or "kitchen");
    }

    private static double Top(Snapshot floor, int[] rooms) => Math.Round(floor.Rooms.Where(r => rooms.Contains(r.Id)).Max(r => r.Outline.Max(p => p.Y)) / 3);

    private static double Left(Snapshot floor, int[] rooms) => floor.Rooms.Where(r => rooms.Contains(r.Id)).Min(r => r.Outline.Min(p => p.X));

    private static List<(int A, int B)> Doors(Snapshot floor) =>
        [.. floor.Walls.SelectMany(w => w.Openings.Where(o => o.Kind != "window").Select(o => w.Beside(floor.Rooms, o.Offset + (o.Width / 2))))
            .Where(d => d.Left is not null && d.Right is not null && d.Left.Id != d.Right.Id).Select(d => (d.Left!.Id, d.Right!.Id))];

    private static List<int[]> Groups(Snapshot floor, List<(int A, int B)> doors, HashSet<int> shared)
    {
        var left = floor.Rooms.Select(r => r.Id).Where(id => !shared.Contains(id)).ToHashSet();
        var groups = new List<int[]>();
        while (left.Count > 0)
        {
            var group = new HashSet<int> { left.Min() };
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var (a, b) in doors.Where(d => !shared.Contains(d.A) && !shared.Contains(d.B)))
                {
                    if (group.Contains(a) != group.Contains(b))
                    {
                        group.Add(a);
                        group.Add(b);
                        grew = true;
                    }
                }
            }

            left.ExceptWith(group);
            groups.Add([.. group.Order()]);
        }

        return groups;
    }
}
