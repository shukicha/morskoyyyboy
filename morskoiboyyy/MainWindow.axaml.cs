using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SeaBattle.Shared;

namespace SeaBattle.Client;

/// <summary>
/// Главное окно клиента на Avalonia (Linux / Windows).
/// Экраны: Menu → Lobby → Placement → Battle → Result.
/// </summary>
public partial class MainWindow : Window
{
    private enum Screen { Menu, Lobby, Placement, Battle, Result }

    private readonly Panel content = new() { [DockPanel.DockProperty] = Dock.Top };
    private readonly TextBlock contextLabel = Caption("", 14, Palette.Muted);
    private readonly TextBlock notice = Caption("", 14, Palette.Muted);
    private readonly Button leave = ButtonFor("В меню");
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly List<ShipPlacement> fleet = new();
    private readonly Dictionary<int, BoardControl> battleBoards = new();
    private readonly Dictionary<int, TextBlock> battleLabels = new();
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
    private TextBlock lobbyCode = null!;
    private TextBlock[] lobbyPlayers = [];
    private BoardControl placementBoard = null!;
    private Button[] lengthButtons = [];
    private Button rotate = null!;
    private Button auto = null!;
    private Button clear = null!;
    private Button ready = null!;
    private TextBlock placementStatus = null!;
    private TextBlock turnLabel = null!;
    private TextBlock timeLabel = null!;
    private TextBlock resultTitle = null!;
    private TextBlock resultDetail = null!;

    public MainWindow()
    {
        InitializeComponent();
        FontFamily = new FontFamily("Inter");

        var header = BuildHeader();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(notice, Dock.Bottom);
        notice.Margin = new Thickness(24, 0, 24, 12);
        notice.TextWrapping = TextWrapping.Wrap;

        var root = new DockPanel { Margin = new Thickness(0) };
        root.Children.Add(header);
        root.Children.Add(notice);
        content.Margin = new Thickness(24, 8, 24, 8);
        root.Children.Add(content);
        Content = root;

        KeyDown += OnWindowKeyDown;
        timer.Tick += (_, _) => Tick();
        Closed += (_, _) =>
        {
            timer.Stop();
            GameConnection? current = connection;
            connection = null;
            current?.Dispose();
        };

        SetScreen(Screen.Menu);
        timer.Start();
    }

