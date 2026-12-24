using System.Text;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>一条从 Broker 收到的 MQTT 消息；Bytes 保留原始载荷，供 HEX 偏移解析使用</summary>
public sealed record MqttIncomingMessage(
    string Topic, string Payload, int QoS, bool Retain, byte[]? Bytes = null);

/// <summary>
/// 一台 MQTT 服务器的真实连接（MQTTnet 3.1.1 over TCP）。
/// 负责连接、订阅、发布和消息接收；线程无关，调用方负责切回 UI 线程。
/// </summary>
public sealed class MqttConnection : IAsyncDisposable
{
    private readonly IMqttClient _client;
    private readonly string _host;
    private readonly int _port;
    private readonly string _username;
    private readonly string _password;
    private readonly string _clientId;
    private bool _manualDisconnect;
    private bool _connectedOnce;

    public bool IsConnected => _client.IsConnected;

    /// <summary>实际使用的 Client ID，断线冲突提示用</summary>
    public string ClientId => _clientId;

    /// <summary>本次连接建立成功的 UTC 时间，用于识别“刚连上就被断开”的反复重连</summary>
    public DateTime ConnectedAtUtc { get; private set; }

    /// <summary>收到订阅消息（可能来自后台线程）</summary>
    public event Action<MqttIncomingMessage>? MessageReceived;

    /// <summary>非主动断开时触发，参数为原因</summary>
    public event Action<string>? Disconnected;

    public MqttConnection(MqttServerInfo server)
    {
        _host = server.Host.Trim();
        _port = server.Port;
        _username = server.Username;
        _password = server.Password;
        _clientId = string.IsNullOrWhiteSpace(server.ClientId)
            ? "mst-" + Guid.NewGuid().ToString("N")[..12]
            : server.ClientId.Trim();

        _client = new MqttFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnApplicationMessageReceived;
        _client.DisconnectedAsync += OnDisconnected;
    }

    public async Task ConnectAsync(IEnumerable<(string Topic, int QoS)> topics, CancellationToken cancellationToken = default)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_host, _port)
            .WithClientId(_clientId)
            .WithCleanSession()
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(5));

        if (!string.IsNullOrEmpty(_username))
            builder = builder.WithCredentials(_username, _password);

        await _client.ConnectAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        _connectedOnce = true;
        ConnectedAtUtc = DateTime.UtcNow;

        var filters = topics.Where(t => !string.IsNullOrWhiteSpace(t.Topic)).ToList();
        if (filters.Count > 0)
            await SubscribeManyAsync(filters, cancellationToken).ConfigureAwait(false);
    }

    public async Task SubscribeAsync(string topic, int qos, CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected)
            return;

        await SubscribeManyAsync(new[] { (topic, qos) }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UnsubscribeAsync(string topic, CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected)
            return;

        var options = new MqttClientUnsubscribeOptionsBuilder()
            .WithTopicFilter(topic)
            .Build();
        await _client.UnsubscribeAsync(options, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishAsync(string topic, byte[] payload, int qos, bool retain, CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected)
            throw new InvalidOperationException("MQTT client is not connected.");

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2))
            .WithRetainFlag(retain)
            .Build();

        await _client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        _manualDisconnect = true;
        try
        {
            if (_client.IsConnected)
                await _client.DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectedOnce = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _manualDisconnect = true;
        _client.ApplicationMessageReceivedAsync -= OnApplicationMessageReceived;
        _client.DisconnectedAsync -= OnDisconnected;

        try
        {
            if (_client.IsConnected)
                await _client.DisconnectAsync().ConfigureAwait(false);
        }
        catch
        {
            // 断开失败时直接释放客户端
        }

        _client.Dispose();
    }

    private async Task SubscribeManyAsync(IEnumerable<(string Topic, int QoS)> filters, CancellationToken cancellationToken)
    {
        var builder = new MqttClientSubscribeOptionsBuilder();
        foreach (var (topic, qos) in filters)
        {
            builder.WithTopicFilter(f => f
                .WithTopic(topic)
                .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2)));
        }

        var result = await _client.SubscribeAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
        foreach (var item in result.Items)
        {
            if (item.ResultCode is MqttClientSubscribeResultCode.GrantedQoS0
                or MqttClientSubscribeResultCode.GrantedQoS1
                or MqttClientSubscribeResultCode.GrantedQoS2)
                continue;

            throw new InvalidOperationException(
                Loc.T("订阅 {0} 被拒绝：{1}", item.TopicFilter.Topic, item.ResultCode));
        }
    }

    private Task OnApplicationMessageReceived(MqttApplicationMessageReceivedEventArgs e)
    {
        byte[] bytes = e.ApplicationMessage.PayloadSegment.ToArray();
        var message = new MqttIncomingMessage(
            e.ApplicationMessage.Topic ?? string.Empty,
            DecodePayload(bytes),
            (int)e.ApplicationMessage.QualityOfServiceLevel,
            e.ApplicationMessage.Retain,
            bytes);

        MessageReceived?.Invoke(message);
        return Task.CompletedTask;
    }

    private Task OnDisconnected(MqttClientDisconnectedEventArgs e)
    {
        if (_manualDisconnect || !_connectedOnce)
            return Task.CompletedTask;

        _connectedOnce = false;
        string reason = !string.IsNullOrWhiteSpace(e.Exception?.Message)
            ? e.Exception!.Message
            : e.Reason.ToString();

        Disconnected?.Invoke(reason);
        return Task.CompletedTask;
    }

    private static string DecodePayload(byte[] bytes)
    {
        if (bytes.Length == 0)
            return string.Empty;

        // 二进制帧（含不可见控制字符，如 18 04 32 4E）按 HEX 展示，避免日志里变成乱码控制符
        if (bytes.Any(b => (b < 0x20 && b is not 9 and not 10 and not 13) || b == 0x7F))
            return Convert.ToHexString(bytes);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Convert.ToHexString(bytes);
        }
    }
}
