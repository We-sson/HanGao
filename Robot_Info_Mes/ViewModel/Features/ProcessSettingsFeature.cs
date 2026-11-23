using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Robot_Info_Mes.Model;

namespace Robot_Info_Mes.ViewModel
{
    /// <summary>客户端工艺标准节拍、目标产量、稼动率阈值及图表滚动控制设置功能对象。</summary>
    public sealed class ProcessSettingsFeature : ObservableObject
    {
        private readonly File_Int_Model _configuration;
        private readonly ProductionFeature _production;

        /// <summary>初始化工艺设置界面行集合、滚动控制行与配置保存命令。</summary>
        public ProcessSettingsFeature(
            File_Int_Model configuration,
            ProductionFeature production,
            Action saveGlobalSettings)
        {
            _configuration = configuration;
            _production = production;

            ScrollControl = new ToggleSettingField(
                "滚动控制",
                () => _production.Work_Factor_Seried.KanBan_Chart_Data_Scroll,
                v => _production.Work_Factor_Seried.KanBan_Chart_Data_Scroll = v,
                _production.Work_Factor_Seried,
                nameof(Work_Factor_Seried_Model.KanBan_Chart_Data_Scroll));

            _production.SeriesModelChanged += RefreshBindings;

            var standard = _configuration.Mes_Standard_Time;
            Sliders =
            [
                new("标准节拍", "秒", 0.1, 100, 0.1, () => standard.Work_Standard_Time, v => standard.Work_Standard_Time = v, standard, nameof(Mes_Standard_Time_Model.Work_Standard_Time), "{0:F1}", 80),
                new("作业时间", "时", 0.1, 12, 0.1, () => standard.Work_Standard_Hours, v => standard.Work_Standard_Hours = v, standard, nameof(Mes_Standard_Time_Model.Work_Standard_Hours), "{0:F1}", 80),
                new("标准产量", "Psc", 1, 2000, 1, () => standard.Robot_Work_ABCD_Number_Max, v => standard.Robot_Work_ABCD_Number_Max = (int)Math.Round(v), standard, nameof(Mes_Standard_Time_Model.Robot_Work_ABCD_Number_Max), "{0:F0}", 80),
                new("时间稼动", "%", 0, 100, 1, () => standard.Work_Availability_Factor_Max, v => standard.Work_Availability_Factor_Max = (int)Math.Round(v), standard, nameof(Mes_Standard_Time_Model.Work_Availability_Factor_Max), "{0:F0}", 80),
                new("性能稼动", "%", 0, 100, 1, () => standard.Work_Performance_Factor_Max, v => standard.Work_Performance_Factor_Max = (int)Math.Round(v), standard, nameof(Mes_Standard_Time_Model.Work_Performance_Factor_Max), "{0:F0}", 80),
            ];

            SaveCommand = new RelayCommand(saveGlobalSettings);
        }

        /// <summary>决定鼠标悬停图表时是否暂停自动轮播。</summary>
        public ToggleSettingField ScrollControl { get; }

        /// <summary>五项工艺与 OEE 阈值滑块设置行。</summary>
        public IReadOnlyList<SliderSettingField> Sliders { get; }

        /// <summary>将当前工艺及全局配置保存写入 Configs_Data.Xml 的命令。</summary>
        public ICommand SaveCommand { get; }

        /// <summary>当月度趋势模型实例在启动期重新加载时，重接滚动开关的属性监听。</summary>
        public void RefreshBindings() =>
            ScrollControl.RebindSource(_production.Work_Factor_Seried, nameof(Work_Factor_Seried_Model.KanBan_Chart_Data_Scroll));
    }
}