    private Control BuildHeader()
    {
        leave.Click += (_, _) => ReturnToMenu("");
        leave.Width = 140;
        leave.HorizontalAlignment = HorizontalAlignment.Right;

        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(Caption("Морской бой", 28, bold: true));
        titles.Children.Add(contextLabel);

        var header = new Grid
        {
            Margin = new Thickness(24, 12, 24, 4),
            ColumnDefinitions = new ColumnDefinitions("*, Auto")
        };
        header.Children.Add(titles);
        Grid.SetColumn(leave, 1);
        header.Children.Add(leave);
        return header;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.R && screen == Screen.Placement && CanPlaceShips)
        {
            RotateShip();
            e.Handled = true;
        }
    }

    private void SetScreen(Screen next)
    {
        if (screen == next)
            return;

        content.Children.Clear();
        screen = next;
        leave.IsVisible = next != Screen.Menu;
        Control page = next switch
        {
            Screen.Menu => BuildMenu(),
            Screen.Lobby => BuildLobby(),
            Screen.Placement => BuildPlacement(),
            Screen.Battle => BuildBattle(),
            _ => BuildResult()
        };
        content.Children.Add(page);
    }

    private Control BuildMenu()
    {
        contextLabel.Text = "Сетевая игра для двоих · Linux / Windows";
        nameInput = Input(playerName, "Имя игрока", 16);
        hostInput = Input(hostName, "Адрес сервера", 253);
        portInput = Input(portText, "Порт", 5);
        codeInput = Input(roomCode, "Код лобби", 6);
        codeInput.Text = codeInput.Text?.ToUpperInvariant();

        createButton = ButtonFor("Создать лобби", primary: true);
        joinButton = ButtonFor("Подключиться");
        createButton.Click += async (_, _) => await ConnectAsync(ClientAction.Create);
        joinButton.Click += async (_, _) => await ConnectAsync(ClientAction.Join);

        var hostRow = new Grid { ColumnDefinitions = new ColumnDefinitions("2*, 12, *") };
        hostRow.Children.Add(Labeled("Адрес сервера", hostInput));
        var portBlock = Labeled("Порт", portInput);
        Grid.SetColumn(portBlock, 2);
        hostRow.Children.Add(portBlock);

        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*, 10, *"), Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(createButton);
        Grid.SetColumn(joinButton, 2);
        actions.Children.Add(joinButton);

        var card = Card(560);
        AddToCard(card, Caption("Подключение", 22, bold: true));
        AddToCard(card, Labeled("Имя игрока", nameInput));
        AddToCard(card, hostRow);
        AddToCard(card, Labeled("Код лобби для подключения", codeInput));
        AddToCard(card, actions);
        UpdateMenu();
        return Center(card);
    }

    private Control BuildLobby()
    {
        lobbyCode = Caption("", 26, Palette.Accent, bold: true);
        var copy = ButtonFor("Копировать код");
        copy.Click += async (_, _) =>
        {
            if (view is null)
                return;
            var clipboard = Clipboard;
            if (clipboard is null)
            {
                Report("Скопируйте код вручную.", error: true);
                return;
            }
            await clipboard.SetTextAsync(view.Code);
            Report("Код скопирован.");
        };

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        top.Children.Add(lobbyCode);
        Grid.SetColumn(copy, 1);
        top.Children.Add(copy);

        lobbyPlayers = Enumerable.Range(0, WireProtocol.PlayerCount)
            .Select(_ => Caption("", 15)).ToArray();

        var card = Card(550);
        AddToCard(card, top);
        AddToCard(card, Caption("Расстановка начнётся, когда подключатся двое.", 13, Palette.Muted));
        foreach (TextBlock slot in lobbyPlayers)
        {
            slot.Background = Palette.Brush(Palette.Water);
            slot.Padding = new Thickness(12, 10, 12, 10);
            slot.Margin = new Thickness(0, 4, 0, 4);
            AddToCard(card, slot);
        }
        return Center(card);
    }

    private Control BuildPlacement()
    {
        placementBoard = new BoardControl();
        placementBoard.CellClicked += EditFleet;

        placementStatus = Caption("", 13, Palette.Muted);
        lengthButtons = new Button[4];
        var sizes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*,6,*") };
        for (int i = 0; i < 4; i++)
        {
            int choice = i + 1;
            var button = ButtonFor("");
            button.Click += (_, _) =>
            {
                length = choice;
                UpdatePlacement();
            };
            lengthButtons[i] = button;
            Grid.SetColumn(button, i * 2);
            sizes.Children.Add(button);
        }

        rotate = ButtonFor("");
        rotate.Click += (_, _) => RotateShip();
        auto = ButtonFor("Расставить автоматически");
        auto.Click += (_, _) =>
        {
            fleet.Clear();
            fleet.AddRange(FleetRules.PlaceAutomatically());
            Report("");
            UpdatePlacement();
        };
        clear = ButtonFor("Очистить поле");
        clear.Click += (_, _) =>
        {
            ResetFleet();
            Report("");
            UpdatePlacement();
        };
        ready = ButtonFor("Подтвердить расстановку", primary: true);
        ready.Click += async (_, _) =>
            await SendAsync(new ClientCommand(ClientAction.Ready, NextRequest(), Ships: fleet.ToArray()));

        var side = new StackPanel
        {
            Spacing = 8,
            Width = 320,
            Background = Palette.Brush(Palette.Panel),
            Margin = new Thickness(8, 0, 0, 0)
        };
        side.Children.Add(Caption("Расстановка флота", 18, bold: true));
        side.Children.Add(placementStatus);
        side.Children.Add(sizes);
        side.Children.Add(rotate);
        side.Children.Add(auto);
        side.Children.Add(clear);
        side.Children.Add(Caption("ЛКМ — поставить, ПКМ (или Ctrl+ЛКМ) — убрать.\nКорабли не соприкасаются.", 12, Palette.Muted));
        side.Children.Add(ready);
        var sideBox = new Border
        {
            Child = side,
            Padding = new Thickness(16),
            Background = Palette.Brush(Palette.Panel),
            Margin = new Thickness(8, 0, 0, 0),
            Width = 352
        };
        side.Width = double.NaN;
        side.Background = null;
        side.Margin = new Thickness(0);

        var page = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        var boardCard = BoardCard(Caption("Ваше поле", 18, bold: true), placementBoard);
        page.Children.Add(boardCard);
        Grid.SetColumn(sideBox, 1);
        page.Children.Add(sideBox);
        return page;
    }

    private Control BuildBattle()
    {
        battleBoards.Clear();
        battleLabels.Clear();

        turnLabel = Caption("", 18, bold: true);
        timeLabel = Caption("", 24, Palette.Accent, bold: true);
        timeLabel.HorizontalAlignment = HorizontalAlignment.Right;

        var turnInner = new Grid { ColumnDefinitions = new ColumnDefinitions("*, Auto") };
        turnInner.Children.Add(turnLabel);
        Grid.SetColumn(timeLabel, 1);
        turnInner.Children.Add(timeLabel);
        var turn = new Border
        {
            Child = turnInner,
            Background = Palette.Brush(Palette.Panel),
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(14, 10, 14, 10)
        };

        var boardCols = string.Join(",8,", Enumerable.Repeat("*", WireProtocol.PlayerCount));
        var boards = new Grid { ColumnDefinitions = ColumnDefinitions.Parse(boardCols) };
        int index = 0;
        foreach (PlayerView player in view!.Players.OrderBy(p => p.Id != view.SelfId))
        {
            bool own = player.Id == view.SelfId;
            var board = new BoardControl();
            if (!own)
                board.CellClicked += (x, y, right) => Shoot(player.Id, x, y, right);
            var heading = Caption("", 14, bold: true);
            battleBoards[player.Id] = board;
            battleLabels[player.Id] = heading;
            var card = BoardCard(heading, board);
            Grid.SetColumn(card, index * 2);
            boards.Children.Add(card);
            index++;
        }

        var legend = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), Margin = new Thickness(0, 8, 0, 0) };
        legend.Children.Add(Caption("■  Корабль", 13, Palette.Ship));
        var miss = Caption("●  Промах", 13, Palette.Muted);
        Grid.SetColumn(miss, 1);
        legend.Children.Add(miss);
        var hit = Caption("×  Попадание", 13, Palette.Hit);
        Grid.SetColumn(hit, 2);
        legend.Children.Add(hit);
        var sunk = Caption("×  Потоплен", 13, Palette.Sunk);
        Grid.SetColumn(sunk, 3);
        legend.Children.Add(sunk);

        var page = new DockPanel();
        DockPanel.SetDock(turn, Dock.Top);
        DockPanel.SetDock(legend, Dock.Bottom);
        page.Children.Add(turn);
        page.Children.Add(legend);
        page.Children.Add(boards);
        return page;
    }

    private Control BuildResult()
    {
        resultTitle = Caption("", 34, Palette.Accent, bold: true);
        resultDetail = Caption("", 14, Palette.Muted);
        resultDetail.TextWrapping = TextWrapping.Wrap;
        var back = ButtonFor("Вернуться в меню", primary: true);
        back.Click += (_, _) => ReturnToMenu("");

        var card = Card(530);
        AddToCard(card, resultTitle);
        AddToCard(card, resultDetail);
        AddToCard(card, back);
        return Center(card);
    }

    private async Task ConnectAsync(ClientAction action)
    {
        if (connection is not null)
            return;

        playerName = nameInput.Text?.Trim() ?? "";
        hostName = hostInput.Text?.Trim() ?? "";
        portText = portInput.Text?.Trim() ?? "";
        roomCode = (codeInput.Text?.Trim() ?? "").ToUpperInvariant();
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
                await current.WatchAsync(message =>
                    Dispatcher.UIThread.Post(() => Receive(current, message)));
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
        nameInput.IsEnabled = hostInput.IsEnabled = portInput.IsEnabled = codeInput.IsEnabled = available;
        createButton.IsEnabled = joinButton.IsEnabled = available;
    }

    private void UpdateLobby()
    {
        lobbyCode.Text = view!.Code;
        for (int i = 0; i < lobbyPlayers.Length; i++)
        {
            if (i >= view.Players.Length)
            {
                lobbyPlayers[i].Text = "Свободное место";
                lobbyPlayers[i].Foreground = Palette.Brush(Palette.Muted);
                continue;
            }
            PlayerView player = view.Players[i];
            lobbyPlayers[i].Text = player.Id == view.SelfId ? $"{player.Name}  ·  Вы" : player.Name;
            lobbyPlayers[i].Foreground = Palette.Brush(Palette.Text);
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
            lengthButtons[i].Content = $"{size} × {available}";
            lengthButtons[i].IsEnabled = editable && available > 0;
            lengthButtons[i].Background = Palette.Brush(size == length && available > 0 ? Palette.Accent : Palette.Water);
            lengthButtons[i].Foreground = Palette.Brush(size == length && available > 0 ? Palette.Background : Palette.Text);
        }
        rotate.Content = vertical ? "Вертикально  ·  R" : "Горизонтально  ·  R";
        rotate.IsEnabled = editable && fleet.Count < FleetRules.Lengths.Count;
        auto.IsEnabled = editable;
        clear.IsEnabled = editable && fleet.Count > 0;
        ready.IsEnabled = editable && fleet.Count == FleetRules.Lengths.Count;
        ready.Content = Self.Ready ? "Расстановка подтверждена" : "Подтвердить расстановку";

        var cells = new CellMark[FleetRules.Size * FleetRules.Size];
        foreach (var (x, y) in fleet.SelectMany(ship => ship.Cells()))
            cells[FleetRules.Index(x, y)] = CellMark.Ship;
        placementBoard.Board = cells;
        placementBoard.PlacementPreview = editable ? PreviewPlacement : null;
        placementBoard.InvalidateVisual();
    }

    private (ShipPlacement Ship, bool Valid)? PreviewPlacement(int x, int y)
    {
        if (AvailableLength(length) == 0)
            return null;
        var ship = new ShipPlacement(x, y, length, vertical);
        return (ship, FleetRules.CanPlace(ship, fleet));
    }

    private void EditFleet(int x, int y, bool right)
    {
        if (!CanPlaceShips)
            return;
        if (right)
        {
            if (fleet.RemoveAll(ship => ship.Cells().Contains((x, y))) == 0)
                return;
        }
        else if (PreviewPlacement(x, y) is { } preview)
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
            battleBoards[player.Id].InvalidateVisual();
        }
        UpdateClock();
    }

    private int RemainingSeconds => view is null ? 0 : (int)Math.Ceiling(
        Math.Max(0, view.TurnMilliseconds - Stopwatch.GetElapsedTime(turnReceived).TotalMilliseconds) / 1000);

    private bool CanShoot(PlayerView target, int seconds) => screen == Screen.Battle && view is not null &&
        view.ActiveId == view.SelfId && target.Id != view.SelfId && target.Connected &&
        target.RemainingShips > 0 && pending == 0 && seconds > 0;

    private async void Shoot(int targetId, int x, int y, bool right)
    {
        if (right || view?.Players.FirstOrDefault(player => player.Id == targetId) is not { } target ||
            !CanShoot(target, RemainingSeconds) || target.Board[FleetRules.Index(x, y)] != CellMark.Unknown)
            return;
        await SendAsync(new ClientCommand(ClientAction.Shoot, NextRequest(), TargetId: targetId, X: x, Y: y));
    }

    private void UpdateClock()
    {
        int seconds = RemainingSeconds;
        timeLabel.Text = $"00:{seconds:00}";
        timeLabel.Foreground = Palette.Brush(seconds <= 5 ? Palette.Hit : Palette.Accent);
        foreach (PlayerView player in view!.Players)
        {
            BoardControl board = battleBoards[player.Id];
            bool canShoot = CanShoot(player, seconds);
            if (board.CanShoot == canShoot)
                continue;
            board.CanShoot = canShoot;
            board.InvalidateVisual();
        }
    }

    private void UpdateResult()
    {
        MatchView state = view!;
        bool won = state.WinnerId == state.SelfId;
        PlayerView? winner = state.Players.FirstOrDefault(player => player.Id == state.WinnerId);
        resultTitle.Text = won ? "Победа" : state.Phase == MatchPhase.Finished && winner is null ? "Ничья" : "Поражение";
        resultTitle.Foreground = Palette.Brush(won ? Palette.Accent : Palette.Text);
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
        notice.Foreground = Palette.Brush(error ? Palette.Sunk : Palette.Muted);
    }

    private static string ConnectionMessage(Exception error) => error switch
    {
        OperationCanceledException => "Сервер не ответил вовремя. Проверьте подключение.",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
            "Подключение отклонено. Проверьте, запущен ли сервер на указанном порту.",
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "Адрес сервера не найден.",
        JsonException => "Сервер прислал сообщение в неизвестном формате.",
        ArgumentException => "Проверьте адрес сервера и порт.",
        _ => "Связь с сервером потеряна. Можно подключиться снова из меню."
    };

    private static Border Card(double width)
    {
        var stack = new StackPanel { Spacing = 10 };
        return new Border
        {
            Width = width,
            Background = Palette.Brush(Palette.Panel),
            Padding = new Thickness(24, 18, 24, 18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = stack,
            Tag = stack
        };
    }

    private static void AddToCard(Border card, Control child) =>
        ((StackPanel)card.Tag!).Children.Add(child);

    private static Control Center(Control card) => new Panel
    {
        Children = { card }
    };

    private static Control BoardCard(TextBlock heading, BoardControl board)
    {
        board.HorizontalAlignment = HorizontalAlignment.Stretch;
        board.VerticalAlignment = VerticalAlignment.Stretch;
        var box = new DockPanel
        {
            Background = Palette.Brush(Palette.Panel),
            Margin = new Thickness(3)
        };
        DockPanel.SetDock(heading, Dock.Top);
        heading.Margin = new Thickness(10, 10, 10, 6);
        board.Margin = new Thickness(10, 0, 10, 10);
        box.Children.Add(heading);
        box.Children.Add(board);
        return box;
    }

    private static StackPanel Labeled(string title, Control input)
    {
        var block = new StackPanel { Spacing = 4 };
        block.Children.Add(Caption(title, 12, Palette.Muted));
        block.Children.Add(input);
        return block;
    }

    private static TextBlock Caption(string text, double size, Color? color = null, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeight.Bold : FontWeight.Normal,
        Foreground = Palette.Brush(color ?? Palette.Text),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button ButtonFor(string text, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 10, 12, 10),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = Palette.Brush(primary ? Palette.Accent : Palette.Water),
            Foreground = Palette.Brush(primary ? Palette.Background : Palette.Text)
        };
        return button;
    }

    private static TextBox Input(string text, string watermark, int maxLength) => new()
    {
        Text = text,
        Watermark = watermark,
        MaxLength = maxLength,
        Padding = new Thickness(10, 8, 10, 8),
        Background = Palette.Brush(Palette.Water),
        Foreground = Palette.Brush(Palette.Text),
        FontSize = 15
    };
}
