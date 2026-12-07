using System;
using Macad.Occt;

namespace RobotSimulator.Services;

/// <summary>
/// 写实机械（PBR 材质/阴影）档位的材质分类、程序化工业棚拍 HDR 环境贴图与物理灯光配置。
/// 集中隔离材质映射与环境光照参数，避免场景控制逻辑与着色细节耦合。
/// </summary>
internal static class RealisticRenderStyle
{
    internal const int ShadowMapResolution = 4096;
    internal const float ShadowMapBias = 0.0018f;
    internal const float Exposure = 0.21f;
    internal const float WhitePoint = 1.48f;
    internal const int PbrEnvPow2Size = 8;
    internal const int PbrEnvBakingDiffNbSamples = 512;
    internal const int PbrEnvBakingSpecNbSamples = 256;
    internal const int WeldEffectZLayer = 100;
    internal const string KeyLightName = "realistic_key";
    internal const string FrostedShaderId = "robot_sim_realistic_frosted_pbr";

    const int CubeFaceSize = 128;

    static readonly Lazy<byte[]> StudioCubeMapBytes = new(BuildStudioCubeMapBytes);
    static readonly Lazy<Graphic3d_ShaderProgram> FrostedPbrShader = new(BuildFrostedPbrShaderProgram);

    /// <summary>单个颜色组对应的物理渲染材质参数。</summary>
    internal readonly record struct PbrMaterialSpec(
        float Metallic,
        float Roughness,
        float Ior,
        double AlbedoScale);

    /// <summary>返回所有画质档位共用的视口渐变背景顶部颜色。</summary>
    internal static Quantity_Color CreateCadBackgroundTop() => CadColors.Srgb(151, 165, 186);

    /// <summary>返回所有画质档位共用的视口渐变背景底部颜色。</summary>
    internal static Quantity_Color CreateCadBackgroundBottom() => CadColors.Srgb(213, 225, 243);

    /// <summary>
    /// 按面色 sRGB 特征与所属部位推导机械物理材质参数（金属度、粗糙度、折射率与反照率上限倍率）。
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

        // 工装喷砂黄铜/铜合金夹爪与定位块。
        if (!isRobotBody
            && saturation >= 0.45
            && r > g
            && g > b
            && (g - b) / Math.Max(1e-6, r - b) is >= 0.45 and <= 0.85
            && luminance is >= 0.45 and <= 0.85)
        {
            return new PbrMaterialSpec(0.50f, 0.56f, 1.46f, 0.96);
        }

        // 高饱和磨砂工业烤漆与安全标识色件（KUKA 橙、FANUC 黄、ABB 红等）。
        if (saturation > 0.24)
        {
            return isRobotBody
                ? new PbrMaterialSpec(0.02f, 0.58f, 1.44f, 0.98)
                : new PbrMaterialSpec(0.02f, 0.64f, 1.42f, 0.96);
        }

        // 磨砂亮白/浅灰机器人烤漆外壳：在保持高光不溢出的同时保留亮白受光面与背光面跨度。
        if (isRobotBody && luminance >= 0.80)
        {
            return new PbrMaterialSpec(0.02f, 0.62f, 1.44f, 0.94);
        }

        // 工装与工具上的纯白结构件：磨砂粉末喷涂或哑光铝合金。
        if (!isRobotBody && luminance >= 0.90)
        {
            return new PbrMaterialSpec(0.06f, 0.62f, 1.44f, 0.92);
        }

        // 深炭灰/黑色磨砂铸件、伺服电机与喷砂阳极氧化激光头，压实暗部锚点对比。
        if (luminance < 0.36)
        {
            return isRobotBody
                ? new PbrMaterialSpec(0.15f, 0.68f, 1.44f, 0.85)
                : new PbrMaterialSpec(0.26f, 0.60f, 1.46f, 0.88);
        }

