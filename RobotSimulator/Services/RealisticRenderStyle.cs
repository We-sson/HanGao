using System;
using System.Collections.Generic;
using Macad.Occt;
using RobotSimulator.Models;

namespace RobotSimulator.Services;

/// <summary>
/// 写实机械（PBR 材质/阴影）档位的分材质微质感分类、360° 均衡棚拍 HDRI、六灯世界固定光照、
/// PCSS 接触硬化软阴影、3D 烘焙体素缝隙 AO 采样、透明纯接影地面与焊弧局部光着色器管理。
/// </summary>
internal static class RealisticRenderStyle
{
    // 统一面向现场核显与独显的均衡写实配置：2048 阴影 + 4× MSAA 配合 PCSS 柔化与法向偏移，兼顾画质与低 GPU 占用。
    internal const int ShadowMapResolution = 2048;
    internal const float ShadowMapBias = 0.0020f;
    internal const float Exposure = 0.14f;
    internal const float WhitePoint = 1.65f;
    internal const int PbrEnvPow2Size = 7;
    internal const int PbrEnvBakingDiffNbSamples = 256;
    internal const int PbrEnvBakingSpecNbSamples = 128;
    internal const int WeldEffectZLayer = 100;
    internal const int LightCount = 6;
    internal const string IblLightName = "realistic_ibl";
    internal const string KeyLightName = "realistic_key";
    internal const string FillLightName = "realistic_fill";
    internal const string RimLightName = "realistic_rim";
    internal const string FrontAccentLightName = "realistic_front_accent";
    internal const string CrossBounceLightName = "realistic_cross_bounce";
    internal const string ShaderIdPrefix = "robot_sim_realistic_pbr_";
    internal const string FrostedShaderId = ShaderIdPrefix + "baked_paint";

    const int CubeFaceSize = 128;

    static readonly Lazy<byte[]> StudioCubeMapBytes = new(BuildStudioCubeMapBytes);
    static readonly Lazy<Dictionary<MaterialSurfaceKind, Graphic3d_ShaderProgram>> MaterialShaders = new(BuildMaterialShaderPrograms);
    static readonly Lazy<Graphic3d_ShaderProgram> ShadowCatcherShader = new(BuildShadowCatcherShaderProgram);
    static readonly Lazy<Graphic3d_ShaderProgram> WeldArcHaloShader = new(BuildWeldArcHaloShaderProgram);
    static readonly Lazy<Graphic3d_ShaderProgram> WeldSparkShader = new(BuildWeldSparkShaderProgram);
    static RealisticRenderParameters _activeTuning = RealisticRenderParameters.Default;
    static (float X, float Y, float Z, float Intensity, float R, float G, float B) _activeWeldArc;

    /// <summary>写实档按物理微结构区分的表面材质类别。</summary>
    internal enum MaterialSurfaceKind
    {
        /// <summary>机器人工业烤漆（极细腻光滑漆面 + 柔和清漆高光带，无粗喷砂颗粒）。</summary>
        BakedPaint = 0,
        /// <summary>机加工钢板、铝型材与直线导轨（细密三平面方向拉丝/铣削纹 + 轻度宏观起伏）。</summary>
        MachinedMetal = 1,
        /// <summary>拉丝黄铜定位块与铜合金夹爪。</summary>
        BrushedBrass = 2,
        /// <summary>深色铸件、伺服电机、黑化阳极氧化焊把与哑光护套（细腻微喷砂 + 深色暗部提亮）。</summary>
        AnodizedDark = 3,
        /// <summary>工装粉末喷涂彩色或白色结构件。</summary>
        PowderCoatedWork = 4,
    }

    /// <summary>单个颜色组对应的物理渲染材质参数与表面微结构类别。</summary>
    internal readonly record struct PbrMaterialSpec(
        float Metallic,
        float Roughness,
        float Ior,
        double AlbedoScale,
        MaterialSurfaceKind SurfaceKind);

    /// <summary>返回所有画质档位共用的视口渐变背景顶部颜色。</summary>
    internal static Quantity_Color CreateCadBackgroundTop() => CadColors.Srgb(151, 165, 186);

    /// <summary>返回所有画质档位共用的视口渐变背景底部颜色。</summary>
    internal static Quantity_Color CreateCadBackgroundBottom() => CadColors.Srgb(213, 225, 243);

