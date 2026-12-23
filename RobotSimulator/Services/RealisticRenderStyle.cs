namespace RobotSimulator.Services;

/// <summary>写实机械（PBR 材质/阴影）档位的分材质微质感分类、360° 棚拍 HDRI、六灯世界固定光照、PCSS 软阴影、3D 体素 AO、透明接影地面与焊弧着色器管理。</summary>
internal static class RealisticRenderStyle
{
    /// <summary>方向阴影贴图分辨率。</summary>
    internal const int ShadowMapResolution = 2048;
    /// <summary>基础阴影深度偏移。</summary>
    internal const float ShadowMapBias = 0.0020f;
    /// <summary>默认 Filmic 曝光补偿。</summary>
    internal const float Exposure = 0.14f;
    /// <summary>默认 Filmic 白点。</summary>
    internal const float WhitePoint = 1.65f;
    /// <summary>IBL 立方体环境贴图 2 的幂次尺寸。</summary>
    internal const int PbrEnvPow2Size = 7;
    /// <summary>IBL 漫反射预积分采样数。</summary>
    internal const int PbrEnvBakingDiffNbSamples = 256;
    /// <summary>IBL 镜面预积分采样数。</summary>
    internal const int PbrEnvBakingSpecNbSamples = 128;
    /// <summary>非阴影焊接特效专用 Z-Layer 标识。</summary>
    internal const int WeldEffectZLayer = 100;
    /// <summary>写实棚拍灯光总数。</summary>
    internal const int LightCount = 6;
    /// <summary>IBL 环境系数灯名称。</summary>
    internal const string IblLightName = "realistic_ibl";
    /// <summary>世界投影主光名称。</summary>
    internal const string KeyLightName = "realistic_key";
    /// <summary>后左冷调补光名称。</summary>
    internal const string FillLightName = "realistic_fill";
    /// <summary>后右边缘轮廓光名称。</summary>
    internal const string RimLightName = "realistic_rim";
    /// <summary>前左柔和补光名称。</summary>
    internal const string FrontAccentLightName = "realistic_front_accent";
    /// <summary>前顶交叉辅光名称。</summary>
    internal const string CrossBounceLightName = "realistic_cross_bounce";
    /// <summary>分材质写实 PBR 着色器 ID 前缀。</summary>
    internal const string ShaderIdPrefix = "robot_sim_realistic_pbr_";
    /// <summary>兼容旧测试入口的默认磨砂烤漆着色器 ID。</summary>
    internal const string FrostedShaderId = ShaderIdPrefix + "baked_paint";
    const int CubeFaceSize = 128;

    static readonly Lazy<byte[]> StudioCubeMapBytes = new(BuildStudioCubeMapBytes);
    static readonly Lazy<Dictionary<MaterialSurfaceKind, Graphic3d_ShaderProgram>> MaterialShaders = new(() => Enum.GetValues<MaterialSurfaceKind>().ToDictionary(k => k, BuildMaterialShaderProgram));
    static readonly Lazy<Graphic3d_ShaderProgram> ShadowCatcherShader = new(BuildShadowCatcherShaderProgram);
    static readonly Lazy<Graphic3d_ShaderProgram> WeldArcHaloShader = new(BuildWeldArcHaloShaderProgram);
    static readonly Lazy<Graphic3d_ShaderProgram> WeldSparkShader = new(BuildWeldSparkShaderProgram);
    static readonly (double Lx, double Ly, double Lz, double Radius, double R, double G, double B)[] StudioSoftboxes =
    [
        (0.62, -0.36, 0.70, 0.50, 0.80, 0.79, 0.77), (-0.62, 0.36, 0.70, 0.50, 0.76, 0.78, 0.82),
        (0.42, 0.58, 0.70, 0.48, 0.76, 0.77, 0.80), (-0.42, -0.58, 0.70, 0.48, 0.78, 0.78, 0.80),
        (0.0, 0.0, 1.0, 0.44, 0.65, 0.67, 0.70),
    ];
    static RealisticRenderParameters _activeTuning = RealisticRenderParameters.Default;
    static (float X, float Y, float Z, float Intensity, float R, float G, float B) _activeWeldArc;

    /// <summary>写实档按物理微结构区分的表面材质类别。</summary>
    internal enum MaterialSurfaceKind
    {
        /// <summary>机器人工业烤漆（极细腻光滑漆面 + 柔和清漆高光带）。</summary>
        BakedPaint = 0,
        /// <summary>机加工钢板、铝型材与直线导轨（各向同性细腻缎面）。</summary>
        MachinedMetal = 1,
        /// <summary>拉丝黄铜定位块与铜合金夹爪。</summary>
        BrushedBrass = 2,
        /// <summary>深色铸件、伺服电机、黑化阳极氧化焊把与哑光护套。</summary>
        AnodizedDark = 3,
        /// <summary>工装粉末喷涂彩色或白色结构件。</summary>
        PowderCoatedWork = 4,
    }

    /// <summary>单个颜色组对应的物理渲染材质参数与表面微结构类别。</summary>
    internal readonly record struct PbrMaterialSpec(float Metallic, float Roughness, float Ior, double AlbedoScale, MaterialSurfaceKind SurfaceKind);

    /// <summary>返回所有画质档位共用的视口渐变背景顶部颜色。</summary>
    internal static Quantity_Color CreateCadBackgroundTop() => CadColors.Srgb(151, 165, 186);
    /// <summary>返回所有画质档位共用的视口渐变背景底部颜色。</summary>
    internal static Quantity_Color CreateCadBackgroundBottom() => CadColors.Srgb(213, 225, 243);
    /// <summary>判断给定着色器 ID 是否属于写实机械分材质 PBR 着色器族。</summary>
    internal static bool IsRealisticShaderId(string? shaderId) => !string.IsNullOrEmpty(shaderId) && shaderId.StartsWith(ShaderIdPrefix, StringComparison.Ordinal);

