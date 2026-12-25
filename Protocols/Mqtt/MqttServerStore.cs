using System.Security.Cryptography;
using System.Text;
using MultiSerialTool.Services.Storage;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>mqtt-servers.json 根结构</summary>
public sealed class MqttServerFile
{
    public int Version { get; set; } = 1;

    public string? SelectedServerId { get; set; }

    public List<MqttServerRecord> Servers { get; set; } = new();
}

public sealed class MqttServerRecord
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 1883;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string DefaultModel { get; set; } = string.Empty;
    public string TopicTemplate { get; set; } = MqttDefaultTopics.DefaultTemplate;
    public string LastSendTopic { get; set; } = string.Empty;
    public List<MqttTopicRuleRecord> TopicRules { get; set; } = new();
    public List<MqttTopicRecord> Topics { get; set; } = new();

    /// <summary>用户手动指定的设备；自动发现与回放设备不落盘</summary>
    public List<MqttDeviceRecord> Devices { get; set; } = new();
}

public sealed class MqttDeviceRecord
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
}

public sealed class MqttTopicRuleRecord
{
    public string Name { get; set; } = string.Empty;
    public bool IsDeviceUplink { get; set; }
}

public sealed class MqttTopicRecord
{
    public string Topic { get; set; } = string.Empty;
    public int QoS { get; set; }
    public string Description { get; set; } = string.Empty;
    public bool IsDefaultRule { get; set; }
}

/// <summary>
/// MQTT 服务器配置持久化：服务器地址、账号（密码 DPAPI 当前用户加密）、主题规则与订阅过滤器。
/// 设备与消息属于会话数据，不落盘。
/// </summary>
public static class MqttServerStore
{
    private const string ProtectedPrefix = "dpapi:";

    public static (List<MqttServerInfo> Servers, string? SelectedServerId) Load()
    {
        var file = JsonFile.Load(AppPaths.MqttServersFile, () => new MqttServerFile());
        var servers = new List<MqttServerInfo>();

        foreach (var record in file.Servers ?? new List<MqttServerRecord>())
        {
            if (string.IsNullOrWhiteSpace(record.Host))
                continue;

            var server = new MqttServerInfo
            {
                Id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id,
                Name = record.Name ?? string.Empty,
                Host = record.Host,
                Port = record.Port is >= 1 and <= 65535 ? record.Port : 1883,
                Username = record.Username ?? string.Empty,
                Password = Unprotect(record.Password ?? string.Empty),
                ClientId = record.ClientId ?? string.Empty,
                DefaultModel = record.DefaultModel ?? string.Empty,
                TopicTemplate = string.IsNullOrWhiteSpace(record.TopicTemplate)
                    ? MqttDefaultTopics.DefaultTemplate
                    : record.TopicTemplate,
                LastSendTopic = record.LastSendTopic ?? string.Empty
            };

            foreach (var rule in record.TopicRules ?? new List<MqttTopicRuleRecord>())
            {
                if (string.IsNullOrWhiteSpace(rule.Name))
                    continue;
                server.TopicRules.Add(new MqttTopicRule { Name = rule.Name, IsDeviceUplink = rule.IsDeviceUplink });
            }

            if (server.TopicRules.Count == 0)
            {
                foreach (var rule in MqttDefaultTopics.CreateRules())
                    server.TopicRules.Add(rule);
            }

            foreach (var topic in record.Topics ?? new List<MqttTopicRecord>())
            {
                if (string.IsNullOrWhiteSpace(topic.Topic))
                    continue;
                server.Topics.Add(new MqttTopicInfo
                {
                    Topic = topic.Topic,
                    ServerId = server.Id,
                    QoS = Math.Clamp(topic.QoS, 0, 2),
                    Description = topic.Description ?? string.Empty,
                    IsDefaultRule = topic.IsDefaultRule
                });
            }

            foreach (var savedDevice in record.Devices ?? new List<MqttDeviceRecord>())
            {
                if (string.IsNullOrWhiteSpace(savedDevice.DeviceId))
                    continue;
                if (server.Devices.Any(d =>
                        string.Equals(d.DeviceId, savedDevice.DeviceId, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var device = new MqttDeviceInfo
                {
                    DeviceId = savedDevice.DeviceId,
                    Name = savedDevice.Name ?? string.Empty,
                    ServerId = server.Id,
                    Model = savedDevice.Model ?? string.Empty,
                    Source = MqttDeviceInfo.SourceManual
                };
                device.UplinkTopic = server.BuildTopic(device, "uplink");
                device.DownlinkTopic = server.BuildTopic(device, "downlink");
                server.Devices.Add(device);
            }

            servers.Add(server);
        }

        return (servers, file.SelectedServerId);
    }

    public static void Save(IEnumerable<MqttServerInfo> servers, string? selectedServerId)
    {
        var file = new MqttServerFile { SelectedServerId = selectedServerId };

        foreach (var server in servers)
        {
            var record = new MqttServerRecord
            {
                Id = server.Id,
                Name = server.Name,
                Host = server.Host,
                Port = server.Port,
                Username = server.Username,
                Password = Protect(server.Password),
                ClientId = server.ClientId,
                DefaultModel = server.DefaultModel,
                TopicTemplate = server.TopicTemplate,
                LastSendTopic = server.LastSendTopic
            };

            foreach (var rule in server.TopicRules)
                record.TopicRules.Add(new MqttTopicRuleRecord { Name = rule.Name, IsDeviceUplink = rule.IsDeviceUplink });

            foreach (var topic in server.Topics)
            {
                record.Topics.Add(new MqttTopicRecord
                {
                    Topic = topic.Topic,
                    QoS = topic.QoS,
                    Description = topic.Description,
                    IsDefaultRule = topic.IsDefaultRule
                });
            }

            foreach (var device in server.Devices.Where(d => d.IsManual))
            {
                record.Devices.Add(new MqttDeviceRecord
                {
                    DeviceId = device.DeviceId,
                    Name = device.Name,
                    Model = device.Model
                });
            }

            file.Servers.Add(record);
        }

        JsonFile.Save(AppPaths.MqttServersFile, file);
    }

    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain))
            return string.Empty;

        try
        {
            byte[] encrypted = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return ProtectedPrefix + Convert.ToBase64String(encrypted);
        }
        catch
        {
            return plain;
        }
    }

    private static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored))
            return string.Empty;

        if (!stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            return stored;

        try
        {
            byte[] data = Convert.FromBase64String(stored[ProtectedPrefix.Length..]);
            byte[] plain = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }
}
