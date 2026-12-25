using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BypassTray.Probe;

/// <summary>
/// Тестовый процесс с предсказуемым именем (bypass-probe.exe) для проб «по процессу»
/// и UDP-эха с одноразовой меткой. sub-команды:
///   http &lt;url&gt; [--proxy host:port]  — HTTP(S)-проба (через прокси при --proxy);
///   tcp &lt;host&gt; &lt;port&gt;              — TCP-подключение;
///   udp-echo &lt;host&gt; &lt;port&gt; &lt;label&gt; — UDP-датаграмма с меткой, ожидание эха;
///   echo-server &lt;port&gt;              — мини UDP-эхо-сервер (эхо принятых датаграмм).
/// Вывод: JSON {ok, ...} в stdout.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("использование: bypass-probe <http|tcp|udp-echo|echo-server> ...");
            return 2;
        }

        try
        {
            return args[0] switch
            {
                "http" => await HttpAsync(args),
                "tcp" => Tcp(args),
                "udp-echo" => await UdpEchoAsync(args),
                "echo-server" => await EchoServerAsync(args),
                _ => Unknown(),
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
            return 1;
        }
    }

    private static int Unknown()
    {
        Console.Error.WriteLine("неизвестная команда: см. использование");
        return 2;
    }

    private static async Task<int> HttpAsync(string[] args)
    {
        if (args.Length < 2)
            return 2;
        var url = args[1];
        var proxy = (string?)null;
        for (var i = 2; i + 1 < args.Length; i++)
            if (args[i] == "--proxy")
                proxy = args[i + 1];

        var handler = new HttpClientHandler();
        if (proxy is not null)
            handler.Proxy = new WebProxy(proxy);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var start = Stopwatch.GetTimestamp();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        var ms = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = (int)response.StatusCode < 600,
            status = (int)response.StatusCode,
            ms,
            proxy = proxy ?? "direct",
        }));
        return 0;
    }

    private static int Tcp(string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[2], out var port))
            return 2;
        var start = Stopwatch.GetTimestamp();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(args[1], port);
        var ms = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, ms }));
        return 0;
    }

    private static async Task<int> UdpEchoAsync(string[] args)
    {
        if (args.Length < 4 || !int.TryParse(args[2], out var port))
            return 2;
        var host = args[1];
        var label = args[3];
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        client.ReceiveTimeout = 5000;
        var payload = Encoding.UTF8.GetBytes(label);
        await client.SendToAsync(payload, SocketFlags.None, new IPEndPoint(
            (await Dns.GetHostAddressesAsync(host))[0], port));
        var buffer = new byte[512];
        var received = await client.ReceiveAsync(buffer, SocketFlags.None);
        var echoed = Encoding.UTF8.GetString(buffer, 0, received);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = echoed == label,
            echoed,
            label,
        }));
        return echoed == label ? 0 : 1;
    }

    private static async Task<int> EchoServerAsync(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out var port))
            return 2;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        listener.Bind(new IPEndPoint(IPAddress.Any, port));
        var buffer = new byte[512];
        var end = new IPEndPoint(IPAddress.Any, 0);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, listening = port }));
        while (true)
        {
            var received = await listener.ReceiveFromAsync(buffer, SocketFlags.None, end);
            await listener.SendToAsync(new ArraySegment<byte>(buffer, 0, received.ReceivedBytes), SocketFlags.None, received.RemoteEndPoint);
        }
    }
}