    /// <summary>判断给定着色器 ID 是否属于写实机械分材质 PBR 着色器族。</summary>
    internal static bool IsRealisticShaderId(string? shaderId)
        => !string.IsNullOrEmpty(shaderId) && shaderId.StartsWith(ShaderIdPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 按面色 sRGB 特征与所属部位推导机械物理材质参数与表面微结构类别，
    /// 使烤漆外壳、机加工拉丝金属、黄铜夹块与黑化阳极氧化焊把呈现真实质感分层。
    /// </summary>
    internal static PbrMaterialSpec ClassifyMaterial(byte rByte, byte gByte, byte bByte, bool isRobotBody)
    {
        var r = rByte / 255.0;
        var g = gByte / 255.0;
        var b = bByte / 255.0;
        var maxChannel = Math.Max(r, Math.Max(g, b));
        var minChannel = Math.Min(r, Math.Min(g, b));
        var saturation = maxChannel < 1e-6 ? 0.0 : (maxChannel - minChannel) / maxChannel;
        var luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b;

        // 工装拉丝黄铜/铜合金夹爪与定位块。
        if (!isRobotBody
            && saturation >= 0.45
            && r > g
            && g > b
            && (g - b) / Math.Max(1e-6, r - b) is >= 0.45 and <= 0.85
            && luminance is >= 0.45 and <= 0.85)
        {
            return new PbrMaterialSpec(0.52f, 0.54f, 1.48f, 0.96, MaterialSurfaceKind.BrushedBrass);
        }

        // 高饱和工业烤漆与安全标识色件（KUKA 橙、FANUC 黄、ABB 红等）。
        if (saturation > 0.24)
        {
            return isRobotBody
                ? new PbrMaterialSpec(0.02f, 0.56f, 1.46f, 0.98, MaterialSurfaceKind.BakedPaint)
                : new PbrMaterialSpec(0.02f, 0.62f, 1.44f, 0.96, MaterialSurfaceKind.PowderCoatedWork);
        }

        // 亮白/浅灰机器人烤漆外壳（如 ABB / 川崎机身）：光滑工业烤漆 + 柔和清漆高光。
        if (isRobotBody && luminance >= 0.80)
        {
            return new PbrMaterialSpec(0.02f, 0.60f, 1.46f, 0.94, MaterialSurfaceKind.BakedPaint);
        }

        // 工装与工具上的纯白结构件：工业粉末喷涂或哑光铝合金。
        if (!isRobotBody && luminance >= 0.90)
        {
            return new PbrMaterialSpec(0.06f, 0.60f, 1.44f, 0.92, MaterialSurfaceKind.PowderCoatedWork);
        }

        // 深炭灰/黑色铸件、伺服电机与阳极氧化激光焊把：抬升非机器人暗色工具反照率与金属反射，防止焊把在背光侧发死黑。
        if (luminance < 0.36)
        {
            return isRobotBody
                ? new PbrMaterialSpec(0.20f, 0.62f, 1.46f, 0.96, MaterialSurfaceKind.AnodizedDark)
                : new PbrMaterialSpec(0.36f, 0.50f, 1.48f, 1.12, MaterialSurfaceKind.AnodizedDark);
        }

        // 其余中性及冷灰色部件：机加工钢板、铝型材与直线导轨，兼顾细腻拉丝质感与 360° 明暗稳定。
        return new PbrMaterialSpec(0.24f, 0.54f, 1.46f, 0.94, MaterialSurfaceKind.MachinedMetal);
    }

    /// <summary>创建启用 PBR 物理着色模式的基础材质。</summary>
    internal static Graphic3d_MaterialAspect CreateBasePbrMaterial()
    {
        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        material.SetMaterialType(Graphic3d_TypeOfMaterial.MATERIAL_ASPECT);
        return material;
    }

    /// <summary>为单个颜色槽位生成匹配的 PBR 材质、钳位后的 sRGB 反照率颜色与表面微结构类别。</summary>
    internal static (Graphic3d_MaterialAspect Material, Quantity_Color Color, MaterialSurfaceKind SurfaceKind) CreatePartGroupMaterial(
        byte r,
        byte g,
        byte b,
        bool isRobotBody)
    {
        var spec = ClassifyMaterial(r, g, b, isRobotBody);
        var color = new Quantity_Color(
            Math.Clamp((r / 255.0) * spec.AlbedoScale, 0.0, 0.94),
            Math.Clamp((g / 255.0) * spec.AlbedoScale, 0.0, 0.94),
            Math.Clamp((b / 255.0) * spec.AlbedoScale, 0.0, 0.94),
            Quantity_TypeOfColor.sRGB);

        var material = CreateBasePbrMaterial();
        var pbr = material.PBRMaterial();
        pbr.SetMetallic(spec.Metallic);
        pbr.SetRoughness(spec.Roughness);
        pbr.SetIOR(spec.Ior);
        material.SetPBRMaterial(pbr);
        return (material, color, spec.SurfaceKind);
    }

    /// <summary>
    /// 基于缓存的程序化 HDR 浮点字节构建独立立方体环境贴图实例，供当前 OpenGL 视图烘焙 IBL。
    /// 每次按视图新建包装实例可避免跨窗口或上下文重建时复用失效的底层纹理句柄。
    /// </summary>
    internal static Graphic3d_CubeMapPacked CreateStudioCubeMap()
    {
        var bytes = StudioCubeMapBytes.Value;
        const ulong width = CubeFaceSize * 6;
        const ulong height = CubeFaceSize;

        using var wrapper = new Image_PixMap();
        wrapper.InitWrapper(Image_Format.RGBF, ref bytes[0], width, height);
        wrapper.SetTopDown(true);

        var owned = new Image_PixMap();
        owned.InitCopy(wrapper);
        return new Graphic3d_CubeMapPacked(owned);
    }

    /// <summary>计算程序化工业棚拍 HDR 环境在世界方向 (x, y, up) 上的线性辐射度（360° 环绕均衡柔光穹顶）。</summary>
    internal static (double R, double G, double B) EvaluateStudioRadiance(double x, double y, double up)
    {
        double r, g, b;
        if (up >= 0)
        {
            // 360° 均衡明亮的工业厂房柔光天穹（消除旋转视角时某个方向突然变亮或变暗）。
            var t = Math.Pow(up, 0.65);
            var sideBias = Math.Clamp(0.5 + 0.06 * (x * 0.75 - y * 0.65), 0.44, 0.56);
            var biasScale = 0.94 + 0.12 * sideBias;
            r = (0.37 + 0.34 * t) * biasScale;
            g = (0.39 + 0.35 * t) * biasScale;
            b = (0.43 + 0.38 * t) * (0.97 + 0.06 * (1.0 - sideBias));
        }
        else
        {
            // 压暗下半球地面反射以保持底面与凹槽自然层次，同时保留足够环境回弹不发死黑。
            var t = Math.Pow(-up, 0.50);
            r = 0.08 - 0.045 * t;
            g = 0.085 - 0.048 * t;
            b = 0.095 - 0.052 * t;
        }

        // 四象限高度均衡的顶部柔光灯箱：360° 任意观察角度反射亮度均匀过渡，杜绝特定方位角闪亮。
        var box1 = Softbox(x, y, up, 0.62, -0.36, 0.70, 0.50);
        r += box1 * 0.80;
        g += box1 * 0.79;
        b += box1 * 0.77;

        var box2 = Softbox(x, y, up, -0.62, 0.36, 0.70, 0.50);
        r += box2 * 0.76;
        g += box2 * 0.78;
        b += box2 * 0.82;

        var box3 = Softbox(x, y, up, 0.42, 0.58, 0.70, 0.48);
        r += box3 * 0.76;
        g += box3 * 0.77;
        b += box3 * 0.80;

        var box4 = Softbox(x, y, up, -0.42, -0.58, 0.70, 0.48);
        r += box4 * 0.78;
        g += box4 * 0.78;
        b += box4 * 0.80;

        var topBay = Softbox(x, y, up, 0.0, 0.0, 1.0, 0.44);
        r += topBay * 0.65;
        g += topBay * 0.67;
        b += topBay * 0.70;

        return (r, g, b);
    }

    /// <summary>将主阴影光的方位角与仰角（度）转换为世界空间光线照射方向（由光源指向原点）。</summary>
    internal static Dir ComputeKeyLightDirection(float azimuthDegrees, float elevationDegrees)
    {
        var az = azimuthDegrees * Math.PI / 180.0;
        var el = Math.Clamp(elevationDegrees, 10.0f, 85.0f) * Math.PI / 180.0;
        var cosEl = Math.Cos(el);
        return new Dir(
            cosEl * Math.Cos(az),
            cosEl * Math.Sin(az),
            -Math.Sin(el));
    }

    /// <summary>
    /// 构造写实机械档的六灯多组世界空间固定棚拍组合（全部不随相机转动）：
    /// 1 盏 IBL 环境反射系数 + 1 盏世界投影主光 + 4 盏覆盖四周与顶侧的世界固定补光/轮廓光。
    /// </summary>
    internal static Graphic3d_CLight[] CreateLights(RealisticRenderParameters? parameters = null)
    {
        var p = (parameters ?? _activeTuning).Clamp();

        var iblAmbient = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Ambient);
        iblAmbient.SetName(new TCollection_AsciiString(IblLightName));
        iblAmbient.SetColor(new Quantity_Color(1.0, 1.0, 1.0, Quantity_TypeOfColor.RGB));
        iblAmbient.SetIntensity(p.IblIntensity);

        var key = CreateDirectionalLight(
            KeyLightName,
            headlight: false,
            ComputeKeyLightDirection(p.KeyLightAzimuth, p.KeyLightElevation),
            1.0, 0.97, 0.92,
            intensity: p.KeyLightIntensity,
            castShadows: true,
            smoothAngle: 0.06f);

        // 全部辅助光严格固定在世界坐标系（headlight=false），旋转相机仅观察模型本身，不再跟随视角转动。
        var fill = CreateDirectionalLight(
            FillLightName,
            headlight: false,
            new Dir(0.74, -0.56, -0.37),
            0.76, 0.86, 1.0,
            intensity: p.FillLightIntensity);

        var rim = CreateDirectionalLight(
            RimLightName,
            headlight: false,
            new Dir(-0.64, -0.68, -0.36),
            0.94, 0.97, 1.0,
            intensity: p.RimLightIntensity);

        var frontAccent = CreateDirectionalLight(
            FrontAccentLightName,
            headlight: false,
            new Dir(0.58, 0.74, -0.34),
            1.0, 0.98, 0.94,
            intensity: p.FrontAccentIntensity);

        var crossBounce = CreateDirectionalLight(
            CrossBounceLightName,
            headlight: false,
            new Dir(-0.30, 0.72, -0.62),
            0.84, 0.90, 0.98,
            intensity: p.CrossBounceIntensity);

        return [iblAmbient, key, fill, rim, frontAccent, crossBounce];
    }

    /// <summary>原地刷新当前查看器中六组写实棚拍光源的强度与主光角度，实现零闪烁 60 FPS 滑块微调。</summary>
    internal static bool UpdateLights(V3d_Viewer viewer, RealisticRenderParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var p = parameters.Clamp();
        var updated = 0;

        for (viewer.InitDefinedLights(); viewer.MoreDefinedLights(); viewer.NextDefinedLights())
        {
            var light = viewer.DefinedLight();
            var name = light.Name().ToCString();
            switch (name)
            {
                case IblLightName:
                    light.SetIntensity(p.IblIntensity);
                    updated++;
                    break;
                case KeyLightName:
                    light.SetIntensity(p.KeyLightIntensity);
                    light.SetDirection(ComputeKeyLightDirection(p.KeyLightAzimuth, p.KeyLightElevation));
                    updated++;
                    break;
                case FillLightName:
                    light.SetIntensity(p.FillLightIntensity);
                    updated++;
                    break;
                case RimLightName:
                    light.SetIntensity(p.RimLightIntensity);
                    updated++;
                    break;
                case FrontAccentLightName:
                    light.SetIntensity(p.FrontAccentIntensity);
                    updated++;
                    break;
                case CrossBounceLightName:
                    light.SetIntensity(p.CrossBounceIntensity);
                    updated++;
                    break;
            }
        }

        return updated == LightCount;
    }

    /// <summary>实时推送材质微调参数（粗糙度、金属度、反射、清漆、深色提亮、颗粒、阴影底色与缝隙 AO）到全部写实着色器。</summary>
    internal static void ApplyShaderParameters(RealisticRenderParameters parameters)
    {
        var p = parameters.Clamp();
        _activeTuning = p;
        if (MaterialShaders.IsValueCreated)
        {
            foreach (var program in MaterialShaders.Value.Values)
            {
                PushShaderUniforms(program, p);
            }
        }

        if (ShadowCatcherShader.IsValueCreated)
        {
            ShadowCatcherShader.Value.PushVariableVec4(
                new TCollection_AsciiString("uShadowTune"),
                new Graphic3d_Vec4(p.ShadowFloor, p.CavityAoStrength, 0.0f, 0.0f));
        }
    }