        // 其余中性及冷灰色部件：喷砂机加工钢、磨砂铝型材与直线导轨，保留清晰三面明暗分离。
        return new PbrMaterialSpec(0.26f, 0.58f, 1.46f, 0.94);
    }

    /// <summary>创建启用 PBR 物理着色模式的基础材质。</summary>
    internal static Graphic3d_MaterialAspect CreateBasePbrMaterial()
    {
        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        material.SetMaterialType(Graphic3d_TypeOfMaterial.MATERIAL_ASPECT);
        return material;
    }

    /// <summary>为单个颜色槽位生成匹配的 PBR 材质与钳位后的 sRGB 反照率颜色。</summary>
    internal static (Graphic3d_MaterialAspect Material, Quantity_Color Color) CreatePartGroupMaterial(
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
        return (material, color);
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

    /// <summary>计算程序化工业棚拍 HDR 环境在世界方向 (x, y, up) 上的线性辐射度。</summary>
    internal static (double R, double G, double B) EvaluateStudioRadiance(double x, double y, double up)
    {
        double r, g, b;
        if (up >= 0)
        {
            // 非对称侧向光环境渐变：受光侧暖亮、背光侧冷暗，增强机械多面立体层次。
            var t = Math.Pow(up, 0.85);
            var sideBias = Math.Clamp(0.5 + 0.35 * (x * 0.75 - y * 0.65), 0.15, 0.85);
            r = (0.07 + 0.24 * t) * (0.65 + 0.70 * sideBias);
            g = (0.09 + 0.27 * t) * (0.72 + 0.56 * sideBias);
            b = (0.13 + 0.33 * t) * (0.85 + 0.30 * sideBias);
        }
        else
        {
            // 压暗下半球地面反射以形成自然底面与凹槽遮蔽感。
            var t = Math.Pow(-up, 0.45);
            r = 0.06 - 0.04 * t;
            g = 0.07 - 0.045 * t;
            b = 0.09 - 0.055 * t;
        }

        // 暖白侧顶主天窗（与主光同向）+ 顶部工矿灯带 + 对侧克制冷补窗。
        var keySky = Softbox(x, y, up, 0.62, -0.36, 0.70, 0.36);
        r += keySky * 2.4;
        g += keySky * 2.32;
        b += keySky * 2.18;

        var topBay = Softbox(x, y, up, 0.10, -0.15, 0.98, 0.30);
        r += topBay * 1.45;
        g += topBay * 1.48;
        b += topBay * 1.54;

        var coolFill = Softbox(x, y, up, -0.78, 0.35, 0.52, 0.38);
        r += coolFill * 0.38;
        g += coolFill * 0.52;
        b += coolFill * 0.78;

        return (r, g, b);
    }

    /// <summary>
    /// 构造写实机械档的四灯组合：IBL 强度系数环境光 + 世界空间阴影主光 + 随相机冷补光与轮廓光。
    /// OCCT PBR 着色器将环境光颜色与强度乘以 IBL 漫反射/镜面贡献，缺少环境光会导致金属失去反射变黑。
    /// </summary>
    internal static Graphic3d_CLight[] CreateLights()
    {
        var iblAmbient = new Graphic3d_CLight(Graphic3d_TypeOfLightSource.Ambient);
        iblAmbient.SetName(new TCollection_AsciiString("realistic_ibl"));
        iblAmbient.SetColor(new Quantity_Color(1.0, 1.0, 1.0, Quantity_TypeOfColor.RGB));
        iblAmbient.SetIntensity(0.31f);

        var key = CreateDirectionalLight(
            KeyLightName,
            headlight: false,
            new Dir(-0.62, 0.36, -0.70),
            1.0, 0.97, 0.92,
            intensity: 4.6f,
            castShadows: true,
            smoothAngle: 0.06f);

        var fill = CreateDirectionalLight(
            "realistic_fill",
            headlight: true,
            new Dir(-0.82, 0.14, -0.55),
            0.70, 0.82, 1.0,
            intensity: 0.16f);

        var rim = CreateDirectionalLight(
            "realistic_rim",
            headlight: true,
            new Dir(0.55, 0.68, -0.48),
            0.94, 0.97, 1.0,
            intensity: 0.40f);

        return [iblAmbient, key, fill, rim];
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

    /// <summary>
    /// 获取写实机械档专用的 3D 物体空间细粒喷砂磨砂 + 5×5 双线性柔化阴影 PBR 着色器程序。
    /// 仅挂载在各颜色分组的 CustomAspects 上，切回经典 CAD 档时由 ClearCustomAspects 自动剥离。
    /// </summary>
    internal static Graphic3d_ShaderProgram GetFrostedPbrShaderProgram() => FrostedPbrShader.Value;

    static Graphic3d_ShaderProgram BuildFrostedPbrShaderProgram()
    {
        const string vertexSource = """
uniform mat4 occShadowMapMatrices[THE_NB_SHADOWMAPS];

THE_SHADER_OUT vec4 PositionWorld;
THE_SHADER_OUT vec3 ViewDir;
THE_SHADER_OUT vec3 WorldNormal;
THE_SHADER_OUT vec3 LocalPos;
THE_SHADER_OUT vec4 PosLightSpace[THE_NB_SHADOWMAPS];

void main()
{
  PositionWorld = occModelWorldMatrix * occVertex;
  LocalPos = occVertex.xyz;
  WorldNormal = normalize((occModelWorldMatrixInverseTranspose * vec4(occNormal, 0.0)).xyz);

  if (occProjectionMatrix[3][3] == 1.0)
    ViewDir = (occWorldViewMatrixInverse * vec4(0.0, 0.0, 1.0, 0.0)).xyz;
  else
    ViewDir = normalize((occWorldViewMatrixInverse * vec4(0.0, 0.0, 0.0, 1.0)).xyz - PositionWorld.xyz);

  for (int i = 0; i < THE_NB_SHADOWMAPS; ++i)
    PosLightSpace[i] = occShadowMapMatrices[i] * PositionWorld;

  gl_Position = occProjectionMatrix * occWorldViewMatrix * PositionWorld;
}
""";

        const string fragmentSource = """
uniform sampler2D occShadowMapSamplers[THE_NB_SHADOWMAPS];
uniform vec2      occShadowMapSizeBias;

THE_SHADER_IN vec4 PositionWorld;
THE_SHADER_IN vec3 ViewDir;
THE_SHADER_IN vec3 WorldNormal;
THE_SHADER_IN vec3 LocalPos;
THE_SHADER_IN vec4 PosLightSpace[THE_NB_SHADOWMAPS];

const mat3 kRot1 = mat3( 0.80,  0.60, 0.00, -0.48, 0.64, 0.60,  0.36, -0.48, 0.80);
const mat3 kRot2 = mat3( 0.64, -0.48, 0.60,  0.60, 0.80, 0.00, -0.48,  0.36, 0.80);

float hash31(vec3 p)
{
  p = fract(p * 0.1031);
  p += dot(p, p.yzx + 33.33);
  return fract((p.x + p.y) * p.z);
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

float evalSoftShadow(sampler2D shadowTex, int lightId, vec3 geomNormal)
{
  vec3 lightDir = occLight_Position(lightId);
  float ndotl = dot(geomNormal, lightDir);
  if (ndotl <= 0.0) return 0.0;
  vec4 posLS = PosLightSpace[0];
  vec3 proj = posLS.xyz / posLS.w;
#ifdef THE_ZERO_TO_ONE_DEPTH
  proj.xy = proj.xy * 0.5 + vec2(0.5);
#else
  proj = proj * 0.5 + vec3(0.5);
#endif
  float curDepth = proj.z;
  if (proj.x < 0.0 || proj.x > 1.0 || proj.y < 0.0 || proj.y > 1.0 || curDepth > 1.0) return 1.0;

  float texel = occShadowMapSizeBias.x;
  float bias = max(occShadowMapSizeBias.y * (1.0 - ndotl), occShadowMapSizeBias.y * 0.12);
  float cmpDepth = curDepth - bias;

  float stepUv = texel * 2.0;
  vec2 texPos = proj.xy / stepUv - vec2(0.5);
  vec2 baseCell = floor(texPos);
  vec2 f = texPos - baseCell;
  vec2 originUv = (baseCell - vec2(1.5)) * stepUv;

  float wx[5];
  wx[0] = (1.0 - f.x) * 0.65;
  wx[1] = 1.0 + (1.0 - f.x) * 0.35;
  wx[2] = 1.6;
  wx[3] = 1.0 + f.x * 0.35;
  wx[4] = f.x * 0.65;

  float wy[5];
  wy[0] = (1.0 - f.y) * 0.65;
  wy[1] = 1.0 + (1.0 - f.y) * 0.35;
  wy[2] = 1.6;
  wy[3] = 1.0 + f.y * 0.35;
  wy[4] = f.y * 0.65;

  float lit = 0.0;
  float wSum = 0.0;
  for (int y = 0; y < 5; ++y)
  {
    float rowLit = 0.0;
    float rowW = 0.0;
    float v = originUv.y + float(y) * stepUv;
    for (int x = 0; x < 5; ++x)
    {
      float d = occTexture2D(shadowTex, vec2(originUv.x + float(x) * stepUv, v)).r;
      rowLit += (cmpDepth > d ? 0.0 : 1.0) * wx[x];
      rowW += wx[x];
    }
    lit += rowLit * wy[y];
    wSum += rowW * wy[y];
  }
  float visibility = lit / wSum;
  return mix(0.38, 1.0, visibility);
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

vec3 pbrDirect(vec3 V, vec3 L, vec3 N, vec4 baseColor, float metallic, float rough, float ior, vec3 lightCol, float lightInt)
{
  float cosL = max(dot(L, N), 0.0);
  if (cosL <= 0.0) return vec3(0.0);
  vec3 H = normalize(V + L);
  float cosV = max(dot(V, N), 0.0), cosH = max(dot(H, N), 0.0), cosVH = max(dot(V, H), 0.0);
  vec3 F = pbrFresnel(baseColor.rgb, metallic, ior, cosVH);
  vec3 spec = pbrDistribution(cosH, rough) * pbrGeometry(cosV, cosL, rough) * F * 0.25;
  vec3 diff = (vec3(1.0) - F) * (1.0 - metallic) * INV_PI * baseColor.rgb * baseColor.a;
  return (diff + spec) * lightCol * lightInt * cosL;
}

void main()
{
  if (occFragEarlyReturn()) return;

  bool isFront = gl_FrontFacing;
  vec3 geomN = normalize(WorldNormal);
  if (!isFront) geomN = -geomN;
  vec3 V = normalize(ViewDir);

  vec4 baseColor = occPBRMaterial_Color(isFront);
  float metallic = occPBRMaterial_Metallic(isFront);
  float normRough = occPBRMaterial_NormalizedRoughness(isFront);
  float ior = occPBRMaterial_IOR(isFront);
  vec3 emission = occPBRMaterial_Emission(isFront);

  float pxMm = max(length(fwidth(LocalPos)), 0.001);
  float w0 = 1.0 - smoothstep(0.32, 0.80, pxMm * 2.80);
  float w1 = grainBandWeight(pxMm * 1.40, 0.12, 0.24);
  float w2 = grainBandWeight(pxMm * 0.65, 0.14, 0.28);

  float hSum = 0.0;
  vec3 gradLocal = vec3(0.0);
  float activeEnergy = 0.0;

  if (w0 > 0.01)
  {
    vec4 n0 = noise3DGrad(LocalPos * 2.80 + vec3(19.3, 47.1, 11.7));
    hSum += (n0.x - 0.5) * 0.85 * w0;
    gradLocal += n0.yzw * (0.95 * w0);
    activeEnergy += w0;
  }
  if (w1 > 0.01)
  {
    vec4 n1 = noise3DGrad((kRot1 * LocalPos) * 1.40 + vec3(3.7, 23.1, 61.9));
    hSum += (n1.x - 0.5) * 0.85 * w1;
    gradLocal += (transpose(kRot1) * n1.yzw) * (0.92 * w1);
    activeEnergy += w1;
  }
  if (w2 > 0.01)
  {
    vec4 n2 = noise3DGrad((kRot2 * LocalPos) * 0.65 + vec3(31.4, 7.9, 17.2));
    hSum += (n2.x - 0.5) * 0.68 * w2;
    gradLocal += (transpose(kRot2) * n2.yzw) * (0.68 * w2);
    activeEnergy += w2 * 0.75;
  }

  vec3 gradWorld = (occModelWorldMatrixInverseTranspose * vec4(gradLocal, 0.0)).xyz;
  vec3 tangentGrad = gradWorld - dot(gradWorld, geomN) * geomN;
  vec3 N = normalize(geomN + tangentGrad * 0.25);

  float filterLift = (1.0 - clamp(activeEnergy, 0.0, 1.0)) * 0.055;
  float finalNormRough = clamp(normRough + hSum * 0.18 + filterLift, 0.26, 0.96);
  float rough = occRoughness(finalNormRough);
  baseColor.rgb = clamp(baseColor.rgb * (1.0 + hSum * 0.085), vec3(0.0), vec3(1.0));

  vec3 directLighting = vec3(0.0);
  for (int i = 0; i < occLightSourcesCount; ++i)
  {
    if (occLight_Type(i) == OccLightType_Direct)
    {
      vec3 L = occLight_Position(i);
      float shadow = (i == 0) ? evalSoftShadow(occShadowMapSamplers[0], i, geomN) : 1.0;
      directLighting += pbrDirect(V, L, N, baseColor, metallic, rough, ior,
                                  occLight_Specular(i), occLight_Intensity(i)) * shadow;
    }
  }

  float cosVN = abs(dot(V, N));
  vec3 specIBL = pbrFresnel0(baseColor.rgb, metallic, ior);
  vec2 lut = occTexture2D(occEnvLUT, vec2(cosVN, finalNormRough)).xy;
  specIBL = specIBL * lut.x + vec3(lut.y);
  specIBL *= occTextureCubeLod(occSpecIBLMap, -reflect(V, N), finalNormRough * float(occNbSpecIBLLevels - 1)).rgb;

  vec3 refractCoeff = (vec3(1.0) - pbrFresnelRough(baseColor.rgb, metallic, finalNormRough, ior, cosVN)) * (1.0 - metallic);
  vec3 diffIBL = refractCoeff * baseColor.rgb * baseColor.a * occDiffIBLMap(N).rgb;

  vec3 color = directLighting + occLightAmbient.rgb * (diffIBL + specIBL) + emission;
  occSetFragColor(vec4(color, mix(1.0, baseColor.a, refractCoeff.x)));
}
""";

        var program = new Graphic3d_ShaderProgram();
        program.SetId(new TCollection_AsciiString(FrostedShaderId));
        program.SetHeader(new TCollection_AsciiString("#version 150"));
        program.SetPBR(true);
        program.SetNbLightsMax(4);
        program.SetNbShadowMaps(1);
        program.SetDefaultSampler(false);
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
