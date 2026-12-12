using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SeaBattle.Shared;

namespace SeaBattle.Server;

internal sealed class GameServer
{
    private const string CodeCharacters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private readonly object gate = new();
    private readonly Dictionary<string, Lobby> lobbies = new();

    public async Task RunAsync(int port, CancellationToken stop)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"Морской бой · TCP-порт {port}");
        Task clock = RunClockAsync(stop);
        var sessions = new List<Task>();

        try
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient socket = await listener.AcceptTcpClientAsync(stop);
                sessions.RemoveAll(task => task.IsCompletedSuccessfully);
                sessions.Add(new ClientSession(this, socket).RunAsync(stop));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
            if (stop.IsCancellationRequested)
                await Task.WhenAll(sessions.Append(clock));
        }
    }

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

    public void Handle(ClientSession session, ClientCommand command)
    {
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
                error = EnterLobby(session, command);
            }
            else
            {
                Lobby lobby = session.Lobby;
                CheckDeadline(lobby);
                error = command.Action switch
                {
                    ClientAction.Ready => Ready(lobby, session.Player!, command.Ships),
                    ClientAction.Shoot => Shoot(lobby, session.Player!, command),
                    _ => "Вы уже находитесь в лобби."
                };
            }

            if (error is null)
                Publish(session.Lobby!, session, command.RequestId);
            else
                session.Send(new ServerMessage(Error: error, RequestId: command.RequestId));
        }
    }

    public void Disconnect(ClientSession session)
    {
        lock (gate)
        {
            if (session.Lobby is not { } lobby || session.Player is not { } player)
                return;

            player.Session = null;
            session.Lobby = null;
            session.Player = null;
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
                        member.Fleet = null;
                    break;
                case MatchPhase.Battle:
                    if (!CheckWinner(lobby) && lobby.ActiveId == player.Id)
                        Advance(lobby);
                    break;
            }
            Publish(lobby);
        }
    }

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

        int id = Enumerable.Range(1, WireProtocol.PlayerCount)
            .First(candidate => lobby.Players.All(member => member.Id != candidate));
        var player = new Player(id, name, session);
        lobby.Players.Add(player);
        session.Player = player;
        session.Lobby = lobby;
        lobby.Event = $"{name} вошёл в лобби.";
        if (lobby.Players.Count == WireProtocol.PlayerCount)
        {
            lobby.Phase = MatchPhase.Placement;
            lobby.Event = "Все игроки подключились. Расставьте корабли.";
        }
        return null;
    }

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
            Advance(lobby);
        }
        return null;
    }

    private static string? Shoot(Lobby lobby, Player player, ClientCommand command)
    {
        if (lobby.Phase != MatchPhase.Battle || lobby.ActiveId != player.Id)
            return "Сейчас ход другого игрока.";
        Player? target = lobby.Players.Find(member => member.Id == command.TargetId);
        if (target is null || target.Id == player.Id || !target.InBattle)
            return "Этот игрок недоступен для выстрела.";
        if (command.X is not int x || command.Y is not int y || !FleetRules.InBounds(x, y))
            return "Выберите клетку внутри поля.";
        if (!target.Shots.Add((x, y)))
            return "По этой клетке уже стреляли.";

        ShipPlacement? ship = target.Fleet!.FirstOrDefault(candidate => candidate.Cells().Contains((x, y)));
        string result = ship is null ? "мимо" : target.IsSunk(ship) ? "корабль потоплен" : "попадание";
        lobby.Event = $"{player.Name} → {target.Name}, {FleetRules.Address(x, y)} · {result}.";
        if (target.RemainingShips == 0)
            lobby.Event += $" {target.Name} выбыл из боя.";
        if (!CheckWinner(lobby) && ship is null)
            Advance(lobby);
        return null;
    }

    private void CheckDeadline(Lobby lobby)
    {
        if (lobby.Phase != MatchPhase.Battle || RemainingMilliseconds(lobby) > 0)
            return;

        Player active = lobby.Players.First(player => player.Id == lobby.ActiveId);
        lobby.Event = $"Время хода игрока {active.Name} истекло.";
        Advance(lobby);
        Publish(lobby);
    }

    private static bool CheckWinner(Lobby lobby)
    {
        Player[] survivors = lobby.Players.Where(player => player.InBattle).ToArray();
        if (survivors.Length > 1)
            return false;

        lobby.Phase = MatchPhase.Finished;
        lobby.ActiveId = null;
        lobby.WinnerId = survivors.FirstOrDefault()?.Id;
        return true;
    }

    private static void Advance(Lobby lobby)
    {
        int previous = lobby.ActiveId ?? 0;
        Player[] survivors = lobby.Players.Where(player => player.InBattle).OrderBy(player => player.Id).ToArray();
        lobby.ActiveId = (survivors.FirstOrDefault(player => player.Id > previous) ?? survivors[0]).Id;
        lobby.TurnStarted = Stopwatch.GetTimestamp();
    }

    private static int RemainingMilliseconds(Lobby lobby) => lobby.Phase == MatchPhase.Battle
        ? Math.Max(0, WireProtocol.TurnSeconds * 1000 - (int)Stopwatch.GetElapsedTime(lobby.TurnStarted).TotalMilliseconds)
        : 0;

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

internal sealed class Lobby(string code)
{
    public string Code { get; } = code;
    public List<Player> Players { get; } = new();
    public MatchPhase Phase { get; set; }
    public int? ActiveId { get; set; }
    public int? WinnerId { get; set; }
    public long TurnStarted { get; set; }
    public string Event { get; set; } = "";
}

internal sealed class Player(int id, string name, ClientSession session)
{
    public int Id { get; } = id;
    public string Name { get; } = name;
    public ClientSession? Session { get; set; } = session;
    public ShipPlacement[]? Fleet { get; set; }
    public HashSet<(int X, int Y)> Shots { get; } = new();
    public int RemainingShips => Fleet?.Count(ship => !IsSunk(ship)) ?? 0;
    public bool InBattle => Session is not null && RemainingShips > 0;

    public bool IsSunk(ShipPlacement ship) => ship.Cells().All(Shots.Contains);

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