    /// <summary>按面色 sRGB 特征与所属部位推导机械物理材质参数与表面微结构类别。</summary>
    internal static PbrMaterialSpec ClassifyMaterial(byte rByte, byte gByte, byte bByte, bool isRobotBody)
    {
        double r = rByte / 255.0, g = gByte / 255.0, b = bByte / 255.0;
        double maxC = Math.Max(r, Math.Max(g, b)), minC = Math.Min(r, Math.Min(g, b));
        double sat = maxC < 1e-6 ? 0.0 : (maxC - minC) / maxC, lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        if (!isRobotBody && sat >= 0.45 && r > g && g > b && (g - b) / Math.Max(1e-6, r - b) is >= 0.45 and <= 0.85 && lum is >= 0.45 and <= 0.85)
            return new PbrMaterialSpec(0.52f, 0.54f, 1.48f, 0.96, MaterialSurfaceKind.BrushedBrass);
        if (sat > 0.24) return isRobotBody ? new PbrMaterialSpec(0.02f, 0.56f, 1.46f, 0.98, MaterialSurfaceKind.BakedPaint) : new PbrMaterialSpec(0.02f, 0.62f, 1.44f, 0.96, MaterialSurfaceKind.PowderCoatedWork);
        if (isRobotBody && lum >= 0.80) return new PbrMaterialSpec(0.02f, 0.60f, 1.46f, 0.94, MaterialSurfaceKind.BakedPaint);
        if (!isRobotBody && lum >= 0.90) return new PbrMaterialSpec(0.06f, 0.60f, 1.44f, 0.92, MaterialSurfaceKind.PowderCoatedWork);
        if (lum < 0.36) return isRobotBody ? new PbrMaterialSpec(0.20f, 0.62f, 1.46f, 0.96, MaterialSurfaceKind.AnodizedDark) : new PbrMaterialSpec(0.36f, 0.50f, 1.48f, 1.12, MaterialSurfaceKind.AnodizedDark);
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
    internal static (Graphic3d_MaterialAspect Material, Quantity_Color Color, MaterialSurfaceKind SurfaceKind) CreatePartGroupMaterial(byte r, byte g, byte b, bool isRobotBody)
    {
        var spec = ClassifyMaterial(r, g, b, isRobotBody);
        var color = new Quantity_Color(Math.Clamp((r / 255.0) * spec.AlbedoScale, 0.0, 0.94), Math.Clamp((g / 255.0) * spec.AlbedoScale, 0.0, 0.94), Math.Clamp((b / 255.0) * spec.AlbedoScale, 0.0, 0.94), Quantity_TypeOfColor.sRGB);
        var material = CreateBasePbrMaterial();
        var pbr = material.PBRMaterial();
        pbr.SetMetallic(spec.Metallic);
        pbr.SetRoughness(spec.Roughness);
        pbr.SetIOR(spec.Ior);
        material.SetPBRMaterial(pbr);
        return (material, color, spec.SurfaceKind);
    }

    /// <summary>将线性浮点 RGB 数组拷贝为独立的 OCCT RGBF 图像句柄。</summary>
    internal static Image_PixMap CreateRgbfPixMap(float[] floats, ulong width, ulong height, bool topDown)
    {
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return CreateRgbfPixMap(bytes, width, height, topDown);
    }

    /// <summary>将原始 RGBF 字节缓冲拷贝为独立的 OCCT 图像句柄。</summary>
    static Image_PixMap CreateRgbfPixMap(byte[] bytes, ulong width, ulong height, bool topDown)
    {
        using var wrapper = new Image_PixMap();
        wrapper.InitWrapper(Image_Format.RGBF, ref bytes[0], width, height);
        wrapper.SetTopDown(topDown);
        var owned = new Image_PixMap();
        owned.InitCopy(wrapper);
        return owned;
    }

    /// <summary>基于缓存的程序化 HDR 浮点字节构建独立立方体环境贴图实例，供当前 OpenGL 视图烘焙 IBL。</summary>
    internal static Graphic3d_CubeMapPacked CreateStudioCubeMap() =>
        new(CreateRgbfPixMap(StudioCubeMapBytes.Value, CubeFaceSize * 6, CubeFaceSize, topDown: true));

    /// <summary>计算程序化工业棚拍 HDR 环境在世界方向 (x, y, up) 上的线性辐射度（360° 环绕均衡柔光穹顶）。</summary>
    internal static (double R, double G, double B) EvaluateStudioRadiance(double x, double y, double up)
    {
        double r, g, b;
        if (up >= 0)
        {
            double t = Math.Pow(up, 0.65), sideBias = Math.Clamp(0.5 + 0.06 * (x * 0.75 - y * 0.65), 0.44, 0.56), scale = 0.94 + 0.12 * sideBias;
            r = (0.37 + 0.34 * t) * scale;
            g = (0.39 + 0.35 * t) * scale;
            b = (0.43 + 0.38 * t) * (0.97 + 0.06 * (1.0 - sideBias));
        }
        else
        {
            var t = Math.Pow(-up, 0.50);
            r = 0.08 - 0.045 * t;
            g = 0.085 - 0.048 * t;
            b = 0.095 - 0.052 * t;
        }
        foreach (var box in StudioSoftboxes)
        {
            var w = Softbox(x, y, up, box.Lx, box.Ly, box.Lz, box.Radius);
            r += w * box.R;
            g += w * box.G;
            b += w * box.B;
        }
        return (r, g, b);
    }

    /// <summary>将主阴影光的方位角与仰角（度）转换为世界空间光线照射方向（由光源指向原点）。</summary>
    internal static Dir ComputeKeyLightDirection(float azimuthDegrees, float elevationDegrees)
    {
        double az = azimuthDegrees * Math.PI / 180.0, el = Math.Clamp(elevationDegrees, 10.0f, 85.0f) * Math.PI / 180.0, cosEl = Math.Cos(el);
        return new Dir(cosEl * Math.Cos(az), cosEl * Math.Sin(az), -Math.Sin(el));
    }

    /// <summary>构造写实机械档的六灯世界空间固定棚拍组合（1 环境光 + 1 投影主光 + 4 世界固定补光/轮廓光）。</summary>
    internal static Graphic3d_CLight[] CreateLights(RealisticRenderParameters? parameters = null)
    {
        var p = (parameters ?? _activeTuning).Clamp();
        var ibl = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Ambient);
        ibl.SetName(new TCollection_AsciiString(IblLightName));
        ibl.SetColor(new Quantity_Color(1.0, 1.0, 1.0, Quantity_TypeOfColor.RGB));
        ibl.SetIntensity(p.IblIntensity);
        return
        [
            ibl,
            CreateDirectionalLight(KeyLightName, false, ComputeKeyLightDirection(p.KeyLightAzimuth, p.KeyLightElevation), 1.0, 0.97, 0.92, p.KeyLightIntensity, true, 0.06f),
            CreateDirectionalLight(FillLightName, false, new Dir(0.74, -0.56, -0.37), 0.76, 0.86, 1.0, p.FillLightIntensity),
            CreateDirectionalLight(RimLightName, false, new Dir(-0.64, -0.68, -0.36), 0.94, 0.97, 1.0, p.RimLightIntensity),
            CreateDirectionalLight(FrontAccentLightName, false, new Dir(0.58, 0.74, -0.34), 1.0, 0.98, 0.94, p.FrontAccentIntensity),
            CreateDirectionalLight(CrossBounceLightName, false, new Dir(-0.30, 0.72, -0.62), 0.84, 0.90, 0.98, p.CrossBounceIntensity),
        ];
    }

