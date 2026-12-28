using System.Globalization;

namespace BuildingEngine.Companies;

public sealed record Apartment(Guid Id, Guid FloorId, string Code, int[] RoomIds, string Status, decimal? Price, string Note, string Buyer = "", DateOnly? ReservedUntil = null);

public sealed record Floor(Guid Id, string Name, int Level, Guid PlanId, string PlanStatus, string? PlanError, Snapshot? Snapshot, IReadOnlyDictionary<string, Guid> FixtureItems);

/// <summary>
/// One thing on a floor that is built or bought. <paramref name="ApartmentId"/> is null for what the building shares.
/// <paramref name="ItemId"/> is what a fixture was recognised as; <paramref name="Unknown"/> marks one nobody has named.
/// <paramref name="Drawing"/> is the same for fixtures drawn the same: naming one names them all.
/// </summary>
public sealed record Component(
    string Key, Guid FloorId, Guid? ApartmentId, string? Room, string Kind, string Name, string Detail, double Quantity, string Unit, Guid? ItemId, bool Unknown, bool Guessed, int? FixtureId, string? Drawing = null);

public sealed record Extra(Guid Id, Guid ItemId, decimal Quantity, string Note);

/// <summary><paramref name="Needed"/> is the quantity with its waste; <paramref name="Quantity"/> is what is paid for, in whole packs when it comes in packs.</summary>
public sealed record CostLine(Guid ItemId, string Category, string Name, string Unit, decimal Measured, decimal? Norm, decimal Waste, decimal? Quantity, decimal? Price, decimal? Total, string Counted,
    decimal? Needed = null, decimal? Pack = null, string Supplier = "", bool Work = false);

/// <summary>What a project adds to its materials and work, in percent.</summary>
public sealed record Rates(decimal Overhead, decimal Contingency, decimal Vat);

public sealed record Share(Guid ApartmentId, decimal Cost);

/// <summary>
/// The whole construction cost; <paramref name="Total"/> is the lines together, before what the rates add. <paramref name="Missing"/> lists what keeps it from being complete, in words.
/// <paramref name="Apartments"/> spreads it by floor area, as a floor under each apartment's sale price.
/// </summary>
public sealed record Cost(IReadOnlyList<CostLine> Lines, decimal Total, decimal GrossArea, IReadOnlyList<string> Missing, IReadOnlyList<Share> Apartments, Rates? Rates = null)
{
    /// <summary>A cost approved before there were rates has none.</summary>
    private Rates Added => Rates ?? new Rates(0, 0, 0);

    public decimal Overhead => Math.Round(Total * Added.Overhead / 100, 2);

    public decimal Contingency => Math.Round(Total * Added.Contingency / 100, 2);

    public decimal Net => Total + Overhead + Contingency;

    public decimal Vat => Math.Round(Net * Added.Vat / 100, 2);

    public decimal Gross => Net + Vat;
}

/// <summary>Counts what each floor holds, and prices it with the company's catalog.</summary>
public static class Costs
{
    private sealed record Measure(string Basis, string[] Matches, double Quantity, Guid? ItemId = null, string? Option = null);

    public static bool IsWet(Room? room) => room?.Type is "bathroom" or "toilet" or "laundry";

    /// <summary>Numbers as people here write them.</summary>
    private static readonly NumberFormatInfo Decimals = new() { NumberDecimalSeparator = "," };

