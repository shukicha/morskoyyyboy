using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SeaBattle.Shared;

namespace SeaBattle.Server;

// =============================================================================
// GameServer.cs — вся игровая логика на сервере.
//
// - Слушает TCP, на каждое подключение создаёт ClientSession
// - Хранит словарь лобби по коду
// - Handle обрабатывает команды (под lock, чтобы лобби не ломалось гонками)
// - Раз в 100 мс проверяет таймер хода
// - Publish шлёт каждому игроку свой снимок (свои корабли видны, чужие — нет)
// =============================================================================

internal sealed class GameServer
{
    // Без похожих символов (0/O, 1/I), чтобы код лобби легче диктовать.
    private const string CodeCharacters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    // Один замок на все лобби: команды и таймер не пересекаются.
    private readonly object gate = new();
    private readonly Dictionary<string, Lobby> lobbies = new();

    /// <summary>Старт слушателя и фонового «часов» для таймера хода.</summary>
    public async Task RunAsync(int port, CancellationToken stop)
    {
        var listener = new TcpListener(IPAddress.Any, port); // принимать с любого интерфейса
        listener.Start();
        Console.WriteLine($"Морской бой · TCP-порт {port}");
        Task clock = RunClockAsync(stop);
        var sessions = new List<Task>();

        try
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient socket = await listener.AcceptTcpClientAsync(stop);
                // Чистим завершённые задачи, чтобы список не рос бесконечно.
                sessions.RemoveAll(task => task.IsCompletedSuccessfully);
                sessions.Add(new ClientSession(this, socket).RunAsync(stop));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Нормальная остановка по Ctrl+C.
        }
        finally
        {
            listener.Stop();
            if (stop.IsCancellationRequested)
                await Task.WhenAll(sessions.Append(clock));
        }
    }

    /// <summary>Фоновый тик: каждые 100 мс смотрим, не истекло ли время хода.</summary>
    private async Task RunClockAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                lock (gate)
                    foreach (Lobby lobby in lobbies.Values)
                        CheckDeadline(lobby);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>Обработка одной команды от клиента.</summary>
    public void Handle(ClientSession session, ClientCommand command)
    {
        // Ping не трогает игру — просто пустой ответ «живой».
        if (command.Action == ClientAction.Ping)
        {
            session.Send(new ServerMessage());
            return;
        }

        lock (gate)
        {
            string? error;
            if (session.Lobby is null)
            {
                // Ещё не в лобби — разрешены только Create / Join.
                error = EnterLobby(session, command);
            }
            else
            {
                Lobby lobby = session.Lobby;
                CheckDeadline(lobby); // на всякий случай перед ходом
                error = command.Action switch
                {
                    ClientAction.Ready => Ready(lobby, session.Player!, command.Ships),
                    ClientAction.Shoot => Shoot(lobby, session.Player!, command),
                    _ => "Вы уже находитесь в лобби."
                };
            }

            if (error is null)
                // Успех: разослать всем свежий state; инициатору — с его requestId.
                Publish(session.Lobby!, session, command.RequestId);
            else
                session.Send(new ServerMessage(Error: error, RequestId: command.RequestId));
        }
    }

    /// <summary>
    /// Игрок отвалился.
    /// До боя — место освобождается, расстановки сбрасываются, фаза → Lobby.
    /// В бою — игрок выбывает; если был его ход — передаём дальше.
    /// </summary>
    public void Disconnect(ClientSession session)
    {
        lock (gate)
        {
            if (session.Lobby is not { } lobby || session.Player is not { } player)
                return;

            player.Session = null;
            session.Lobby = null;
            session.Player = null;

            // Все ушли — удаляем лобби целиком.
            if (lobby.Players.All(member => member.Session is null))
            {
                lobbies.Remove(lobby.Code);
                return;
            }

            lobby.Event = $"{player.Name} отключился от игры.";
            switch (lobby.Phase)
            {
                case MatchPhase.Lobby:
                case MatchPhase.Placement:
                    lobby.Players.Remove(player);
                    lobby.Phase = MatchPhase.Lobby;
                    foreach (Player member in lobby.Players)
                        member.Fleet = null; // надо ждать двоих и расставлять заново
                    break;
                case MatchPhase.Battle:
                    if (!CheckWinner(lobby) && lobby.ActiveId == player.Id)
                        Advance(lobby);
                    break;
            }
            Publish(lobby);
        }
    }

    /// <summary>Create или Join. Возвращает текст ошибки или null при успехе.</summary>
    private string? EnterLobby(ClientSession session, ClientCommand command)
    {
        if (command.Action is not (ClientAction.Create or ClientAction.Join))
            return "Сначала создайте лобби или подключитесь к нему.";
        string? name = command.Name?.Trim();
        if (name is null || name.Length is < 1 or > 16 || name.Any(char.IsControl))
            return "Имя должно содержать от 1 до 16 символов.";

        Lobby lobby;
        if (command.Action == ClientAction.Create)
        {
            // Генерируем уникальный 6-символьный код.
            string code;
            do
            {
                code = new string(Random.Shared.GetItems(CodeCharacters.AsSpan(), 6));
            } while (lobbies.ContainsKey(code));
            lobby = new Lobby(code);
            lobbies.Add(code, lobby);
        }
        else
        {
            if (!lobbies.TryGetValue(command.Code?.Trim().ToUpperInvariant() ?? "", out Lobby? existing))
                return "Лобби с таким кодом не найдено.";
            if (existing.Phase != MatchPhase.Lobby)
                return "Лобби заполнено или игра уже началась.";
            if (existing.Players.Any(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)))
                return "В лобби уже есть игрок с таким именем.";
            lobby = existing;
        }

        // Id 1..PlayerCount — первый свободный номер в этом лобби.
        int id = Enumerable.Range(1, WireProtocol.PlayerCount)
            .First(candidate => lobby.Players.All(member => member.Id != candidate));
        var player = new Player(id, name, session);
        lobby.Players.Add(player);
        session.Player = player;
        session.Lobby = lobby;
        lobby.Event = $"{name} вошёл в лобби.";

        // Трое собрались — переходим к расстановке.
        if (lobby.Players.Count == WireProtocol.PlayerCount)
        {
            lobby.Phase = MatchPhase.Placement;
            lobby.Event = "Все игроки подключились. Расставьте корабли.";
        }
        return null;
    }

    /// <summary>Игрок прислал флот. Когда все готовы — старт боя.</summary>
    private static string? Ready(Lobby lobby, Player player, ShipPlacement[]? ships)
    {
        if (lobby.Phase != MatchPhase.Placement || player.Fleet is not null)
            return "Сейчас нельзя изменить расстановку.";
        if (!FleetRules.IsComplete(ships))
            return "Проверьте состав флота и расстояние между кораблями.";

        player.Fleet = ships;
        lobby.Event = $"{player.Name} подтвердил расстановку.";
        if (lobby.Players.All(member => member.Fleet is not null))
        {
            lobby.Phase = MatchPhase.Battle;
            lobby.Event = "Бой начался.";
            Advance(lobby); // выбрать первого ходящего и запустить таймер
        }
        return null;
    }

    /// <summary>
    /// Выстрел. Попадание — ход остаётся у стрелявшего; промах — ход дальше.
    /// Если у цели не осталось кораблей — она выбывает; проверяем победителя.
    /// </summary>
    private static string? Shoot(Lobby lobby, Player player, ClientCommand command)
    {
        if (lobby.Phase != MatchPhase.Battle || lobby.ActiveId != player.Id)
            return "Сейчас ход другого игрока.";
        Player? target = lobby.Players.Find(member => member.Id == command.TargetId);
        if (target is null || target.Id == player.Id || !target.InBattle)
            return "Этот игрок недоступен для выстрела.";
        if (command.X is not int x || command.Y is not int y || !FleetRules.InBounds(x, y))
            return "Выберите клетку внутри поля.";
        // HashSet.Add вернёт false, если клетка уже была под огнём.
        if (!target.Shots.Add((x, y)))
            return "По этой клетке уже стреляли.";

        ShipPlacement? ship = target.Fleet!.FirstOrDefault(candidate => candidate.Cells().Contains((x, y)));
        string result = ship is null ? "мимо" : target.IsSunk(ship) ? "корабль потоплен" : "попадание";
        lobby.Event = $"{player.Name} → {target.Name}, {FleetRules.Address(x, y)} · {result}.";
        if (target.RemainingShips == 0)
            lobby.Event += $" {target.Name} выбыл из боя.";
        // Промах передаёт ход; попадание — можно стрелять ещё (пока не кончится таймер).
        if (!CheckWinner(lobby) && ship is null)
            Advance(lobby);
        return null;
    }

    /// <summary>Если время хода вышло — пропуск и переход к следующему.</summary>
    private void CheckDeadline(Lobby lobby)
    {
        if (lobby.Phase != MatchPhase.Battle || RemainingMilliseconds(lobby) > 0)
            return;

        Player active = lobby.Players.First(player => player.Id == lobby.ActiveId);
        lobby.Event = $"Время хода игрока {active.Name} истекло.";
        Advance(lobby);
        Publish(lobby);
    }

    /// <summary>
    /// Остался ≤1 живой игрок в бою → Finished.
    /// Возвращает true, если матч уже завершён.
    /// </summary>
    private static bool CheckWinner(Lobby lobby)
    {
        Player[] survivors = lobby.Players.Where(player => player.InBattle).ToArray();
        if (survivors.Length > 1)
            return false;

        lobby.Phase = MatchPhase.Finished;
        lobby.ActiveId = null;
        lobby.WinnerId = survivors.FirstOrDefault()?.Id; // null = ничья (все выбыли)
        return true;
    }

    /// <summary>Следующий живой игрок по возрастанию Id (кольцо).</summary>
    private static void Advance(Lobby lobby)
    {
        int previous = lobby.ActiveId ?? 0;
        Player[] survivors = lobby.Players.Where(player => player.InBattle).OrderBy(player => player.Id).ToArray();
        lobby.ActiveId = (survivors.FirstOrDefault(player => player.Id > previous) ?? survivors[0]).Id;
        lobby.TurnStarted = Stopwatch.GetTimestamp(); // точка отсчёта таймера
    }

    private static int RemainingMilliseconds(Lobby lobby) => lobby.Phase == MatchPhase.Battle
        ? Math.Max(0, WireProtocol.TurnSeconds * 1000 - (int)Stopwatch.GetElapsedTime(lobby.TurnStarted).TotalMilliseconds)
        : 0;

    /// <summary>
    /// Разослать персональный MatchView каждому подключённому.
    /// revealShips=true только для «своего» поля — чужие целые корабли скрыты.
    /// </summary>
    private static void Publish(Lobby lobby, ClientSession? sender = null, int? requestId = null)
    {
        foreach (Player player in lobby.Players.Where(member => member.Session is not null))
        {
            PlayerView[] views = lobby.Players.OrderBy(member => member.Id)
                .Select(member => member.View(revealShips: member == player)).ToArray();
            var state = new MatchView(lobby.Code, player.Id, lobby.Phase, views, lobby.ActiveId,
                RemainingMilliseconds(lobby), lobby.WinnerId, lobby.Event);
            player.Session!.Send(new ServerMessage(state, RequestId: player.Session == sender ? requestId : null));
        }
    }
}

