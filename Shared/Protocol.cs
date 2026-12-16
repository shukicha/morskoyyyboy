using System.Text.Json;
using System.Text.Json.Serialization;

namespace SeaBattle.Shared;

// =============================================================================
// Protocol.cs — «язык» общения клиента и сервера по сети.
//
// Канал: TCP, одно JSON-сообщение UTF-8 на строку (заканчивается \n).
// Клиент шлёт ClientCommand, сервер отвечает ServerMessage.
// Оба проекта ссылаются на эту библиотеку, чтобы типы совпадали.
// =============================================================================

/// <summary>Что клиент просит сделать сервер.</summary>
public enum ClientAction
{
    Create, // создать новое лобби
    Join,   // войти в лобби по коду
    Ready,  // подтвердить расстановку кораблей
    Shoot,  // выстрел по клетке соперника
    Ping    // «я ещё на связи» (heartbeat), без игровой логики
}

/// <summary>На какой стадии сейчас партия.</summary>
public enum MatchPhase
{
    Lobby,     // ждём, пока наберутся 2 игрока
    Placement, // все на месте, ставят корабли
    Battle,    // идёт бой
    Finished   // есть победитель (или все выбыли)
}

/// <summary>
/// Что нарисовано в одной клетке поля в снимке для клиента.
/// Unknown — пусто / неизвестно сопернику; Ship видно только владельцу поля.
/// </summary>
public enum CellMark { Unknown, Ship, Miss, Hit, Sunk }

/// <summary>
/// Команда от клиента. Неиспользуемые поля для конкретного Action остаются null.
/// RequestId — номер запроса: сервер вернёт его в ответе, чтобы клиент понял,
/// что именно на его команду пришёл ответ (а не чужой broadcast).
/// </summary>
public sealed record ClientCommand(
    ClientAction Action, int RequestId,
    string? Name = null,           // Create / Join — имя игрока
    string? Code = null,           // Join — код лобби
    ShipPlacement[]? Ships = null, // Ready — полный флот
    int? TargetId = null,          // Shoot — id игрока, по чьему полю стреляем
    int? X = null, int? Y = null); // Shoot — координаты клетки (0..9)

/// <summary>
/// Ответ сервера. Обычно либо State (снимок матча), либо Error.
/// RequestId заполнен только у инициатора команды; у остальных — null (рассылка).
/// </summary>
public sealed record ServerMessage(MatchView? State = null, string? Error = null, int? RequestId = null);

/// <summary>
/// Полный снимок матча «глазами» одного игрока (SelfId).
/// TurnMilliseconds — сколько миллисекунд осталось на текущий ход.
/// Event — текст последнего события для строки статуса в UI.
/// </summary>
public sealed record MatchView(
    string Code, int SelfId, MatchPhase Phase, PlayerView[] Players, int? ActiveId,
    int TurnMilliseconds, int? WinnerId, string Event);

/// <summary>
/// Как один игрок выглядит для получателя снимка.
/// Board — 100 клеток (y * 10 + x). Чужие целые корабли не раскрываются.
/// </summary>
public sealed record PlayerView(
    int Id, string Name, bool Connected, bool Ready, int RemainingShips, CellMark[] Board);

/// <summary>
/// Один корабль: левый верх (или «начало») в (X,Y), длина, ориентация.
/// Vertical=true — клетки идут вниз по Y, иначе вправо по X.
/// </summary>
public sealed record ShipPlacement(int X, int Y, int Length, bool Vertical)
{
    /// <summary>Все клетки, которые занимает этот корабль.</summary>
    public IEnumerable<(int X, int Y)> Cells()
    {
        for (int offset = 0; offset < Length; offset++)
            yield return (X + (Vertical ? 0 : offset), Y + (Vertical ? offset : 0));
    }
}

/// <summary>Константы сети и общие настройки JSON-сериализации.</summary>
public static class WireProtocol
{
    public const int DefaultPort = 5050;
    public const int PlayerCount = 2;   // партия на двоих
    public const int TurnSeconds = 30;  // лимит времени на ход

    // Клиент шлёт Ping с этим интервалом; сервер ждёт данные не дольше ReadTimeout.
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);

    // camelCase в JSON, enum как строки ("create", "lobby"), null-поля не пишем.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}
