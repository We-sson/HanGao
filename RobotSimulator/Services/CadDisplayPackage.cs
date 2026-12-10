using System;
using System.IO;
using System.IO.Compression;
using Macad.Occt;
using Macad.Occt.Helper;

namespace RobotSimulator.Services;

/// <summary>
/// 构建期离线烘焙的局部空间 3D 体素环境光遮蔽（AO）场：
/// 网格尺寸固定为 <c>32³</c>，每体素存 3 字节（R=近距缝隙 AO、G=中程多射线 AO、B=上方向天光可见度）。
/// </summary>
internal sealed class BakedAoVolume
{
    internal const int ExpectedGridSize = 32;
    internal const int AtlasWidth = 256;
    internal const int AtlasHeight = 129;

    internal BakedAoVolume(
        int gridSize,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        byte[] voxels)
    {
        GridSize = gridSize;
        MinX = minX;
        MinY = minY;
        MinZ = minZ;
        MaxX = maxX;
        MaxY = maxY;
        MaxZ = maxZ;
        Voxels = voxels;
    }

    public int GridSize { get; }
    public float MinX { get; }
    public float MinY { get; }
    public float MinZ { get; }
    public float MaxX { get; }
    public float MaxY { get; }
    public float MaxZ { get; }
    public byte[] Voxels { get; }

    /// <summary>
    /// 将 32³ 三通道体素 AO 展开为 256×129（8×4 切片 + 顶部第 128 行包围盒元数据）的 RGBF 浮点纹理。
    /// 每次调用新建独立包装实例，避免跨 OpenGL 上下文复用失效句柄。
    /// </summary>
    public Graphic3d_Texture2D CreateTexture()
    {
        if (GridSize != ExpectedGridSize || Voxels.Length != ExpectedGridSize * ExpectedGridSize * ExpectedGridSize * 3)
            return RealisticRenderStyle.CreateFallbackAoTexture();

        var floats = new float[AtlasWidth * AtlasHeight * 3];
        const float inv255 = 1.0f / 255.0f;

        for (var z = 0; z < ExpectedGridSize; z++)
        {
            var tileX = (z & 7) * ExpectedGridSize;
            var tileY = (z >> 3) * ExpectedGridSize;
            var zBase = z * ExpectedGridSize * ExpectedGridSize;

            for (var y = 0; y < ExpectedGridSize; y++)
            {
                var dstRow = (tileY + y) * AtlasWidth + tileX;
                var srcRow = zBase + y * ExpectedGridSize;
                for (var x = 0; x < ExpectedGridSize; x++)
                {
                    var src = (srcRow + x) * 3;
                    var dst = (dstRow + x) * 3;
                    floats[dst] = Voxels[src] * inv255;
                    floats[dst + 1] = Voxels[src + 1] * inv255;
                    floats[dst + 2] = Voxels[src + 2] * inv255;
                }
            }
        }

        // 第 128 行写入精确局部包围盒下界、倒数跨度与单体素步长（毫米），供片元着色器 texelFetch 读取。
        var sizeX = MathF.Max(MaxX - MinX, 1e-3f);
        var sizeY = MathF.Max(MaxY - MinY, 1e-3f);
        var sizeZ = MathF.Max(MaxZ - MinZ, 1e-3f);

        var metaRow = 128 * AtlasWidth * 3;
        floats[metaRow] = MinX;
        floats[metaRow + 1] = MinY;
        floats[metaRow + 2] = MinZ;

        floats[metaRow + 3] = 1.0f / sizeX;
        floats[metaRow + 4] = 1.0f / sizeY;
        floats[metaRow + 5] = 1.0f / sizeZ;

        floats[metaRow + 6] = sizeX / ExpectedGridSize;
        floats[metaRow + 7] = sizeY / ExpectedGridSize;
        floats[metaRow + 8] = sizeZ / ExpectedGridSize;

        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);

        using var wrapper = new Image_PixMap();
        wrapper.InitWrapper(Image_Format.RGBF, ref bytes[0], AtlasWidth, AtlasHeight);
        // 使用 OpenGL 标准自底向上行序，确保 C# 行 128 严格映射到 texelFetch(..., ivec2(i, 128), 0)。
        wrapper.SetTopDown(false);

        var owned = new Image_PixMap();
        owned.InitCopy(wrapper);
        var texture = new Graphic3d_Texture2D(owned);
        texture.DisableModulate();
        var texParams = texture.GetParams();
        texParams.SetRepeat(false);
        texParams.SetLevelsRange(0, 0);
        texParams.SetFilter(Graphic3d_TypeOfTextureFilter.BILINEAR);
        return texture;
    }
}

/// <summary>
/// 运行时显示缓存（.cad）读取器：BREP 形状 + 逐面 sRGB 颜色 + 可选 3D 烘焙体素 AO 场（v2），整包 Brotli 压缩。
/// 构建脚本写入 Magic、Version(1 或 2)、FaceCount、ColorCount、
/// ColorCount×RGB、FaceCount×颜色索引、BrepLength、BREP 字节，以及 v2 附加的体素 AO 数据。
/// </summary>
internal sealed class CadDisplayPackage
{
    const int Magic = 0x44334748; // "HG3D"
    const int VersionV1 = 1;
    const int VersionV2 = 2;

    readonly byte[] _palette;
    readonly int[] _faceColorIndices;

