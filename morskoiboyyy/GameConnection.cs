using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SeaBattle.Shared;

namespace SeaBattle.Client;

/// <summary>
/// Сетевой слой клиента: TCP, JSON-команды, heartbeat.
/// Не зависит от UI — одинаково на Linux и Windows.
/// </summary>
internal sealed class GameConnection : IDisposable
{
    private readonly TcpClient socket = new() { NoDelay = true };
    private readonly SemaphoreSlim sending = new(1);

    public async Task ConnectAsync(string host, int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(host, port, timeout.Token);
    }

    public async Task SendAsync(ClientCommand command, CancellationToken stop = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await sending.WaitAsync(timeout.Token);
        try
        {
            string json = JsonSerializer.Serialize(command, WireProtocol.Json);
            await socket.GetStream().WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), timeout.Token);
        }
        finally
        {
            sending.Release();
        }
    }

    public async Task WatchAsync(Action<ServerMessage> receive)
    {
        using var stop = new CancellationTokenSource();
        using var reader = new StreamReader(socket.GetStream(), Encoding.UTF8, leaveOpen: true);
        Task reading = ReadAsync(reader, receive, stop.Token);
        Task heartbeat = SendHeartbeatsAsync(stop.Token);
        Task completed = await Task.WhenAny(reading, heartbeat);
        await stop.CancelAsync();
        try
        {
            await completed;
        }
        finally
        {
            try { await (completed == reading ? heartbeat : reading); }
            catch (Exception error) when (IsConnectionError(error)) { }
        }
    }

    private static async Task ReadAsync(StreamReader reader, Action<ServerMessage> receive, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(WireProtocol.ReadTimeout);
            string? line = await reader.ReadLineAsync(timeout.Token);
            if (line is null)
                throw new EndOfStreamException();

            var message = JsonSerializer.Deserialize<ServerMessage>(line, WireProtocol.Json)
                ?? throw new JsonException();
            if (message.State is { } state &&
                (string.IsNullOrEmpty(state.Code) || state.Event is null ||
                 state.Players is not { Length: >= 1 and <= WireProtocol.PlayerCount } ||
                 state.Players.Any(player => player is null || string.IsNullOrWhiteSpace(player.Name) ||
                     player.Board?.Length != FleetRules.Size * FleetRules.Size) ||
                 !state.Players.Any(player => player.Id == state.SelfId)))
                throw new JsonException();
            receive(message);
        }
    }

    private async Task SendHeartbeatsAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(WireProtocol.HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(stop))
            await SendAsync(new ClientCommand(ClientAction.Ping, 0), stop);
    }

    public static bool IsConnectionError(Exception error) => error is IOException or SocketException
        or ObjectDisposedException or InvalidOperationException or OperationCanceledException or JsonException
        or EndOfStreamException;

    public void Dispose() => socket.Dispose();
}
