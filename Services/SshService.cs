using System.Net;
using System.Net.Sockets;
using Renci.SshNet;
using BIOSForwardManager.Models;

namespace BIOSForwardManager.Services;

/// <summary>
/// 使用 SSH.NET 直接連線 Jump Server 並管理 port forwarding。
/// 不需要 ssh.exe、TTY、ConPTY 或 cmd 視窗。
/// 認證：keyboard-interactive (password + 2FA)。
/// </summary>
public class SshService : IDisposable
{
    private SshClient? _client;
    // 以 ForwardConfig 物件（reference）為 key，而非 LocalPort：
    // 否則 config.txt 中兩筆相同 LocalPort 的設定會共用狀態，Enable/Disable 互相連動。
    private readonly Dictionary<ForwardConfig, ForwardedPortLocal> _forwards = new();
    private readonly object _lock = new();

    public bool IsConnected => _client?.IsConnected == true;
    public event Action<string>? Log;

    /// <summary>
    /// 連線「非預期」斷線時觸發（keep-alive 失敗 / 網路錯誤 / server 端關閉 / 操作失敗發現斷線）。
    /// 參數為原因。手動 Disconnect() 不會觸發。
    /// 注意：可能從背景執行緒觸發，訂閱者需自行 Dispatcher 回 UI 執行緒。
    /// </summary>
    public event Action<string?>? Disconnected;

    private int _disconnectFired;

    /// <summary>
    /// 最近一次 Connect 因「尚未設定信任的 host key」而中止時，server 提供的指紋（"SHA256:..."）；其他情況為 null。
    /// host key 檢查在認證之前，因此中止時密碼與 2FA 碼都還沒送出。
    /// </summary>
    public string? UnknownHostKey { get; private set; }

    /// <summary>統一指紋格式為 "SHA256:base64"（去掉結尾 '='）；空白回傳空字串。</summary>
    public static string NormalizeHostKey(string? value)
    {
        string v = (value ?? "").Trim();
        if (v.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) v = v[7..].Trim();
        v = v.TrimEnd('=');
        return v.Length == 0 ? "" : "SHA256:" + v;
    }

    private static readonly string[] OtpPromptKeywords =
    {
        "one-time", "one time", "otp", "verification", "passcode", "2fa", "mfa",
        "factor", "authenticator", "token", "code", "驗證碼", "验证码"
    };

    private static readonly string[] PasswordPromptKeywords = { "password", "passphrase", "密碼", "密码" };

    /// <summary>
    /// 依 server 的提示文字決定要回覆的內容；看不懂的提示回傳 null（呼叫端須中止，不可亂送憑證）。
    /// 先判斷 2FA：常見的 "One-time password" 也含有 "password"。
    /// </summary>
    public static string? AnswerPrompt(string? request, string password, string totpCode)
    {
        string r = request ?? "";
        if (OtpPromptKeywords.Any(k => r.Contains(k, StringComparison.OrdinalIgnoreCase))) return totpCode;
        if (PasswordPromptKeywords.Any(k => r.Contains(k, StringComparison.OrdinalIgnoreCase))) return password;
        return null;
    }

    private void RaiseLog(string msg) => Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    // 注意：SSH.NET 2026.0.0 的 ErrorOccurred 參數型別是 Renci.SshNet.Common.ExceptionEventArgs
    //（舊版的 SshClientExceptionEventArgs 已改名）
    private void OnClientErrorOccurred(object? sender, Renci.SshNet.Common.ExceptionEventArgs e)
    {
        RaiseLog($"Connection error: {e.Exception.Message}");
        RaiseDisconnected(e.Exception.Message);
    }

    /// <summary>觸發 Disconnected 事件（每次連線只觸發一次，避免事件+輪詢重複處理）。</summary>
    private void RaiseDisconnected(string? reason)
    {
        if (Interlocked.Exchange(ref _disconnectFired, 1) == 1) return;
        Disconnected?.Invoke(reason);
    }

