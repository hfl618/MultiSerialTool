using MultiSerialTool.Models.Localization;

namespace MultiSerialTool.Protocols.Mqtt;

/// <summary>
/// MQTT 主题过滤器匹配与校验：支持 + 单层通配和 # 多层通配。
/// 左侧主题列表里用户添加的每一行都是订阅过滤器，点击后按它过滤消息。
/// </summary>
public static class MqttTopicFilter
{
    /// <summary>判断实际主题是否命中过滤器</summary>
    public static bool Matches(string? filter, string? topic)
    {
        if (string.IsNullOrEmpty(filter) || topic is null)
            return false;

        string[] filterLevels = filter.Split('/');
        string[] topicLevels = topic.Split('/');

        for (int i = 0; i < filterLevels.Length; i++)
        {
            string level = filterLevels[i];
            if (level == "#")
                return true;

            if (i >= topicLevels.Length)
                return false;

            if (level != "+" && !string.Equals(level, topicLevels[i], StringComparison.Ordinal))
                return false;
        }

        return topicLevels.Length == filterLevels.Length;
    }

    /// <summary>校验主题过滤器写法；+= 单层，必须独占一段；#=多层，只能位于最后一段</summary>
    public static bool TryValidate(string filter, out string error)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            error = Loc.T("主题不能为空");
            return false;
        }

        string[] levels = filter.Split('/');
        for (int i = 0; i < levels.Length; i++)
        {
            string level = levels[i];
            if (level.Contains('#') && (level != "#" || i != levels.Length - 1))
            {
                error = Loc.T("通配符 # 只能独占最后一段");
                return false;
            }

            if (level.Contains('+') && level != "+")
            {
                error = Loc.T("通配符 + 必须独占一段");
                return false;
            }
        }

        error = string.Empty;
        return true;
    }
}
