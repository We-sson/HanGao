using System.IO.Compression;
using Macad.Occt.Helper;

namespace RobotSimulator.Services;

/// <summary>构建期离线烘焙的局部空间 3D 体素环境光遮蔽（AO）场：尺寸固定为 32³，每体素存 3 字节（R=近距缝隙、G=中程多射线、B=上方向天光）。</summary>
internal sealed class BakedAoVolume(int gridSize, float minX, float minY, float minZ, float maxX, float maxY, float maxZ, byte[] voxels)
{
    /// <summary>体素网格边长（固定 32）。</summary>
    internal const int ExpectedGridSize = 32;
    /// <summary>展开图集纹理宽度。</summary>
    internal const int AtlasWidth = 256;
    /// <summary>展开图集纹理高度（含第 128 行包围盒元数据）。</summary>
    internal const int AtlasHeight = 129;

    /// <summary>体素网格尺寸。</summary>
    public int GridSize { get; } = gridSize;
    /// <summary>局部包围盒 X 下界（mm）。</summary>
    public float MinX { get; } = minX;
    /// <summary>局部包围盒 Y 下界（mm）。</summary>
    public float MinY { get; } = minY;
    /// <summary>局部包围盒 Z 下界（mm）。</summary>
    public float MinZ { get; } = minZ;
    /// <summary>局部包围盒 X 上界（mm）。</summary>
    public float MaxX { get; } = maxX;
    /// <summary>局部包围盒 Y 上界（mm）。</summary>
    public float MaxY { get; } = maxY;
    /// <summary>局部包围盒 Z 上界（mm）。</summary>
    public float MaxZ { get; } = maxZ;
    /// <summary>三通道体素原始字节数据。</summary>
    public byte[] Voxels { get; } = voxels;

    /// <summary>将 32³ 三通道体素 AO 展开为 256×129 的 RGBF 浮点纹理；每次调用新建包装实例避免跨上下文复用失效句柄。</summary>
    public Graphic3d_Texture2D CreateTexture()
    {
        if (GridSize != ExpectedGridSize || Voxels.Length != ExpectedGridSize * ExpectedGridSize * ExpectedGridSize * 3)
            return RealisticRenderStyle.CreateFallbackAoTexture();

        var floats = new float[AtlasWidth * AtlasHeight * 3];
        const float inv255 = 1.0f / 255.0f;
        for (var z = 0; z < ExpectedGridSize; z++)
        {
            int tileX = (z & 7) * ExpectedGridSize, tileY = (z >> 3) * ExpectedGridSize, zBase = z * ExpectedGridSize * ExpectedGridSize;
            for (var y = 0; y < ExpectedGridSize; y++)
            {
                int dstRow = (tileY + y) * AtlasWidth + tileX, srcRow = zBase + y * ExpectedGridSize;
                for (var x = 0; x < ExpectedGridSize; x++)
                {
                    int src = (srcRow + x) * 3, dst = (dstRow + x) * 3;
                    floats[dst] = Voxels[src] * inv255;
                    floats[dst + 1] = Voxels[src + 1] * inv255;
                    floats[dst + 2] = Voxels[src + 2] * inv255;
                }
            }
        }

        // 第 128 行写入局部包围盒下界、倒数跨度与单体素步长（mm），供片元着色器 texelFetch 读取。
        float sizeX = MathF.Max(MaxX - MinX, 1e-3f), sizeY = MathF.Max(MaxY - MinY, 1e-3f), sizeZ = MathF.Max(MaxZ - MinZ, 1e-3f);
        const int metaRow = 128 * AtlasWidth * 3;
        float[] meta = [MinX, MinY, MinZ, 1.0f / sizeX, 1.0f / sizeY, 1.0f / sizeZ, sizeX / ExpectedGridSize, sizeY / ExpectedGridSize, sizeZ / ExpectedGridSize];
        Array.Copy(meta, 0, floats, metaRow, meta.Length);

        // OpenGL 标准自底向上行序（topDown=false），确保 C# 行 128 严格映射到 texelFetch(..., ivec2(i, 128), 0)。
        return RealisticRenderStyle.CreateAoTexture(floats, AtlasWidth, AtlasHeight, topDown: false, Graphic3d_TypeOfTextureFilter.BILINEAR);
    }
}

/// <summary>运行时显示缓存（.cad）读取器：BREP 形状 + 逐面 sRGB 颜色 + 可选 3D 烘焙体素 AO 场（v2），整包 Brotli 压缩。</summary>
internal sealed class CadDisplayPackage
{
    const int Magic = 0x44334748; // "HG3D"
    const int VersionV1 = 1;
    const int VersionV2 = 2;

    readonly byte[] _palette;
    readonly int[] _faceColorIndices;

    /// <summary>以解析好的 BREP 形状、调色板、面颜色索引与可选 AO 体素构建缓存包。</summary>
    CadDisplayPackage(TopoDS_Shape shape, byte[] palette, int[] faceColorIndices, BakedAoVolume? aoVolume)
    {
        Shape = shape;
        _palette = palette;
        _faceColorIndices = faceColorIndices;
        AoVolume = aoVolume;
    }

