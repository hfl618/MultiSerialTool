using System.Windows.Threading;
using MultiSerialTool.Models.Localization;
using MultiSerialTool.Protocols.Serial;
using MultiSerialTool.Shared;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 快捷命令运行器：启用校验、轮询定时下发与应答等待判定。
/// 定时器运行在 UI 线程；切换设备/服务器、断开连接或编辑删除命令时由外层停止。
/// </summary>
public sealed class MqttCommandRunner
{
    private const int MinIntervalMs = 50;
    private const int ReplyPreviewLength = 80;

    /// <summary>一条轮询中的命令及其所属服务器</summary>
    private sealed class RepeatState
    {
        public required MqttServerInfo Server { get; init; }
        public required DispatcherTimer Timer { get; init; }
    }

    /// <summary>一条等待应答的命令：只匹配出对应服务器的应答主题</summary>
    private sealed class PendingExpectation
    {
        public required MqttServerInfo Server { get; init; }
        public required string ExpectTopic { get; init; }
        public required DispatcherTimer Timer { get; init; }
    }

    private readonly MqttViewModel _owner;
    private readonly Dictionary<MqttCommandRule, RepeatState> _repeats = new();
    private readonly Dictionary<MqttCommandRule, PendingExpectation> _pending = new();
    // 正在等待发布完成的命令：轮询周期短于网络耗时或重复点击时避免叠发
    private readonly HashSet<MqttCommandRule> _inflight = new();
    private readonly HashSet<MqttCommandRule> _toggling = new();

    /// <summary>操作结果提示：由侧边栏状态栏展示</summary>
    public event Action<string>? StatusReported;

    public MqttCommandRunner(MqttViewModel owner) => _owner = owner;

    /// <summary>侧边栏点击入口：RepeatMs 大于 0 时切换轮询，否则单次下发</summary>
    public async void Execute(MqttCommandRule? rule)
    {
        if (rule is null)
            return;

        if (!rule.Enabled)
        {
            Report(Loc.T("命令已禁用"));
            return;
        }

        if (rule.RepeatMs > 0)
        {
            await ToggleRepeatAsync(rule);
            return;
        }

        var (ok, error) = await SendOnceAsync(rule, fromRepeat: false);
        if (ok)
            Report(Loc.T("已下发"));
        else
            Report(error);
    }

    /// <summary>收到订阅消息：对所有在途等待按应答主题判定通过</summary>
    public void OnIncomingMessage(MqttServerInfo server, MqttIncomingMessage message)
    {
        if (_pending.Count == 0)
            return;

        foreach (var pair in _pending.ToList())
        {
            var (rule, pending) = pair;
            if (!ReferenceEquals(pending.Server, server))
                continue;

            if (!MqttTopicFilter.Matches(pending.ExpectTopic, message.Topic))
                continue;

            StopPending(rule, pending);

            string text = Loc.T("收到应答：{0}", Shorten(message.Payload));
            rule.SetPass(text);
            if (!rule.IsRepeating)
                Report(text);
        }
    }

    /// <summary>服务器断开或删除：停止该服务器的轮询并取消其等待</summary>
    public void StopForServer(MqttServerInfo server)
    {
        bool stoppedRepeat = false;
        foreach (var pair in _repeats.ToList())
        {
            var (rule, state) = pair;
            if (!ReferenceEquals(state.Server, server))
                continue;

            state.Timer.Stop();
            rule.IsRepeating = false;
            _repeats.Remove(rule);
            stoppedRepeat = true;
        }

        foreach (var pair in _pending.ToList())
        {
            var (rule, pending) = pair;
            if (!ReferenceEquals(pending.Server, server))
                continue;

            StopPending(rule, pending);
            if (rule.Status == ExpectStatus.Pending)
                rule.SetIdle(Loc.T("连接已断开，等待已取消"));
        }

        if (stoppedRepeat)
            Report(Loc.T("连接已断开，轮询已停止"));
    }

    /// <summary>切换设备/服务器前停止全部轮询并取消所有等待</summary>
    public void StopAll()
    {
        foreach (var pair in _repeats.ToList())
        {
            var (rule, state) = pair;
            state.Timer.Stop();
            rule.IsRepeating = false;
        }
        _repeats.Clear();

        foreach (var pair in _pending.ToList())
        {
            var (rule, pending) = pair;
            StopPending(rule, pending);
            if (rule.Status == ExpectStatus.Pending)
                rule.SetIdle(Loc.T("已停止"));
        }
    }

    /// <summary>命令被编辑或删除前调用：停止其轮询并取消在途等待</summary>
    public void Forget(MqttCommandRule rule)
    {
        StopRepeat(rule);
        if (_pending.Remove(rule, out var pending))
            pending.Timer.Stop();
    }

