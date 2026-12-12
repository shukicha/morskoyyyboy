using System.Net.Sockets;
using SeaBattle.Server;
using SeaBattle.Shared;

int port = WireProtocol.DefaultPort;
if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], out port) || port is < 1 or > 65535)))
{
    Console.Error.WriteLine("Укажите порт от 1 до 65535.");
    return 1;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

try
{
    await new GameServer().RunAsync(port, stop.Token);
    return 0;
}
catch (SocketException error)
{
    Console.Error.WriteLine($"Ошибка сокета на порту {port}: {error.Message}");
    return 1;
}
