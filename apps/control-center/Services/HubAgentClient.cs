using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace IrisControlCenter.Services;

public sealed class HubAgentClient : IDisposable
{
    private readonly string _agentId = $"agent-{Environment.MachineName.ToLowerInvariant()}";
    private readonly ConcurrentDictionary<int, int> _managedPids = new(); // pid -> year
    private readonly Action<string> _log;
    private CancellationTokenSource? _cts;
    private ClientWebSocket? _ws;

    public HubAgentClient(Action<string> log)
    {
        _log = log;
    }

    public void Restart(AppSettings settings, int[] availableYears)
    {
        Stop();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => RunLoopAsync(settings, availableYears, token), token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _ws = null;
    }

    private static string ToAgentWsUrl(string serverUrl)
    {
        var norm = ControlCenterService.NormalizeHttpUrl(serverUrl);
        if (norm.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "wss://" + norm.Substring(8) + "/ws/agent";
        if (norm.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "ws://" + norm.Substring(7) + "/ws/agent";
        return norm + "/ws/agent";
    }

    private async Task RunLoopAsync(AppSettings settings, int[] availableYears, CancellationToken ct)
    {
        var backoffMs = 3000;
        var wsUrl = ToAgentWsUrl(settings.ServerUrl);
        var alias = string.IsNullOrWhiteSpace(settings.MachineAlias) ? Environment.MachineName : settings.MachineAlias.Trim();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", $"Bearer {settings.ApiKey.Trim()}");
                await ws.ConnectAsync(new Uri(wsUrl), ct);
                _ws = ws;
                backoffMs = 3000;

                _log($"[Agent] Đã kết nối kênh điều khiển từ xa ({wsUrl}) — sẵn sàng nhận revit_launch / revit_stop.");
                await SendJsonAsync(ws, new
                {
                    type = "agent_hello",
                    agentId = _agentId,
                    machineAlias = alias,
                    availableRevitYears = availableYears,
                    managedPids = LiveManagedPids()
                }, ct);

                using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var hbTask = HeartbeatLoopAsync(ws, hbCts.Token);

                await ReceiveLoopAsync(ws, ct);

                hbCts.Cancel();
                try { await hbTask; } catch { }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(backoffMs, ct);
                backoffMs = Math.Min(backoffMs * 2, 30_000);
            }
            finally
            {
                _ws = null;
            }
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await Task.Delay(15_000, ct);
            await SendJsonAsync(ws, new
            {
                type = "agent_heartbeat",
                agentId = _agentId,
                managedPids = LiveManagedPids(),
                timestampUtc = DateTime.UtcNow.ToString("O")
            }, ct);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        using var ms = new MemoryStream();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var text = Encoding.UTF8.GetString(ms.ToArray());
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)) continue;
            var msgType = typeProp.GetString();

            if (msgType == "launch_revit")
            {
                var callId = doc.RootElement.GetProperty("callId").GetString() ?? "";
                var year = doc.RootElement.GetProperty("year").GetInt32();
                var model = doc.RootElement.TryGetProperty("model", out var mp) ? mp.GetString() : null;
                var reply = HandleLaunchRevit(callId, year, model);
                await SendJsonAsync(ws, reply, ct);
            }
            else if (msgType == "stop_revit")
            {
                var callId = doc.RootElement.GetProperty("callId").GetString() ?? "";
                var pid = doc.RootElement.GetProperty("pid").GetInt32();
                var force = doc.RootElement.TryGetProperty("force", out var fp) && fp.GetBoolean();
                var reply = HandleStopRevit(callId, pid, force);
                await SendJsonAsync(ws, reply, ct);
            }
        }
    }

    private object HandleLaunchRevit(string callId, int year, string? model)
    {
        var exePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Autodesk",
            $"Revit {year}",
            "Revit.exe");

        if (!File.Exists(exePath))
        {
            return new
            {
                type = "agent_result",
                callId,
                status = "failed",
                statusCode = "REVIT_NOT_INSTALLED",
                error = new { code = "REVIT_NOT_INSTALLED", message = $"Không tìm thấy Revit {year} tại '{exePath}'." }
            };
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.IsNullOrWhiteSpace(model) ? "" : $"\"{model}\"",
                UseShellExecute = true
            };
            var proc = Process.Start(psi);
            if (proc is null)
            {
                return new
                {
                    type = "agent_result",
                    callId,
                    status = "failed",
                    statusCode = "LAUNCH_FAILED",
                    error = new { code = "LAUNCH_FAILED", message = "Không khởi chạy được tiến trình Revit.exe." }
                };
            }

            _managedPids[proc.Id] = year;
            _log($"[Agent] Đã khởi chạy Revit {year} (PID={proc.Id}).");
            return new
            {
                type = "agent_result",
                callId,
                status = "succeeded",
                statusCode = "OK",
                result = new { pid = proc.Id, year, model = model ?? "", note = "Revit đã khởi chạy; chờ ~15-30s để Connector kết nối lên Hub." }
            };
        }
        catch (Exception ex)
        {
            return new
            {
                type = "agent_result",
                callId,
                status = "failed",
                statusCode = "LAUNCH_EXCEPTION",
                error = new { code = "LAUNCH_EXCEPTION", message = ex.Message }
            };
        }
    }

    private object HandleStopRevit(string callId, int pid, bool force)
    {
        if (!_managedPids.ContainsKey(pid))
        {
            return new
            {
                type = "agent_result",
                callId,
                status = "failed",
                statusCode = "NOT_MANAGED_PID",
                error = new { code = "NOT_MANAGED_PID", message = $"PID {pid} không phải phiên Revit do revit_launch mở (từ chối tắt phiên người dùng tự mở)." }
            };
        }

        try
        {
            var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.CloseMainWindow();
                if (!proc.WaitForExit(5000) && force)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            _managedPids.TryRemove(pid, out _);
            _log($"[Agent] Đã dừng Revit managed PID={pid}.");
            return new
            {
                type = "agent_result",
                callId,
                status = "succeeded",
                statusCode = "OK",
                result = new { pid, stopped = true }
            };
        }
        catch (ArgumentException)
        {
            _managedPids.TryRemove(pid, out _);
            return new
            {
                type = "agent_result",
                callId,
                status = "succeeded",
                statusCode = "OK",
                result = new { pid, stopped = true, note = "Tiến trình đã thoát từ trước." }
            };
        }
        catch (Exception ex)
        {
            return new
            {
                type = "agent_result",
                callId,
                status = "failed",
                statusCode = "STOP_FAILED",
                error = new { code = "STOP_FAILED", message = ex.Message }
            };
        }
    }

    private int[] LiveManagedPids()
    {
        var live = new List<int>();
        foreach (var pid in _managedPids.Keys.ToArray())
        {
            try
            {
                var p = Process.GetProcessById(pid);
                if (!p.HasExited) live.Add(pid);
                else _managedPids.TryRemove(pid, out _);
            }
            catch
            {
                _managedPids.TryRemove(pid, out _);
            }
        }
        return live.ToArray();
    }

    private static Task SendJsonAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    public void Dispose()
    {
        Stop();
    }
}