    /// <summary>原地刷新当前查看器中六组写实棚拍光源的强度与主光角度。</summary>
    internal static bool UpdateLights(V3d_Viewer viewer, RealisticRenderParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var p = parameters.Clamp();
        var updated = 0;
        for (viewer.InitDefinedLights(); viewer.MoreDefinedLights(); viewer.NextDefinedLights())
        {
            var light = viewer.DefinedLight();
            var name = light.Name().ToCString();
            var intensity = name switch
            {
                IblLightName => p.IblIntensity,
                KeyLightName => p.KeyLightIntensity,
                FillLightName => p.FillLightIntensity,
                RimLightName => p.RimLightIntensity,
                FrontAccentLightName => p.FrontAccentIntensity,
                CrossBounceLightName => p.CrossBounceIntensity,
                _ => (float?)null,
            };
            if (intensity is not { } value) continue;
            light.SetIntensity(value);
            if (name == KeyLightName) light.SetDirection(ComputeKeyLightDirection(p.KeyLightAzimuth, p.KeyLightElevation));
            updated++;
        }
        return updated == LightCount;
    }

    /// <summary>实时推送材质微调参数到全部写实着色器与透明接影地面着色器。</summary>
    internal static void ApplyShaderParameters(RealisticRenderParameters parameters)
    {
        var p = parameters.Clamp();
        _activeTuning = p;
        if (MaterialShaders.IsValueCreated)
            foreach (var program in MaterialShaders.Value.Values) PushShaderUniforms(program, p);
        if (ShadowCatcherShader.IsValueCreated)
            ShadowCatcherShader.Value.PushVariableVec4(new TCollection_AsciiString("uShadowTune"), new Graphic3d_Vec4(p.ShadowFloor, p.CavityAoStrength, 0.0f, 0.0f));
    }

    /// <summary>同步焊接电弧局部暖光点光源位置与强度到全部写实材质着色器。</summary>
    internal static void UpdateDynamicWeldArcLight(float x, float y, float z, float intensity, float r, float g, float b)
    {
        _activeWeldArc = (x, y, z, intensity, r, g, b);
        if (!MaterialShaders.IsValueCreated) return;
        Graphic3d_Vec4 posInt = new(x, y, z, intensity);
        Graphic3d_Vec3 color = new(r, g, b);
        TCollection_AsciiString posName = new("uWeldArcPosInt"), colName = new("uWeldArcColor");
        foreach (var program in MaterialShaders.Value.Values)
        {
            program.PushVariableVec4(posName, posInt);
            program.PushVariableVec3(colName, color);
        }
    }

    /// <summary>确保焊接电弧与立体焊道专用的非阴影、非即时 Z-Layer 已注册在默认层之后。</summary>
    internal static int EnsureWeldEffectZLayer(V3d_Viewer viewer)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var layers = new TColStd_SequenceOfInteger();
        viewer.GetAllZLayers(layers);
        for (var i = layers.Lower(); i <= layers.Upper(); i++)
            if (layers.Value(i) == WeldEffectZLayer) return WeldEffectZLayer;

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
    internal static Graphic3d_ShaderProgram GetFrostedPbrShaderProgram() => GetMaterialShaderProgram(MaterialSurfaceKind.BakedPaint);
    /// <summary>按表面微结构类别获取对应的写实机械 PBR 着色器程序。</summary>
    internal static Graphic3d_ShaderProgram GetMaterialShaderProgram(MaterialSurfaceKind kind) => MaterialShaders.Value[kind];
    /// <summary>获取写实档透明纯接影地面着色器。</summary>
    internal static Graphic3d_ShaderProgram GetShadowCatcherShaderProgram() => ShadowCatcherShader.Value;
    /// <summary>获取焊弧与激光护套的 Fresnel 边缘柔化发光着色器。</summary>
    internal static Graphic3d_ShaderProgram GetWeldArcHaloShaderProgram() => WeldArcHaloShader.Value;
    /// <summary>获取飞溅火星的白炽头部到金橙拖尾渐变自发光着色器。</summary>
    internal static Graphic3d_ShaderProgram GetWeldSparkShaderProgram() => WeldSparkShader.Value;

    /// <summary>从线性浮点 RGB 数据创建无重复、关闭调制的 AO 纹理。</summary>
    internal static Graphic3d_Texture2D CreateAoTexture(float[] floats, ulong width, ulong height, bool topDown, Graphic3d_TypeOfTextureFilter filter)
    {
        var texture = new Graphic3d_Texture2D(CreateRgbfPixMap(floats, width, height, topDown));
        texture.DisableModulate();
        var texParams = texture.GetParams();
        texParams.SetRepeat(false);
        texParams.SetLevelsRange(0, 0);
        texParams.SetFilter(filter);
        return texture;
    }

    /// <summary>构建默认 1×1 空回退纹理，保证未携带 3D 烘焙 AO 体素的旧版 .cad 也能安全绑定采样器。</summary>
    internal static Graphic3d_Texture2D CreateFallbackAoTexture() =>
        CreateAoTexture([0.0f, 0.0f, 0.0f], 1, 1, topDown: true, Graphic3d_TypeOfTextureFilter.NEAREST);

    /// <summary>将材质与阴影微调参数写入着色器 uniform 变量。</summary>
    static void PushShaderUniforms(Graphic3d_ShaderProgram program, RealisticRenderParameters p)
    {
        program.PushVariableVec4(new TCollection_AsciiString("uTuneMaterial"), new Graphic3d_Vec4(p.RoughnessOffset, p.MetallicBoost, p.SpecularReflectance, p.DarkPartLift));
        program.PushVariableVec4(new TCollection_AsciiString("uTuneCoat"), new Graphic3d_Vec4(p.ClearcoatStrength, p.ClearcoatRoughness, p.GrainStrength, p.ShadowFloor));
        program.PushVariableVec4(new TCollection_AsciiString("uTuneExtra"), new Graphic3d_Vec4(p.CavityAoStrength, 0.0f, 0.0f, 0.0f));
    }

