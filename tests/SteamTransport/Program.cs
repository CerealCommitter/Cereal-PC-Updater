using System.Net.WebSockets;
using System.Text.Json;
using ComputerUpdater;
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls("http://127.0.0.1:0");
var app = builder.Build();
app.UseWebSockets();
app.MapGet("/json/list", () => new[] {
    new { id="BOGUS",title="SharedJSContext",type="page",url="https://fake.invalid/" },
    new { id="REAL",title="SharedJSContext",type="page",url="https://steamloopback.host/routes/store" }
});
var received = new List<int>();
app.Map("/devtools/page/REAL", async ctx =>
{
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var buf = new byte[16384];
    for (int i = 0; i <= 3; i++)
    {
        var req = await ws.ReceiveAsync(buf.AsMemory(), ctx.RequestAborted);
        using var doc = JsonDocument.Parse(buf.AsMemory(0, req.Count));
        int id = doc.RootElement.GetProperty("id").GetInt32();
        var expr = doc.RootElement.GetProperty("params").GetProperty("expression").GetString()!;
        if (i is 1 or 2 && !expr.Contains($"QueueAppUpdate({41 + i},0)")) throw new Exception("Invalid action");
        received.Add(id);
        await ws.SendAsync("{}"u8.ToArray(), WebSocketMessageType.Text, true, ctx.RequestAborted);
        if (i == 3 && (!expr.Contains("RegisterForDownloadOverview") || expr.Contains("QueueAppUpdate"))) throw new Exception("Invalid progress request");
        object value = i == 3 ? new { AppId = 42, Received = 45, DownloadSize = 100, NetworkRate = 1024 } : i != 2;
        var reply = JsonSerializer.SerializeToUtf8Bytes(new { id, result = new { result = new { value } } });
        await ws.SendAsync(reply.AsMemory(0, 10), WebSocketMessageType.Text, false, ctx.RequestAborted);
        await ws.SendAsync(reply.AsMemory(10), WebSocketMessageType.Text, true, ctx.RequestAborted);
    }
});
await app.StartAsync();
SteamSession.Port = new Uri(app.Urls.Single()).Port;
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
try
{
    using var conflict = new SteamQueue();
    SteamSession.Listener = 99;
    try
    {
        await conflict.Connect("mock", cts.Token);
        throw new Exception("Unexpected listener accepted");
    }
    catch (IOException ex) when (ex.Message.Contains("changed while connecting")) { }
    SteamSession.Listener = 42;
    using var queue = new SteamQueue();
    await queue.Connect("mock", cts.Token);
    if (!await queue.Queue(42, cts.Token) || await queue.Queue(43, cts.Token) || !received.SequenceEqual(new[] { 1, 2, 3 })) throw new Exception("Mock failure");
    if (await queue.Sample([42], cts.Token) is not { AppId: 42, Received: 45, NetworkRate: 1024 }) throw new Exception("Progress sample failed");
    Console.WriteLine("Steam simulator passed discovery, filtering, handshake, fragmented replies, progress, success and rejection.");
}
finally { await app.StopAsync(); }
namespace ComputerUpdater
{
    static class SteamSession
    {
        public static int Port, Listener;
        public static Task<int> Prepare(string exe, CancellationToken ct, bool existingOnly = false) => Task.FromResult(42);
        public static int Owner(string exe) => Listener;
    }
}