    /// <summary>Everything on the floor, listed for the architect.</summary>
    public static IReadOnlyList<Component> Components(Floor floor, IReadOnlyList<Apartment> apartments, IReadOnlyList<Item> items, IReadOnlyDictionary<string, Guid> lessons)
    {
        if (floor.Snapshot is not { } s)
        {
            return [];
        }

        var homes = apartments.Where(a => a.FloorId == floor.Id).SelectMany(a => a.RoomIds.Select(r => (r, a.Id))).ToDictionary(p => p.r, p => (Guid?)p.Id);
        string Option(string? id) => items.FirstOrDefault(i => i.Is(id))?.Name ?? "";
        Guid? Home(Room? room) => room is null ? null : homes.GetValueOrDefault(room.Id);
        var components = new List<Component>();
        foreach (var r in s.Rooms)
        {
            components.Add(new Component($"room-{r.Id}", floor.Id, Home(r), Name(r), "room", Name(r), string.Join(", ", new[] { Option(r.FloorOption), Option(r.WallOption) }.Where(o => o.Length > 0)), r.Area, "m²", null, false, false, null));
        }

        foreach (var w in s.Walls)
        {
            // A wall is one apartment's as long as nothing of anyone else is behind it.
            var stretches = Geometry.Split(w, s.Rooms, (left, right) => left is null || right is null || Home(left) == Home(right) ? Home(left ?? right) : null);
            components.AddRange(stretches.Select((p, i) => new Component($"wall-{w.Id}-{i}", floor.Id, p.Kind, null, "wall", string.Create(CultureInfo.InvariantCulture, $"Mur {Math.Round(w.Thickness * 100)} cm"),
                string.Join(" + ", w.Build.Select(l => l.Material)), p.Part.NetArea, "m²", null, false, false, null)));
            foreach (var o in w.Openings.Where(o => o.Kind is "door" or "window"))
            {
                var (left, right) = w.Beside(s.Rooms, o.Offset + (o.Width / 2));
                // The entrance door is the apartment's, although a shared corridor is on its other side.
                var room = Home(left) is not null ? left : Home(right) is not null ? right : left ?? right;
                components.Add(new Component($"opening-{o.Id}", floor.Id, Home(room), room is null ? null : Name(room), o.Kind, o.Kind == "door" ? "Derë" : "Dritare",
                    string.Create(Decimals, $"{o.Width:0.00} × {o.Head - o.Sill:0.00} m{(o.Material.Length > 0 ? ", " + o.Material : "")}{(Option(o.Option) is { Length: > 0 } chosen ? ", " + chosen : "")}"), 1, "copë", null, false, false, null));
            }
        }

        foreach (var f in s.Fixtures)
        {
            var (item, sure) = Recognise(f, floor.FixtureItems, items, lessons);
            var room = s.Rooms.FirstOrDefault(r => r.Id == f.RoomId);
            var known = item is not null || f.Type is not null;
            components.Add(new Component($"fixture-{f.Id}", floor.Id, Home(room), room is null ? null : Name(room), f.Category == "furniture" && item is null ? "furniture" : "fixture",
                item?.Name ?? f.Type ?? f.Label ?? "", string.Create(Decimals, $"{f.Width:0.00} × {f.Depth:0.00} m{(f.Label is null ? "" : ", simboli " + f.Label)}"), 1, "copë", item?.Id, !known, f.Guessed && !sure, f.Id, Catalog.Keys(f).FirstOrDefault()));
        }

        return components;
    }