    /// <summary>创建并编译挂载顶点与片元源码的 GLSL 150 着色器程序。</summary>
    static Graphic3d_ShaderProgram CreateShaderProgram(string id, string vertexSource, string fragmentSource, bool pbr, bool defaultSampler, int nbLightsMax = 0, int nbShadowMaps = 0, bool oit = false)
    {
        var program = new Graphic3d_ShaderProgram();
        program.SetId(new TCollection_AsciiString(id));
        program.SetHeader(new TCollection_AsciiString("#version 150"));
        program.SetPBR(pbr);
        program.SetDefaultSampler(defaultSampler);
        if (nbLightsMax > 0) program.SetNbLightsMax(nbLightsMax);
        if (nbShadowMaps > 0) program.SetNbShadowMaps(nbShadowMaps);
        if (oit)
        {
            program.SetNbFragmentOutputs(2);
            program.SetOitOutput(Graphic3d_RenderTransparentMethod.BLEND_OIT);
        }
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(Graphic3d_TypeOfShaderObject.TOS_VERTEX, new TCollection_AsciiString(vertexSource)));
        program.AttachShader(Graphic3d_ShaderObject.CreateFromSource(Graphic3d_TypeOfShaderObject.TOS_FRAGMENT, new TCollection_AsciiString(fragmentSource)));
        return program;
    }

    const string SharedIgnNoiseChunk = """
float ignNoise(vec2 fragCoord) { return fract(52.9829189 * fract(dot(fragCoord, vec2(0.06711056, 0.00583715)))); }
""";

    const string SharedViewDirVertChunk = """
  if (occProjectionMatrix[3][3] == 1.0)
    ViewDir = (occWorldViewMatrixInverse * vec4(0.0, 0.0, 1.0, 0.0)).xyz;
  else
    ViewDir = normalize((occWorldViewMatrixInverse * vec4(0.0, 0.0, 0.0, 1.0)).xyz - PositionWorld.xyz);
""";

    const string SharedPcssShadowChunk = """
const vec2 kVogel6[6] = vec2[6](
  vec2( 0.2887,  0.0000), vec2(-0.3687,  0.3375), vec2( 0.0548, -0.6430),
  vec2( 0.5239,  0.5448), vec2(-0.8578, -0.1120), vec2( 0.6865, -0.6697)
);
const vec2 kVogel10[10] = vec2[10](
  vec2( 0.2236,  0.0000), vec2(-0.2856,  0.2614), vec2( 0.0425, -0.4981), vec2( 0.4058,  0.4220), vec2(-0.6644, -0.0867),
  vec2( 0.5317, -0.5188), vec2(-0.0649,  0.8032), vec2(-0.5591, -0.6617), vec2( 0.9207,  0.0578), vec2(-0.7110,  0.6875)
);
float evalPcssVisibility(sampler2D shadowTex, int lightId, vec3 geomNormal, vec4 posLS, vec3 normalLS)
{
  vec3 proj = posLS.xyz / posLS.w;
#ifdef THE_ZERO_TO_ONE_DEPTH
  proj.xy = proj.xy * 0.5 + vec2(0.5);
#else
  proj = proj * 0.5 + vec3(0.5);
#endif
  vec3 dPdx = dFdx(proj), dPdy = dFdy(proj);
  vec3 lightDir = occLight_Position(lightId);
  float ndotl = dot(geomNormal, lightDir);
  if (ndotl <= 0.0) return 0.0;
  float texel = occShadowMapSizeBias.x;
  float sinTheta = sqrt(max(0.0, 1.0 - ndotl * ndotl));
  float tanTheta = min(sinTheta / max(ndotl, 0.14), 5.0);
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
    proj.z -= abs(nStep.z) * (offsetTexels * texel * 0.55);
  }
  float curDepth = proj.z;
  if (proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0 || curDepth > 1.0) return 1.0;
  float det = dPdx.x * dPdy.y - dPdx.y * dPdy.x;
  vec2 dzduv = vec2(0.0);
  bool hasPlaneSlope = abs(det) > 1e-12;
  if (hasPlaneSlope)
    dzduv = clamp(vec2(dPdy.y * dPdx.z - dPdx.y * dPdy.z, -dPdy.x * dPdx.z + dPdx.x * dPdy.z) / det, vec2(-4.0), vec2(4.0));
  float baseBias = hasPlaneSlope ? max(occShadowMapSizeBias.y * 0.70, texel * (1.5 + 1.6 * tanTheta)) : max(occShadowMapSizeBias.y * 0.90, texel * (2.2 + 2.6 * tanTheta));
  float angle = ignNoise(gl_FragCoord.xy) * 6.2831853, ca = cos(angle), sa = sin(angle);
  mat2 rot = mat2(ca, -sa, sa, ca);
  float searchRadius = texel * 3.0, blockerSum = 0.0, blockerCount = 0.0;
  for (int i = 0; i < 6; ++i)
  {
    vec2 ofs = (rot * kVogel6[i]) * searchRadius;
    float d = occTexture2D(shadowTex, proj.xy + ofs).r;
    if (d < curDepth + clamp(dot(dzduv, ofs), -0.0040, 0.0040) - baseBias) { blockerSum += d; blockerCount += 1.0; }
  }
  if (blockerCount < 0.5) return 1.0;
  float receiverDist = max(curDepth - blockerSum / blockerCount, 0.0);
  if (blockerCount > 5.5 && receiverDist > 0.005) return nLen > 1e-6 ? (1.0 - smoothstep(0.03, 0.22, ndotl)) : 0.0;
  float filterRadius = clamp(0.85 + receiverDist * 34.0, 0.85, 2.8) * texel, lit = 0.0;
  for (int i = 0; i < 10; ++i)
  {
    vec2 ofs = (rot * kVogel10[i]) * filterRadius;
    float d = occTexture2D(shadowTex, proj.xy + ofs).r;
    lit += (curDepth + clamp(dot(dzduv, ofs), -0.0040, 0.0040) - baseBias > d) ? 0.0 : 1.0;
  }
  float vis = lit * (1.0 / 10.0);
  return nLen > 1e-6 ? mix(1.0, vis, smoothstep(0.03, 0.22, ndotl)) : vis;
}
""";

    /// <summary>按表面微结构类别构建写实 PBR 着色器程序。</summary>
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
        const string vertexSource = $$"""
uniform mat4 occShadowMapMatrices[THE_NB_SHADOWMAPS];
THE_SHADER_OUT vec4 PositionWorld; THE_SHADER_OUT vec3 ViewDir; THE_SHADER_OUT vec3 WorldNormal;
THE_SHADER_OUT vec3 LocalPos; THE_SHADER_OUT vec3 LocalNormal; THE_SHADER_OUT vec3 NormalLightSpace;
THE_SHADER_OUT vec4 PosLightSpace[THE_NB_SHADOWMAPS];
void main()
{
  PositionWorld = occModelWorldMatrix * occVertex;
  LocalPos = occVertex.xyz;
  LocalNormal = normalize(occNormal);
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);
  NormalLightSpace = (occShadowMapMatrices[0] * vec4(WorldNormal, 0.0)).xyz;
{{SharedViewDirVertChunk}}
  for (int i = 0; i < THE_NB_SHADOWMAPS; ++i) PosLightSpace[i] = occShadowMapMatrices[i] * PositionWorld;
  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";
        var fragmentSource = $$"""
