using System;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BHaptics
{
    /// <summary>
    /// Неблокирующий WebSocket-клиент для локального bHaptics Player (ws://127.0.0.1:15881/v2/feedbacks).
    /// Не требует внешних DLL и облачных API-ключей. Безопасно переподключается в фоне,
    /// коалесцирует кадры моторов (всегда уходит самое свежее состояние) и при остановке гасит жилет.
    /// </summary>
    public sealed class BHapticsVestClient : IDisposable
    {
        public const int MotorsPerSide = 20;
        private const string FrontKey = "lunar_vest_front";
        private const string BackKey = "lunar_vest_back";
        private const string TurnOffAllJson = "{\"Register\":[],\"Submit\":[{\"type\":\"turnOffAll\"}]}";

        private readonly string _uriString;
        private readonly int _reconnectDelayMs;
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
        private readonly ManualResetEventSlim _turnOffFlushed = new(false);

        private CancellationTokenSource _cts;
        private Task _workerTask;

        private string _pendingFrameJson;
        private bool _pendingTurnOffAll;
        private bool _prevFrontActive;
        private bool _prevBackActive;
        private bool _disposed;

        private volatile bool _isConnected;
        private volatile bool _vestPaired;
        private volatile int _connectedDeviceCount;
        private volatile string _lastError = "";
        private long _framesSent;
        private long _turnOffsSent;

        public bool IsConnected => _isConnected;
        public bool VestPaired => _vestPaired;
        public int ConnectedDeviceCount => _connectedDeviceCount;
        public long FramesSent => Interlocked.Read(ref _framesSent);
        public long TurnOffsSent => Interlocked.Read(ref _turnOffsSent);
        public string LastError => _lastError;

        public BHapticsVestClient(string host, int port, string appId, string appName, int reconnectDelayMs = 2500)
        {
            var safeHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            var safeId = Uri.EscapeDataString(string.IsNullOrWhiteSpace(appId) ? "MechatronicsVR.LunarRally2DOF" : appId.Trim());
            var safeName = Uri.EscapeDataString(string.IsNullOrWhiteSpace(appName) ? "Lunar_Rally_2DOF" : appName.Trim());
            _uriString = $"ws://{safeHost}:{port}/v2/feedbacks?app_id={safeId}&app_name={safeName}";
            _reconnectDelayMs = Math.Max(50, reconnectDelayMs);
        }

        public void Start()
        {
            lock (_stateLock)
            {
                if (_disposed || _workerTask != null) return;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _workerTask = Task.Run(() => RunLoopAsync(token), token);
            }
        }

        /// <summary>Поставить в очередь актуальное состояние 20 передних и 20 задних моторов (0..100).</summary>
        public void SendMotors(int[] front20, int[] back20, int durationMillis)
        {
            if (_disposed) return;

            var clampedDuration = ClampInt(durationMillis, 40, 2000);
            var hasFront = HasActiveMotor(front20);
            var hasBack = HasActiveMotor(back20);

            if (!hasFront && !hasBack)
            {
                TurnOffAll();
                return;
            }

            string json;
            lock (_stateLock)
            {
                var turnOffFront = _prevFrontActive && !hasFront;
                var turnOffBack = _prevBackActive && !hasBack;
                _prevFrontActive = hasFront;
                _prevBackActive = hasBack;

                json = BuildFrameJson(front20, hasFront, turnOffFront, back20, hasBack, turnOffBack, clampedDuration);
                _pendingTurnOffAll = false;
                _pendingFrameJson = json;
            }

            ReleaseSignal();
        }

        /// <summary>Немедленно погасить все моторы жилета.</summary>
        public void TurnOffAll()
        {
            if (_disposed) return;

            lock (_stateLock)
            {
                _pendingFrameJson = null;
                _pendingTurnOffAll = true;
                _prevFrontActive = false;
                _prevBackActive = false;
                _turnOffFlushed.Reset();
            }

            ReleaseSignal();
        }

        public void Shutdown()
        {
            Task worker;
            CancellationTokenSource cts;
            bool wasConnected;

            lock (_stateLock)
            {
                if (_disposed) return;
                wasConnected = _isConnected;
                worker = _workerTask;
                cts = _cts;

                if (wasConnected)
                {
                    _pendingFrameJson = null;
                    _pendingTurnOffAll = true;
                    _prevFrontActive = false;
                    _prevBackActive = false;
                    _turnOffFlushed.Reset();
                }
            }

            if (wasConnected)
            {
                ReleaseSignal();
                _turnOffFlushed.Wait(150);
            }

            lock (_stateLock)
            {
                _disposed = true;
            }

            try
            {
                cts?.Cancel();
            }
            catch
            {
                // Игнорируем отмену при завершении.
            }

            ReleaseSignal();

            if (worker != null)
            {
                try
                {
                    worker.Wait(200);
                }
                catch
                {
                    // Фоновая задача завершилась по отмене или таймауту.
                }
            }

            _isConnected = false;
            _vestPaired = false;
            _connectedDeviceCount = 0;

            try { cts?.Dispose(); } catch { }
            try { _signal.Dispose(); } catch { }
            try { _turnOffFlushed.Dispose(); } catch { }
        }

        public void Dispose() => Shutdown();

        private void ReleaseSignal()
        {
            try
            {
                if (_signal.CurrentCount < 4) _signal.Release();
            }
            catch
            {
                // Семафор уже освобождён при остановке.
            }
        }

        private async Task RunLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                ClientWebSocket socket = null;
                CancellationTokenSource sessionCts = null;

                try
                {
                    socket = new ClientWebSocket();
                    socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

                    using (var connectTimeout = new CancellationTokenSource(2000))
                    using (var linkedConnect = CancellationTokenSource.CreateLinkedTokenSource(token, connectTimeout.Token))
                    {
                        await socket.ConnectAsync(new Uri(_uriString), linkedConnect.Token).ConfigureAwait(false);
                    }

                    if (socket.State != WebSocketState.Open)
                    {
                        throw new WebSocketException("Сокет не перешёл в состояние Open");
                    }

                    _isConnected = true;
                    _lastError = "";

                    sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var receiveTask = ReceiveLoopAsync(socket, sessionCts.Token);
                    var sendTask = SendLoopAsync(socket, sessionCts.Token);

                    await Task.WhenAny(receiveTask, sendTask).ConfigureAwait(false);
                    sessionCts.Cancel();

                    try { await Task.WhenAll(receiveTask, sendTask).ConfigureAwait(false); }
                    catch { }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    _lastError = e.Message;
                }
                finally
                {
                    _isConnected = false;
                    _vestPaired = false;
                    _connectedDeviceCount = 0;

                    if (socket != null)
                    {
                        try
                        {
                            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                            {
                                using var closeTimeout = new CancellationTokenSource(100);
                                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", closeTimeout.Token).ConfigureAwait(false);
                            }
                        }
                        catch
                        {
                            try { socket.Abort(); } catch { }
                        }

                        try { socket.Dispose(); } catch { }
                    }

                    sessionCts?.Dispose();
                }

                if (token.IsCancellationRequested) break;

                try
                {
                    await Task.Delay(_reconnectDelayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream(4096);

            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.Count > 0) ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                {
                    var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    ParsePlayerResponse(text);
                }
            }
        }

        private async Task SendLoopAsync(ClientWebSocket socket, CancellationToken token)
        {
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);

                while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    string payload = null;
                    var isTurnOffAll = false;

                    lock (_stateLock)
                    {
                        if (_pendingTurnOffAll)
                        {
                            _pendingTurnOffAll = false;
                            _pendingFrameJson = null;
                            payload = TurnOffAllJson;
                            isTurnOffAll = true;
                        }
                        else if (_pendingFrameJson != null)
                        {
                            payload = _pendingFrameJson;
                            _pendingFrameJson = null;
                        }
                    }

                    if (payload == null) break;

                    var bytes = Encoding.UTF8.GetBytes(payload);
                    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);

                    if (isTurnOffAll)
                    {
                        Interlocked.Increment(ref _turnOffsSent);
                        _turnOffFlushed.Set();
                    }
                    else
                    {
                        Interlocked.Increment(ref _framesSent);
                    }
                }
            }
        }

        private static bool HasActiveMotor(int[] motors)
        {
            if (motors == null) return false;
            var len = Math.Min(motors.Length, MotorsPerSide);
            for (var i = 0; i < len; i++)
            {
                if (motors[i] > 0) return true;
            }

            return false;
        }

        private static string BuildFrameJson(
            int[] front20, bool hasFront, bool turnOffFront,
            int[] back20, bool hasBack, bool turnOffBack,
            int durationMillis)
        {
            var sb = new StringBuilder(512);
            sb.Append("{\"Register\":[],\"Submit\":[");

            var first = true;
            if (hasFront)
            {
                AppendFrameEntry(sb, FrontKey, "VestFront", front20, durationMillis);
                first = false;
            }
            else if (turnOffFront)
            {
                AppendTurnOffEntry(sb, FrontKey);
                first = false;
            }

            if (hasBack)
            {
                if (!first) sb.Append(',');
                AppendFrameEntry(sb, BackKey, "VestBack", back20, durationMillis);
            }
            else if (turnOffBack)
            {
                if (!first) sb.Append(',');
                AppendTurnOffEntry(sb, BackKey);
            }

            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendTurnOffEntry(StringBuilder sb, string key)
        {
            sb.Append("{\"type\":\"turnOff\",\"key\":\"").Append(key).Append("\"}");
        }

        private static void AppendFrameEntry(StringBuilder sb, string key, string position, int[] motors, int durationMillis)
        {
            sb.Append("{\"type\":\"frame\",\"key\":\"").Append(key)
                .Append("\",\"Frame\":{\"durationMillis\":")
                .Append(durationMillis.ToString(CultureInfo.InvariantCulture))
                .Append(",\"position\":\"").Append(position)
                .Append("\",\"dotPoints\":[");

            var len = Math.Min(motors.Length, MotorsPerSide);
            var first = true;
            for (var i = 0; i < len; i++)
            {
                var intensity = ClampInt(motors[i], 0, 100);
                if (intensity <= 0) continue;

                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"index\":").Append(i.ToString(CultureInfo.InvariantCulture))
                    .Append(",\"intensity\":").Append(intensity.ToString(CultureInfo.InvariantCulture))
                    .Append('}');
            }

            sb.Append("],\"pathPoints\":[]}}");
        }

        private static int ClampInt(int value, int min, int max) => value < min ? min : value > max ? max : value;

        /// <summary>
        /// Чистый C#-парсинг PlayerResponse от bHaptics Player (вызывается в фоновом потоке,
        /// поэтому UnityEngine.JsonUtility использовать нельзя).
        /// </summary>
        private void ParsePlayerResponse(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

            if (TryExtractInt(json, "\"ConnectedDeviceCount\"", out var count))
            {
                _connectedDeviceCount = Math.Max(0, count);
            }

            if (TryExtractArraySegment(json, "\"ConnectedPositions\"", out var positionsSegment))
            {
                _vestPaired = positionsSegment.Contains("\"Vest\"")
                    || positionsSegment.Contains("\"VestFront\"")
                    || positionsSegment.Contains("\"VestBack\"");
            }
        }

        private static bool TryExtractInt(string json, string fieldToken, out int value)
        {
            value = 0;
            var idx = json.IndexOf(fieldToken, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;

            var colon = json.IndexOf(':', idx + fieldToken.Length);
            if (colon < 0) return false;

            var p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;

            var start = p;
            if (p < json.Length && json[p] == '-') p++;
            while (p < json.Length && char.IsDigit(json[p])) p++;

            if (p <= start) return false;
            return int.TryParse(json.Substring(start, p - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryExtractArraySegment(string json, string fieldToken, out string segment)
        {
            segment = null;
            var idx = json.IndexOf(fieldToken, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;

            var open = json.IndexOf('[', idx + fieldToken.Length);
            if (open < 0) return false;

            var close = json.IndexOf(']', open + 1);
            if (close < 0) return false;

            segment = json.Substring(open, close - open + 1);
            return true;
        }
    }
}