/// <summary>Комната: код, список игроков, фаза, чей ход, таймер, последнее событие.</summary>
internal sealed class Lobby(string code)
{
    public string Code { get; } = code;
    public List<Player> Players { get; } = new();
    public MatchPhase Phase { get; set; }
    public int? ActiveId { get; set; }   // чей сейчас ход
    public int? WinnerId { get; set; }
    public long TurnStarted { get; set; } // Stopwatch timestamp начала хода
    public string Event { get; set; } = "";
}

/// <summary>Игрок внутри лобби: флот, попавшие по нему выстрелы, связь с сессией.</summary>
internal sealed class Player(int id, string name, ClientSession session)
{
    public int Id { get; } = id;
    public string Name { get; } = name;
    public ClientSession? Session { get; set; } = session; // null = отключился
    public ShipPlacement[]? Fleet { get; set; }            // null = ещё не Ready
    public HashSet<(int X, int Y)> Shots { get; } = new(); // все выстрелы ПО этому игроку
    public int RemainingShips => Fleet?.Count(ship => !IsSunk(ship)) ?? 0;
    // В бою только если онлайн и есть живые корабли.
    public bool InBattle => Session is not null && RemainingShips > 0;

    public bool IsSunk(ShipPlacement ship) => ship.Cells().All(Shots.Contains);

    /// <summary>
    /// Собрать Board для клиента.
    /// Сначала помечаем все выстрелы как Miss, потом поверх — Hit/Sunk/Ship.
    /// </summary>
    public PlayerView View(bool revealShips)
    {
        var board = new CellMark[FleetRules.Size * FleetRules.Size];
        foreach (var (x, y) in Shots)
            board[FleetRules.Index(x, y)] = CellMark.Miss;

        foreach (ShipPlacement ship in Fleet ?? [])
        {
            bool sunk = IsSunk(ship);
            foreach (var (x, y) in ship.Cells())
            {
                if (sunk)
                    board[FleetRules.Index(x, y)] = CellMark.Sunk;
                else if (Shots.Contains((x, y)))
                    board[FleetRules.Index(x, y)] = CellMark.Hit;
                else if (revealShips)
                    board[FleetRules.Index(x, y)] = CellMark.Ship;
            }
        }
        return new PlayerView(Id, Name, Session is not null, Fleet is not null, RemainingShips, board);
    }
}
