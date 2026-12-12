using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using SeaBattle.Shared;

namespace SeaBattle.Client;

internal sealed class MainForm : Form
{
    private enum Screen { Menu, Lobby, Placement, Battle, Result }

    private readonly Panel content = new() { Dock = DockStyle.Fill };
    private readonly Label contextLabel = Caption("", 10, Palette.Muted);
    private readonly Label notice = Caption("", 11, Palette.Muted);
    private readonly Button leave = ButtonFor("В меню");
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    private readonly List<ShipPlacement> fleet = new();
    private readonly Dictionary<int, BoardControl> battleBoards = new();
    private readonly Dictionary<int, Label> battleLabels = new();
    private const int RequestTimeoutSeconds = 8;

    private Screen? screen;
    private GameConnection? connection;
    private MatchView? view;
    private int requestSequence;
    private int pending;
    private long requestStarted;
    private long turnReceived;
    private int length = 4;
    private bool vertical;

    private string playerName = "";
    private string hostName = "127.0.0.1";
    private string portText = WireProtocol.DefaultPort.ToString();
    private string roomCode = "";
    private TextBox nameInput = null!;
    private TextBox hostInput = null!;
    private TextBox portInput = null!;
    private TextBox codeInput = null!;
    private Button createButton = null!;
    private Button joinButton = null!;
    private Label lobbyCode = null!;
    private Label[] lobbyPlayers = [];
    private BoardControl placementBoard = null!;
    private Button[] lengthButtons = [];
    private Button rotate = null!;
    private Button auto = null!;
    private Button clear = null!;
    private Button ready = null!;
    private Label placementStatus = null!;
    private Label turnLabel = null!;
    private Label timeLabel = null!;
    private Label resultTitle = null!;
    private Label resultDetail = null!;

    public MainForm()
    {
        Text = "Морской бой";
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1160, 730);
        MinimumSize = new Size(990, 645);
        BackColor = Palette.Background;
        ForeColor = Palette.Text;