    /// <summary>发送一次命令；成功且配置了应答主题时启动或保留等待判定</summary>
    private async Task<(bool Ok, string Error)> SendOnceAsync(MqttCommandRule rule, bool fromRepeat)
    {
        if (!_inflight.Add(rule))
            return (true, string.Empty);

        try
        {
            var (ok, expectTopic, error) = await _owner.SendCommandAsync(rule);
            if (!ok)
            {
                if (_pending.Remove(rule, out var stale))
                    stale.Timer.Stop();
                rule.SetFail(error);
                return (false, error);
            }

            if (expectTopic.Length == 0 || rule.TimeoutMs <= 0)
            {
                if (!fromRepeat)
                    rule.SetIdle(Loc.T("已下发"));
                return (true, string.Empty);
            }

            // 轮询期间已有在途等待时保留原计时，避免轮询间隔短于超时导致永远不超时
            if (fromRepeat && _pending.ContainsKey(rule))
                return (true, string.Empty);

            StartExpectation(rule, expectTopic);
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            string error = Loc.T("发送失败：{0}", ex.GetBaseException().Message);
            if (_pending.Remove(rule, out var stale))
                stale.Timer.Stop();
            rule.SetFail(error);
            return (false, error);
        }
        finally
        {
            _inflight.Remove(rule);
        }
    }

    private void StartExpectation(MqttCommandRule rule, string expectTopic)
    {
        var server = _owner.SelectedServer;
        if (server is null)
            return;

        if (_pending.Remove(rule, out var existing))
            existing.Timer.Stop();

        var timer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(MinIntervalMs, rule.TimeoutMs))
        };
        var pending = new PendingExpectation
        {
            Server = server,
            ExpectTopic = expectTopic,
            Timer = timer
        };
        timer.Tick += (_, _) => OnExpectationTimeout(rule, pending);

        _pending[rule] = pending;
        rule.SetPending();
        timer.Start();
    }

    private void OnExpectationTimeout(MqttCommandRule rule, PendingExpectation pending)
    {
        if (!_pending.TryGetValue(rule, out var current) || !ReferenceEquals(current, pending))
            return;

        StopPending(rule, pending);
        string text = Loc.T("超时 {0}ms 未收到应答", rule.TimeoutMs);
        rule.SetTimeout(text);
        if (!rule.IsRepeating)
            Report(text);
    }

    private async Task ToggleRepeatAsync(MqttCommandRule rule)
    {
        if (_repeats.ContainsKey(rule))
        {
            StopRepeat(rule);
            Report(Loc.T("已停止轮询：{0}", rule.Name));
            return;
        }

        var server = _owner.SelectedServer;
        if (server is null)
        {
            Report(Loc.T("请先选择服务器"));
            return;
        }

        if (!_toggling.Add(rule))
            return;

        try
        {
            var (ok, error) = await SendOnceAsync(rule, fromRepeat: true);
            if (!ok)
            {
                Report(error);
                return;
            }

            // 等待发布期间命令可能已被停止或服务器已切换
            if (!rule.Enabled || !ReferenceEquals(_owner.SelectedServer, server) || _repeats.ContainsKey(rule))
                return;

            var timer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(MinIntervalMs, rule.RepeatMs))
            };
            var state = new RepeatState { Server = server, Timer = timer };
            timer.Tick += (_, _) => OnRepeatTick(rule, state);

            _repeats[rule] = state;
            rule.IsRepeating = true;
            Report(Loc.T("开始轮询：{0}", rule.Name));
        }
        finally
        {
            _toggling.Remove(rule);
        }
    }

    private async void OnRepeatTick(MqttCommandRule rule, RepeatState state)
    {
        if (!_repeats.TryGetValue(rule, out var current) || !ReferenceEquals(current, state))
            return;

        if (!rule.Enabled || state.Server.State != DeviceState.Connected)
        {
            StopRepeat(rule);
            Report(Loc.T("已停止轮询：{0}", rule.Name));
            return;
        }

        var (ok, error) = await SendOnceAsync(rule, fromRepeat: true);
        if (!ok)
        {
            StopRepeat(rule);
            Report(error);
        }
    }

    private void StopRepeat(MqttCommandRule rule)
    {
        if (_repeats.Remove(rule, out var state))
        {
            state.Timer.Stop();
            rule.IsRepeating = false;
        }
    }

    private void StopPending(MqttCommandRule rule, PendingExpectation pending)
    {
        pending.Timer.Stop();
        if (_pending.TryGetValue(rule, out var current) && ReferenceEquals(current, pending))
            _pending.Remove(rule);
    }

    private void Report(string message)
    {
        if (!string.IsNullOrEmpty(message))
            StatusReported?.Invoke(message);
    }

    private static string Shorten(string? text)
    {
        string flat = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
        return flat.Length <= ReplyPreviewLength ? flat : flat[..ReplyPreviewLength] + "…";
    }
}
