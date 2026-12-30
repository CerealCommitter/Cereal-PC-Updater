using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

internal sealed record SteamTransfer(uint AppId = 0, long Received = 0, long DownloadSize = 0, long Staged = 0,
    long StageSize = 0, long Processed = 0, long ProcessSize = 0, long NetworkRate = 0, long DiskRate = 0,
    int SecondsLeft = 0, bool Paused = false);

internal sealed class SteamQueue : IDisposable
{
    readonly ClientWebSocket socket = new();
    readonly HttpClient http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    })
    { MaxResponseContentBufferSize = 1_048_576 };
    int sequence;

    public void Dispose() { socket.Dispose(); http.Dispose(); }

    internal static string? Target(string json)
    {
        using var document = JsonDocument.Parse(json);
        string? match = null;
        foreach (var target in document.RootElement.EnumerateArray())
        {
            string Get(string key) => target.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            if (Get("type") != "page" || Get("title") != "SharedJSContext" ||
                !Uri.TryCreate(Get("url"), UriKind.Absolute, out var url) ||
                url.Scheme != "https" || url.Host != "steamloopback.host" || url.UserInfo != "" || !url.IsDefaultPort) continue;
            var id = Get("id");
            // Ignore page-supplied WebSocket addresses. Only use a fixed local endpoint.
            if (match != null || !Regex.IsMatch(id, @"\A[a-zA-Z0-9-]{1,128}\z")) return null;
            match = id;
        }
        return match;
    }

    internal async Task Connect(string exe, CancellationToken token, bool existingOnly = false)
    {
        var owner = await SteamSession.Prepare(exe, token, existingOnly);
        for (int i = 0; i < 20; i++)
        {
            token.ThrowIfCancellationRequested();
            if (SteamSession.Owner(exe) != owner) throw new IOException("Steam changed while connecting. Retry.");
            var target = Target(await http.GetStringAsync($"http://127.0.0.1:{SteamSession.Port}/json/list", token));
            if (target != null)
            {
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{SteamSession.Port}/devtools/page/{target}"), http, token);
                if (SteamSession.Owner(exe) != owner) throw new IOException("Steam connection changed. Retry.");
                for (int j = 0; j < 15; j++)
                {
                    if (await Evaluate(null, token)) return;
                    await Task.Delay(800, token);
                }
                break;
            }
            await Task.Delay(750, token);
        }
        throw new IOException("Steam’s download interface is unavailable. Sign in and retry or use standard updates.");
    }

    // Only send fixed operations with typed app IDs.
    internal static byte[] Request(int sequence, uint? app)
    {
        if (app == 0) throw new ArgumentOutOfRangeException(nameof(app));
        const string ready = "location.origin==='https://steamloopback.host' && typeof globalThis.SteamClient?.Downloads?.QueueAppUpdate==='function'";
        string expression = app == null ? ready :
            $"(async()=>{{if(!({ready}))return false;const result=await SteamClient.Downloads.QueueAppUpdate({app.Value},0);return result!==false;}})()";
        return Command(sequence, expression);
    }

    static byte[] Command(int sequence, string expression) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        id = sequence,
        method = "Runtime.evaluate",
        @params = new { expression, awaitPromise = true, returnByValue = true }
    });

    // Read only the current transfer for the requested apps. Release the callback on
    // the first sample or timeout, including when the updater window has closed.
    internal async Task<SteamTransfer?> Sample(uint[] selected, CancellationToken token)
    {
        var expression = $$"""
            new Promise(resolve => {
                if (location.origin !== 'https://steamloopback.host' ||
                    typeof globalThis.SteamClient?.Downloads?.RegisterForDownloadOverview !== 'function') return resolve(null);
                const ids = {{JsonSerializer.Serialize(selected)}};
                let sub;
                const finish = value => {
                    clearTimeout(timer);
                    queueMicrotask(() => sub?.unregister?.());
                    resolve(value);
                };
                const timer = setTimeout(() => finish(null), 1300);
                sub = SteamClient.Downloads.RegisterForDownloadOverview(o => {
                    const id = Number(o.update_appid);
                    if (!ids.includes(id) || o.update_is_workshop || o.update_is_upload || o.update_is_shader)
                        return finish({AppId:0});
                    const count = n => Math.max(0, Math.floor(Number(n) || 0));
                    finish({AppId:id, Received:count(o.update_bytes_downloaded), DownloadSize:count(o.update_bytes_to_download),
                        Staged:count(o.update_bytes_staged), StageSize:count(o.update_bytes_to_stage),
                        Processed:count(o.update_bytes_processed), ProcessSize:count(o.update_bytes_to_process),
                        NetworkRate:count(o.update_network_bytes_per_second), DiskRate:count(o.update_disc_bytes_per_second),
                        SecondsLeft:Math.min(count(o.update_seconds_remaining), 604800), Paused:!!o.paused});
                });
            })
            """;
        var result = await Exchange(Command(++sequence, expression), token);
        return result.ValueKind == JsonValueKind.Object ? result.Deserialize<SteamTransfer>() : null;
    }

    internal static bool? Response(ReadOnlyMemory<byte> message, int sequence)
    {
        var reply = Reply(message, sequence);
        return reply.HasValue ? reply.Value.ValueKind == JsonValueKind.True : null;
    }

    static JsonElement? Reply(ReadOnlyMemory<byte> message, int sequence)
    {
        using var doc = JsonDocument.Parse(message);
        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var id) || !id.TryGetInt32(out var number) || number != sequence) return null;
        if (!root.TryGetProperty("error", out _) && root.TryGetProperty("result", out var result)
            && !result.TryGetProperty("exceptionDetails", out _) && result.TryGetProperty("result", out var value)
            && value.TryGetProperty("value", out var flag)) return flag.Clone();
        return default(JsonElement);
    }

    async Task<bool> Evaluate(uint? app, CancellationToken token) =>
        (await Exchange(Request(++sequence, app), token)).ValueKind == JsonValueKind.True;

    async Task<JsonElement> Exchange(byte[] payload, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = timeout.Token;
        await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, ct);
        var buffer = new byte[65536];
        while (true)
        {
            int used = 0;
            ValueWebSocketReceiveResult packet;
            do
            {
                if (used == buffer.Length) throw new IOException("Unexpected Steam reply size.");
                packet = await socket.ReceiveAsync(buffer.AsMemory(used), ct);
                if (packet.MessageType != WebSocketMessageType.Text) throw new IOException("Steam disconnected.");
                used += packet.Count;
            } while (!packet.EndOfMessage);
            if (Reply(buffer.AsMemory(0, used), sequence) is JsonElement result) return result;
        }
    }

    internal Task<bool> Queue(uint id, CancellationToken token) => Evaluate(id, token);
}
