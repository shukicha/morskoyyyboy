using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SeaBattle.Shared;

namespace SeaBattle.Server;

// =============================================================================
// ClientSession.cs — одно TCP-подключение игрока.
// Читает JSON-команды построчно и передаёт их в GameServer.Handle.
// Ответы кладёт в очередь Channel и пишет в сокет отдельной задачей.
// При любом обрыве вызывает server.Disconnect.
// =============================================================================

internal sealed class ClientSession(GameServer server, TcpClient socket)
{
    // Очередь исходящих сообщений. Если переполнена (клиент не читает) — рвём сокет.
    private readonly Channel<ServerMessage> messages = Channel.CreateBounded<ServerMessage>(64);

    /// <summary>Лобби, в котором сейчас этот клиент (null до Create/Join).</summary>
    public Lobby? Lobby { get; set; }

    /// <summary>Игрок внутри лобби, привязанный к этой сессии.</summary>
    public Player? Player { get; set; }

    /// <summary>Положить ответ в очередь на отправку (вызывается из GameServer).</summary>
    public void Send(ServerMessage message)
    {
        if (!messages.Writer.TryWrite(message))
            socket.Dispose(); // клиент «завис» — закрываем соединение
    }

    /// <summary>Главный цикл сессии: параллельно чтение и запись, пока одно не упадёт.</summary>
    public async Task RunAsync(CancellationToken serverStop)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(serverStop);
        using (socket)
        {
            socket.NoDelay = true; // не копить мелкие пакеты (Nagle off)
            var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            Task reading = ReadAsync(reader, stop.Token);
            Task writing = WriteAsync(stream, stop.Token);
            try
            {
                // Как только чтение или запись закончились — гасим вторую задачу.
                await Task.WhenAny(reading, writing);
                await stop.CancelAsync();
                await Task.WhenAll(reading, writing);
            }
            catch (Exception error) when (error is IOException or SocketException
                or ObjectDisposedException or OperationCanceledException)
            {
                // Штатный обрыв сети / отмена — не логируем как аварию.
            }
            finally
            {
                // Важно: убрать игрока из лобби и уведомить остальных.
                server.Disconnect(this);
            }
        }
    }

    /// <summary>Цикл приёма: строка → JSON → Handle. Таймаут чтения = ReadTimeout.</summary>
    private async Task ReadAsync(StreamReader reader, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(WireProtocol.ReadTimeout);
            string? line = await reader.ReadLineAsync(timeout.Token);
            if (line is null)
                return; // клиент закрыл соединение

            try
            {
                ClientCommand command = JsonSerializer.Deserialize<ClientCommand>(line, WireProtocol.Json)
                    ?? throw new JsonException();
                server.Handle(this, command);
            }
            catch (JsonException)
            {
                Send(new ServerMessage(Error: "Сервер получил некорректное сообщение."));
            }
        }
    }

    /// <summary>Цикл отправки: берём из Channel, сериализуем, пишем строку + \\n.</summary>
    private async Task WriteAsync(NetworkStream stream, CancellationToken stop)
    {
        await foreach (ServerMessage message in messages.Reader.ReadAllAsync(stop))
        {
            string line = JsonSerializer.Serialize(message, WireProtocol.Json);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), stop);
        }
    }
}
