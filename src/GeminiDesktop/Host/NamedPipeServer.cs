using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Host;

public sealed class NamedPipeServer : IDisposable
{
    private readonly SessionController _controller;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenTask;

    public static string PipeName => $"GeminiDesktop.IPC.v1.{SanitizeUser(Environment.UserName)}";
    public string ActivePipeName => _pipeName;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public NamedPipeServer(SessionController controller, string? customPipeName = null)
    {
        _controller = controller;
        _pipeName = string.IsNullOrWhiteSpace(customPipeName) ? PipeName : customPipeName;
    }

    public void Start()
    {
        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(ct);

                var connectedPipe = pipe;
                pipe = null; // ownership transferred to client task
                _ = Task.Run(() => HandleClientAsync(connectedPipe, ct), ct);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch
            {
                pipe?.Dispose();
                try { await Task.Delay(150, ct); } catch { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        string? boundSessionClientId = null;
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using (pipe)
        using (var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true))
        using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
        {
            bool IsPipeAlive()
            {
                if (connCts.IsCancellationRequested || !pipe.IsConnected)
                    return false;
                try
                {
                    var h = pipe.SafePipeHandle;
                    if (h.IsClosed || h.IsInvalid)
                        return false;
                    return Win32.PeekNamedPipe(h, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                }
                catch
                {
                    return false;
                }
            }

            try
            {
                while (pipe.IsConnected && !connCts.IsCancellationRequested)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(connCts.Token);
                    }
                    catch
                    {
                        break;
                    }

                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    IpcResponse resp;
                    try
                    {
                        var req = JsonSerializer.Deserialize<IpcRequest>(line, JsonOpts);
                        if (req == null)
                        {
                            resp = new IpcResponse { Ok = false, Error = "Invalid IPC payload." };
                        }
                        else
                        {
                            string cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
                            bool isControlOnly = cmd is "hello" or "ping" or "cancel_request" or "query_request" or "client_disconnect";
                            if (!isControlOnly && boundSessionClientId == null && !string.IsNullOrWhiteSpace(req.ClientId))
                            {
                                boundSessionClientId = req.ClientId;
                                _controller.RegisterClientStream(boundSessionClientId);
                            }

                            if (isControlOnly)
                            {
                                resp = await _controller.HandleCommandAsync(req, connCts.Token);
                            }
                            else
                            {
                                if (!IsPipeAlive())
                                {
                                    try { connCts.Cancel(); } catch { }
                                    break;
                                }

                                // Start independent disconnect monitoring BEFORE entering the command handler
                                // so synchronous lookups cannot delay pipe-close detection.
                                using var watchDone = new CancellationTokenSource();
                                var watchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                var disconnectWatch = Task.Run(async () =>
                                {
                                    watchStarted.TrySetResult();
                                    try
                                    {
                                        while (!watchDone.IsCancellationRequested && !connCts.IsCancellationRequested)
                                        {
                                            if (!IsPipeAlive())
                                            {
                                                try { connCts.Cancel(); } catch { }
                                                if (!string.IsNullOrWhiteSpace(boundSessionClientId))
                                                    _controller.CancelClientInFlightRequests(boundSessionClientId);
                                                break;
                                            }
                                            await Task.Delay(15, watchDone.Token);
                                        }
                                    }
                                    catch (OperationCanceledException) { }
                                    catch
                                    {
                                        try { connCts.Cancel(); } catch { }
                                    }
                                });

                                try
                                {
                                    await watchStarted.Task;
                                    if (!IsPipeAlive())
                                    {
                                        try { connCts.Cancel(); } catch { }
                                        break;
                                    }
                                    resp = await _controller.HandleCommandAsync(req, connCts.Token, IsPipeAlive);
                                }
                                finally
                                {
                                    watchDone.Cancel();
                                    try { await disconnectWatch; } catch { }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        resp = new IpcResponse { Ok = false, Error = ex.Message };
                    }

                    if (connCts.IsCancellationRequested || !pipe.IsConnected)
                        break;

                    try
                    {
                        string json = JsonSerializer.Serialize(resp, JsonOpts);
                        await writer.WriteLineAsync(json);
                    }
                    catch
                    {
                        break;
                    }
                }
            }
            finally
            {
                try { connCts.Cancel(); } catch { }
                if (!string.IsNullOrWhiteSpace(boundSessionClientId))
                {
                    _controller.UnregisterClientStream(boundSessionClientId);
                }
            }
        }
    }

    public static async Task<IpcResponse?> SendOnceAsync(IpcRequest req, int connectTimeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(connectTimeoutMs);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, new UTF8Encoding(false), leaveOpen: true);

            await writer.WriteLineAsync(JsonSerializer.Serialize(req, JsonOpts));
            string? line = await reader.ReadLineAsync();
            if (string.IsNullOrWhiteSpace(line)) return null;
            return JsonSerializer.Deserialize<IpcResponse>(line, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeUser(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