    /// <summary>部件 BREP 几何形状。</summary>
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
        if (reader.ReadInt32() != Magic) throw new InvalidDataException("不是有效的 .cad 三维模型文件。");
        var version = reader.ReadInt32();
        if (version is not (VersionV1 or VersionV2)) throw new InvalidDataException($"不支持的 .cad 三维模型版本：{version}。");

        int faceCount = reader.ReadInt32(), colorCount = reader.ReadInt32();
        if (faceCount < 0 || colorCount < 0) throw new InvalidDataException(".cad 三维模型的面数无效。");
        if (faceCount > 10_000_000 || colorCount > 1_000_000) throw new InvalidDataException(".cad 三维模型头部计数超出合理上限。");

        var palette = reader.ReadBytes(colorCount * 3);
        if (palette.Length != colorCount * 3) throw new InvalidDataException(".cad 三维模型的调色板数据长度不完整。");

        var faceColorIndices = new int[faceCount];
        for (var i = 0; i < faceColorIndices.Length; i++) faceColorIndices[i] = reader.ReadInt32();

        var brepLength = reader.ReadInt32();
        if (brepLength <= 0) throw new InvalidDataException(".cad 三维模型缺少 BREP 数据。");
        var brep = reader.ReadBytes(brepLength);
        if (brep.Length != brepLength) throw new InvalidDataException(".cad 三维模型的 BREP 数据长度不完整。");
        var shape = BRepExchange.ReadBinary(brep) ?? throw new InvalidDataException(".cad 三维模型的 BREP 反序列化失败。");

        BakedAoVolume? aoVolume = null;
        if (version == VersionV2 && buffer.Position + sizeof(int) <= buffer.Length)
        {
            var gridSize = reader.ReadInt32();
            if (gridSize == BakedAoVolume.ExpectedGridSize)
            {
                float minX = reader.ReadSingle(), minY = reader.ReadSingle(), minZ = reader.ReadSingle();
                float maxX = reader.ReadSingle(), maxY = reader.ReadSingle(), maxZ = reader.ReadSingle();
                var expectedBytes = gridSize * gridSize * gridSize * 3;
                var voxels = reader.ReadBytes(expectedBytes);
                if (voxels.Length != expectedBytes) throw new InvalidDataException(".cad 三维模型的体素 AO 数据长度不完整。");
                aoVolume = new BakedAoVolume(gridSize, minX, minY, minZ, maxX, maxY, maxZ, voxels);
            }
            else if (gridSize != 0) throw new InvalidDataException($"不支持的 .cad 体素 AO 网格尺寸：{gridSize}。");
        }

        return new CadDisplayPackage(shape, palette, faceColorIndices, aoVolume);
    }

    /// <summary>取 1-based 面号的颜色槽位；越界返回 0。</summary>
    public int ColorSlot(int faceNumber) => faceNumber - 1 is var slot && slot >= 0 && slot < _faceColorIndices.Length ? _faceColorIndices[slot] : 0;

    /// <summary>按颜色槽位返回对应 sRGB 字节三元组；越界槽位退回白色。</summary>
    public (byte R, byte G, byte B) PaletteSrgb(int slot) =>
        slot < 0 || slot * 3 + 2 >= _palette.Length ? ((byte)255, (byte)255, (byte)255) : (_palette[slot * 3], _palette[slot * 3 + 1], _palette[slot * 3 + 2]);
}

/// <summary>sRGB 颜色转换：Macad 的 Quantity_Color 只有在 sRGB 枚举下才与原始面色一致。</summary>
internal static class CadColors
{
    /// <summary>以 sRGB 空间创建 Macad/OCCT 颜色值，确保与原始 STEP 面色一致。</summary>
    internal static Quantity_Color Srgb(byte r, byte g, byte b) => new(r / 255.0, g / 255.0, b / 255.0, Quantity_TypeOfColor.sRGB);
}

/// <summary>一个已解析的模型部件：BREP 形状、逐面颜色缓存和局部包围盒；读取在后台线程完成，AIS 显示对象由 UI 线程创建。</summary>
internal sealed class CadModelPart(string name, CadDisplayPackage package, Bnd_Box bounds)
{
    /// <summary>部件名称。</summary>
    public string Name { get; } = name;
    /// <summary>反序列化后的显示缓存包。</summary>
    public CadDisplayPackage Package { get; } = package;
    /// <summary>预计算的局部包围盒。</summary>
    public Bnd_Box Bounds { get; } = bounds;
    /// <summary>部件加载进度摘要文本。</summary>
    public string LoadMessage => $"{Name}：{Package.FaceCount} 个面";

    /// <summary>从 <c>.cad</c> 资源流加载几何与颜色调色板并预计算局部包围盒。</summary>
    public static CadModelPart Load(string name, Stream source)
    {
        var package = CadDisplayPackage.Read(source);
        var bounds = new Bnd_Box();
        BRepBndLib.Add(package.Shape, bounds);
        return new CadModelPart(name, package, bounds);
    }
}
