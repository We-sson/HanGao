using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RobotSimulator.Models;
using RobotSimulator.Services;

namespace RobotSimulator.ViewModels;

/// <summary>
/// 写实机械（PBR）档位的多组光源、表面反射、粗糙度与曝光实时微调功能对象。
/// 任意参数变化零重载即时推送到三维视口；若当前非写实画质，微调时自动切换到写实档以便实时观察效果。
/// </summary>
public sealed class RenderTuningFeature : ObservableObject
{
    private readonly IRobotSceneService _sceneService;
    private readonly ISimulatorCoordinator _coordinator;
    private readonly Action _ensureRealisticQuality;
    private bool _suppressApply;

    /// <summary>初始化光影材质微调参数、四组预设、恢复默认与复制参数命令。</summary>
    internal RenderTuningFeature(
        IRobotSceneService sceneService,
        ISimulatorCoordinator coordinator,
        Action ensureRealisticQuality)
    {
        _sceneService = sceneService;
        _coordinator = coordinator;
        _ensureRealisticQuality = ensureRealisticQuality;

        ApplyDefaultPresetCommand = new RelayCommand(() => ApplyPreset(RealisticRenderParameters.Default, "工业均衡（默认）"));
        ApplyMetallicPresetCommand = new RelayCommand(() => ApplyPreset(RealisticRenderParameters.MetallicStudio, "高亮金属"));
        ApplyShowroomPresetCommand = new RelayCommand(() => ApplyPreset(RealisticRenderParameters.GlossyShowroom, "清漆棚拍"));
        ApplySoftFrostedPresetCommand = new RelayCommand(() => ApplyPreset(RealisticRenderParameters.SoftFrosted, "柔和磨砂"));
        ResetCommand = new RelayCommand(() => ApplyPreset(RealisticRenderParameters.Default, "默认参数"));
        CopyParametersCommand = new RelayCommand(CopyParametersToClipboard);

        LoadFrom(RealisticRenderParameters.Default);
    }

    // ── 多组棚拍光源（6 组灯） ───────────────────────────────────────

    /// <summary>环境贴图 IBL 漫反射与镜面反射整体强度。</summary>
    public double IblIntensity
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>世界空间投影主光强度。</summary>
    public double KeyLightIntensity
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>主阴影光水平方位角（度）。</summary>
    public double KeyLightAzimuth
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>主阴影光俯仰角（度）。</summary>
    public double KeyLightElevation
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>左侧随相机冷补光强度。</summary>
    public double FillLightIntensity
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>后侧轮廓边缘光强度。</summary>
    public double RimLightIntensity
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>正面柔和补光强度（重点照亮机器人腕部下方的焊把暗面）。</summary>
    public double FrontAccentIntensity
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>世界空间顶侧车间交叉辅光强度。</summary>
    public double CrossBounceIntensity
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>阴影区内保留的最低直光底色亮度。</summary>
    public double ShadowFloor
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    // ── 表面反射与粗糙度 ─────────────────────────────────────────────

    /// <summary>全局粗糙度偏移量（负值更光滑有反射，正值更偏哑光磨砂）。</summary>
    public double RoughnessOffset
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>金属与阳极氧化部件金属度增益（不影响烤漆件）。</summary>
    public double MetallicBoost
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>直接高光与环境镜面反射倍率。</summary>
    public double SpecularReflectance
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>表层透明清漆反射强度。</summary>
    public double ClearcoatStrength
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>表层透明清漆粗糙度。</summary>
    public double ClearcoatRoughness
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>深色零件（焊把黑壳、线缆、电机）暗部提亮强度。</summary>
    public double DarkPartLift
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>微喷砂法线颗粒起伏强度（0 为平滑表面）。</summary>
    public double GrainStrength
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>离线烘焙 3D 孔洞与装配缝隙微遮蔽（AO）强度（0 关闭，1 满额）。</summary>
    public double CavityAoStrength
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    // ── 曝光与色调映射 ───────────────────────────────────────────────

    /// <summary>Filmic 色调映射曝光补偿。</summary>
    public double Exposure
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>Filmic 色调映射高光白点。</summary>
    public double WhitePoint
    {
        get => field;
        set { if (SetProperty(ref field, value)) PushLiveUpdate(); }
    }

    /// <summary>应用默认工业均衡写实预设。</summary>
    public IRelayCommand ApplyDefaultPresetCommand { get; }

    /// <summary>应用高亮金属预设。</summary>
    public IRelayCommand ApplyMetallicPresetCommand { get; }

