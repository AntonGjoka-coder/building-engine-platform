namespace BuildingEngine.Companies.Tests;

public sealed class GeometryTests
{
    private static Room Room(int id, double x0, double x1, double y0 = 0.1, double y1 = 3) => new(id, null, null, [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)], (x1 - x0) * (y1 - y0), [], []);

    [Fact]
    public void A_wall_past_two_homes_is_cut_in_the_middle_of_the_wall_between_them()
    {
        // Room 1, a 20 cm wall, room 2, along one outside wall of 10.2 m with a window in each.
        Room[] rooms = [Room(1, 0, 5), Room(2, 5.2, 10.2)];
        var wall = new Wall(7, new(0, 0), new(10.2, 0), 0.2, 2.8, [new(1, "window", 1, 1, 0.9, 2.2, ""), new(2, "window", 7, 1.5, 0.9, 2.2, "")], []);

        var parts = Geometry.Split(wall, rooms, (left, right) => (left ?? right)?.Id);

        Assert.Equal([1, 2], parts.Select(p => p.Kind));
        Assert.Equal(0, parts[0].Part.Start.X);
        Assert.InRange(parts[0].Part.End.X, 5.04, 5.16);
        Assert.Equal(parts[0].Part.End, parts[1].Part.Start);
        Assert.Equal(10.2, parts[1].Part.End.X, 6);
        Assert.Equal(wall.Openings.Select(o => o.Offset), parts.SelectMany(p => p.Part.Openings.Select(o => p.Part.Start.X + o.Offset)).Select(x => Math.Round(x, 6)));
        Assert.Equal(wall.NetArea, parts.Sum(p => p.Part.NetArea), 6);
    }

    [Fact]
    public void A_wall_that_does_not_change_stays_whole()
    {
        var wall = new Wall(7, new(0, 0), new(5, 0), 0.2, 2.8, [], []);
        Assert.Equal(wall with { }, Assert.Single(Geometry.Split(wall, [Room(1, 0, 5)], (_, _) => "")).Part with { Openings = wall.Openings });
    }

    [Fact]
    public void Inside_a_home_each_wall_stands_between_two_rooms()
    {
        // A home of rooms 1 and 2 above room 3, with a short wall between 1 and 2 meeting the long one; a neighbour, 4, at its end.
        Room[] rooms = [Room(1, 0, 3, 0.1), Room(2, 3.2, 6, 0.1), Room(3, 0, 6, -3, -0.1), Room(4, 6.2, 9, 0.1), Room(5, 6.2, 9, -3, -0.1)];
        var long_ = new Wall(1, new(0, 0), new(9, 0), 0.2, 2.8, [new(8, "door", 1, 0.9, 0, 2.1, "")], []);
        var part = new Snapshot(2.8, rooms, [long_], []).Part([1, 2, 3]);

        Assert.Equal([100, 101], part.Walls.Select(w => w.Id));
        Assert.InRange(part.Walls[0].End.X, 3.0, 3.2);
        Assert.Equal(part.Walls[0].End, part.Walls[1].Start);
        Assert.InRange(part.Walls[1].End.X, 6, 6.2);
        Assert.Equal(8, Assert.Single(part.Walls.SelectMany(w => w.Openings)).Id);
    }
}
