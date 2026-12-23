namespace Robot_Info_Mes.Model;

/// <summary>客户端 Wi-Fi 强关联状态检测与 Ping 联动阶梯重连持久化配置模型。</summary>
[Serializable]
public partial class WifiReconnectConfiguration : ObservableObject
{
    /// <summary>默认强关联 Wi-Fi SSID。</summary>
    public const string DefaultTargetSsid = "HG_PD";

    /// <summary>默认连续 Ping 异常触发恢复阈值。</summary>
    public const int DefaultFailureThreshold = 3;

    /// <summary>允许配置的最小连续异常触发次数。</summary>
    public const int MinFailureThreshold = 1;

    /// <summary>允许配置的最大连续异常触发次数。</summary>
    public const int MaxFailureThreshold = 10;

    /// <summary>是否启用 Wi-Fi 自动保活（默认关闭，需按工位显式开启）。</summary>
    [XmlIgnore]
    [ObservableProperty] public partial bool Auto_Reconnect_Enabled { get; set; } = false;

    /// <summary>自动保活开关 XML 容错读写代理。</summary>
    [XmlElement("Auto_Reconnect_Enabled")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Auto_Reconnect_Enabled_Xml
    {
        get => Auto_Reconnect_Enabled ? "true" : "false";
        set => Auto_Reconnect_Enabled = ParseBoolOrFalse(value);
    }

    /// <summary>强关联目标 Wi-Fi 的 SSID 名称；复用系统已保存配置。</summary>
    public string Target_Ssid { get; set => SetProperty(ref field, value?.Trim() ?? string.Empty); } = DefaultTargetSsid;

    /// <summary>自定义 Ping 检测目标 IP；留空时复用看板服务器 IP。</summary>
    public string Ping_Target_Ip { get; set => SetProperty(ref field, value?.Trim() ?? string.Empty); } = string.Empty;

    /// <summary>指定管理的无线网卡名称；留空时自动识别无线网卡。</summary>
    public string Adapter_Name { get; set => SetProperty(ref field, value?.Trim() ?? string.Empty); } = string.Empty;

    /// <summary>Ping 连续异常触发阶梯恢复的阈值（默认 3 次，范围 1~10）。</summary>
    [XmlIgnore]
    public int Failure_Threshold { get; set => SetProperty(ref field, Math.Clamp(value, MinFailureThreshold, MaxFailureThreshold)); } = DefaultFailureThreshold;

    /// <summary>触发次数 XML 容错读写代理。</summary>
    [XmlElement("Failure_Threshold")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Failure_Threshold_Xml
    {
        get => Failure_Threshold.ToString(CultureInfo.InvariantCulture);
        set => Failure_Threshold = ParseThresholdOrDefault(value);
    }

    /// <summary>返回归一化后的有效强关联目标 SSID，留空时回退默认值。</summary>
    public string GetEffectiveTargetSsid()
        => string.IsNullOrWhiteSpace(Target_Ssid) ? DefaultTargetSsid : Target_Ssid.Trim();

    /// <summary>返回生效的 Ping 目标地址，未自定义时回退看板服务器 IP。</summary>
    public string GetEffectivePingTarget(string? fallbackKanbanIp)
        => string.IsNullOrWhiteSpace(Ping_Target_Ip) ? (fallbackKanbanIp?.Trim() ?? string.Empty) : Ping_Target_Ip.Trim();

    /// <summary>返回限幅到合法区间的连续失败触发阈值。</summary>
    public int GetEffectiveFailureThreshold() => Math.Clamp(Failure_Threshold, MinFailureThreshold, MaxFailureThreshold);

    /// <summary>容错解析 XML 布尔文本，非法或空白回退 false。</summary>
    private static bool ParseBoolOrFalse(string? raw)
    {
        string t = raw?.Trim() ?? string.Empty;
        return bool.TryParse(t, out bool b) ? b : t == "1";
    }

    /// <summary>容错解析 XML 连续异常触发次数，非法文本回退默认值并限幅。</summary>
    private static int ParseThresholdOrDefault(string? raw)
    {
        string t = raw?.Trim() ?? string.Empty;
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
            return Math.Clamp(iv, MinFailureThreshold, MaxFailureThreshold);
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
            return Math.Clamp((int)Math.Round(dv), MinFailureThreshold, MaxFailureThreshold);
        return DefaultFailureThreshold;
    }
}