    /// <summary>Which catalog item a drawing is: as the company's own object or option put there, as the architect said here, as learned, by its written symbol, else by its type. Only the last can be a guess of the reading.</summary>
    internal static (Item? Item, bool Sure) Recognise(Fixture f, IReadOnlyDictionary<string, Guid> chosen, IReadOnlyList<Item> items, IReadOnlyDictionary<string, Guid> lessons)
    {
        Item? ById(Guid id) => items.FirstOrDefault(i => i.Id == id);
        if (items.FirstOrDefault(i => i.Is(f.ObjectId)) is { } put)
        {
            return (put, true);
        }

        if (chosen.TryGetValue(f.Id.ToString(CultureInfo.InvariantCulture), out var here))
        {
            return (ById(here), true);
        }

        foreach (var key in Catalog.Keys(f))
        {
            if (lessons.TryGetValue(key, out var learned) && ById(learned) is { } item)
            {
                return (item, true);
            }
        }

        return f.Label is { Length: > 0 } label && items.FirstOrDefault(i => i.Symbol.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase)) is { } marked ? (marked, true)
            : (f.Type is { } type ? items.Where(i => i.Basis == Basis.Fixture && i.Shape is null && i.Option?.Of is null && i.Match == type).OrderByDescending(i => i.Active).FirstOrDefault() : null, false);
    }

    public static Cost Calculate(IReadOnlyList<Floor> floors, IReadOnlyList<Apartment> apartments, IReadOnlyList<Item> items, IReadOnlyDictionary<string, Guid> lessons, IReadOnlyList<Extra> extras, Rates rates)
    {
        var measures = floors.Where(f => f.Snapshot is not null).SelectMany(f => Measures(f, items, lessons)).ToList();
        var lines = new List<CostLine>();
        var missing = new List<string>();
        foreach (var item in items.Where(i => i.Active))
        {
            var measured = Counted(item, measures, items);
            var extra = extras.Where(e => e.ItemId == item.Id).Sum(e => e.Quantity);
            if (measured == 0 && extra == 0)
            {
                continue;
            }

            decimal? net = measured == 0 ? extra : item.Norm is { } norm ? (measured * norm) + extra : null;
            decimal? quantity = net is { } n ? Math.Round(n * (1 + (item.Waste / 100)), 3) : null;
            var needed = quantity;
            if (quantity is { } bought && (item.Pack ?? (item.Unit == "copë" ? 1 : null)) is { } pack)
            {
                quantity = Math.Ceiling(bought / pack) * pack;
            }

            decimal? total = quantity is { } q && item.Price is { } p ? Math.Round(q * p, 2) : null;
            if (quantity is null)
            {
                missing.Add($"{item.Name}: mungon norma ({item.Unit} për njësi të matur).");
            }

            if (item.Price is null)
            {
                missing.Add($"{item.Name}: mungon çmimi.");
            }

            lines.Add(new CostLine(item.Id, item.Category, item.Name, item.Unit, measured, item.Norm, item.Waste, quantity, item.Price, total, item.Basis, needed, item.Pack, item.Supplier, item.Work));
        }

        var unnamed = floors.Where(f => f.Snapshot is not null).SelectMany(f => f.Snapshot!.Fixtures.Where(x => x.Category != "furniture").Select(x => (Fixture: x, Item: Recognise(x, f.FixtureItems, items, lessons).Item)))
            .Where(x => x.Item is null).GroupBy(x => x.Fixture.Type ?? x.Fixture.Label ?? "e panjohur");
        missing.AddRange(unnamed.Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Count()} pajisje pa element në katalog ({g.Key}).")));

        var sum = lines.Sum(l => l.Total ?? 0);
        var areas = apartments.Select(a => (a.Id, Area: (decimal)AreaOf(a, floors))).ToList();
        var all = areas.Sum(a => a.Area);
        var cost = new Cost(lines, sum, Math.Round((decimal)measures.Where(m => m.Basis == Basis.GrossArea).Sum(m => m.Quantity), 1), missing, [], rates);
        return cost with { Apartments = [.. areas.Select(a => new Share(a.Id, all == 0 ? 0 : Math.Round(cost.Gross * a.Area / all, 0)))] };
    }

    /// <summary>
    /// What a package adds to one apartment's price: the difference in material between what it takes out and what it puts
    /// in, with the company's markup, to the nearest ten. Null while a price or a norm is missing.
    /// </summary>
    public static decimal? PackagePrice(Package package, Floor floor, Apartment apartment, IReadOnlyList<Item> items, IReadOnlyDictionary<string, Guid> lessons)
    {
        if (floor.Snapshot is not { } whole)
        {
            return null;
        }

        var measures = Measures(floor with { Snapshot = whole.Part(apartment.RoomIds) }, items, lessons).ToList();
        decimal difference = 0;
        foreach (var swap in package.Swaps)
        {
            if (items.FirstOrDefault(i => i.Id == swap.From) is not { } from || items.FirstOrDefault(i => i.Id == swap.To) is not { } to)
            {
                return null;
            }

            var measured = Counted(from, measures, items);
            if (measured == 0)
            {
                continue;
            }

            if (Each(from) is not { } before || Each(to) is not { } after)
            {
                return null;
            }

            difference += measured * (after - before);
        }

        return Math.Round(difference * (1 + (package.Markup / 100)) / 10, MidpointRounding.AwayFromZero) * 10;

        static decimal? Each(Item i) => i.Price * i.Norm * (1 + (i.Waste / 100));
    }

    /// <summary>
    /// How much of the building an item is counted from. An option is counted only where it was chosen, and there the
    /// item it stands in for is not; one no longer in the cost leaves the standard in its place.
    /// </summary>
    private static decimal Counted(Item item, List<Measure> measures, IReadOnlyList<Item> items)
    {
        var instead = items.Where(i => i.Active && i.Option?.Of == item.Id).ToList();
        var counted = measures.Where(m => item.Basis == Basis.Fixture ? m.ItemId == item.Id
            : m.Basis == item.Basis && (item.Match.Length == 0 || m.Matches.Contains(item.Match, StringComparer.OrdinalIgnoreCase))
                && (item.Option?.Of is null ? !instead.Exists(i => i.Is(m.Option)) : item.Is(m.Option))).Sum(m => m.Quantity);
        // A drawing taught to be this item counts too, whatever else the item is counted from.
        if (item.Basis != Basis.Fixture)
        {
            counted += measures.Where(m => m.ItemId == item.Id).Sum(m => m.Quantity);
        }

        return Math.Round((decimal)counted, 3);
    }

    public static double AreaOf(Apartment apartment, IReadOnlyList<Floor> floors) =>
        floors.FirstOrDefault(f => f.Id == apartment.FloorId)?.Snapshot?.Rooms.Where(r => apartment.RoomIds.Contains(r.Id)).Sum(r => r.Area) ?? 0;

    private static IEnumerable<Measure> Measures(Floor floor, IReadOnlyList<Item> items, IReadOnlyDictionary<string, Guid> lessons)
    {
        var s = floor.Snapshot!;
        static string[] Of(Room r) => r.Type is null ? [IsWet(r) ? "wet" : "dry"] : [IsWet(r) ? "wet" : "dry", r.Type];
        yield return new Measure(Basis.GrossArea, [], s.Rooms.Sum(r => r.Area) + s.Walls.Sum(w => w.Length * w.Thickness));
        foreach (var r in s.Rooms)
        {
            yield return new Measure(Basis.FloorArea, Of(r), r.Area, Option: r.FloorOption);
            yield return new Measure(Basis.CeilingArea, Of(r), r.Area);
            foreach (var layer in r.Floor.Concat(r.Ceiling))
            {
                yield return new Measure(Basis.LayerArea, [layer.Material], r.Area);
                yield return new Measure(Basis.LayerVolume, [layer.Material], r.Area * layer.ThicknessMeters);
            }
        }

        foreach (var w in s.Walls)
        {
            var thickness = Math.Round(w.Thickness * 100).ToString(CultureInfo.InvariantCulture);
            yield return new Measure(Basis.WallArea, [thickness], w.NetArea);
            yield return new Measure(Basis.WallVolume, [thickness], w.NetArea * w.Thickness);
            foreach (var layer in w.Build)
            {
                yield return new Measure(Basis.LayerArea, [layer.Material], w.NetArea);
                yield return new Measure(Basis.LayerVolume, [layer.Material], w.NetArea * layer.ThicknessMeters);
            }

            // Each room finishes the stretch of the wall it sees.
            var places = Geometry.Along(w).ToList();
            foreach (var place in places)
            {
                var (left, right) = w.Beside(s.Rooms, place);
                foreach (var room in new[] { left, right }.OfType<Room>())
                {
                    yield return new Measure(Basis.WallFinish, Of(room), w.NetArea / places.Count, Option: room.WallOption);
                }
            }

            foreach (var o in w.Openings.Where(o => o.Kind is "door" or "window"))
            {
                yield return new Measure(o.Kind == "door" ? Basis.Door : Basis.Window, [o.Material], 1, Option: o.Option);
                if (o.Kind == "window")
                {
                    yield return new Measure(Basis.WindowArea, [o.Material], o.Width * (o.Head - o.Sill), Option: o.Option);
                }
            }
        }

        foreach (var f in s.Fixtures)
        {
            if (Recognise(f, floor.FixtureItems, items, lessons).Item is { } item)
            {
                yield return new Measure(Basis.Fixture, [], 1, item.Id);
            }
        }
    }

    /// <summary>A room's use, for one the plan does not name.</summary>
    internal static string RoomName(Room r) => r.Type switch
    {
        "bedroom" => "Dhomë gjumi", "bathroom" => "Banjo", "toilet" => "WC", "kitchen" => "Kuzhinë", "corridor" => "Korridor", "living_room" => "Dhomë dite", "balcony" => "Ballkon",
        "storage" => "Depo", "laundry" => "Lavanderi", "dining_room" => "Ngrënie", _ => string.Create(CultureInfo.InvariantCulture, $"Dhoma {r.Id}"),
    };

    private static string Name(Room r) => r.Name ?? r.Type ?? string.Create(CultureInfo.InvariantCulture, $"Dhoma {r.Id}");
}
