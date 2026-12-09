using System;
using System.Globalization;

namespace RobotSimulator.Models;

/// <summary>
/// 写实机械（PBR 材质/阴影）档位的实时光影与表面材质微调参数。
/// 所有参数均支持零重载实时推送到着色器与多组棚拍光源，便于在演示端交互式调试并固化为默认视觉风格。
/// </summary>
public sealed record RealisticRenderParameters
{
    /// <summary>默认工业均衡写实预设：六组棚拍光均衡照亮焊把与工装，兼具清晰金属反射与细腻烤漆清漆。</summary>
    public static RealisticRenderParameters Default { get; } = new();

    /// <summary>高亮金属预设：更低粗糙度与更强金属镜面反射，突出机加工钢、黄铜与黑化阳极氧化焊把的高光层次。</summary>
    public static RealisticRenderParameters MetallicStudio { get; } = new()
    {
        IblIntensity = 0.54f,
        KeyLightIntensity = 2.75f,
        FillLightIntensity = 0.48f,
        RimLightIntensity = 0.85f,
        FrontAccentIntensity = 0.42f,
        CrossBounceIntensity = 0.32f,
        ShadowFloor = 0.30f,
        RoughnessOffset = -0.22f,
        MetallicBoost = 0.36f,
        SpecularReflectance = 1.42f,
        ClearcoatStrength = 0.24f,
        ClearcoatRoughness = 0.13f,
        DarkPartLift = 0.22f,
        GrainStrength = 0.08f,
        Exposure = 0.10f,
        WhitePoint = 1.90f,
    };

    /// <summary>清漆棚拍预设：强化双层透明清漆与多角度轮廓高光，适合展示机器人工业烤漆与展厅质感。</summary>
    public static RealisticRenderParameters GlossyShowroom { get; } = new()
    {
        IblIntensity = 0.50f,
        KeyLightIntensity = 2.65f,
        KeyLightAzimuth = 142.0f,
        KeyLightElevation = 48.0f,
        FillLightIntensity = 0.46f,
        RimLightIntensity = 0.90f,
        FrontAccentIntensity = 0.40f,
        CrossBounceIntensity = 0.30f,
        ShadowFloor = 0.30f,
        RoughnessOffset = -0.18f,
        MetallicBoost = 0.26f,
        SpecularReflectance = 1.32f,
        ClearcoatStrength = 0.72f,
        ClearcoatRoughness = 0.10f,
        DarkPartLift = 0.20f,
        GrainStrength = 0.06f,
        Exposure = 0.10f,
        WhitePoint = 1.92f,
    };

    /// <summary>柔和喷砂预设：接近原始细粒喷砂磨砂观感，同时保留正面补光与深色焊把防死黑优化。</summary>
    public static RealisticRenderParameters SoftFrosted { get; } = new()
    {
        IblIntensity = 0.36f,
        KeyLightIntensity = 3.25f,
        FillLightIntensity = 0.32f,
        RimLightIntensity = 0.52f,
        FrontAccentIntensity = 0.28f,
        CrossBounceIntensity = 0.18f,
        ShadowFloor = 0.38f,
        RoughnessOffset = -0.02f,
        MetallicBoost = 0.06f,
        SpecularReflectance = 1.05f,
        ClearcoatStrength = 0.10f,
        ClearcoatRoughness = 0.24f,
        DarkPartLift = 0.16f,
        GrainStrength = 0.18f,
        Exposure = 0.14f,
        WhitePoint = 1.65f,
    };

    /// <summary>环境贴图 IBL 漫反射与镜面反射整体强度（0.0 ~ 1.8）。</summary>
    public float IblIntensity { get; init; } = 0.36f;

    /// <summary>世界空间投影主光强度（0.0 ~ 8.0）。</summary>
    public float KeyLightIntensity { get; init; } = 3.25f;

    /// <summary>主阴影光水平方位角（度，-180 ~ 180；默认 150° 对应原始左前上方向）。</summary>
    public float KeyLightAzimuth { get; init; } = 150.0f;

    /// <summary>主阴影光俯仰高度角（度，10 ~ 85；默认 44°）。</summary>
    public float KeyLightElevation { get; init; } = 44.0f;

    /// <summary>世界固定后左冷调补光强度（0.0 ~ 3.0，不随视角转动）。</summary>
    public float FillLightIntensity { get; init; } = 0.32f;

    /// <summary>世界固定后右边缘轮廓光强度（0.0 ~ 3.0，不随视角转动），用于勾勒暗色焊把与机身轮廓。</summary>
    public float RimLightIntensity { get; init; } = 0.52f;

    /// <summary>世界固定前左柔和补光强度（0.0 ~ 2.5，不随视角转动），照亮机器人腕部下方的焊把与夹具暗面。</summary>
    public float FrontAccentIntensity { get; init; } = 0.28f;

    /// <summary>世界固定前顶车间交叉辅光强度（0.0 ~ 2.5，不随视角转动），丰富双工位台面与黄铜夹块的多角度高光。</summary>
    public float CrossBounceIntensity { get; init; } = 0.18f;

    /// <summary>阴影区内保留的最低直光底色（0.05 ~ 0.90），越小阴影越深沉，越大越通透。</summary>
    public float ShadowFloor { get; init; } = 0.65f;

    /// <summary>全局粗糙度偏移量（-0.40 ~ +0.30）；负值更光滑有反射，正值更偏哑光磨砂。</summary>
    public float RoughnessOffset { get; init; } = -0.24f;

    /// <summary>金属件（钢/铝/黄铜/阳极氧化焊把）金属度增益（-0.30 ~ +0.60），不影响烤漆件。</summary>
    public float MetallicBoost { get; init; } = 0.06f;