    /// <summary>
    /// 同步焊接电弧局部暖光点光源位置与强度到全部写实材质着色器（紧致 360 mm 光滑截断半径，只照亮焊嘴与近处夹具，不扰动远端静物）。
    /// </summary>
    internal static void UpdateDynamicWeldArcLight(float x, float y, float z, float intensity, float r, float g, float b)
    {
        _activeWeldArc = (x, y, z, intensity, r, g, b);
        if (!MaterialShaders.IsValueCreated) return;

        var posInt = new Graphic3d_Vec4(x, y, z, intensity);
        var color = new Graphic3d_Vec3(r, g, b);
        var posName = new TCollection_AsciiString("uWeldArcPosInt");
        var colName = new TCollection_AsciiString("uWeldArcColor");

        foreach (var program in MaterialShaders.Value.Values)
        {
            program.PushVariableVec4(posName, posInt);
            program.PushVariableVec3(colName, color);
        }
    }

    /// <summary>
    /// 确保焊接电弧与立体焊道专用的非阴影、非即时（Immediate=false）Z-Layer 已注册在默认层之后。
    /// 该层启用深度测试以维持正确遮挡，但关闭深度预通道与光线追踪标记，避免飞行火星与焊道扰动阴影贴图。
    /// </summary>
    internal static int EnsureWeldEffectZLayer(V3d_Viewer viewer)
    {
        ArgumentNullException.ThrowIfNull(viewer);

        var existingLayers = new TColStd_SequenceOfInteger();
        viewer.GetAllZLayers(existingLayers);
        for (var i = existingLayers.Lower(); i <= existingLayers.Upper(); i++)
        {
            if (existingLayers.Value(i) == WeldEffectZLayer)
                return WeldEffectZLayer;
        }

        var settings = new Graphic3d_ZLayerSettings();
        settings.SetName(new TCollection_AsciiString("WELD_EFFECTS"));
        settings.SetImmediate(false);
        settings.SetEnableDepthTest(true);
        settings.SetEnableDepthWrite(true);
        settings.SetClearDepth(false);
        settings.SetRenderInDepthPrepass(false);
        settings.SetRaytracable(false);
        viewer.Driver().InsertLayerAfter(WeldEffectZLayer, settings, 0);
        return WeldEffectZLayer;
    }

    /// <summary>获取默认写实 PBR 着色器程序（向后兼容测试校验入口）。</summary>
    internal static Graphic3d_ShaderProgram GetFrostedPbrShaderProgram()
        => GetMaterialShaderProgram(MaterialSurfaceKind.BakedPaint);

    /// <summary>按表面微结构类别获取对应的写实机械 PBR 着色器程序。</summary>
    internal static Graphic3d_ShaderProgram GetMaterialShaderProgram(MaterialSurfaceKind kind)
        => MaterialShaders.Value[kind];

    /// <summary>获取写实档透明纯接影地面着色器（无底色块，仅在工装支脚与投影区叠加柔和接触影）。</summary>
    internal static Graphic3d_ShaderProgram GetShadowCatcherShaderProgram()
        => ShadowCatcherShader.Value;

    /// <summary>获取焊弧与激光护套的 Fresnel 边缘柔化发光着色器，消除半透明球体的硬几何边。</summary>
    internal static Graphic3d_ShaderProgram GetWeldArcHaloShaderProgram()
        => WeldArcHaloShader.Value;

    /// <summary>获取飞溅火星的白炽头部到金橙拖尾渐变自发光着色器。</summary>
    internal static Graphic3d_ShaderProgram GetWeldSparkShaderProgram()
        => WeldSparkShader.Value;

    /// <summary>构建默认 1×1 空回退纹理，保证未携带 3D 烘焙 AO 体素的旧版 .cad 也能安全绑定采样器。</summary>
    internal static Graphic3d_Texture2D CreateFallbackAoTexture()
    {
        var floats = new[] { 0.0f, 0.0f, 0.0f };
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);

        using var wrapper = new Image_PixMap();
        wrapper.InitWrapper(Image_Format.RGBF, ref bytes[0], 1, 1);
        wrapper.SetTopDown(true);