const int kSurfaceKind = {{(int)kind}};
uniform sampler2D occShadowMapSamplers[THE_NB_SHADOWMAPS];
uniform vec2 occShadowMapSizeBias;
uniform vec4 uTuneMaterial; uniform vec4 uTuneCoat; uniform vec4 uTuneExtra;
uniform vec4 uWeldArcPosInt; uniform vec3 uWeldArcColor;
THE_SHADER_IN vec4 PositionWorld; THE_SHADER_IN vec3 ViewDir; THE_SHADER_IN vec3 WorldNormal;
THE_SHADER_IN vec3 LocalPos; THE_SHADER_IN vec3 LocalNormal; THE_SHADER_IN vec3 NormalLightSpace;
THE_SHADER_IN vec4 PosLightSpace[THE_NB_SHADOWMAPS];
const mat3 kRot1 = mat3(0.80, 0.60, 0.00, -0.48, 0.64, 0.60, 0.36, -0.48, 0.80);
const mat3 kRot2 = mat3(0.64, -0.48, 0.60, 0.60, 0.80, 0.00, -0.48, 0.36, 0.80);
float hash31(vec3 p) { p = fract(p * 0.1031); p += dot(p, p.yzx + 33.33); return fract((p.x + p.y) * p.z); }
float valueNoise3D(vec3 x)
{
  vec3 i = floor(x), f = fract(x), u = f * f * (3.0 - 2.0 * f);
  return mix(
    mix(mix(hash31(i + vec3(0,0,0)), hash31(i + vec3(1,0,0)), u.x), mix(hash31(i + vec3(0,1,0)), hash31(i + vec3(1,1,0)), u.x), u.y),
    mix(mix(hash31(i + vec3(0,0,1)), hash31(i + vec3(1,0,1)), u.x), mix(hash31(i + vec3(0,1,1)), hash31(i + vec3(1,1,1)), u.x), u.y), u.z);
}
vec4 noise3DGrad(vec3 x)
{
  vec3 i = floor(x), f = fract(x);
  vec3 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0), du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
  float a = hash31(i + vec3(0,0,0)), b = hash31(i + vec3(1,0,0)), c = hash31(i + vec3(0,1,0)), d = hash31(i + vec3(1,1,0));
  float e = hash31(i + vec3(0,0,1)), g = hash31(i + vec3(1,0,1)), h = hash31(i + vec3(0,1,1)), k = hash31(i + vec3(1,1,1));
  float k1 = b - a, k2 = c - a, k3 = e - a, k4 = a - b - c + d, k5 = a - c - e + h, k6 = a - b - e + g, k7 = -a + b + c - d + e - g - h + k;
  return vec4(a + k1*u.x + k2*u.y + k3*u.z + k4*u.x*u.y + k5*u.y*u.z + k6*u.z*u.x + k7*u.x*u.y*u.z,
              du * vec3(k1 + k4*u.y + k6*u.z + k7*u.y*u.z, k2 + k5*u.z + k4*u.x + k7*u.z*u.x, k3 + k6*u.x + k5*u.y + k7*u.x*u.y));
}
float grainBandWeight(float cpp, float s, float e) { return smoothstep(s, e, cpp) * (1.0 - smoothstep(0.32, 0.78, cpp)); }
{{SharedIgnNoiseChunk}}
{{SharedPcssShadowChunk}}
vec3 sampleBakedAoVolume(vec3 localPos, vec3 localN)
{
  ivec2 texSz = textureSize(occSampler0, 0);
  if (texSz.x < 256 || texSz.y < 129) return vec3(1.0);
  vec3 aoMin = texelFetch(occSampler0, ivec2(0, 128), 0).rgb;
  vec3 aoInvSize = texelFetch(occSampler0, ivec2(1, 128), 0).rgb;
  vec3 aoStep = texelFetch(occSampler0, ivec2(2, 128), 0).rgb;
  if (aoInvSize.x <= 0.0 || aoInvSize.y <= 0.0 || aoInvSize.z <= 0.0) return vec3(1.0);
  vec3 uvw = clamp((localPos + localN * aoStep * 1.15 - aoMin) * aoInvSize, vec3(0.015), vec3(0.985));
  float zf = clamp(uvw.z * 32.0 - 0.5, 0.0, 31.0), fz = fract(zf);
  int z0 = int(floor(zf)), z1 = min(z0 + 1, 31);
  vec2 tileXY = clamp(uvw.xy * 32.0, vec2(0.5), vec2(31.5)), invAtlas = vec2(1.0 / 256.0, 1.0 / 129.0);
  vec2 uv0 = (vec2(float(z0 & 7) * 32.0, float(z0 >> 3) * 32.0) + tileXY) * invAtlas;
  vec2 uv1 = (vec2(float(z1 & 7) * 32.0, float(z1 >> 3) * 32.0) + tileXY) * invAtlas;
  // 显式 textureLod(..., 0.0) 防止 Z 切片索引跃迁误选高阶 mipmap 混入元数据行产生白线。
  return clamp(mix(textureLod(occSampler0, uv0, 0.0).rgb, textureLod(occSampler0, uv1, 0.0).rgb, fz), vec3(0.22), vec3(1.0));
}
void evalIsotropicSatinMetal(vec3 localPos, float pxMm, out float satinVal, out vec3 gradLocal)
{
  float fineFade = 1.0 - smoothstep(0.28, 0.78, pxMm * 3.4);
  if (fineFade <= 0.01) { satinVal = 0.0; gradLocal = vec3(0.0); return; }
  vec4 nA = noise3DGrad(localPos * 3.40 + vec3(17.3, 41.9, 9.1));
  vec4 nB = noise3DGrad((kRot1 * localPos) * 1.75 + vec3(7.1, 29.3, 53.7));
  satinVal = ((nA.x - 0.5) * 0.55 + (nB.x - 0.5) * 0.45) * fineFade;
  gradLocal = (nA.yzw * 0.42 + (transpose(kRot1) * nB.yzw) * 0.35) * fineFade;
}
vec3 pbrFresnel0(vec3 bc, float m, float ior) { float f = (1.0 - ior) / (1.0 + ior); return mix(vec3(f * f), bc, m); }
vec3 pbrFresnel(vec3 bc, float m, float ior, float c) { vec3 f0 = pbrFresnel0(bc, m, ior); float x = clamp(1.0 - c, 0.0, 1.0), x2 = x * x; return f0 + (vec3(1.0) - f0) * (x2 * x2 * x); }
vec3 pbrFresnelRough(vec3 bc, float m, float r, float ior, float c) { vec3 f0 = pbrFresnel0(bc, m, ior); float x = clamp(1.0 - c, 0.0, 1.0), x2 = x * x; return f0 + (max(vec3(1.0 - r), f0) - f0) * (x2 * x2 * x); }
float pbrDistribution(float cosH, float rough) { float a = rough * rough, r = a / max(cosH * cosH * (a * a - 1.0) + 1.0, 1e-6); return INV_PI * r * r; }
float pbrGeometry(float cosV, float cosL, float rough) { float k = rough + 1.0; k *= 0.125 * k; return (1.0 / (cosV * (1.0 - k) + k)) * (1.0 / (cosL * (1.0 - k) + k)); }
vec3 pbrDirect(vec3 V, vec3 L, vec3 N, vec3 coatN, vec4 baseColor, float metallic, float rough, float ior, float specScale, float clearcoat, float coatRough, vec3 lightCol, float lightInt)
{
  float cosL = max(dot(L, N), 0.0);
  if (cosL <= 0.0) return vec3(0.0);
  vec3 H = normalize(V + L);
  float cosV = max(dot(V, N), 0.0), cosH = max(dot(H, N), 0.0), cosVH = max(dot(V, H), 0.0);
  float directRough = clamp(sqrt(rough * rough + 0.16), 0.42, 0.96), directCoatRough = clamp(sqrt(coatRough * coatRough + 0.12), 0.36, 0.92);
  vec3 F = pbrFresnel(baseColor.rgb, metallic, ior, cosVH);
  vec3 spec = pbrDistribution(cosH, directRough) * pbrGeometry(cosV, cosL, directRough) * F * (0.20 * specScale);
  vec3 diff = (vec3(1.0) - F) * (1.0 - metallic) * INV_PI * baseColor.rgb * baseColor.a;
  vec3 coatSpec = vec3(0.0); float coatAtten = 1.0;
  if (clearcoat > 0.005)
  {
    float cosLC = max(dot(L, coatN), 0.0), cosVC = max(dot(V, coatN), 0.0), cosHC = max(dot(H, coatN), 0.0);
    float x = clamp(1.0 - cosVH, 0.0, 1.0), x2 = x * x, fc = 0.04 + 0.96 * (x2 * x2 * x);
    coatSpec = vec3(pbrDistribution(cosHC, directCoatRough) * pbrGeometry(cosVC, cosLC, directCoatRough) * fc * (0.18 * clearcoat * specScale)) * cosLC;
    coatAtten = 1.0 - clearcoat * fc * 0.65;
  }
  vec3 diffDirect = diff * coatAtten * cosL * lightCol * lightInt;
  vec3 specDirect = (spec * coatAtten * cosL + coatSpec) * lightCol * lightInt;
  float specPeak = max(specDirect.r, max(specDirect.g, specDirect.b));
  const float specShoulder = 0.18;
  if (specPeak > 1e-4) specDirect *= (specShoulder / (specPeak + specShoulder));
  return diffDirect + specDirect;
}
void main()
{
  if (occFragEarlyReturn()) return;
  bool isFront = gl_FrontFacing;
  vec3 geomN = normalize(WorldNormal), localN = normalize(LocalNormal), V = normalize(ViewDir);
  if (!isFront) { geomN = -geomN; localN = -localN; }
  vec4 baseColor = occPBRMaterial_Color(isFront);
  float rawMetallic = occPBRMaterial_Metallic(isFront), normRough = occPBRMaterial_NormalizedRoughness(isFront), ior = occPBRMaterial_IOR(isFront);
  vec3 emission = occPBRMaterial_Emission(isFront);
  float roughOffset = uTuneMaterial.x, metallicBoost = uTuneMaterial.y, specScale = max(uTuneMaterial.z, 0.05), darkLift = clamp(uTuneMaterial.w, 0.0, 0.60);
  float clearcoatBase = clamp(uTuneCoat.x, 0.0, 1.0), coatNormRough = clamp(uTuneCoat.y, 0.05, 0.45), grainStrength = clamp(uTuneCoat.z, 0.0, 0.45), shadowFloor = clamp(uTuneCoat.w, 0.05, 0.95);
  float cavityAoStrength = clamp(uTuneExtra.x, 0.0, 1.0);
  float metallic = clamp(rawMetallic + metallicBoost * smoothstep(0.05, 0.22, rawMetallic), 0.0, 0.95);
  float darkMask = 1.0 - smoothstep(0.03, 0.22, dot(baseColor.rgb, vec3(0.2126, 0.7152, 0.0722)));
  baseColor.rgb = clamp(baseColor.rgb + vec3(darkMask * darkLift * 0.14), vec3(0.0), vec3(1.0));
  float pxMm = max(length(fwidth(LocalPos)), 0.001), macroMix = valueNoise3D(LocalPos * 0.0085 + vec3(5.3, 13.7, 2.9)) - 0.5;
  float hSum = 0.0, activeEnergy = 0.0, normalScale = grainStrength, roughMod = 0.0, albedoMod = 1.0, clearcoat = clearcoatBase;
  vec3 gradLocal = vec3(0.0);
  if (kSurfaceKind == 0)
  {
    float peelFade = 1.0 - smoothstep(0.32, 0.85, pxMm * 1.45);
    if (grainStrength > 0.002 && peelFade > 0.01) { vec4 nP = noise3DGrad(LocalPos * 1.25 + vec3(19.3, 47.1, 11.7)); hSum = (nP.x - 0.5) * 0.35 * peelFade; gradLocal = nP.yzw * (0.45 * peelFade); activeEnergy = peelFade; }
    normalScale = grainStrength * 0.24; roughMod = macroMix * 0.035; albedoMod = 1.0 + macroMix * 0.025; clearcoat = max(clearcoatBase, 0.18);
  }
  else if (kSurfaceKind == 1 || kSurfaceKind == 2)
  {
    float satinVal; evalIsotropicSatinMetal(LocalPos, pxMm, satinVal, gradLocal);
    hSum = satinVal; activeEnergy = 1.0; normalScale = grainStrength * (kSurfaceKind == 2 ? 0.14 : 0.18);
    roughMod = satinVal * 0.03 + macroMix * 0.04; albedoMod = 1.0 + macroMix * 0.02; clearcoat = clearcoatBase * 0.14;
  }
  else
  {
    float w0 = 1.0 - smoothstep(0.32, 0.80, pxMm * 4.20), w1 = grainBandWeight(pxMm * 2.10, 0.12, 0.24), w2 = grainBandWeight(pxMm * 0.95, 0.14, 0.28);
    if (grainStrength > 0.002)
    {
      if (w0 > 0.01) { vec4 n0 = noise3DGrad(LocalPos * 4.20 + vec3(19.3, 47.1, 11.7)); hSum += (n0.x - 0.5) * 0.65 * w0; gradLocal += n0.yzw * (0.55 * w0); activeEnergy += w0; }
      if (w1 > 0.01) { vec4 n1 = noise3DGrad((kRot1 * LocalPos) * 2.10 + vec3(3.7, 23.1, 61.9)); hSum += (n1.x - 0.5) * 0.60 * w1; gradLocal += (transpose(kRot1) * n1.yzw) * (0.52 * w1); activeEnergy += w1; }
      if (w2 > 0.01) { vec4 n2 = noise3DGrad((kRot2 * LocalPos) * 0.95 + vec3(31.4, 7.9, 17.2)); hSum += (n2.x - 0.5) * 0.45 * w2; gradLocal += (transpose(kRot2) * n2.yzw) * (0.38 * w2); activeEnergy += w2 * 0.75; }
    }
    normalScale = grainStrength * (kSurfaceKind == 3 ? 0.36 : 0.34); roughMod = macroMix * 0.05; albedoMod = 1.0 + macroMix * 0.035; clearcoat = clearcoatBase * (kSurfaceKind == 3 ? 0.20 : 0.45);
  }
  vec3 gradWorld = (occModelWorldMatrixInverseTranspose * vec4(gradLocal, 0.0)).xyz;
  vec3 tangentGrad = gradWorld - dot(gradWorld, geomN) * geomN;
  vec3 N = normalize(geomN + tangentGrad * normalScale), coatN = normalize(geomN + tangentGrad * (normalScale * 0.28));
  float grainRatio = grainStrength / 0.25, filterLift = (1.0 - clamp(activeEnergy, 0.0, 1.0)) * 0.035 * grainRatio;
  float finalNormRough = clamp(normRough + roughOffset + roughMod + hSum * (0.11 * grainRatio) + filterLift, 0.20, 0.96);
  float rough = occRoughness(finalNormRough), coatRough = occRoughness(max(coatNormRough, 0.12));
  baseColor.rgb = clamp(baseColor.rgb * albedoMod * (1.0 + hSum * (0.045 * grainRatio)), vec3(0.0), vec3(1.0));
  float directAo = 1.0, envAo = 1.0;
  if (cavityAoStrength > 0.005)
  {
    vec3 bakedAo = sampleBakedAoVolume(LocalPos, localN);
    float voxelAo = mix(bakedAo.r, bakedAo.g, 0.55);
    directAo = mix(1.0, voxelAo, cavityAoStrength * 0.45);
    envAo = mix(1.0, voxelAo * (0.85 + 0.15 * bakedAo.b), cavityAoStrength * 0.82);
  }
  vec3 normalLS = isFront ? NormalLightSpace : -NormalLightSpace, directLighting = vec3(0.0);
  for (int i = 0; i < occLightSourcesCount; ++i)
  {
    if (occLight_Type(i) == OccLightType_Direct)
    {
      float shadow = (i == 0) ? mix(shadowFloor, 1.0, evalPcssVisibility(occShadowMapSamplers[0], i, geomN, PosLightSpace[0], normalLS)) : 1.0;
      directLighting += pbrDirect(V, occLight_Position(i), N, coatN, baseColor, metallic, rough, ior, specScale, (i == 0) ? clearcoat : 0.0, coatRough, occLight_Specular(i), occLight_Intensity(i)) * shadow;
    }
  }
  directLighting *= directAo;
  if (uWeldArcPosInt.w > 0.001)
  {
    vec3 toArc = uWeldArcPosInt.xyz - PositionWorld.xyz;
    float dist = length(toArc);
    const float arcRadius = 360.0;
    if (dist < arcRadius && dist > 1.0)
    {
      float ratio = dist / arcRadius, r4 = ratio * ratio * ratio * ratio, win = clamp(1.0 - r4, 0.0, 1.0);
      float atten = (win * win) / (1.0 + (dist * 0.011) * (dist * 0.011));
      directLighting += pbrDirect(V, toArc / dist, N, coatN, baseColor, metallic, rough, ior, specScale, 0.0, coatRough, uWeldArcColor, uWeldArcPosInt.w * atten);
    }
  }
  float cosVN = abs(dot(V, N));
  vec2 lut = occTexture2D(occEnvLUT, vec2(cosVN, finalNormRough)).xy;
  vec3 specIBL = (pbrFresnel0(baseColor.rgb, metallic, ior) * lut.x + vec3(lut.y)) * specScale * occTextureCubeLod(occSpecIBLMap, -reflect(V, N), finalNormRough * float(occNbSpecIBLLevels - 1)).rgb;
  if (clearcoat > 0.005 || darkMask * darkLift > 0.005)
  {
    float cosVC = abs(dot(V, coatN)), fRim = pow(clamp(1.0 - cosVC, 0.0, 1.0), 4.0);
    specIBL += occTextureCubeLod(occSpecIBLMap, -reflect(V, coatN), coatNormRough * float(occNbSpecIBLLevels - 1)).rgb * ((0.04 + 0.96 * fRim * (1.0 - cosVC)) * clearcoat * 0.55 + fRim * darkMask * darkLift * 0.26) * specScale;
  }
  specIBL = specIBL / (vec3(1.0) + specIBL * 0.85);
  vec3 refractCoeff = (vec3(1.0) - pbrFresnelRough(baseColor.rgb, metallic, finalNormRough, ior, cosVN)) * (1.0 - metallic);
  vec3 diffIBL = refractCoeff * baseColor.rgb * baseColor.a * occDiffIBLMap(N).rgb;
  occSetFragColor(vec4(directLighting + occLightAmbient.rgb * (diffIBL + specIBL) * envAo + emission, mix(1.0, baseColor.a, refractCoeff.x)));
}
""";
        var program = CreateShaderProgram(shaderId, vertexSource, fragmentSource, pbr: true, defaultSampler: true, nbLightsMax: 8, nbShadowMaps: 1);
        PushShaderUniforms(program, _activeTuning);
        program.PushVariableVec4(new TCollection_AsciiString("uWeldArcPosInt"), new Graphic3d_Vec4(_activeWeldArc.X, _activeWeldArc.Y, _activeWeldArc.Z, _activeWeldArc.Intensity));
        program.PushVariableVec3(new TCollection_AsciiString("uWeldArcColor"), new Graphic3d_Vec3(_activeWeldArc.R, _activeWeldArc.G, _activeWeldArc.B));
        return program;
    }

    /// <summary>构建透明纯接影地面着色器。</summary>
    static Graphic3d_ShaderProgram BuildShadowCatcherShaderProgram()
    {
        const string vertexSource = """
