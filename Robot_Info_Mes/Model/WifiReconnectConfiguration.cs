using System.ComponentModel;
using System.Globalization;
using System.Xml.Serialization;
using PropertyChanged;

namespace Robot_Info_Mes.Model
{
    /// <summary>
    /// 客户端 Wi-Fi 强关联状态检测与 Ping 联动阶梯重连的持久化配置模型。
    /// </summary>
    /// <remarks>
    /// 作为 <see cref="File_Int_Model.Mes_Wifi_Reconnect"/> 保存在 Configs_Data.Xml 中，
    /// 旧配置文件缺少本节点、缺少字段或出现空白/非法值时均平滑回退到安全默认值（默认关闭自动重连），
    /// 避免新旧版本过渡期间因 XML 反序列化失败导致整份配置被判定损坏。
    /// </remarks>
    [Serializable]
    [AddINotifyPropertyChangedInterface]
    public class WifiReconnectConfiguration
    {
        /// <summary>默认强关联 Wi-Fi SSID。</summary>
        public const string DefaultTargetSsid = "HG_PD";

        /// <summary>默认连续 Ping 异常触发恢复的次数阈值。</summary>
        public const int DefaultFailureThreshold = 3;

        /// <summary>允许配置的最小连续异常触发次数。</summary>
        public const int MinFailureThreshold = 1;

        /// <summary>允许配置的最大连续异常触发次数。</summary>
        public const int MaxFailureThreshold = 10;

        private string _targetSsid = DefaultTargetSsid;
        private string _pingTargetIp = string.Empty;
        private string _adapterName = string.Empty;
        private int _failureThreshold = DefaultFailureThreshold;

        /// <summary>是否启用 Wi-Fi 自动保活（默认关闭；旧配置缺少该节点或字段时同样默认关闭，需按工位显式开启）。</summary>
        [XmlIgnore]
        public bool Auto_Reconnect_Enabled { get; set; } = false;

        /// <summary>自动保活开关 XML 容错代理：兼容空白、大小写 True/False、0/1 及非法文本，避免反序列化异常。</summary>
        [XmlElement("Auto_Reconnect_Enabled")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        [DoNotNotify]
        public string Auto_Reconnect_Enabled_Xml
        {
            get => Auto_Reconnect_Enabled ? "true" : "false";
            set => Auto_Reconnect_Enabled = ParseBoolOrFalse(value);
        }

        /// <summary>强关联目标 Wi-Fi 的 SSID 名称；使用系统已保存配置连接，不保存密码。</summary>
        public string Target_Ssid
        {
            get => _targetSsid;
            set => _targetSsid = value?.Trim() ?? string.Empty;
        }

        /// <summary>自定义 Ping 检测目标 IP；留空时自动复用看板服务器 IP。</summary>
        public string Ping_Target_Ip
        {
            get => _pingTargetIp;
            set => _pingTargetIp = value?.Trim() ?? string.Empty;
        }

        /// <summary>指定管理的无线网卡名称；留空时自动识别无线网卡，绝不操作有线网卡。</summary>
        public string Adapter_Name
        {
            get => _adapterName;
            set => _adapterName = value?.Trim() ?? string.Empty;
        }

        /// <summary>跟随 Ping 连续异常达到该次数后才触发 Wi-Fi 阶梯恢复（默认 3 次，范围 1~10）。</summary>
        [XmlIgnore]
        public int Failure_Threshold
        {
            get => _failureThreshold;
            set => _failureThreshold = Math.Clamp(value, MinFailureThreshold, MaxFailureThreshold);
        }

        /// <summary>触发次数 XML 容错代理：空白或非整数值安全回退默认值，超范围自动限幅。</summary>
        [XmlElement("Failure_Threshold")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        [DoNotNotify]
        public string Failure_Threshold_Xml
        {
            get => Failure_Threshold.ToString(CultureInfo.InvariantCulture);
            set => Failure_Threshold = ParseThresholdOrDefault(value);
        }

        /// <summary>返回归一化后的有效强关联目标 SSID；配置为空时回退默认值。</summary>
        public string GetEffectiveTargetSsid()
        {
            string trimmed = Target_Ssid?.Trim() ?? string.Empty;
            return string.IsNullOrEmpty(trimmed) ? DefaultTargetSsid : trimmed;
        }

        /// <summary>返回当前生效的 Ping 目标地址；未自定义时回退到看板服务器 IP。</summary>
        public string GetEffectivePingTarget(string? fallbackKanbanIp)
        {
            string custom = Ping_Target_Ip?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(custom))
            {
                return custom;
            }

            return fallbackKanbanIp?.Trim() ?? string.Empty;
        }

        /// <summary>返回限幅后的连续失败触发阈值。</summary>
        public int GetEffectiveFailureThreshold()
            => Math.Clamp(Failure_Threshold, MinFailureThreshold, MaxFailureThreshold);

        /// <summary>容错解析 XML 布尔文本；兼容大小写 true/false 与 1/0，空白或非法值回退 false。</summary>
        private static bool ParseBoolOrFalse(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw.Trim();
            if (bool.TryParse(trimmed, out bool parsed))
            {
                return parsed;
            }

            return trimmed == "1";
        }

        /// <summary>容错解析 XML 连续异常触发次数；空白或非法文本回退默认值并限幅到合法区间。</summary>
        private static int ParseThresholdOrDefault(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return DefaultFailureThreshold;
            }

            string trimmed = raw.Trim();
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
            {
                return Math.Clamp(intVal, MinFailureThreshold, MaxFailureThreshold);
            }

            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double dblVal) && double.IsFinite(dblVal))
            {
                return Math.Clamp((int)Math.Round(dblVal), MinFailureThreshold, MaxFailureThreshold);
            }

            return DefaultFailureThreshold;
        }
    }
}
