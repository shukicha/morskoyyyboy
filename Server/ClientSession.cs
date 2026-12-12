using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SeaBattle.Shared;

namespace SeaBattle.Server;

internal sealed class ClientSession(GameServer server, TcpClient socket)
{
    private readonly Channel<ServerMessage> messages = Channel.CreateBounded<ServerMessage>(64);

    public Lobby? Lobby { get; set; }
    public Player? Player { get; set; }

    public void Send(ServerMessage message)
    {
        if (!messages.Writer.TryWrite(message))
            socket.Dispose();
    }

    public async Task RunAsync(CancellationToken serverStop)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(serverStop);
        using (socket)
        {
            socket.NoDelay = true;
            var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            Task reading = ReadAsync(reader, stop.Token);
            Task writing = WriteAsync(stream, stop.Token);
            try
            {
                await Task.WhenAny(reading, writing);
                await stop.CancelAsync();
                await Task.WhenAll(reading, writing);
            }
            catch (Exception error) when (error is IOException or SocketException
                or ObjectDisposedException or OperationCanceledException)
            {
            }
            finally
            {
                server.Disconnect(this);
            }
        }
    }

    private async Task ReadAsync(StreamReader reader, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(WireProtocol.ReadTimeout);
            string? line = await reader.ReadLineAsync(timeout.Token);
            if (line is null)
                return;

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

    private async Task WriteAsync(NetworkStream stream, CancellationToken stop)
    {
        await foreach (ServerMessage message in messages.Reader.ReadAllAsync(stop))
        {
            string line = JsonSerializer.Serialize(message, WireProtocol.Json);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), stop);
        }
    }
}