uniform mat4 occShadowMapMatrices[THE_NB_SHADOWMAPS];
THE_SHADER_OUT vec4 PositionWorld; THE_SHADER_OUT vec4 PosLightSpace[THE_NB_SHADOWMAPS];
void main()
{
  PositionWorld = occModelWorldMatrix * occVertex;
  for (int i = 0; i < THE_NB_SHADOWMAPS; ++i) PosLightSpace[i] = occShadowMapMatrices[i] * PositionWorld;
  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";
        const string fragmentSource = $$"""
uniform sampler2D occShadowMapSamplers[THE_NB_SHADOWMAPS];
uniform vec2 occShadowMapSizeBias;
uniform vec4 uCatcherRect; uniform vec4 uAnchorRect; uniform vec4 uShadowTune;
THE_SHADER_IN vec4 PositionWorld; THE_SHADER_IN vec4 PosLightSpace[THE_NB_SHADOWMAPS];
const vec2 kCatcherVogel8[8] = vec2[8](
  vec2( 0.2500,  0.0000), vec2(-0.3193,  0.2923), vec2( 0.0475, -0.5569), vec2( 0.4537,  0.4718),
  vec2(-0.7429, -0.0970), vec2( 0.5945, -0.5800), vec2(-0.0725,  0.8980), vec2(-0.6251, -0.7398)
);
{{SharedIgnNoiseChunk}}
float evalCatcherSoftShadow(sampler2D shadowTex, vec4 posLS)
{
  vec3 proj = posLS.xyz / posLS.w;
#ifdef THE_ZERO_TO_ONE_DEPTH
  proj.xy = proj.xy * 0.5 + vec2(0.5);
#else
  proj = proj * 0.5 + vec3(0.5);
#endif
  if (proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0 || proj.z > 1.0) return 1.0;
  float texel = occShadowMapSizeBias.x, bias = max(occShadowMapSizeBias.y * 0.65, texel * 1.8);
  float angle = ignNoise(gl_FragCoord.xy) * 6.2831853, ca = cos(angle), sa = sin(angle), radius = texel * 2.1, lit = 0.0;
  mat2 rot = mat2(ca, -sa, sa, ca);
  for (int i = 0; i < 8; ++i) lit += (proj.z - bias > occTexture2D(shadowTex, proj.xy + (rot * kCatcherVogel8[i]) * radius).r) ? 0.0 : 1.0;
  return lit * 0.125;
}
void main()
{
  if (occFragEarlyReturn()) return;
  vec2 xy = PositionWorld.xy, dMin = xy - uCatcherRect.xy, dMax = uCatcherRect.zw - xy;
  float edgeFade = smoothstep(0.0, 360.0, min(min(dMin.x, dMax.x), min(dMin.y, dMax.y)));
  if (edgeFade <= 0.002) { occSetFragColor(vec4(0.0)); return; }
  float vis = evalCatcherSoftShadow(occShadowMapSamplers[0], PosLightSpace[0]);
  float castShadow = (1.0 - vis) * mix(0.42, 0.16, clamp(uShadowTune.x, 0.05, 0.95));
  vec2 q = abs(xy - 0.5 * (uAnchorRect.xy + uAnchorRect.zw)) - max(0.5 * (uAnchorRect.zw - uAnchorRect.xy), vec2(120.0));
  float contactShadow = (1.0 - smoothstep(-60.0, 260.0, length(max(q, vec2(0.0))) + min(max(q.x, q.y), 0.0))) * 0.15;
  float alpha = clamp(max(castShadow, contactShadow) + castShadow * contactShadow * 0.35, 0.0, 0.42) * edgeFade;
  occSetFragColor(alpha <= 0.003 ? vec4(0.0) : vec4(0.055, 0.080, 0.125, alpha));
}
""";
        var program = CreateShaderProgram("robot_sim_realistic_shadow_catcher", vertexSource, fragmentSource, pbr: false, defaultSampler: false, nbLightsMax: 8, nbShadowMaps: 1, oit: true);
        program.PushVariableVec4(new TCollection_AsciiString("uShadowTune"), new Graphic3d_Vec4(_activeTuning.ShadowFloor, _activeTuning.CavityAoStrength, 0.0f, 0.0f));
        return program;
    }

    /// <summary>构建焊弧光晕 Fresnel 边缘柔化发光着色器。</summary>
    static Graphic3d_ShaderProgram BuildWeldArcHaloShaderProgram()
    {
        const string vertexSource = $$"""
THE_SHADER_OUT vec3 ViewDir; THE_SHADER_OUT vec3 WorldNormal;
void main()
{
  vec4 PositionWorld = occModelWorldMatrix * occVertex;
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);
{{SharedViewDirVertChunk}}
  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";
        const string fragmentSource = """
THE_SHADER_IN vec3 ViewDir; THE_SHADER_IN vec3 WorldNormal;
void main()
{
  if (occFragEarlyReturn()) return;
  float softFalloff = pow(clamp(abs(dot(normalize(WorldNormal), normalize(ViewDir))), 0.0, 1.0), 1.85);
  vec4 baseCol = occColor;
  float alpha = clamp(baseCol.a * softFalloff * 1.35, 0.0, 0.95);
  if (alpha < 0.01) discard;
  occSetFragColor(vec4(mix(baseCol.rgb, vec3(1.0, 0.98, 0.90), softFalloff * 0.55) * (1.2 + 0.9 * softFalloff), alpha));
}
""";
        return CreateShaderProgram("robot_sim_realistic_weld_halo", vertexSource, fragmentSource, pbr: false, defaultSampler: false, oit: true);
    }

    /// <summary>构建飞溅火星白炽光头至金橙拖尾渐变自发光着色器。</summary>
    static Graphic3d_ShaderProgram BuildWeldSparkShaderProgram()
    {
        const string vertexSource = $$"""
THE_SHADER_OUT vec3 LocalPos; THE_SHADER_OUT vec3 ViewDir; THE_SHADER_OUT vec3 WorldNormal;
void main()
{
  LocalPos = occVertex.xyz;
  vec4 PositionWorld = occModelWorldMatrix * occVertex;
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);
{{SharedViewDirVertChunk}}
  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";
        const string fragmentSource = """
THE_SHADER_IN vec3 LocalPos; THE_SHADER_IN vec3 ViewDir; THE_SHADER_IN vec3 WorldNormal;
void main()
{
  if (occFragEarlyReturn()) return;
  float tailT = clamp(-LocalPos.z / 38.0, 0.0, 1.0), headHot = pow(1.0 - tailT, 1.7);
  float ndotv = pow(clamp(abs(dot(normalize(WorldNormal), normalize(ViewDir))), 0.15, 1.0), 0.55);
  vec3 sparkCol = mix(occColor.rgb * vec3(1.15, 0.52, 0.14), vec3(1.0, 0.99, 0.90), headHot * 0.82);
  occSetFragColor(vec4(sparkCol * (1.25 + 1.35 * headHot), clamp((0.35 + 0.65 * (1.0 - tailT)) * ndotv, 0.0, 1.0)));
}
""";
        return CreateShaderProgram("robot_sim_realistic_weld_spark", vertexSource, fragmentSource, pbr: false, defaultSampler: false, oit: true);
    }

    /// <summary>构造带可选阴影和平滑角的方向光源。</summary>
    static Graphic3d_CLight CreateDirectionalLight(string name, bool headlight, Dir direction, double r, double g, double b, float intensity, bool castShadows = false, float smoothAngle = 0.0f)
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

    /// <summary>生成 360° 均衡棚拍 HDR 立方体贴图 RGBF 原始字节缓冲。</summary>
    static byte[] BuildStudioCubeMapBytes()
    {
        const int width = CubeFaceSize * 6;
        var floats = new float[width * CubeFaceSize * 3];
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
                        0 => (1.0, -v, -u), 1 => (-1.0, -v, u), 2 => (u, 1.0, v),
                        3 => (u, -1.0, -v), 4 => (u, -v, 1.0), _ => (-u, -v, -1.0),
                    };
                    var inv = 1.0 / Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    // OpenGL 立方体贴图默认 ZIsInverted=false，翻转 Z 分量以对齐世界 +Z 朝上坐标系。
                    var (r, g, b) = EvaluateStudioRadiance(dx * inv, dy * inv, -dz * inv);
                    var index = (y * width + face * CubeFaceSize + x) * 3;
                    floats[index] = (float)r;
                    floats[index + 1] = (float)g;
                    floats[index + 2] = (float)b;
                }
            }
        }
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    /// <summary>计算单个柔光灯箱方向在球面上的平滑余弦衰减权重。</summary>
    static double Softbox(double x, double y, double z, double lx, double ly, double lz, double radius)
    {
        var dot = (x * lx + y * ly + z * lz) / Math.Sqrt(lx * lx + ly * ly + lz * lz);
        var t = Math.Clamp((dot - (Math.Cos(radius * Math.PI * 0.5) - 0.18)) / 0.36, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }
}
