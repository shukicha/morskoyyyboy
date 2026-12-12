namespace SeaBattle.Shared;

public static class FleetRules
{
    public const int Size = 10;
    public const string Columns = "АБВГДЕЖЗИК";
    public static IReadOnlyList<int> Lengths { get; } =
        Array.AsReadOnly(new[] { 4, 3, 3, 2, 2, 2, 1, 1, 1, 1 });

    public static bool InBounds(int x, int y) => x >= 0 && x < Size && y >= 0 && y < Size;
    public static int Index(int x, int y) => y * Size + x;
    public static string Address(int x, int y) => $"{Columns[x]}{y + 1}";

    public static bool CanPlace(ShipPlacement ship, IEnumerable<ShipPlacement> fleet)
    {
        if (ship.Length is < 1 or > 4 || !InBounds(ship.X, ship.Y))
            return false;

        var existing = fleet.SelectMany(other => other.Cells()).ToArray();
        return ship.Cells().All(cell => InBounds(cell.X, cell.Y) &&
            existing.All(other => Math.Abs(cell.X - other.X) > 1 || Math.Abs(cell.Y - other.Y) > 1));
    }

    public static bool IsComplete(IReadOnlyCollection<ShipPlacement>? fleet)
    {
        if (fleet is null || fleet.Count != Lengths.Count || fleet.Any(ship => ship is null) ||
            !fleet.Select(ship => ship.Length).OrderDescending().SequenceEqual(Lengths))
            return false;

        var placed = new List<ShipPlacement>();
        foreach (ShipPlacement ship in fleet)
        {
            if (!CanPlace(ship, placed))
                return false;
            placed.Add(ship);
        }
        return true;
    }

    public static List<ShipPlacement> PlaceAutomatically()
    {
        var fleet = new List<ShipPlacement>();
        Fill(0);
        return fleet;

        bool Fill(int index)
        {
            if (index == Lengths.Count)
                return true;

            int length = Lengths[index];
            var options = (
                from y in Enumerable.Range(0, Size)
                from x in Enumerable.Range(0, Size)
                from vertical in length == 1 ? new[] { false } : new[] { false, true }
                select new ShipPlacement(x, y, length, vertical)).ToArray();
            Random.Shared.Shuffle(options);
            foreach (ShipPlacement option in options)
            {
                if (!CanPlace(option, fleet))
                    continue;

                fleet.Add(option);
                if (Fill(index + 1))
                    return true;
                fleet.RemoveAt(fleet.Count - 1);
            }
            return false;
        }
    }
}