        var root = Grid(1, 3, 74, 0, 51);
        root.Padding = new Padding(24, 10, 24, 8);
        root.Controls.Add(CreateHeader(), 0, 0);
        root.Controls.Add(content, 0, 1);
        notice.Padding = new Padding(2, 0, 0, 0);
        notice.AccessibleName = "События игры";
        root.Controls.Add(notice, 0, 2);
        Controls.Add(root);

        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.R && screen == Screen.Placement && CanPlaceShips)
            {
                RotateShip();
                e.Handled = true;
            }
        };
        timer.Tick += (_, _) => Tick();
        SetScreen(Screen.Menu);
        timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Dispose();
        GameConnection? current = connection;
        connection = null;
        current?.Dispose();
        base.OnFormClosed(e);
    }

    private Control CreateHeader()
    {
        var header = Grid(2, 2, 42, 23);
        header.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100);
        header.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 164);
        header.Controls.Add(Caption("Морской бой", 24, bold: true), 0, 0);
        header.Controls.Add(contextLabel, 0, 1);
        leave.Click += (_, _) => ReturnToMenu("");
        leave.Margin = new Padding(0, 11, 0, 11);
        header.Controls.Add(leave, 1, 0);
        header.SetRowSpan(leave, 2);
        return header;
    }

    private void SetScreen(Screen next)
    {
        if (screen == next)
            return;

        content.SuspendLayout();
        while (content.Controls.Count > 0)
            content.Controls[0].Dispose();
        screen = next;
        leave.Visible = next != Screen.Menu;
        Control page = next switch
        {
            Screen.Menu => BuildMenu(),
            Screen.Lobby => BuildLobby(),
            Screen.Placement => BuildPlacement(),
            Screen.Battle => BuildBattle(),
            _ => BuildResult()
        };
        page.Dock = DockStyle.Fill;
        content.Controls.Add(page);
        content.ResumeLayout();
    }

    private Control BuildMenu()
    {
        contextLabel.Text = "Сетевая игра для троих";
        var card = Grid(2, 8, 52, 25, 46, 25, 46, 25, 46, 56);
        card.BackColor = Palette.Panel;
        card.Padding = new Padding(24, 15, 24, 19);
        card.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 68);
        card.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 32);
        Span(card, Caption("Подключение", 20, bold: true), 0);

        nameInput = Input(playerName, "Имя игрока", 16);
        hostInput = Input(hostName, "Адрес сервера", 253);
        portInput = Input(portText, "Порт", 5);
        codeInput = Input(roomCode, "Код лобби", 6);
        codeInput.CharacterCasing = CharacterCasing.Upper;
        Span(card, Caption("Имя игрока", 10, Palette.Muted), 1);
        Span(card, nameInput, 2);
        card.Controls.Add(Caption("Адрес сервера", 10, Palette.Muted), 0, 3);
        card.Controls.Add(Caption("Порт", 10, Palette.Muted), 1, 3);
        card.Controls.Add(hostInput, 0, 4);
        card.Controls.Add(portInput, 1, 4);
        Span(card, Caption("Код лобби для подключения", 10, Palette.Muted), 5);
        Span(card, codeInput, 6);

        var actions = Grid(2, 1, 0);
        createButton = ButtonFor("Создать лобби", primary: true);
        joinButton = ButtonFor("Подключиться");
        createButton.Click += async (_, _) => await ConnectAsync(ClientAction.Create);
        joinButton.Click += async (_, _) => await ConnectAsync(ClientAction.Join);
        actions.Controls.Add(createButton, 0, 0);
        actions.Controls.Add(joinButton, 1, 0);
        Span(card, actions, 7);
        UpdateMenu();
        return Center(card, 560, 355);
    }

    private Control BuildLobby()
    {
        var card = Grid(2, 5, 65, 36, 47, 47, 47);
        card.Padding = new Padding(24, 17, 24, 13);
        card.BackColor = Palette.Panel;
        card.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 66);
        card.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 34);
        lobbyCode = Caption("", 22, Palette.Accent, bold: true);
        var copy = ButtonFor("Копировать код");
        copy.Margin = new Padding(3, 12, 3, 12);
        copy.Click += (_, _) =>
        {
            if (view is null)
                return;
            try
            {
                Clipboard.SetText(view.Code);
                Report("Код скопирован.");
            }
            catch (ExternalException)
            {
                Report("Буфер обмена занят. Код можно переписать вручную.", error: true);
            }
        };
        card.Controls.Add(lobbyCode, 0, 0);
        card.Controls.Add(copy, 1, 0);
        Span(card, Caption("Расстановка начнётся, когда подключатся трое.", 10, Palette.Muted), 1);
        lobbyPlayers = Enumerable.Range(0, WireProtocol.PlayerCount).Select(_ => Caption("", 12)).ToArray();
        for (int i = 0; i < lobbyPlayers.Length; i++)
        {
            lobbyPlayers[i].BackColor = Palette.Water;
            lobbyPlayers[i].Padding = new Padding(12, 0, 8, 0);
            lobbyPlayers[i].Margin = new Padding(0, 4, 0, 4);
            Span(card, lobbyPlayers[i], i + 2);
        }
        return Center(card, 550, 274);
    }

    private Control BuildPlacement()
    {
        var page = Grid(2, 1, 0);
        page.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 63);
        page.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 37);
        placementBoard = new BoardControl("Своё поле для расстановки");
        placementBoard.CellClicked += EditFleet;
        page.Controls.Add(BoardCard(Caption("Ваше поле", 17, bold: true), placementBoard), 0, 0);

        var side = Grid(1, 9, 44, 37, 46, 48, 47, 47, 56, 0, 56);
        side.BackColor = Palette.Panel;
        side.Padding = new Padding(18, 12, 18, 10);
        side.Margin = new Padding(8, 3, 0, 3);
        side.Controls.Add(Caption("Расстановка флота", 17, bold: true), 0, 0);
        placementStatus = Caption("", 10, Palette.Muted);
        side.Controls.Add(placementStatus, 0, 1);
        var sizes = Grid(4, 1, 0);
        lengthButtons = new Button[4];
        for (int i = 0; i < lengthButtons.Length; i++)
        {
            int choice = i + 1;
            var button = ButtonFor("");
            button.AccessibleName = $"Корабль на {choice} клетки";
            button.Click += (_, _) =>
            {
                length = choice;
                UpdatePlacement();
            };
            lengthButtons[i] = button;
            sizes.Controls.Add(button, i, 0);
        }
        side.Controls.Add(sizes, 0, 2);
        rotate = ButtonFor("");
        rotate.Click += (_, _) => RotateShip();
        side.Controls.Add(rotate, 0, 3);
        auto = ButtonFor("Расставить автоматически");
        auto.Click += (_, _) =>
        {
            fleet.Clear();
            fleet.AddRange(FleetRules.PlaceAutomatically());
            Report("");
            UpdatePlacement();
        };
        side.Controls.Add(auto, 0, 4);
        clear = ButtonFor("Очистить поле");
        clear.Click += (_, _) =>
        {
            ResetFleet();
            Report("");
            UpdatePlacement();
        };
        side.Controls.Add(clear, 0, 5);
        side.Controls.Add(Caption("Щёлкните слева, чтобы поставить корабль,\nсправа — чтобы убрать. Корабли не соприкасаются.", 10, Palette.Muted), 0, 6);
        ready = ButtonFor("Подтвердить расстановку", primary: true);
        ready.Click += async (_, _) => await SendAsync(new ClientCommand(ClientAction.Ready, NextRequest(), Ships: fleet.ToArray()));
        side.Controls.Add(ready, 0, 8);
        page.Controls.Add(side, 1, 0);
        return page;
    }

    private Control BuildBattle()
    {
        battleBoards.Clear();
        battleLabels.Clear();
        var page = Grid(1, 3, 61, 0, 44);
        var turn = Grid(2, 1, 0);
        turn.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100);
        turn.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 100);
        turn.BackColor = Palette.Panel;
        turn.Margin = new Padding(0, 2, 0, 7);
        turn.Padding = new Padding(14, 0, 14, 0);
        turnLabel = Caption("", 16, bold: true);
        timeLabel = Caption("", 22, Palette.Accent, bold: true);
        timeLabel.TextAlign = ContentAlignment.MiddleRight;
        turn.Controls.Add(turnLabel, 0, 0);
        turn.Controls.Add(timeLabel, 1, 0);
        page.Controls.Add(turn, 0, 0);

        var boards = Grid(WireProtocol.PlayerCount, 1, 0);
        int index = 0;
        foreach (PlayerView player in view!.Players.OrderBy(player => player.Id != view.SelfId))
        {
            bool own = player.Id == view.SelfId;
            var board = new BoardControl(own ? "Ваше поле" : $"Поле игрока {player.Name}");
            if (!own)
                board.CellClicked += (x, y, button) => Shoot(player.Id, x, y, button);
            var heading = Caption("", 12, bold: true);
            battleBoards.Add(player.Id, board);
            battleLabels.Add(player.Id, heading);
            boards.Controls.Add(BoardCard(heading, board), index++, 0);
        }
        page.Controls.Add(boards, 0, 1);

        var legend = Grid(4, 1, 0);
        legend.Controls.Add(Caption("■  Корабль", 11, Palette.Ship), 0, 0);
        legend.Controls.Add(Caption("●  Промах", 11, Palette.Muted), 1, 0);
        legend.Controls.Add(Caption("×  Попадание", 11, Palette.Hit), 2, 0);
        legend.Controls.Add(Caption("×  Потоплен", 11, Palette.Sunk), 3, 0);
        page.Controls.Add(legend, 0, 2);
        return page;
    }

    private Control BuildResult()
    {
        var card = Grid(1, 3, 81, 69, 58);
        card.Padding = new Padding(26, 16, 26, 16);
        card.BackColor = Palette.Panel;
        resultTitle = Caption("", 30, Palette.Accent, bold: true);
        resultDetail = Caption("", 12, Palette.Muted);
        var back = ButtonFor("Вернуться в меню", primary: true);
        back.Click += (_, _) => ReturnToMenu("");
        card.Controls.Add(resultTitle, 0, 0);
        card.Controls.Add(resultDetail, 0, 1);
        card.Controls.Add(back, 0, 2);
        return Center(card, 530, 240);
    }

    private async Task ConnectAsync(ClientAction action)
    {
        if (connection is not null)
            return;

        playerName = nameInput.Text.Trim();
        hostName = hostInput.Text.Trim();
        portText = portInput.Text.Trim();
        roomCode = codeInput.Text.Trim();
        if (playerName.Length == 0 || hostName.Length == 0 ||
            !int.TryParse(portText, out int port) || port is < 1 or > 65535)
        {
            Report("Введите имя, адрес сервера и порт от 1 до 65535.", error: true);
            return;
        }
        if (action == ClientAction.Join && (roomCode.Length != 6 || !roomCode.All(char.IsAsciiLetterOrDigit)))
        {
            Report("Введите шестизначный код лобби.", error: true);
            return;
        }

        var current = new GameConnection();
        connection = current;
        UpdateMenu();
        Report("Подключение к серверу…");
        try
        {
            await current.ConnectAsync(hostName, port);
            if (connection != current)
                return;
            await SendAsync(new ClientCommand(action, NextRequest(), Name: playerName, Code: roomCode));
            if (connection == current)
                await current.WatchAsync(message => Receive(current, message));
        }
        catch (Exception error) when (GameConnection.IsConnectionError(error) || error is ArgumentException)
        {
            if (connection == current)
                ReturnToMenu(ConnectionMessage(error), error: true);
        }
    }

    private async Task SendAsync(ClientCommand command)
    {
        if (connection is not { } current || pending != 0)
            return;
        pending = command.RequestId;
        requestStarted = Stopwatch.GetTimestamp();
        RefreshScreen();
        try
        {
            await current.SendAsync(command);
        }
        catch (Exception error) when (GameConnection.IsConnectionError(error))
        {
            if (connection == current)
                ReturnToMenu(ConnectionMessage(error), error: true);
        }
    }

    private void Receive(GameConnection current, ServerMessage message)
    {
        if (connection != current)
            return;

        if (message.RequestId == pending)
            pending = 0;
        if (message.Error is { } error)
        {
            if (view is null)
                ReturnToMenu(error, error: true);
            else
            {
                Report(error, error: true);
                RefreshScreen();
            }
            return;
        }
        if (message.State is not { } state)
            return;

        if (state.Phase == MatchPhase.Placement && view?.Phase != MatchPhase.Placement)
            ResetFleet();
        view = state;
        turnReceived = Stopwatch.GetTimestamp();
        Screen next = state.Phase switch
        {
            MatchPhase.Lobby => Screen.Lobby,
            MatchPhase.Placement => Screen.Placement,
            MatchPhase.Battle when Self.RemainingShips > 0 => Screen.Battle,
            _ => Screen.Result
        };
        SetScreen(next);
        contextLabel.Text = $"Лобби {state.Code}   ·   Вы — {Self.Name}";
        RefreshScreen();
        Report(state.Event);
    }

    private void RefreshScreen()
    {
        switch (screen)
        {
            case Screen.Menu: UpdateMenu(); break;
            case Screen.Lobby: UpdateLobby(); break;
            case Screen.Placement: UpdatePlacement(); break;
            case Screen.Battle: UpdateBattle(); break;
            case Screen.Result: UpdateResult(); break;
        }
    }

    private void UpdateMenu()
    {
        bool available = connection is null;
        nameInput.Enabled = hostInput.Enabled = portInput.Enabled = codeInput.Enabled = available;
        createButton.Enabled = joinButton.Enabled = available;
    }

    private void UpdateLobby()
    {
        lobbyCode.Text = view!.Code;
        for (int i = 0; i < lobbyPlayers.Length; i++)
        {
            if (i >= view.Players.Length)
            {
                lobbyPlayers[i].Text = "Свободное место";
                lobbyPlayers[i].ForeColor = Palette.Muted;
                continue;
            }
            PlayerView player = view.Players[i];
            lobbyPlayers[i].Text = player.Id == view.SelfId ? $"{player.Name}  ·  Вы" : player.Name;
            lobbyPlayers[i].ForeColor = Palette.Text;
        }
    }

    private bool CanPlaceShips => view is { Phase: MatchPhase.Placement } && !Self.Ready && pending == 0;
    private PlayerView Self => view!.Players.First(player => player.Id == view.SelfId);

    private int AvailableLength(int size) =>
        FleetRules.Lengths.Count(item => item == size) - fleet.Count(ship => ship.Length == size);

    private void UpdatePlacement()
    {
        bool editable = CanPlaceShips;
        placementStatus.Text = Self.Ready
            ? $"Готовы {view!.Players.Count(player => player.Ready)} из {WireProtocol.PlayerCount}. Ожидаем остальных."
            : $"На поле {fleet.Count} из {FleetRules.Lengths.Count} кораблей";
        for (int i = 0; i < lengthButtons.Length; i++)
        {
            int size = i + 1;
            int available = AvailableLength(size);
            lengthButtons[i].Text = $"{size} × {available}";
            lengthButtons[i].Enabled = editable && available > 0;
            lengthButtons[i].BackColor = size == length && available > 0 ? Palette.Accent : Palette.Water;
            lengthButtons[i].ForeColor = size == length && available > 0 ? Palette.Background : Palette.Text;
        }
        rotate.Text = vertical ? "Вертикально  ·  R" : "Горизонтально  ·  R";
        rotate.Enabled = editable && fleet.Count < FleetRules.Lengths.Count;
        auto.Enabled = editable;
        clear.Enabled = editable && fleet.Count > 0;
        ready.Enabled = editable && fleet.Count == FleetRules.Lengths.Count;
        ready.Text = Self.Ready ? "Расстановка подтверждена" : "Подтвердить расстановку";

        var cells = new CellMark[FleetRules.Size * FleetRules.Size];
        foreach (var (x, y) in fleet.SelectMany(ship => ship.Cells()))
            cells[FleetRules.Index(x, y)] = CellMark.Ship;
        placementBoard.Board = cells;
        placementBoard.PlacementPreview = editable ? PreviewPlacement : null;
        placementBoard.Invalidate();
    }

    private (ShipPlacement Ship, bool Valid)? PreviewPlacement(int x, int y)
    {
        if (AvailableLength(length) == 0)
            return null;
        var ship = new ShipPlacement(x, y, length, vertical);
        return (ship, FleetRules.CanPlace(ship, fleet));
    }

    private void EditFleet(int x, int y, MouseButtons button)
    {
        if (!CanPlaceShips)
            return;
        if (button == MouseButtons.Right)
        {
            int removed = fleet.RemoveAll(ship => ship.Cells().Contains((x, y)));
            if (removed == 0)
                return;
        }
        else if (button == MouseButtons.Left && PreviewPlacement(x, y) is { } preview)
        {
            if (!preview.Valid)
            {
                Report("Корабль должен помещаться на поле и находиться на расстоянии от других.", error: true);
                return;
            }
            fleet.Add(preview.Ship);
        }
        else
        {
            return;
        }
        if (AvailableLength(length) == 0)
            length = FleetRules.Lengths.FirstOrDefault(size => AvailableLength(size) > 0, 4);
        Report("");
        UpdatePlacement();
    }

    private void RotateShip()
    {
        vertical = !vertical;
        UpdatePlacement();
    }

    private void ResetFleet()
    {
        fleet.Clear();
        length = 4;
        vertical = false;
    }

    private void UpdateBattle()
    {
        MatchView state = view!;
        string activeName = state.Players.FirstOrDefault(player => player.Id == state.ActiveId)?.Name ?? "—";
        turnLabel.Text = state.ActiveId == state.SelfId ? "Ваш ход" : $"Ход игрока {activeName}";
        foreach (PlayerView player in state.Players)
        {
            string status = !player.Connected ? "отключился" :
                player.RemainingShips == 0 ? "выбыл" : $"корабли: {player.RemainingShips}";
            battleLabels[player.Id].Text = $"{(player.Id == state.SelfId ? "Ваше поле" : player.Name)}  ·  {status}";
            battleBoards[player.Id].Board = player.Board;
            battleBoards[player.Id].Invalidate();
        }
        UpdateClock();
    }

    private int RemainingSeconds => view is null ? 0 : (int)Math.Ceiling(
        Math.Max(0, view.TurnMilliseconds - Stopwatch.GetElapsedTime(turnReceived).TotalMilliseconds) / 1000);

    private bool CanShoot(PlayerView target, int seconds) => screen == Screen.Battle && view is not null &&
        view.ActiveId == view.SelfId && target.Id != view.SelfId && target.Connected &&
        target.RemainingShips > 0 && pending == 0 && seconds > 0;

    private async void Shoot(int targetId, int x, int y, MouseButtons button)
    {
        if (button != MouseButtons.Left || view?.Players.FirstOrDefault(player => player.Id == targetId) is not { } target ||
            !CanShoot(target, RemainingSeconds) || target.Board[FleetRules.Index(x, y)] != CellMark.Unknown)
            return;
        await SendAsync(new ClientCommand(ClientAction.Shoot, NextRequest(), TargetId: targetId, X: x, Y: y));
    }

    private void UpdateClock()
    {
        int seconds = RemainingSeconds;
        timeLabel.Text = $"00:{seconds:00}";
        timeLabel.ForeColor = seconds <= 5 ? Palette.Hit : Palette.Accent;
        foreach (PlayerView player in view!.Players)
        {
            BoardControl board = battleBoards[player.Id];
            bool canShoot = CanShoot(player, seconds);
            if (board.CanShoot == canShoot)
                continue;
            board.CanShoot = canShoot;
            board.Invalidate();
        }
    }

    private void UpdateResult()
    {
        MatchView state = view!;
        bool won = state.WinnerId == state.SelfId;
        PlayerView? winner = state.Players.FirstOrDefault(player => player.Id == state.WinnerId);
        resultTitle.Text = won ? "Победа" : state.Phase == MatchPhase.Finished && winner is null ? "Ничья" : "Поражение";
        resultTitle.ForeColor = won ? Palette.Accent : Palette.Text;
        string message = won ? "Вы остались в бою последним." : winner is not null
            ? $"Победил игрок {winner.Name}."
            : state.Phase == MatchPhase.Finished ? "Партия завершена." : "Ваш флот потоплен.";
        string disconnected = string.Join(", ", state.Players.Where(player => !player.Connected).Select(player => player.Name));
        resultDetail.Text = disconnected.Length == 0 ? message : $"{message}\nОтключились: {disconnected}.";
    }

    private void Tick()
    {
        if (pending != 0 && Stopwatch.GetElapsedTime(requestStarted) > TimeSpan.FromSeconds(RequestTimeoutSeconds))
        {
            ReturnToMenu("Сервер не ответил вовремя. Попробуйте подключиться снова.", error: true);
            return;
        }
        if (screen == Screen.Battle)
            UpdateClock();
    }

    private int NextRequest() => ++requestSequence;

    private void ReturnToMenu(string message, bool error = false)
    {
        GameConnection? current = connection;
        connection = null;
        current?.Dispose();
        pending = 0;
        view = null;
        SetScreen(Screen.Menu);
        UpdateMenu();
        Report(message, error);
    }

    private void Report(string message, bool error = false)
    {
        notice.Text = message;
        notice.ForeColor = error ? Palette.Sunk : Palette.Muted;
    }

    private static string ConnectionMessage(Exception error) => error switch
    {
        OperationCanceledException => "Сервер не ответил вовремя. Проверьте подключение.",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "Подключение отклонено. Проверьте, запущен ли сервер на указанном порту.",
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "Адрес сервера не найден.",
        JsonException => "Сервер прислал сообщение в неизвестном формате.",
        ArgumentException => "Проверьте адрес сервера и порт.",
        _ => "Связь с сервером потеряна. Можно подключиться снова из меню."
    };

    private static TableLayoutPanel Grid(int columns, int rows, params int[] heights)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = columns, RowCount = rows,
            Margin = Padding.Empty, Padding = Padding.Empty
        };
        for (int i = 0; i < columns; i++)
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
        for (int i = 0; i < rows; i++)
            table.RowStyles.Add(heights[i] == 0
                ? new RowStyle(SizeType.Percent, 100)
                : new RowStyle(SizeType.Absolute, heights[i]));
        return table;
    }

    private static Control Center(Control card, int width, int height)
    {
        var center = Grid(3, 3, 0, height, 0);
        center.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 50);
        center.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, width);
        center.ColumnStyles[2] = new ColumnStyle(SizeType.Percent, 50);
        center.Controls.Add(card, 1, 1);
        return center;
    }

    private static Control BoardCard(Label heading, BoardControl board)
    {
        var card = Grid(1, 2, 41, 0);
        card.BackColor = Palette.Panel;
        card.Padding = new Padding(9, 6, 9, 9);
        card.Margin = new Padding(3);
        card.Controls.Add(heading, 0, 0);
        board.Dock = DockStyle.Fill;
        card.Controls.Add(board, 0, 1);
        return card;
    }

    private static void Span(TableLayoutPanel table, Control child, int row)
    {
        table.Controls.Add(child, 0, row);
        table.SetColumnSpan(child, table.ColumnCount);
    }

    private static Label Caption(string text, int size, Color? color = null, bool bold = false) => new()
    {
        Text = text, Dock = DockStyle.Fill, Margin = Padding.Empty, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, ForeColor = color ?? Palette.Text,
        Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular)
    };

    private static Button ButtonFor(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, Dock = DockStyle.Fill, Margin = new Padding(3, 5, 3, 5), FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Palette.Accent : Palette.Water,
            ForeColor = primary ? Palette.Background : Palette.Text,
            UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    private static TextBox Input(string text, string description, int maxLength) => new()
    {
        Text = text, AccessibleName = description, MaxLength = maxLength,
        Dock = DockStyle.Top, Margin = new Padding(3, 3, 6, 5), BorderStyle = BorderStyle.FixedSingle,
        BackColor = Palette.Water, ForeColor = Palette.Text, Font = new Font("Segoe UI", 12)
    };
}