        var owned = new Image_PixMap();
        owned.InitCopy(wrapper);
        var texture = new Graphic3d_Texture2D(owned);
        texture.DisableModulate();
        var texParams = texture.GetParams();
        texParams.SetRepeat(false);
        texParams.SetLevelsRange(0, 0);
        texParams.SetFilter(Graphic3d_TypeOfTextureFilter.NEAREST);
        return texture;
    }

    static void PushShaderUniforms(Graphic3d_ShaderProgram program, RealisticRenderParameters p)
    {
        program.PushVariableVec4(
            new TCollection_AsciiString("uTuneMaterial"),
            new Graphic3d_Vec4(p.RoughnessOffset, p.MetallicBoost, p.SpecularReflectance, p.DarkPartLift));
        program.PushVariableVec4(
            new TCollection_AsciiString("uTuneCoat"),
            new Graphic3d_Vec4(p.ClearcoatStrength, p.ClearcoatRoughness, p.GrainStrength, p.ShadowFloor));
        program.PushVariableVec4(
            new TCollection_AsciiString("uTuneExtra"),
            new Graphic3d_Vec4(p.CavityAoStrength, 0.0f, 0.0f, 0.0f));
    }

    static Dictionary<MaterialSurfaceKind, Graphic3d_ShaderProgram> BuildMaterialShaderPrograms()
    {
        var map = new Dictionary<MaterialSurfaceKind, Graphic3d_ShaderProgram>(5);
        foreach (var kind in Enum.GetValues<MaterialSurfaceKind>())
        {
            map[kind] = BuildMaterialShaderProgram(kind);
        }
        return map;
    }

    // 共享的轻量高精度 PCSS 接触硬化软阴影 + 世界法向偏移 GLSL 函数块：
    // 6-tap 遮挡搜索 + 全亮/全暗双早退 + 10-tap 旋转 Vogel PCF，保持同等软边品质下将阴影纹理采样降载 60%+。
    const string SharedPcssShadowChunk = """
const vec2 kVogel6[6] = vec2[6](
  vec2( 0.2887,  0.0000),
  vec2(-0.3687,  0.3375),
  vec2( 0.0548, -0.6430),
  vec2( 0.5239,  0.5448),
  vec2(-0.8578, -0.1120),
  vec2( 0.6865, -0.6697)
);

const vec2 kVogel10[10] = vec2[10](
  vec2( 0.2236,  0.0000),
  vec2(-0.2856,  0.2614),
  vec2( 0.0425, -0.4981),
  vec2( 0.4058,  0.4220),
  vec2(-0.6644, -0.0867),
  vec2( 0.5317, -0.5188),
  vec2(-0.0649,  0.8032),
  vec2(-0.5591, -0.6617),
  vec2( 0.9207,  0.0578),
  vec2(-0.7110,  0.6875)
);

float ignNoise(vec2 fragCoord)
{
  return fract(52.9829189 * fract(dot(fragCoord, vec2(0.06711056, 0.00583715))));
}

// 计算 PCSS 接触硬化软阴影原始可见度（0 = 全影，1 = 全亮），
// 融合世界法向偏移（Normal Offset Bias）、接收面斜率偏置、全亮/全暗双早退与柔和明暗交界过渡。
float evalPcssVisibility(sampler2D shadowTex, int lightId, vec3 geomNormal, vec4 posLS, vec3 normalLS)
{
  vec3 proj = posLS.xyz / posLS.w;
#ifdef THE_ZERO_TO_ONE_DEPTH
  proj.xy = proj.xy * 0.5 + vec2(0.5);
#else
  proj = proj * 0.5 + vec3(0.5);
#endif
  vec3 dPdx = dFdx(proj);
  vec3 dPdy = dFdy(proj);

  vec3 lightDir = occLight_Position(lightId);
  float ndotl = dot(geomNormal, lightDir);
  if (ndotl <= 0.0) return 0.0;

  float texel = occShadowMapSizeBias.x;
  float sinTheta = sqrt(max(0.0, 1.0 - ndotl * ndotl));
  float tanTheta = min(sinTheta / max(ndotl, 0.14), 5.0);

  // 沿表面外法线方向做与光照掠射角成正比的阴影坐标偏移（适配 2048 贴图尺寸，保持物理世界偏移量不变）。
  float nLen = length(normalLS);
  if (nLen > 1e-6)
  {
    vec3 nStep = normalLS / nLen;
#ifdef THE_ZERO_TO_ONE_DEPTH
    nStep.xy *= 0.5;
#else
    nStep *= 0.5;
#endif
    float offsetTexels = 1.3 + 2.8 * sinTheta;
    proj.xy += nStep.xy * (offsetTexels * texel);
    proj.z  -= abs(nStep.z) * (offsetTexels * texel * 0.55);
  }

  float curDepth = proj.z;
  if (proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0 || curDepth > 1.0) return 1.0;

  float det = dPdx.x * dPdy.y - dPdx.y * dPdy.x;
  vec2 dzduv = vec2(0.0);
  bool hasPlaneSlope = abs(det) > 1e-12;
  if (hasPlaneSlope)
  {
    dzduv = vec2(
      dPdy.y * dPdx.z - dPdx.y * dPdy.z,
      -dPdy.x * dPdx.z + dPdx.x * dPdy.z) / det;
    dzduv = clamp(dzduv, vec2(-4.0), vec2(4.0));
  }

  float baseBias = hasPlaneSlope
    ? max(occShadowMapSizeBias.y * 0.70, texel * (1.5 + 1.6 * tanTheta))
    : max(occShadowMapSizeBias.y * 0.90, texel * (2.2 + 2.6 * tanTheta));

  // 确定性像素级 IGN 旋转角：打散环形条带且在静态相机下 100% 像素锁定无时间闪烁。
  float angle = ignNoise(gl_FragCoord.xy) * 6.2831853;
  float ca = cos(angle);
  float sa = sin(angle);
  mat2 rot = mat2(ca, -sa, sa, ca);

  // 1. 6-tap Vogel 遮挡物深度搜索（确定接触距离，并支持全亮与深本影双早退，大幅减少核显纹理采样）。
  float searchRadius = texel * 3.0;
  float blockerSum = 0.0;
  float blockerCount = 0.0;
  for (int i = 0; i < 6; ++i)
  {
    vec2 ofs = (rot * kVogel6[i]) * searchRadius;
    vec2 tapUv = proj.xy + ofs;
    float planeDelta = clamp(dot(dzduv, ofs), -0.0040, 0.0040);
    float d = occTexture2D(shadowTex, tapUv).r;
    if (d < curDepth + planeDelta - baseBias)
    {
      blockerSum += d;
      blockerCount += 1.0;
    }
  }

  if (blockerCount < 0.5) return 1.0;

  float avgBlocker = blockerSum / blockerCount;
  float receiverDist = max(curDepth - avgBlocker, 0.0);

  // 深本影区（全部 6 个搜索点均被较远遮挡物挡住）直接早退，跳过 10-tap PCF 节省核显带宽。
  if (blockerCount > 5.5 && receiverDist > 0.005)
  {
    return nLen > 1e-6 ? (1.0 - smoothstep(0.03, 0.22, ndotl)) : 0.0;
  }

  // 2. 按遮挡物到接收面的深度差自适应计算半影半径：贴合接缝锐利，远距机械臂投影柔和虚化。
  float penumbraTexels = clamp(0.85 + receiverDist * 34.0, 0.85, 2.8);
  float filterRadius = penumbraTexels * texel;

  // 3. 10-tap 旋转 Vogel Disk PCF 柔化采样 + 每 tap 接收面平面深度外推。
  float lit = 0.0;
  for (int i = 0; i < 10; ++i)
  {
    vec2 ofs = (rot * kVogel10[i]) * filterRadius;
    vec2 tapUv = proj.xy + ofs;
    float planeDelta = clamp(dot(dzduv, ofs), -0.0040, 0.0040);
    float d = occTexture2D(shadowTex, tapUv).r;
    lit += (curDepth + planeDelta - baseBias > d) ? 0.0 : 1.0;
  }
  float vis = lit * (1.0 / 10.0);
  // 在曲面明暗交界极限掠射带（ndotl < 0.22）做柔和过渡，彻底消除浅色光滑曲面的自阴影横点。
  if (nLen > 1e-6)
  {
    float terminatorFade = smoothstep(0.03, 0.22, ndotl);
    vis = mix(1.0, vis, terminatorFade);
  }
  return vis;
}
""";

    static Graphic3d_ShaderProgram BuildMaterialShaderProgram(MaterialSurfaceKind kind)
    {
        var shaderId = kind switch
        {
            MaterialSurfaceKind.BakedPaint => ShaderIdPrefix + "baked_paint",
            MaterialSurfaceKind.MachinedMetal => ShaderIdPrefix + "machined_metal",
            MaterialSurfaceKind.BrushedBrass => ShaderIdPrefix + "brushed_brass",
            MaterialSurfaceKind.AnodizedDark => ShaderIdPrefix + "anodized_dark",
            _ => ShaderIdPrefix + "powder_work",
        };

        const string vertexSource = """
uniform mat4 occShadowMapMatrices[THE_NB_SHADOWMAPS];

THE_SHADER_OUT vec4 PositionWorld;
THE_SHADER_OUT vec3 ViewDir;
THE_SHADER_OUT vec3 WorldNormal;
THE_SHADER_OUT vec3 LocalPos;
THE_SHADER_OUT vec3 LocalNormal;
THE_SHADER_OUT vec3 NormalLightSpace;
THE_SHADER_OUT vec4 PosLightSpace[THE_NB_SHADOWMAPS];

void main()
{
  PositionWorld = occModelWorldMatrix * occVertex;
  LocalPos = occVertex.xyz;
  LocalNormal = normalize(occNormal);
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);
  NormalLightSpace = (occShadowMapMatrices[0] * vec4(WorldNormal, 0.0)).xyz;

  if (occProjectionMatrix[3][3] == 1.0)
    ViewDir = (occWorldViewMatrixInverse * vec4(0.0, 0.0, 1.0, 0.0)).xyz;
  else
    ViewDir = normalize((occWorldViewMatrixInverse * vec4(0.0, 0.0, 0.0, 1.0)).xyz - PositionWorld.xyz);

  for (int i = 0; i < THE_NB_SHADOWMAPS; ++i)
    PosLightSpace[i] = occShadowMapMatrices[i] * PositionWorld;

  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";

        var kindConst = $"const int kSurfaceKind = {(int)kind};\n";
        var fragmentSource = $$"""
{{kindConst}}
uniform sampler2D occShadowMapSamplers[THE_NB_SHADOWMAPS];
uniform vec2      occShadowMapSizeBias;
uniform vec4      uTuneMaterial; // x=roughOffset, y=metallicBoost, z=specScale, w=darkPartLift
uniform vec4      uTuneCoat;     // x=clearcoatStrength, y=clearcoatRough, z=grainStrength, w=shadowFloor
uniform vec4      uTuneExtra;    // x=cavityAoStrength
uniform vec4      uWeldArcPosInt;
uniform vec3      uWeldArcColor;

THE_SHADER_IN vec4 PositionWorld;
THE_SHADER_IN vec3 ViewDir;
THE_SHADER_IN vec3 WorldNormal;
THE_SHADER_IN vec3 LocalPos;
THE_SHADER_IN vec3 LocalNormal;
THE_SHADER_IN vec3 NormalLightSpace;
THE_SHADER_IN vec4 PosLightSpace[THE_NB_SHADOWMAPS];

const mat3 kRot1 = mat3( 0.80,  0.60, 0.00, -0.48, 0.64, 0.60,  0.36, -0.48, 0.80);
const mat3 kRot2 = mat3( 0.64, -0.48, 0.60,  0.60, 0.80, 0.00, -0.48,  0.36, 0.80);

float hash31(vec3 p)
{
  p = fract(p * 0.1031);
  p += dot(p, p.yzx + 33.33);
  return fract((p.x + p.y) * p.z);
}

float valueNoise3D(vec3 x)
{
  vec3 i = floor(x);
  vec3 f = fract(x);
  vec3 u = f * f * (3.0 - 2.0 * f);
  return mix(
    mix(mix(hash31(i + vec3(0,0,0)), hash31(i + vec3(1,0,0)), u.x),
        mix(hash31(i + vec3(0,1,0)), hash31(i + vec3(1,1,0)), u.x), u.y),
    mix(mix(hash31(i + vec3(0,0,1)), hash31(i + vec3(1,0,1)), u.x),
        mix(hash31(i + vec3(0,1,1)), hash31(i + vec3(1,1,1)), u.x), u.y), u.z);
}

vec4 noise3DGrad(vec3 x)
{
  vec3 i = floor(x);
  vec3 f = fract(x);
  vec3 u  = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
  vec3 du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
  float a = hash31(i + vec3(0, 0, 0)), b = hash31(i + vec3(1, 0, 0));
  float c = hash31(i + vec3(0, 1, 0)), d = hash31(i + vec3(1, 1, 0));
  float e = hash31(i + vec3(0, 0, 1)), g = hash31(i + vec3(1, 0, 1));
  float h = hash31(i + vec3(0, 1, 1)), k = hash31(i + vec3(1, 1, 1));
  float k1 = b - a, k2 = c - a, k3 = e - a;
  float k4 = a - b - c + d, k5 = a - c - e + h, k6 = a - b - e + g;
  float k7 = -a + b + c - d + e - g - h + k;
  float val = a + k1*u.x + k2*u.y + k3*u.z + k4*u.x*u.y + k5*u.y*u.z + k6*u.z*u.x + k7*u.x*u.y*u.z;
  vec3 grad = du * vec3(k1 + k4*u.y + k6*u.z + k7*u.y*u.z,
                        k2 + k5*u.z + k4*u.x + k7*u.z*u.x,
                        k3 + k6*u.x + k5*u.y + k7*u.x*u.y);
  return vec4(val, grad);
}

float grainBandWeight(float cyclesPerPx, float lowFadeStart, float lowFadeEnd)
{
  return smoothstep(lowFadeStart, lowFadeEnd, cyclesPerPx) * (1.0 - smoothstep(0.32, 0.78, cyclesPerPx));
}

{{SharedPcssShadowChunk}}

// 采样构建期烘焙的 32³ 三通道局部体素 AO（256×129 RGBF 图集），仅对孔洞与装配夹缝做克制压暗。
vec3 sampleBakedAoVolume(vec3 localPos, vec3 localN)
{
  ivec2 texSz = textureSize(occSampler0, 0);
  if (texSz.x < 256 || texSz.y < 129) return vec3(1.0);

  vec3 aoMin = texelFetch(occSampler0, ivec2(0, 128), 0).rgb;
  vec3 aoInvSize = texelFetch(occSampler0, ivec2(1, 128), 0).rgb;
  vec3 aoStep = texelFetch(occSampler0, ivec2(2, 128), 0).rgb;
  if (aoInvSize.x <= 0.0 || aoInvSize.y <= 0.0 || aoInvSize.z <= 0.0) return vec3(1.0);

  // 沿法向向外偏移 1.15 体素，防止薄壁零件自遮蔽。
  vec3 pSample = localPos + localN * aoStep * 1.15;
  vec3 uvw = clamp((pSample - aoMin) * aoInvSize, vec3(0.015), vec3(0.985));

  float zf = clamp(uvw.z * 32.0 - 0.5, 0.0, 31.0);
  int z0 = int(floor(zf));
  int z1 = min(z0 + 1, 31);
  float fz = fract(zf);

  vec2 tileXY = clamp(uvw.xy * 32.0, vec2(0.5), vec2(31.5));
  vec2 invAtlas = vec2(1.0 / 256.0, 1.0 / 129.0);
  vec2 uv0 = (vec2(float(z0 & 7) * 32.0, float(z0 >> 3) * 32.0) + tileXY) * invAtlas;
  vec2 uv1 = (vec2(float(z1 & 7) * 32.0, float(z1 >> 3) * 32.0) + tileXY) * invAtlas;
  // 必须使用显式 textureLod(..., 0.0)：z0 切片索引在曲面横向跳变时会触发 32 像素 UV 跃迁，
  // 若走隐式导数采样会误选高阶 Mipmap（混入第 128 行包围盒大浮点）而在曲面每层 Z 切片处打出白色横线。
  vec3 ao0 = textureLod(occSampler0, uv0, 0.0).rgb;
  vec3 ao1 = textureLod(occSampler0, uv1, 0.0).rgb;
  return clamp(mix(ao0, ao1, fz), vec3(0.22), vec3(1.0));
}

// 各向同性超细 CNC 精密缎面微纹理（无横条纹/无方向条带，近景保持细腻均一的机加工金属光泽）。
void evalIsotropicSatinMetal(vec3 localPos, float pxMm, out float satinVal, out vec3 gradLocal)
{
  float fineFade = 1.0 - smoothstep(0.28, 0.78, pxMm * 3.4);
  if (fineFade <= 0.01)
  {
    satinVal = 0.0;
    gradLocal = vec3(0.0);
    return;
  }
  vec4 nA = noise3DGrad(localPos * 3.40 + vec3(17.3, 41.9, 9.1));
  vec4 nB = noise3DGrad((kRot1 * localPos) * 1.75 + vec3(7.1, 29.3, 53.7));
  satinVal = ((nA.x - 0.5) * 0.55 + (nB.x - 0.5) * 0.45) * fineFade;
  gradLocal = (nA.yzw * 0.42 + (transpose(kRot1) * nB.yzw) * 0.35) * fineFade;
}

vec3 pbrFresnel0(vec3 baseColor, float metallic, float ior)
{
  float f = (1.0 - ior) / (1.0 + ior);
  return mix(vec3(f * f), baseColor, metallic);
}

vec3 pbrFresnel(vec3 baseColor, float metallic, float ior, float cosVH)
{
  vec3 f0 = pbrFresnel0(baseColor, metallic, ior);
  float x = clamp(1.0 - cosVH, 0.0, 1.0);
  float x2 = x * x;
  return f0 + (vec3(1.0) - f0) * (x2 * x2 * x);
}

vec3 pbrFresnelRough(vec3 baseColor, float metallic, float rough, float ior, float cosV)
{
  vec3 f0 = pbrFresnel0(baseColor, metallic, ior);
  float x = clamp(1.0 - cosV, 0.0, 1.0);
  float x2 = x * x;
  return f0 + (max(vec3(1.0 - rough), f0) - f0) * (x2 * x2 * x);
}

float pbrDistribution(float cosH, float rough)
{
  float a = rough * rough;
  float r = a / max(cosH * cosH * (a * a - 1.0) + 1.0, 1e-6);
  return INV_PI * r * r;
}

float pbrGeometry(float cosV, float cosL, float rough)
{
  float k = rough + 1.0;
  k *= 0.125 * k;
  return (1.0 / (cosV * (1.0 - k) + k)) * (1.0 / (cosL * (1.0 - k) + k));
}

vec3 pbrDirect(
  vec3 V, vec3 L, vec3 N, vec3 coatN,
  vec4 baseColor, float metallic, float rough, float ior,
  float specScale, float clearcoat, float coatRough,
  vec3 lightCol, float lightInt)
{
  float cosL = max(dot(L, N), 0.0);
  if (cosL <= 0.0) return vec3(0.0);
  vec3 H = normalize(V + L);
  float cosV = max(dot(V, N), 0.0), cosH = max(dot(H, N), 0.0), cosVH = max(dot(V, H), 0.0);
  // 模拟宽面工业柔光灯箱：展宽直接光 GGX 高光瓣，彻底消除正交视角旋转到主光镜像角时平板突然闪亮再变暗的突变。
  float directRough = clamp(sqrt(rough * rough + 0.16), 0.42, 0.96);
  float directCoatRough = clamp(sqrt(coatRough * coatRough + 0.12), 0.36, 0.92);

  vec3 F = pbrFresnel(baseColor.rgb, metallic, ior, cosVH);
  vec3 spec = pbrDistribution(cosH, directRough) * pbrGeometry(cosV, cosL, directRough) * F * (0.20 * specScale);
  vec3 diff = (vec3(1.0) - F) * (1.0 - metallic) * INV_PI * baseColor.rgb * baseColor.a;

  vec3 coatSpec = vec3(0.0);
  float coatAtten = 1.0;
  if (clearcoat > 0.005)
  {
    float cosLC = max(dot(L, coatN), 0.0);
    float cosVC = max(dot(V, coatN), 0.0);
    float cosHC = max(dot(H, coatN), 0.0);
    float x = clamp(1.0 - cosVH, 0.0, 1.0);
    float x2 = x * x;
    float fc = 0.04 + 0.96 * (x2 * x2 * x);
    float coatVal = pbrDistribution(cosHC, directCoatRough) * pbrGeometry(cosVC, cosLC, directCoatRough) * fc * (0.18 * clearcoat * specScale);
    coatSpec = vec3(coatVal) * cosLC;
    coatAtten = 1.0 - clearcoat * fc * 0.65;
  }

  // 柔和肩部压缩单盏直光镜面尖峰，杜绝正交相机下大面积水平工装台在镜像角突然闪亮或过曝死白。
  vec3 diffDirect = diff * coatAtten * cosL * lightCol * lightInt;
  vec3 specDirect = (spec * coatAtten * cosL + coatSpec) * lightCol * lightInt;
  float specPeak = max(specDirect.r, max(specDirect.g, specDirect.b));
  const float specShoulder = 0.18;
  if (specPeak > 1e-4)
  {
    specDirect *= (specShoulder / (specPeak + specShoulder));
  }

  return diffDirect + specDirect;
}

void main()
{
  if (occFragEarlyReturn()) return;

  bool isFront = gl_FrontFacing;
  vec3 geomN = normalize(WorldNormal);
  vec3 localN = normalize(LocalNormal);
  if (!isFront)
  {
    geomN = -geomN;
    localN = -localN;
  }
  vec3 V = normalize(ViewDir);

  vec4 baseColor = occPBRMaterial_Color(isFront);
  float rawMetallic = occPBRMaterial_Metallic(isFront);
  float normRough = occPBRMaterial_NormalizedRoughness(isFront);
  float ior = occPBRMaterial_IOR(isFront);
  vec3 emission = occPBRMaterial_Emission(isFront);

  float roughOffset = uTuneMaterial.x;
  float metallicBoost = uTuneMaterial.y;
  float specScale = max(uTuneMaterial.z, 0.05);
  float darkLift = clamp(uTuneMaterial.w, 0.0, 0.60);
  float clearcoatBase = clamp(uTuneCoat.x, 0.0, 1.0);
  float coatNormRough = clamp(uTuneCoat.y, 0.05, 0.45);
  float grainStrength = clamp(uTuneCoat.z, 0.0, 0.45);
  float shadowFloor = clamp(uTuneCoat.w, 0.05, 0.95);
  float cavityAoStrength = clamp(uTuneExtra.x, 0.0, 1.0);

  // 仅对金属与阳极氧化零件叠加金属度增益，确保白色/橙色机器人工业烤漆维持非金属漆面本色。
  float metalMask = smoothstep(0.05, 0.22, rawMetallic);
  float metallic = clamp(rawMetallic + metallicBoost * metalMask, 0.0, 0.95);

  // 深色零件（焊把黑壳、线缆、电机）柔和暗部提亮，防死黑且保留立体轮廓。
  float lum = dot(baseColor.rgb, vec3(0.2126, 0.7152, 0.0722));
  float darkMask = 1.0 - smoothstep(0.03, 0.22, lum);
  baseColor.rgb = clamp(baseColor.rgb + vec3(darkMask * darkLift * 0.14), vec3(0.0), vec3(1.0));

  float pxMm = max(length(fwidth(LocalPos)), 0.001);
  // 极轻宏观破面（±3%），打散大块纯色平面的塑料感而不显脏花。
  float macroMix = valueNoise3D(LocalPos * 0.0085 + vec3(5.3, 13.7, 2.9)) - 0.5;

  float hSum = 0.0;
  vec3 gradLocal = vec3(0.0);
  float activeEnergy = 0.0;
  float normalScale = grainStrength;
  float roughMod = 0.0;
  float albedoMod = 1.0;
  float clearcoat = clearcoatBase;

  if (kSurfaceKind == 0)
  {
    // 机器人烤漆外壳：极细光滑漆面，去掉粗砂纸颗粒感，保留细腻清漆通透度。
    float peelFade = 1.0 - smoothstep(0.32, 0.85, pxMm * 1.45);
    if (grainStrength > 0.002 && peelFade > 0.01)
    {
      vec4 nPeel = noise3DGrad(LocalPos * 1.25 + vec3(19.3, 47.1, 11.7));
      hSum = (nPeel.x - 0.5) * 0.35 * peelFade;
      gradLocal = nPeel.yzw * (0.45 * peelFade);
      activeEnergy = peelFade;
    }
    normalScale = grainStrength * 0.24;
    roughMod = macroMix * 0.035;
    albedoMod = 1.0 + macroMix * 0.025;
    clearcoat = max(clearcoatBase, 0.18);
  }
  else if (kSurfaceKind == 1 || kSurfaceKind == 2)
  {
    // 机加工钢板/导轨/黄铜定位块：各向同性细腻 CNC 缎面微质感（彻底去除立面横条纹）+ 极轻宏观光泽过渡。
    float satinVal;
    evalIsotropicSatinMetal(LocalPos, pxMm, satinVal, gradLocal);
    hSum = satinVal;
    activeEnergy = 1.0;
    normalScale = grainStrength * (kSurfaceKind == 2 ? 0.14 : 0.18);
    roughMod = satinVal * 0.03 + macroMix * 0.04;
    albedoMod = 1.0 + macroMix * 0.02;
    clearcoat = clearcoatBase * 0.14;
  }
  else
  {
    // 黑化阳极氧化焊把/铸件/粉末喷涂工装：细腻多频微喷砂。
    float w0 = 1.0 - smoothstep(0.32, 0.80, pxMm * 4.20);
    float w1 = grainBandWeight(pxMm * 2.10, 0.12, 0.24);
    float w2 = grainBandWeight(pxMm * 0.95, 0.14, 0.28);
    if (grainStrength > 0.002)
    {
      if (w0 > 0.01)
      {
        vec4 n0 = noise3DGrad(LocalPos * 4.20 + vec3(19.3, 47.1, 11.7));
        hSum += (n0.x - 0.5) * 0.65 * w0;
        gradLocal += n0.yzw * (0.55 * w0);
        activeEnergy += w0;
      }
      if (w1 > 0.01)
      {
        vec4 n1 = noise3DGrad((kRot1 * LocalPos) * 2.10 + vec3(3.7, 23.1, 61.9));
        hSum += (n1.x - 0.5) * 0.60 * w1;
        gradLocal += (transpose(kRot1) * n1.yzw) * (0.52 * w1);
        activeEnergy += w1;
      }
      if (w2 > 0.01)
      {
        vec4 n2 = noise3DGrad((kRot2 * LocalPos) * 0.95 + vec3(31.4, 7.9, 17.2));
        hSum += (n2.x - 0.5) * 0.45 * w2;
        gradLocal += (transpose(kRot2) * n2.yzw) * (0.38 * w2);
        activeEnergy += w2 * 0.75;
      }
    }
    normalScale = grainStrength * (kSurfaceKind == 3 ? 0.36 : 0.34);
    roughMod = macroMix * 0.05;
    albedoMod = 1.0 + macroMix * 0.035;
    clearcoat = clearcoatBase * (kSurfaceKind == 3 ? 0.20 : 0.45);
  }

  vec3 gradWorld = (occModelWorldMatrixInverseTranspose * vec4(gradLocal, 0.0)).xyz;
  vec3 tangentGrad = gradWorld - dot(gradWorld, geomN) * geomN;
  vec3 N = normalize(geomN + tangentGrad * normalScale);
  vec3 coatN = normalize(geomN + tangentGrad * (normalScale * 0.28));

  float grainRatio = grainStrength / 0.25;
  float filterLift = (1.0 - clamp(activeEnergy, 0.0, 1.0)) * 0.035 * grainRatio;
  float finalNormRough = clamp(normRough + roughOffset + roughMod + hSum * (0.11 * grainRatio) + filterLift, 0.20, 0.96);
  float rough = occRoughness(finalNormRough);
  float coatRough = occRoughness(max(coatNormRough, 0.12));
  baseColor.rgb = clamp(baseColor.rgb * albedoMod * (1.0 + hSum * (0.045 * grainRatio)), vec3(0.0), vec3(1.0));

  // 离线烘焙 32³ 缝隙/孔洞 AO：仅在开关大于 0 时执行采样，跳过无用纹理读取。
  float directAo = 1.0;
  float envAo = 1.0;
  if (cavityAoStrength > 0.005)
  {
    vec3 bakedAo = sampleBakedAoVolume(LocalPos, localN);
    float voxelAo = mix(bakedAo.r, bakedAo.g, 0.55);
    directAo = mix(1.0, voxelAo, cavityAoStrength * 0.45);
    envAo = mix(1.0, voxelAo * (0.85 + 0.15 * bakedAo.b), cavityAoStrength * 0.82);
  }

  vec3 normalLS = isFront ? NormalLightSpace : -NormalLightSpace;
  vec3 directLighting = vec3(0.0);
  for (int i = 0; i < occLightSourcesCount; ++i)
  {
    if (occLight_Type(i) == OccLightType_Direct)
    {
      vec3 L = occLight_Position(i);
      float shadow = (i == 0)
        ? mix(shadowFloor, 1.0, evalPcssVisibility(occShadowMapSamplers[0], i, geomN, PosLightSpace[0], normalLS))
        : 1.0;
      // 仅对主光（i==0）与环境 IBL 计算透明清漆高光，跳过 4 盏低强度补光上的微弱清漆分支以显著降低核显 ALU 开销。
      float lightCoat = (i == 0) ? clearcoat : 0.0;
      directLighting += pbrDirect(V, L, N, coatN, baseColor, metallic, rough, ior,
                                  specScale, lightCoat, coatRough,
                                  occLight_Specular(i), occLight_Intensity(i)) * shadow;
    }
  }
  directLighting *= directAo;

  // 焊接出光时的局部柔和暖光映照（紧致 360 mm 光滑截断半径，仅照亮焊嘴与近邻夹具，绝不扰动远端静物）。
  if (uWeldArcPosInt.w > 0.001)
  {
    vec3 toArc = uWeldArcPosInt.xyz - PositionWorld.xyz;
    float dist = length(toArc);
    const float arcRadius = 360.0;
    if (dist < arcRadius && dist > 1.0)
    {
      vec3 arcL = toArc / dist;
      float ratio = dist / arcRadius;
      float r4 = ratio * ratio * ratio * ratio;
      float win = clamp(1.0 - r4, 0.0, 1.0);
      float atten = (win * win) / (1.0 + (dist * 0.011) * (dist * 0.011));
      directLighting += pbrDirect(V, arcL, N, coatN, baseColor, metallic, rough, ior,
                                  specScale, 0.0, coatRough,
                                  uWeldArcColor, uWeldArcPosInt.w * atten);
    }
  }

  float cosVN = abs(dot(V, N));
  vec3 specIBL = pbrFresnel0(baseColor.rgb, metallic, ior);
  vec2 lut = occTexture2D(occEnvLUT, vec2(cosVN, finalNormRough)).xy;
  specIBL = (specIBL * lut.x + vec3(lut.y)) * specScale;
  specIBL *= occTextureCubeLod(occSpecIBLMap, -reflect(V, N), finalNormRough * float(occNbSpecIBLLevels - 1)).rgb;

  if (clearcoat > 0.005 || darkMask * darkLift > 0.005)
  {
    float cosVC = abs(dot(V, coatN));
    float fRim = pow(clamp(1.0 - cosVC, 0.0, 1.0), 4.0);
    float coatFresnel = 0.04 + 0.96 * fRim * (1.0 - cosVC);
    vec3 coatEnv = occTextureCubeLod(occSpecIBLMap, -reflect(V, coatN), coatNormRough * float(occNbSpecIBLLevels - 1)).rgb;
    specIBL += coatEnv * (coatFresnel * clearcoat * 0.55 + fRim * darkMask * darkLift * 0.26) * specScale;
  }

  specIBL = specIBL / (vec3(1.0) + specIBL * 0.85);

  vec3 refractCoeff = (vec3(1.0) - pbrFresnelRough(baseColor.rgb, metallic, finalNormRough, ior, cosVN)) * (1.0 - metallic);
  vec3 diffIBL = refractCoeff * baseColor.rgb * baseColor.a * occDiffIBLMap(N).rgb;

  vec3 color = directLighting + occLightAmbient.rgb * (diffIBL + specIBL) * envAo + emission;
  occSetFragColor(vec4(color, mix(1.0, baseColor.a, refractCoeff.x)));
}
""";

        var program = new Graphic3d_ShaderProgram();
        program.SetId(new TCollection_AsciiString(shaderId));
        program.SetHeader(new TCollection_AsciiString("#version 150"));
        program.SetPBR(true);
        program.SetNbLightsMax(8);
        program.SetNbShadowMaps(1);
        program.SetDefaultSampler(true);
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_VERTEX,
            new TCollection_AsciiString(vertexSource)));
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_FRAGMENT,
            new TCollection_AsciiString(fragmentSource)));
        PushShaderUniforms(program, _activeTuning);
        program.PushVariableVec4(
            new TCollection_AsciiString("uWeldArcPosInt"),
            new Graphic3d_Vec4(_activeWeldArc.X, _activeWeldArc.Y, _activeWeldArc.Z, _activeWeldArc.Intensity));
        program.PushVariableVec3(
            new TCollection_AsciiString("uWeldArcColor"),
            new Graphic3d_Vec3(_activeWeldArc.R, _activeWeldArc.G, _activeWeldArc.B));
        return program;
    }

    static Graphic3d_ShaderProgram BuildShadowCatcherShaderProgram()
    {
        const string vertexSource = """
uniform mat4 occShadowMapMatrices[THE_NB_SHADOWMAPS];

THE_SHADER_OUT vec4 PositionWorld;
THE_SHADER_OUT vec4 PosLightSpace[THE_NB_SHADOWMAPS];

void main()
{
  PositionWorld = occModelWorldMatrix * occVertex;
  for (int i = 0; i < THE_NB_SHADOWMAPS; ++i)
    PosLightSpace[i] = occShadowMapMatrices[i] * PositionWorld;
  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";

        var fragmentSource = """
uniform sampler2D occShadowMapSamplers[THE_NB_SHADOWMAPS];
uniform vec2      occShadowMapSizeBias;
uniform vec4      uCatcherRect; // xy=minXY, zw=maxXY
uniform vec4      uAnchorRect;  // xy=anchorMinXY, zw=anchorMaxXY
uniform vec4      uShadowTune;  // x=shadowFloor, y=cavityAoStrength

THE_SHADER_IN vec4 PositionWorld;
THE_SHADER_IN vec4 PosLightSpace[THE_NB_SHADOWMAPS];

const vec2 kCatcherVogel8[8] = vec2[8](
  vec2( 0.2500,  0.0000),
  vec2(-0.3193,  0.2923),
  vec2( 0.0475, -0.5569),
  vec2( 0.4537,  0.4718),
  vec2(-0.7429, -0.0970),
  vec2( 0.5945, -0.5800),
  vec2(-0.0725,  0.8980),
  vec2(-0.6251, -0.7398)
);

float catcherIgn(vec2 fragCoord)
{
  return fract(52.9829189 * fract(dot(fragCoord, vec2(0.06711056, 0.00583715))));
}

// 水平接影地面专用轻量 8-tap 旋转 Vogel 软影（无 discard 保留硬件 Early-Z 深度剔除）。
float evalCatcherSoftShadow(sampler2D shadowTex, vec4 posLS)
{
  vec3 proj = posLS.xyz / posLS.w;
#ifdef THE_ZERO_TO_ONE_DEPTH
  proj.xy = proj.xy * 0.5 + vec2(0.5);
#else
  proj = proj * 0.5 + vec3(0.5);
#endif
  if (proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0 || proj.z > 1.0) return 1.0;

  float texel = occShadowMapSizeBias.x;
  float bias = max(occShadowMapSizeBias.y * 0.65, texel * 1.8);
  float angle = catcherIgn(gl_FragCoord.xy) * 6.2831853;
  float ca = cos(angle);
  float sa = sin(angle);
  mat2 rot = mat2(ca, -sa, sa, ca);

  float radius = texel * 2.1;
  float lit = 0.0;
  for (int i = 0; i < 8; ++i)
  {
    vec2 tapUv = proj.xy + (rot * kCatcherVogel8[i]) * radius;
    float d = occTexture2D(shadowTex, tapUv).r;
    lit += (proj.z - bias > d) ? 0.0 : 1.0;
  }
  return lit * 0.125;
}

void main()
{
  if (occFragEarlyReturn()) return;

  vec2 xy = PositionWorld.xy;
  vec2 dMin = xy - uCatcherRect.xy;
  vec2 dMax = uCatcherRect.zw - xy;
  float distEdge = min(min(dMin.x, dMax.x), min(dMin.y, dMax.y));
  // 边缘 360 mm 柔和淡出为完全透明；在 OIT 通道下输出 vec4(0.0) 等价完全透明且保留 Early-Z 剔除。
  float edgeFade = smoothstep(0.0, 360.0, distEdge);
  if (edgeFade <= 0.002)
  {
    occSetFragColor(vec4(0.0));
    return;
  }

  // 1. 轻量 8-tap 主光投射软阴影。
  float vis = evalCatcherSoftShadow(occShadowMapSamplers[0], PosLightSpace[0]);
  float shadowFloor = clamp(uShadowTune.x, 0.05, 0.95);
  float castShadow = (1.0 - vis) * mix(0.42, 0.16, shadowFloor);

  // 2. 工装与底座正下方的极柔和接触落影（增强落地厚重感，避免悬空）。
  vec2 anchorCenter = 0.5 * (uAnchorRect.xy + uAnchorRect.zw);
  vec2 anchorHalf = max(0.5 * (uAnchorRect.zw - uAnchorRect.xy), vec2(120.0));
  vec2 q = abs(xy - anchorCenter) - anchorHalf;
  float sdAnchor = length(max(q, vec2(0.0))) + min(max(q.x, q.y), 0.0);
  float contactShadow = (1.0 - smoothstep(-60.0, 260.0, sdAnchor)) * 0.15;

  float alpha = clamp(max(castShadow, contactShadow) + castShadow * contactShadow * 0.35, 0.0, 0.42) * edgeFade;
  if (alpha <= 0.003)
  {
    occSetFragColor(vec4(0.0));
    return;
  }

  // 与浅蓝灰 CAD 背景融为一体的冷青灰柔和棚拍落影。
  occSetFragColor(vec4(0.055, 0.080, 0.125, alpha));
}
""";

        var program = new Graphic3d_ShaderProgram();
        program.SetId(new TCollection_AsciiString("robot_sim_realistic_shadow_catcher"));
        program.SetHeader(new TCollection_AsciiString("#version 150"));
        program.SetPBR(false);
        program.SetNbLightsMax(8);
        program.SetNbShadowMaps(1);
        program.SetDefaultSampler(false);
        program.SetNbFragmentOutputs(2);
        program.SetOitOutput(Graphic3d_RenderTransparentMethod.BLEND_OIT);
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_VERTEX,
            new TCollection_AsciiString(vertexSource)));
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_FRAGMENT,
            new TCollection_AsciiString(fragmentSource)));
        program.PushVariableVec4(
            new TCollection_AsciiString("uShadowTune"),
            new Graphic3d_Vec4(_activeTuning.ShadowFloor, _activeTuning.CavityAoStrength, 0.0f, 0.0f));
        return program;
    }

    static Graphic3d_ShaderProgram BuildWeldArcHaloShaderProgram()
    {
        const string vertexSource = """
THE_SHADER_OUT vec3 ViewDir;
THE_SHADER_OUT vec3 WorldNormal;

void main()
{
  vec4 posWorld = occModelWorldMatrix * occVertex;
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);
  if (occProjectionMatrix[3][3] == 1.0)
    ViewDir = (occWorldViewMatrixInverse * vec4(0.0, 0.0, 1.0, 0.0)).xyz;
  else
    ViewDir = normalize((occWorldViewMatrixInverse * vec4(0.0, 0.0, 0.0, 1.0)).xyz - posWorld.xyz);
  gl_Position = occProjectionMatrix * occWorldViewMatrix * posWorld;
}
""";

        const string fragmentSource = """
THE_SHADER_IN vec3 ViewDir;
THE_SHADER_IN vec3 WorldNormal;

void main()
{
  if (occFragEarlyReturn()) return;
  float ndotv = abs(dot(normalize(WorldNormal), normalize(ViewDir)));
  // 中心炽亮、边缘随视角平滑衰减为 0，彻底消除电弧光晕球与激光护套的硬几何边缘。
  float softFalloff = pow(clamp(ndotv, 0.0, 1.0), 1.85);
  vec4 baseCol = occColor;
  vec3 hotCore = mix(baseCol.rgb, vec3(1.0, 0.98, 0.90), softFalloff * 0.55);
  float alpha = clamp(baseCol.a * softFalloff * 1.35, 0.0, 0.95);
  if (alpha < 0.01) discard;
  occSetFragColor(vec4(hotCore * (1.2 + 0.9 * softFalloff), alpha));
}
""";

        var program = new Graphic3d_ShaderProgram();
        program.SetId(new TCollection_AsciiString("robot_sim_realistic_weld_halo"));
        program.SetHeader(new TCollection_AsciiString("#version 150"));
        program.SetPBR(false);
        program.SetDefaultSampler(false);
        program.SetNbFragmentOutputs(2);
        program.SetOitOutput(Graphic3d_RenderTransparentMethod.BLEND_OIT);
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_VERTEX,
            new TCollection_AsciiString(vertexSource)));
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_FRAGMENT,
            new TCollection_AsciiString(fragmentSource)));
        return program;
    }

    static Graphic3d_ShaderProgram BuildWeldSparkShaderProgram()
    {
        const string vertexSource = """
THE_SHADER_OUT vec3 LocalPos;
THE_SHADER_OUT vec3 ViewDir;
THE_SHADER_OUT vec3 WorldNormal;

void main()
{
  LocalPos = occVertex.xyz;
  vec4 posWorld = occModelWorldMatrix * occVertex;
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);
  if (occProjectionMatrix[3][3] == 1.0)
    ViewDir = (occWorldViewMatrixInverse * vec4(0.0, 0.0, 1.0, 0.0)).xyz;
  else
    ViewDir = normalize((occWorldViewMatrixInverse * vec4(0.0, 0.0, 0.0, 1.0)).xyz - posWorld.xyz);
  gl_Position = occProjectionMatrix * occWorldViewMatrix * posWorld;
}
""";

        const string fragmentSource = """
THE_SHADER_IN vec3 LocalPos;
THE_SHADER_IN vec3 ViewDir;
THE_SHADER_IN vec3 WorldNormal;

void main()
{
  if (occFragEarlyReturn()) return;
  // 火星沿局部 -Z 拖尾：z=0 处为炽白光头，z<0 处平滑渐变至金橙火尾并自然收淡。
  float tailT = clamp(-LocalPos.z / 38.0, 0.0, 1.0);
  float headHot = pow(1.0 - tailT, 1.7);
  float ndotv = pow(clamp(abs(dot(normalize(WorldNormal), normalize(ViewDir))), 0.15, 1.0), 0.55);
  vec3 baseCol = occColor.rgb;
  vec3 sparkCol = mix(baseCol * vec3(1.15, 0.52, 0.14), vec3(1.0, 0.99, 0.90), headHot * 0.82);
  float glowBoost = 1.25 + 1.35 * headHot;
  float alpha = clamp((0.35 + 0.65 * (1.0 - tailT)) * ndotv, 0.0, 1.0);
  occSetFragColor(vec4(sparkCol * glowBoost, alpha));
}
""";

        var program = new Graphic3d_ShaderProgram();
        program.SetId(new TCollection_AsciiString("robot_sim_realistic_weld_spark"));
        program.SetHeader(new TCollection_AsciiString("#version 150"));
        program.SetPBR(false);
        program.SetDefaultSampler(false);
        program.SetNbFragmentOutputs(2);
        program.SetOitOutput(Graphic3d_RenderTransparentMethod.BLEND_OIT);
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_VERTEX,
            new TCollection_AsciiString(vertexSource)));
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(
            Graphic3d_TypeOfShaderObject.TOS_FRAGMENT,
            new TCollection_AsciiString(fragmentSource)));
        return program;
    }

    static Graphic3d_CLight CreateDirectionalLight(
        string name,
        bool headlight,
        Dir direction,
        double r,
        double g,
        double b,
        float intensity,
        bool castShadows = false,
        float smoothAngle = 0.0f)
    {
        var light = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Directional);
        light.SetName(new TCollection_AsciiString(name));
        light.SetHeadlight(headlight);
        light.SetDirection(direction);
        light.SetColor(new Quantity_Color(r, g, b, Quantity_TypeOfColor.RGB));
        light.SetIntensity(intensity);
        if (castShadows)
        {
            light.SetCastShadows(true);
            light.SetSmoothAngle(smoothAngle);
        }
        return light;
    }

    static byte[] BuildStudioCubeMapBytes()
    {
        const int width = CubeFaceSize * 6;
        const int height = CubeFaceSize;
        var floats = new float[width * height * 3];

        for (var face = 0; face < 6; face++)
        {
            for (var y = 0; y < CubeFaceSize; y++)
            {
                var v = ((y + 0.5) / CubeFaceSize) * 2.0 - 1.0;
                for (var x = 0; x < CubeFaceSize; x++)
                {
                    var u = ((x + 0.5) / CubeFaceSize) * 2.0 - 1.0;
                    var (dx, dy, dz) = face switch
                    {
                        0 => (1.0, -v, -u),
                        1 => (-1.0, -v, u),
                        2 => (u, 1.0, v),
                        3 => (u, -1.0, -v),
                        4 => (u, -v, 1.0),
                        _ => (-u, -v, -1.0),
                    };
                    var inv = 1.0 / Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    dx *= inv;
                    dy *= inv;
                    // OpenGL 立方体贴图默认 ZIsInverted 为 false，翻转 Z 分量以对齐世界 +Z 朝上坐标系。
                    dz = -dz * inv;

                    var (r, g, b) = EvaluateStudioRadiance(dx, dy, dz);
                    var index = (y * width + (face * CubeFaceSize + x)) * 3;
                    floats[index] = (float)r;
                    floats[index + 1] = (float)g;
                    floats[index + 2] = (float)b;
                }
            }
        }

        // Quantity_Color 对超过 1.0 的 HDR 分量会抛出异常，因此直接将线性浮点写入 RGBF 字节缓冲。
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    static double Softbox(double x, double y, double z, double lx, double ly, double lz, double radius)
    {
        var length = Math.Sqrt(lx * lx + ly * ly + lz * lz);
        var dot = (x * lx + y * ly + z * lz) / length;
        var edge = Math.Cos(radius * Math.PI * 0.5);
        var t = Math.Clamp((dot - (edge - 0.18)) / 0.36, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }
}
