using System.Net.Sockets;
using SeaBattle.Server;
using SeaBattle.Shared;

// =============================================================================
// Program.cs (сервер) — точка входа консольного сервера.
// Запуск: dotnet run --project Server/Server.csproj
//         или с портом: ... -- 5050
// Ctrl+C корректно останавливает Accept и сессии через CancellationToken.
// =============================================================================

// Порт по умолчанию 5050; можно передать один аргумент-число.
int port = WireProtocol.DefaultPort;
if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], out port) || port is < 1 or > 65535)))
{
    Console.Error.WriteLine("Укажите порт от 1 до 65535.");
    return 1;
}

using var stop = new CancellationTokenSource();
// Не даём процессу сразу умереть на Ctrl+C — сначала отменяем токен.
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
    // Например порт уже занят другим процессом.
    Console.Error.WriteLine($"Ошибка сокета на порту {port}: {error.Message}");
    return 1;
}
