using System.Text.Json;
using System.Text.Json.Serialization;

namespace SeaBattle.Shared;

public enum ClientAction { Create, Join, Ready, Shoot, Ping }
public enum MatchPhase { Lobby, Placement, Battle, Finished }
public enum CellMark { Unknown, Ship, Miss, Hit, Sunk }

public sealed record ClientCommand(
    ClientAction Action, int RequestId,
    string? Name = null, string? Code = null, ShipPlacement[]? Ships = null,
    int? TargetId = null, int? X = null, int? Y = null);

public sealed record ServerMessage(MatchView? State = null, string? Error = null, int? RequestId = null);

public sealed record MatchView(
    string Code, int SelfId, MatchPhase Phase, PlayerView[] Players, int? ActiveId,
    int TurnMilliseconds, int? WinnerId, string Event);

public sealed record PlayerView(
    int Id, string Name, bool Connected, bool Ready, int RemainingShips, CellMark[] Board);

public sealed record ShipPlacement(int X, int Y, int Length, bool Vertical)
{
    public IEnumerable<(int X, int Y)> Cells()
    {
        for (int offset = 0; offset < Length; offset++)
            yield return (X + (Vertical ? 0 : offset), Y + (Vertical ? offset : 0));
    }
}

public static class WireProtocol
{
    public const int DefaultPort = 5050;
    public const int PlayerCount = 3;
    public const int TurnSeconds = 30;
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}
