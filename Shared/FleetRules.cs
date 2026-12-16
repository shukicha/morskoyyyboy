namespace SeaBattle.Shared;

// =============================================================================
// FleetRules.cs — правила поля и флота (одинаковы на клиенте и на сервере).
// Клиент использует их для превью/авторасстановки, сервер — для проверки Ready.
// =============================================================================

public static class FleetRules
{
    public const int Size = 10; // поле 10×10

    // Подписи столбцов как в классическом морском бое (без буквы «Й»).
    public const string Columns = "АБВГДЕЖЗИК";

    // Классический набор: один 4-палубный, два 3, три 2, четыре 1.
    public static IReadOnlyList<int> Lengths { get; } =
        Array.AsReadOnly(new[] { 4, 3, 3, 2, 2, 2, 1, 1, 1, 1 });

    public static bool InBounds(int x, int y) => x >= 0 && x < Size && y >= 0 && y < Size;

    /// <summary>Индекс в плоском массиве 100 клеток: сначала строка (y), потом столбец (x).</summary>
    public static int Index(int x, int y) => y * Size + x;

    /// <summary>Человекочитаемый адрес клетки, например «Б3».</summary>
    public static string Address(int x, int y) => $"{Columns[x]}{y + 1}";

    /// <summary>
    /// Можно ли поставить корабль рядом с уже стоящим флотом.
    /// Правило: клетки не должны выходить за поле и корабли не соприкасаются
    /// даже углами (между любыми двумя клетками разных кораблей расстояние > 1
    /// по Манхэттену в чебышёвской метрике: max(|dx|,|dy|) > 1).
    /// </summary>
    public static bool CanPlace(ShipPlacement ship, IEnumerable<ShipPlacement> fleet)
    {
        if (ship.Length is < 1 or > 4 || !InBounds(ship.X, ship.Y))
            return false;

        var existing = fleet.SelectMany(other => other.Cells()).ToArray();
        return ship.Cells().All(cell => InBounds(cell.X, cell.Y) &&
            existing.All(other => Math.Abs(cell.X - other.X) > 1 || Math.Abs(cell.Y - other.Y) > 1));
    }

    /// <summary>
    /// Флот полный и корректный: ровно нужные длины, без наложений/касаний.
    /// Сервер принимает Ready только если IsComplete == true.
    /// </summary>
    public static bool IsComplete(IReadOnlyCollection<ShipPlacement>? fleet)
    {
        if (fleet is null || fleet.Count != Lengths.Count || fleet.Any(ship => ship is null) ||
            !fleet.Select(ship => ship.Length).OrderDescending().SequenceEqual(Lengths))
            return false;

        // Ставим по одному и проверяем CanPlace относительно уже принятых —
        // так ловим и пересечения, и касания.
        var placed = new List<ShipPlacement>();
        foreach (ShipPlacement ship in fleet)
        {
            if (!CanPlace(ship, placed))
                return false;
            placed.Add(ship);
        }
        return true;
    }

    /// <summary>
    /// Авторасстановка: перебор с возвратом (backtracking).
    /// Для каждой длины корабля перебираем случайный порядок позиций/ориентаций,
    /// ставим, рекурсивно идём дальше; если тупик — откатываем и пробуем другое.
    /// </summary>
    public static List<ShipPlacement> PlaceAutomatically()
    {
        var fleet = new List<ShipPlacement>();
        Fill(0);
        return fleet;

        bool Fill(int index)
        {
            // Все корабли из Lengths уже стоят — успех.
            if (index == Lengths.Count)
                return true;

            int length = Lengths[index];
            // Все возможные клетки и ориентации (для 1-палубного ориентация не важна).
            var options = (
                from y in Enumerable.Range(0, Size)
                from x in Enumerable.Range(0, Size)
                from vertical in length == 1 ? new[] { false } : new[] { false, true }
                select new ShipPlacement(x, y, length, vertical)).ToArray();
            Random.Shared.Shuffle(options); // чтобы каждый раз раскладка была разной
            foreach (ShipPlacement option in options)
            {
                if (!CanPlace(option, fleet))
                    continue;

                fleet.Add(option);
                if (Fill(index + 1))
                    return true;
                fleet.RemoveAt(fleet.Count - 1); // откат
            }
            return false;
        }
    }
}
