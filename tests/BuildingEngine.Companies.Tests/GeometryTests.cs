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
}