    public (bool Success, string Error) Connect(SshConfig ssh, string password, string totpCode)
    {
        if (IsConnected) return (true, "Already connected.");

        UnknownHostKey = null;
        string? hostKeyError = null;

        try
        {
            // 斷線後重連：清理殘留的舊轉發（否則舊 listener 仍佔著本機 port，StartAuto 會跳過）、
            // 舊 client，並重置「已觸發」旗標
            lock (_lock) StopAllForwards();
            if (_client != null) { try { _client.Dispose(); } catch { } _client = null; }
            Interlocked.Exchange(ref _disconnectFired, 0);

            int port = int.TryParse(ssh.Port, out int p) ? p : 22;

            var connectionInfo = new KeyboardInteractiveConnectionInfo(ssh.Host, port, ssh.User);

            // 處理 server 的 prompt（password / 2FA）
            connectionInfo.AuthenticationPrompt += (sender, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    // 在此擲出的例外會由 SSH.NET 傳回 Connect()，連線中止且不會送出任何回覆
                    prompt.Response = AnswerPrompt(prompt.Request, password, totpCode)
                        ?? throw new InvalidOperationException(
                            $"Unrecognized authentication prompt: \"{prompt.Request}\". Nothing was sent for it.");
                }
            };

            _client = new SshClient(connectionInfo);

            // Host key 驗證：SSH.NET 在沒有訂閱此事件時會信任任何 server（可被中間人冒充）。
            // 不符或尚未設定 → 拒絕；此時尚未進入認證，密碼與 2FA 碼不會送出。
            string expectedHostKey = NormalizeHostKey(ssh.HostKey);
            _client.HostKeyReceived += (_, e) =>
            {
                string actual = NormalizeHostKey(e.FingerPrintSHA256);
                e.CanTrust = expectedHostKey.Length > 0
                    && string.Equals(actual, expectedHostKey, StringComparison.Ordinal);
                if (e.CanTrust) return;

                if (expectedHostKey.Length == 0)
                {
                    UnknownHostKey = actual;
                    hostKeyError = $"Host key not trusted yet: {e.HostKeyName} {actual}";
                }
                else
                {
                    hostKeyError = $"HOST KEY MISMATCH - possible man-in-the-middle. " +
                                   $"Expected {expectedHostKey}, got {e.HostKeyName} {actual}";
                }
            };

            // Keep-alive：等同 OpenSSH 的 ServerAliveInterval 60。
            // 防止 NAT/防火牆把閒置連線砍掉導致 port forward 靜默失效。
            // （ServerAliveCountMax 無對應 — SSH.NET keep-alive 失敗即判定斷線）
            // 注意：SSH.NET 2026.0.0 起此屬性在 BaseClient（SshClient）上，不在 ConnectionInfo。
            _client.KeepAliveInterval = TimeSpan.FromSeconds(60);

            // 非預期斷線偵測：SSH.NET 偵測到斷線（keep-alive 失敗/網路錯誤/server 關閉）
            // 會觸發 ErrorOccurred → 通知 UI 立即切換為「已斷線」（不用等 5 秒輪詢）
            _client.ErrorOccurred += OnClientErrorOccurred;

            RaiseLog($"Connecting to {ssh.User}@{ssh.Host}:{port}...");
            _client.Connect();

            RaiseLog($"Connected to {ssh.User}@{ssh.Host}");
            return (true, "");
        }
        catch (Exception ex)
        {
            string error = hostKeyError ?? ex.Message;
            RaiseLog($"Connection ERROR: {error}");
            try { _client?.Dispose(); } catch { }
            _client = null;
            return (false, error);
        }
    }

    public (bool Success, string Output) EnableForward(ForwardConfig cfg)
    {
        if (!IsConnected || _client == null) return (false, "Not connected");

        try
        {
            lock (_lock)
            {
                if (_forwards.TryGetValue(cfg, out var existing))
                {
                    if (existing.IsStarted) return (true, "Already active");
                    try { _client.RemoveForwardedPort(existing); } catch { }
                    _forwards.Remove(cfg);
                }

                var forward = new ForwardedPortLocal(
                    "127.0.0.1", (uint)cfg.LocalPort, cfg.RemoteIp, (uint)cfg.RemotePort);
                _client.AddForwardedPort(forward);
                try
                {
                    forward.Start();
                }
                catch
                {
                    // Start 失敗（例如 port 被佔用）→ 移除，避免殘留在 client 上
                    try { _client.RemoveForwardedPort(forward); } catch { }
                    throw;
                }
                _forwards[cfg] = forward;
                RaiseLog($"Enabled {cfg.Name}: 127.0.0.1:{cfg.LocalPort} -> {cfg.RemoteIp}:{cfg.RemotePort}");
                return (true, "");
            }
        }
        catch (Exception ex)
        {
            RaiseLog($"FAILED enable {cfg.Name}: {ex.Message}");
            if (!IsConnected) RaiseDisconnected(ex.Message);
            return (false, ex.Message);
        }
    }

    public (bool Success, string Output) DisableForward(ForwardConfig cfg)
    {
        if (!IsConnected || _client == null) return (false, "Not connected");

        try
        {
            lock (_lock)
            {
                if (_forwards.TryGetValue(cfg, out var forward))
                {
                    forward.Stop();
                    _client.RemoveForwardedPort(forward);
                    _forwards.Remove(cfg);
                    RaiseLog($"Disabled {cfg.Name}: 127.0.0.1:{cfg.LocalPort}");
                    return (true, "");
                }
                return (false, "Forward not found");
            }
        }
        catch (Exception ex)
        {
            if (!IsConnected) RaiseDisconnected(ex.Message);
            return (false, ex.Message);
        }
    }

    public bool IsPortInUse(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return false;
        }
        catch { return true; }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            // 手動斷線：先標記「已觸發」，避免 ErrorOccurred 誤觸發 Disconnected 事件
            Interlocked.Exchange(ref _disconnectFired, 1);
            StopAllForwards();
            if (_client != null)
            {
                try { _client.ErrorOccurred -= OnClientErrorOccurred; } catch { }
                try { _client.Disconnect(); } catch { }
                try { _client.Dispose(); } catch { }
                _client = null;
            }
            RaiseLog("Disconnected.");
        }
    }

    /// <summary>停止並移除所有轉發（呼叫端需持有 _lock）。</summary>
    private void StopAllForwards()
    {
        foreach (var f in _forwards.Values)
        {
            try { f.Stop(); } catch { }
            try { _client?.RemoveForwardedPort(f); } catch { }
        }
        _forwards.Clear();
    }

    public void Cleanup() => Disconnect();

    /// <summary>建立互動 shell（用於 Terminal 視窗下指令）。</summary>
    public ShellStream? CreateShellStream()
    {
        if (!IsConnected || _client == null) return null;
        // TERM 必須用 "xterm-256color"（不是 "xterm"）：
        // Ubuntu 預設 .bashrc 只在 $TERM 匹配 xterm-color|xterm-256color|putty|... 時才啟用 color_prompt，
        // 純 "xterm" 不在清單內 → bash 用無色 prompt（u@h:~$ 全白）。
        // 用 xterm-256color 可讓遠端送出彩色 prompt（綠色 user@host、藍色路徑）。
        try
        {
            return _client.CreateShellStream("xterm-256color", 80, 24, 800, 600, 4096);
        }
        catch (Exception ex)
        {
            RaiseLog($"CreateShellStream failed: {ex.Message}");
            if (!IsConnected) RaiseDisconnected(ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 送 SIGWINCH（window-change）通知遠端 PTY 尺寸變更。
    /// SSH.NET 的 ShellStream 未公開 channel，故用 reflection 取內部 _channel 並呼叫 SendWindowChangeRequest。
    /// 失敗時靜默忽略（終端機仍可運作，只是遠端尺寸不更新）。
    /// </summary>
    public void SendWindowChange(ShellStream shell, uint cols, uint rows, uint widthPx, uint heightPx)
    {
        try
        {
            var field = typeof(ShellStream).GetField("_channel",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var channel = field?.GetValue(shell);
            if (channel == null) return;
            var method = channel.GetType().GetMethod("SendWindowChangeRequest",
                new[] { typeof(uint), typeof(uint), typeof(uint), typeof(uint) });
            method?.Invoke(channel, new object[] { cols, rows, widthPx, heightPx });
        }
        catch { /* 忽略：SIGWINCH 失敗不影響終端機 */ }
    }

    // ===== Compat (old API) =====
    public bool IsMasterReady() => IsConnected;
    public void StopMaster() => Disconnect();
    /// <summary>此設定的轉發是否啟用中（未連線時一律 false，避免斷線後殘留的 forward 讓 UI 顯示 ACTIVE）。</summary>
    public bool IsForwardActive(ForwardConfig cfg)
    {
        if (!IsConnected) return false;
        lock (_lock) return _forwards.TryGetValue(cfg, out var f) && f.IsStarted;
    }

    public void Dispose() => Disconnect();
}