    /// <summary>直接高光与环境镜面反射综合倍率（0.20 ~ 2.50）。</summary>
    public float SpecularReflectance { get; init; } = 1.05f;

    /// <summary>表层透明清漆反射强度（0.00 ~ 1.00），提升烤漆与外壳光泽通透度。</summary>
    public float ClearcoatStrength { get; init; } = 0.10f;

    /// <summary>表层清漆粗糙度（0.05 ~ 0.45），越小高光带越锐利。</summary>
    public float ClearcoatRoughness { get; init; } = 0.24f;

    /// <summary>深色零件（焊把黑壳、线缆、伺服电机）暗部细节提亮强度（0.00 ~ 0.50），防止暗色零件发死黑。</summary>
    public float DarkPartLift { get; init; } = 0.22f;

    /// <summary>表面微纹理起伏强度（0.00 ~ 0.40）；0 为完全平滑机加工/烤漆面。</summary>
    public float GrainStrength { get; init; } = 0.18f;

    /// <summary>孔洞、凹槽与装配夹缝的离线烘焙局部遮蔽（AO）压暗强度（0.00 ~ 1.00）。</summary>
    public float CavityAoStrength { get; init; } = 0.34f;

    /// <summary>Filmic 色调映射曝光补偿（-0.80 ~ +1.20）。</summary>
    public float Exposure { get; init; } = 0.14f;

    /// <summary>Filmic 色调映射高光白点（1.00 ~ 3.00），越大亮部白色机身越不易过曝发平。</summary>
    public float WhitePoint { get; init; } = 1.65f;

    /// <summary>将全部参数裁剪到安全有限区间，避免异常输入导致 OpenGL 渲染发黑或过曝。</summary>
    public RealisticRenderParameters Clamp() => new()
    {
        IblIntensity = ClampFinite(IblIntensity, 0.0f, 1.8f, Default.IblIntensity),
        KeyLightIntensity = ClampFinite(KeyLightIntensity, 0.0f, 8.0f, Default.KeyLightIntensity),
        KeyLightAzimuth = ClampFinite(KeyLightAzimuth, -180.0f, 180.0f, Default.KeyLightAzimuth),
        KeyLightElevation = ClampFinite(KeyLightElevation, 10.0f, 85.0f, Default.KeyLightElevation),
        FillLightIntensity = ClampFinite(FillLightIntensity, 0.0f, 3.0f, Default.FillLightIntensity),
        RimLightIntensity = ClampFinite(RimLightIntensity, 0.0f, 3.0f, Default.RimLightIntensity),
        FrontAccentIntensity = ClampFinite(FrontAccentIntensity, 0.0f, 2.5f, Default.FrontAccentIntensity),
        CrossBounceIntensity = ClampFinite(CrossBounceIntensity, 0.0f, 2.5f, Default.CrossBounceIntensity),
        ShadowFloor = ClampFinite(ShadowFloor, 0.05f, 0.90f, Default.ShadowFloor),
        RoughnessOffset = ClampFinite(RoughnessOffset, -0.40f, 0.30f, Default.RoughnessOffset),
        MetallicBoost = ClampFinite(MetallicBoost, -0.30f, 0.60f, Default.MetallicBoost),
        SpecularReflectance = ClampFinite(SpecularReflectance, 0.20f, 2.50f, Default.SpecularReflectance),
        ClearcoatStrength = ClampFinite(ClearcoatStrength, 0.0f, 1.0f, Default.ClearcoatStrength),
        ClearcoatRoughness = ClampFinite(ClearcoatRoughness, 0.05f, 0.45f, Default.ClearcoatRoughness),
        DarkPartLift = ClampFinite(DarkPartLift, 0.0f, 0.50f, Default.DarkPartLift),
        GrainStrength = ClampFinite(GrainStrength, 0.0f, 0.40f, Default.GrainStrength),
        CavityAoStrength = ClampFinite(CavityAoStrength, 0.0f, 1.0f, Default.CavityAoStrength),
        Exposure = ClampFinite(Exposure, -0.80f, 1.20f, Default.Exposure),
        WhitePoint = ClampFinite(WhitePoint, 1.00f, 3.00f, Default.WhitePoint),
    };

    /// <summary>生成可直接回传或写入默认配置的可读参数摘要文本。</summary>
    public string FormatSummary() => string.Create(CultureInfo.InvariantCulture,
        $"IblIntensity={IblIntensity:F2}, KeyLightIntensity={KeyLightIntensity:F2}, KeyLightAzimuth={KeyLightAzimuth:F0}, KeyLightElevation={KeyLightElevation:F0}, " +
        $"FillLightIntensity={FillLightIntensity:F2}, RimLightIntensity={RimLightIntensity:F2}, FrontAccentIntensity={FrontAccentIntensity:F2}, CrossBounceIntensity={CrossBounceIntensity:F2}, " +
        $"ShadowFloor={ShadowFloor:F2}, RoughnessOffset={RoughnessOffset:F2}, MetallicBoost={MetallicBoost:F2}, SpecularReflectance={SpecularReflectance:F2}, " +
        $"ClearcoatStrength={ClearcoatStrength:F2}, ClearcoatRoughness={ClearcoatRoughness:F2}, DarkPartLift={DarkPartLift:F2}, GrainStrength={GrainStrength:F2}, CavityAoStrength={CavityAoStrength:F2}, " +
        $"Exposure={Exposure:F2}, WhitePoint={WhitePoint:F2}");

    static float ClampFinite(float value, float min, float max, float fallback)
        => float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