    CadDisplayPackage(TopoDS_Shape shape, byte[] palette, int[] faceColorIndices, BakedAoVolume? aoVolume)
    {
        Shape = shape;
        _palette = palette;
        _faceColorIndices = faceColorIndices;
        AoVolume = aoVolume;
    }

    public TopoDS_Shape Shape { get; }

    /// <summary>与 BREP 中 <c>TopExp.MapShapes</c> 的面顺序一一对应的面数。</summary>
    public int FaceCount => _faceColorIndices.Length;

    /// <summary>调色板颜色数，用于校验面颜色索引。</summary>
    public int ColorCount => _palette.Length / 3;

    /// <summary>构建期离线烘焙的 3D 体素环境光遮蔽场；旧版 v1 缓存为空。</summary>
    public BakedAoVolume? AoVolume { get; }

    /// <summary>从 Brotli 压缩流反序列化 <c>.cad</c> 显示缓存包，兼容 v1 与带 3D 体素 AO 的 v2 格式。</summary>
    public static CadDisplayPackage Read(Stream source)
    {
        using var brotli = new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var buffer = new MemoryStream();
        brotli.CopyTo(buffer);
        buffer.Position = 0;

        using var reader = new BinaryReader(buffer);
        if (reader.ReadInt32() != Magic)
            throw new InvalidDataException("不是有效的 .cad 三维模型文件。");

        var version = reader.ReadInt32();
        if (version is not (VersionV1 or VersionV2))
            throw new InvalidDataException($"不支持的 .cad 三维模型版本：{version}。");

        var faceCount = reader.ReadInt32();
        var colorCount = reader.ReadInt32();
        if (faceCount < 0 || colorCount < 0)
            throw new InvalidDataException(".cad 三维模型的面数无效。");
        if (faceCount > 10_000_000 || colorCount > 1_000_000)
            throw new InvalidDataException(".cad 三维模型头部计数超出合理上限。");

        var palette = new byte[colorCount * 3];
        for (var i = 0; i < palette.Length; i++) palette[i] = reader.ReadByte();

        var faceColorIndices = new int[faceCount];
        for (var i = 0; i < faceColorIndices.Length; i++) faceColorIndices[i] = reader.ReadInt32();

        var brepLength = reader.ReadInt32();
        if (brepLength <= 0)
            throw new InvalidDataException(".cad 三维模型缺少 BREP 数据。");

        var brep = reader.ReadBytes(brepLength);
        if (brep.Length != brepLength)
            throw new InvalidDataException(".cad 三维模型的 BREP 数据长度不完整。");
        var shape = BRepExchange.ReadBinary(brep)
            ?? throw new InvalidDataException(".cad 三维模型的 BREP 反序列化失败。");

        BakedAoVolume? aoVolume = null;
        if (version == VersionV2 && buffer.Position + sizeof(int) <= buffer.Length)
        {
            var gridSize = reader.ReadInt32();
            if (gridSize == BakedAoVolume.ExpectedGridSize)
            {
                var minX = reader.ReadSingle();
                var minY = reader.ReadSingle();
                var minZ = reader.ReadSingle();
                var maxX = reader.ReadSingle();
                var maxY = reader.ReadSingle();
                var maxZ = reader.ReadSingle();
                var expectedBytes = gridSize * gridSize * gridSize * 3;
                var voxels = reader.ReadBytes(expectedBytes);
                if (voxels.Length != expectedBytes)
                    throw new InvalidDataException(".cad 三维模型的体素 AO 数据长度不完整。");

                aoVolume = new BakedAoVolume(gridSize, minX, minY, minZ, maxX, maxY, maxZ, voxels);
            }
            else if (gridSize != 0)
            {
                throw new InvalidDataException($"不支持的 .cad 体素 AO 网格尺寸：{gridSize}。");
            }
        }

        return new CadDisplayPackage(shape, palette, faceColorIndices, aoVolume);
    }

    /// <summary>取 1-based 面号的颜色槽位；越界返回 0。</summary>
    public int ColorSlot(int faceNumber)
    {
        var slot = faceNumber - 1;
        return slot >= 0 && slot < _faceColorIndices.Length ? _faceColorIndices[slot] : 0;
    }

    /// <summary>按颜色槽位返回对应 sRGB 字节三元组；越界槽位退回白色。</summary>
    public (byte R, byte G, byte B) PaletteSrgb(int slot) =>
        slot < 0 || slot * 3 + 2 >= _palette.Length
            ? ((byte)255, (byte)255, (byte)255)
            : (_palette[slot * 3], _palette[slot * 3 + 1], _palette[slot * 3 + 2]);

    /// <summary>按颜色槽位返回对应 sRGB 颜色；越界槽位退回白色。</summary>
    public Quantity_Color PaletteColor(int slot)
    {
        var (r, g, b) = PaletteSrgb(slot);
        return CadColors.Srgb(r, g, b);
    }
}

/// <summary>sRGB 颜色转换：Macad 的 Quantity_Color 只有在 sRGB 枚举下才与原始面色一致。</summary>
internal static class CadColors
{
    /// <summary>以 sRGB 空间创建 Macad/OCCT 颜色值，确保与原始 STEP 面色一致。</summary>
    internal static Quantity_Color Srgb(byte r, byte g, byte b) =>
        new(r / 255.0, g / 255.0, b / 255.0, Quantity_TypeOfColor.sRGB);
}
