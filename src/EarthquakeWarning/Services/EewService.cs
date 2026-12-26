using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Meridian.EarthquakeWarning.Models;

namespace Meridian.EarthquakeWarning.Services;

public sealed partial class EewService : BackgroundService
{
    private const string ApiUrl = "wss://api.odysphere.tech/cea";
    private const string TokenMissingText = "未连接（未填写 API Token）";
    private const string MiuiUrlEncoded = "aHR0cHM6Ly9zcnYuc2VjLm1pdWkuY29tL2VhcnRocXVha2Uvd2FybmluZy9yZWNvcmRz";
    private const string MiuiSignEncoded = "M0YwRkM1MzA4QUFBQkFGNjY2RTg3MEJFQ0NFNzY2REU=";

    private static readonly string MiuiUrl = Decode(MiuiUrlEncoded);
    private static readonly string MiuiSign = Decode(MiuiSignEncoded);
    private static readonly TimeSpan MiuiTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MiuiPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private static readonly HttpClient MiuiClient = new() { Timeout = MiuiTimeout };

    private readonly WarningEngine _engine;
    private string? _lastMiuiKey;
    private CancellationTokenSource _switchSource = new();

    public EewService(WarningEngine engine) => _engine = engine;

    public void Restart()
    {
        var previous = _switchSource;
        _switchSource = new CancellationTokenSource();
        _lastMiuiKey = null;
        previous.Cancel();
    }

    private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));

    private static ApiSource CurrentSource => Plugin.Current!.Settings.ApiSource;

    private static void SetStatus(ApiSource source, string text)
    {
        if (Plugin.Current!.Settings.ApiSource == source) Plugin.Current!.Settings.ApiConnectionTimeText = text;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _switchSource.Token);

            try
            {
                if (CurrentSource == ApiSource.Miui) await IterateMiuiAsync(linked.Token).ConfigureAwait(false);
                else await IterateMeridianAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
        }
    }

    private static DateTime NowBeijing() => DateTime.UtcNow.AddHours(8);

    private async Task IterateMeridianAsync(CancellationToken token)
    {
        var apiToken = Plugin.Current!.Settings.ApiToken?.Trim() ?? "";

        if (apiToken.Length == 0)
        {
            SetStatus(ApiSource.Meridian, TokenMissingText);
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            return;
        }

        var connected = false;
        var start = DateTime.UtcNow;

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(ApiUrl), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            connected = true;
            start = DateTime.UtcNow;
            SetStatus(ApiSource.Meridian, $"API连接于：{NowBeijing():yyyy-MM-dd HH:mm:ss}");
            await ws.SendAsync(Encoding.UTF8.GetBytes(apiToken), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            await ReceiveLoopAsync(ws, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { SetStatus(ApiSource.Meridian, $"连接失败：{ex.Message}"); }

        if (!connected || DateTime.UtcNow - start < RetryInterval) await Task.Delay(RetryInterval, token).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken token)
    {
        var buffer = new byte[32 * 1024];
        using var ms = new MemoryStream();

        while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            var result = await ws.ReceiveAsync(buffer, token).ConfigureAwait(false);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                var reason = string.IsNullOrWhiteSpace(result.CloseStatusDescription)
                    ? $"连接已被服务端关闭（{result.CloseStatus}）"
                    : $"连接已被服务端关闭：{result.CloseStatusDescription}";

                SetStatus(ApiSource.Meridian, reason);
                break;
            }

            if (result.MessageType != WebSocketMessageType.Text) continue;

            ms.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var json = Encoding.UTF8.GetString(ms.ToArray());
            ms.SetLength(0);

            EewEnvelope? envelope;

            try { envelope = JsonSerializer.Deserialize<EewEnvelope>(json); }
            catch (JsonException ex)
            {
                Plugin.Current!.Settings.ApiRecentDataText = $"数据解析失败：{ex.Message}";
                ErrorReporter.Report(ex, "API数据解析", true);
                continue;
            }

            if (envelope?.Data is null) continue;

            var d = envelope.Data;
            var depth = d.Depth ?? 0;

            Plugin.Current!.Settings.ApiRecentDataText =
                $"中国地震预警网第{d.Updates}报，{d.ShockTime}在{d.PlaceName}附近({d.Latitude:0.###},{d.Longitude:0.###})正在发生{d.Magnitude}级地震，震源深度{depth:0.#}km，预估最大烈度{d.EpiIntensity:0.#}";

            try { await _engine.ProcessAsync(d, false, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ErrorReporter.Report(ex, "EewService.ProcessAsync", true); }
        }
    }

    private async Task IterateMiuiAsync(CancellationToken token)
    {
        try
        {
            await RequestMiuiAsync(token).ConfigureAwait(false);
            await Task.Delay(MiuiPollInterval, token).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        {
            SetStatus(ApiSource.Miui, "最近验证失败：请求超时");
            await Task.Delay(RetryInterval, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            SetStatus(ApiSource.Miui, $"最近验证失败：{ex.Message}");
            await Task.Delay(RetryInterval, token).ConfigureAwait(false);
        }
    }

    private async Task RequestMiuiAsync(CancellationToken token)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["version"] = "2", ["sign"] = MiuiSign });
        using var response = await MiuiClient.PostAsync(MiuiUrl, content, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        SetStatus(ApiSource.Miui, $"最近验证时间：{NowBeijing():yyyy-MM-dd HH:mm:ss}");

        MiuiEnvelope? envelope;

        try { envelope = JsonSerializer.Deserialize<MiuiEnvelope>(json); }
        catch (JsonException ex)
        {
            Plugin.Current!.Settings.ApiRecentDataText = $"数据解析失败：{ex.Message}";
            ErrorReporter.Report(ex, "API数据解析", true);
            return;
        }

        var record = envelope?.Data?.FirstOrDefault();
        if (record is null) return;

        var key = string.Create(CultureInfo.InvariantCulture, $"{record.EventId}-{record.Update}");
        if (key == _lastMiuiKey) return;
        _lastMiuiKey = key;

        var depth = record.Depth;
        var shockTime = DateTimeOffset.FromUnixTimeMilliseconds(record.StartAt).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        var d = new EewData
        {
            Id = record.Id.ToString(CultureInfo.InvariantCulture),
            EventId = record.EventId.ToString(CultureInfo.InvariantCulture),
            ShockTime = shockTime,
            Longitude = record.Longitude,
            Latitude = record.Latitude,
            PlaceName = record.Epicenter ?? "",
            Magnitude = record.Magnitude.ToString("0.0", CultureInfo.InvariantCulture),
            Depth = depth,
            Updates = record.Update
        };

        Plugin.Current!.Settings.ApiRecentDataText =
            $"中国地震预警网第{d.Updates}报，{d.ShockTime}在{d.PlaceName}附近({d.Latitude:0.###},{d.Longitude:0.###})正在发生{d.Magnitude}级地震，震源深度{depth:0.#}km";

        try { await _engine.ProcessAsync(d, false, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorReporter.Report(ex, "EewService.ProcessAsync", true); }
    }
}