    /// <summary>应用清漆棚拍预设。</summary>
    public IRelayCommand ApplyShowroomPresetCommand { get; }

    /// <summary>应用柔和磨砂预设。</summary>
    public IRelayCommand ApplySoftFrostedPresetCommand { get; }

    /// <summary>重置全部光影与材质滑块为默认值。</summary>
    public IRelayCommand ResetCommand { get; }

    /// <summary>将当前全部参数数值复制到剪贴板，便于保存或回传固化。</summary>
    public IRelayCommand CopyParametersCommand { get; }

    /// <summary>组装当前滑块状态为不可变参数快照。</summary>
    public RealisticRenderParameters BuildParameters() => new RealisticRenderParameters
    {
        IblIntensity = (float)IblIntensity,
        KeyLightIntensity = (float)KeyLightIntensity,
        KeyLightAzimuth = (float)KeyLightAzimuth,
        KeyLightElevation = (float)KeyLightElevation,
        FillLightIntensity = (float)FillLightIntensity,
        RimLightIntensity = (float)RimLightIntensity,
        FrontAccentIntensity = (float)FrontAccentIntensity,
        CrossBounceIntensity = (float)CrossBounceIntensity,
        ShadowFloor = (float)ShadowFloor,
        RoughnessOffset = (float)RoughnessOffset,
        MetallicBoost = (float)MetallicBoost,
        SpecularReflectance = (float)SpecularReflectance,
        ClearcoatStrength = (float)ClearcoatStrength,
        ClearcoatRoughness = (float)ClearcoatRoughness,
        DarkPartLift = (float)DarkPartLift,
        GrainStrength = (float)GrainStrength,
        CavityAoStrength = (float)CavityAoStrength,
        Exposure = (float)Exposure,
        WhitePoint = (float)WhitePoint,
    }.Clamp();

    /// <summary>视口首次就绪时将当前参数同步给场景服务，不强制切换当前画质档位。</summary>
    public void ApplyParametersIfReady()
    {
        if (_coordinator.IsViewerReady)
        {
            _sceneService.SetRealisticParameters(BuildParameters());
        }
    }

    /// <summary>批量写入预设并一次性触发场景实时刷新。</summary>
    public void ApplyPreset(RealisticRenderParameters preset, string presetName)
    {
        LoadFrom(preset);
        PushLiveUpdate();
        _coordinator.SetStatusMessage($"已应用写实光影预设：{presetName}。");
    }

    private void LoadFrom(RealisticRenderParameters p)
    {
        _suppressApply = true;
        try
        {
            IblIntensity = p.IblIntensity;
            KeyLightIntensity = p.KeyLightIntensity;
            KeyLightAzimuth = p.KeyLightAzimuth;
            KeyLightElevation = p.KeyLightElevation;
            FillLightIntensity = p.FillLightIntensity;
            RimLightIntensity = p.RimLightIntensity;
            FrontAccentIntensity = p.FrontAccentIntensity;
            CrossBounceIntensity = p.CrossBounceIntensity;
            ShadowFloor = p.ShadowFloor;
            RoughnessOffset = p.RoughnessOffset;
            MetallicBoost = p.MetallicBoost;
            SpecularReflectance = p.SpecularReflectance;
            ClearcoatStrength = p.ClearcoatStrength;
            ClearcoatRoughness = p.ClearcoatRoughness;
            DarkPartLift = p.DarkPartLift;
            GrainStrength = p.GrainStrength;
            CavityAoStrength = p.CavityAoStrength;
            Exposure = p.Exposure;
            WhitePoint = p.WhitePoint;
        }
        finally
        {
            _suppressApply = false;
        }
    }

    private void PushLiveUpdate()
    {
        if (_suppressApply || !_coordinator.IsViewerReady || _coordinator.IsClosing) return;

        // 交互微调时自动确保处于写实机械档，避免在高清/性能档下拖动滑块看不到变化。
        _ensureRealisticQuality();
        _sceneService.SetRealisticParameters(BuildParameters());
    }

    private void CopyParametersToClipboard()
    {
        var summary = BuildParameters().FormatSummary();
        try
        {
            Clipboard.SetText(summary);
            _coordinator.SetStatusMessage("已复制当前写实光影材质参数到剪贴板。");
        }
        catch (Exception exception)
        {
            _coordinator.SetStatusMessage($"复制失败：{exception.Message}");
        }
    }
}
