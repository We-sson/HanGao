using System;
using Macad.Occt;

namespace RobotSimulator.Services;

/// <summary>
/// 写实机械（PBR）档专用的透明纯接影地面（Shadow Catcher）：
/// 不绘制任何底色地板块，仅在静态底座与工装正下方及主光投射区域叠加极柔和的冷灰接触与投射软阴影，
/// 并在矩形边界内 360 mm 处平滑淡出为完全透明，100% 保持原浅蓝灰 CAD 渐变背景纯净无边界感。
/// </summary>
internal sealed class ShadowCatcherEffect : IDisposable
{
    const int GridSubdivisions = 4;
    const double DefaultMarginMm = 920.0;
    const double MinHalfExtentMm = 980.0;
    const double FloorOffsetMm = 0.5;

    readonly Graphic3d_Structure _structure;
    readonly Graphic3d_AspectFillArea3d _aspect;

    bool _visible;
    bool _hasFootprint;
    double _anchorMinX;
    double _anchorMinY;
    double _anchorMaxX;
    double _anchorMaxY;
    double _floorZ;
    bool _disposed;

    /// <summary>初始化无限状态（不参与 FitAll 与阴影视锥计算）的透明接影地面图形结构。</summary>
    public ShadowCatcherEffect(AIS_InteractiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var viewer = context.CurrentViewer();
        _structure = new Graphic3d_Structure(viewer.StructureManager());
        _structure.SetInfiniteState(true);
        _aspect = CreateCatcherAspect();
    }

    /// <summary>透明接影地面当前是否可见（仅在写实机械档位开启）。</summary>
    public bool IsVisible => _visible;

    /// <summary>切换接影地面显隐状态；切回经典 CAD 档位时立即完全擦除。</summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;

        if (!_visible)
        {
            if (_structure.IsDisplayed())
                _structure.Erase();
            return;
        }

        if (_hasFootprint)
            RebuildStructure();
    }

    /// <summary>按静态机器人底座与工装的世界空间底面范围更新接影平面几何与着色器边界参数。</summary>
    public void UpdateFootprint(double anchorMinX, double anchorMinY, double anchorMaxX, double anchorMaxY, double floorZ)
    {
        if (_disposed) return;

        if (!double.IsFinite(anchorMinX) || !double.IsFinite(anchorMinY)
            || !double.IsFinite(anchorMaxX) || !double.IsFinite(anchorMaxY)
            || !double.IsFinite(floorZ)
            || anchorMaxX <= anchorMinX || anchorMaxY <= anchorMinY)
        {
            _hasFootprint = false;
            _structure.Clear();
            if (_structure.IsDisplayed())
                _structure.Erase();
            return;
        }

        _anchorMinX = anchorMinX;
        _anchorMinY = anchorMinY;
        _anchorMaxX = anchorMaxX;
        _anchorMaxY = anchorMaxY;
        _floorZ = floorZ;
        _hasFootprint = true;

        var (minX, minY, maxX, maxY) = ComputeCatcherRect(anchorMinX, anchorMinY, anchorMaxX, anchorMaxY);
        var shader = RealisticRenderStyle.GetShadowCatcherShaderProgram();
        shader.PushVariableVec4(
            new TCollection_AsciiString("uCatcherRect"),
            new Graphic3d_Vec4((float)minX, (float)minY, (float)maxX, (float)maxY));
        shader.PushVariableVec4(
            new TCollection_AsciiString("uAnchorRect"),
            new Graphic3d_Vec4((float)anchorMinX, (float)anchorMinY, (float)anchorMaxX, (float)anchorMaxY));

        if (_visible)
            RebuildStructure();
    }

    /// <summary>按静态支撑包络外扩计算接影平面的水平矩形范围，保证完整承接主光投射影并预留 360 mm 边缘淡出区。</summary>
    internal static (double MinX, double MinY, double MaxX, double MaxY) ComputeCatcherRect(
        double anchorMinX,
        double anchorMinY,
        double anchorMaxX,
        double anchorMaxY)
    {
        var centerX = 0.5 * (anchorMinX + anchorMaxX);
        var centerY = 0.5 * (anchorMinY + anchorMaxY);
        var halfX = Math.Max(0.5 * (anchorMaxX - anchorMinX) + DefaultMarginMm, MinHalfExtentMm);
        var halfY = Math.Max(0.5 * (anchorMaxY - anchorMinY) + DefaultMarginMm, MinHalfExtentMm);
        return (centerX - halfX, centerY - halfY, centerX + halfX, centerY + halfY);
    }

    /// <summary>释放底层 OCCT 接影地面图形结构。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visible = false;

        if (_structure.IsDisplayed())
            _structure.Erase();
        _structure.Remove();
    }

    void RebuildStructure()
    {
        if (_disposed || !_visible || !_hasFootprint) return;

        var (minX, minY, maxX, maxY) = ComputeCatcherRect(_anchorMinX, _anchorMinY, _anchorMaxX, _anchorMaxY);
        var z = _floorZ - FloorOffsetMm;

        const int vertsPerSide = GridSubdivisions + 1;
        const int vertexCount = vertsPerSide * vertsPerSide;
        const int indexCount = GridSubdivisions * GridSubdivisions * 6;

        var triangles = new Graphic3d_ArrayOfTriangles(
            vertexCount,
            indexCount,
            theHasVNormals: true,
            theHasVColors: false,
            theHasVTexels: false);

        var stepX = (maxX - minX) / GridSubdivisions;
        var stepY = (maxY - minY) / GridSubdivisions;
        for (var iy = 0; iy <= GridSubdivisions; iy++)
        {
            var y = minY + stepY * iy;
            for (var ix = 0; ix <= GridSubdivisions; ix++)
            {
                var x = minX + stepX * ix;
                triangles.AddVertex(new Pnt(x, y, z), Dir.DZ);
            }
        }

        for (var iy = 0; iy < GridSubdivisions; iy++)
        {
            for (var ix = 0; ix < GridSubdivisions; ix++)
            {
                var v00 = iy * vertsPerSide + ix + 1;
                var v10 = v00 + 1;
                var v01 = (iy + 1) * vertsPerSide + ix + 1;
                var v11 = v01 + 1;
                triangles.AddTriangleEdges(v00, v10, v11);
                triangles.AddTriangleEdges(v00, v11, v01);
            }
        }

        _structure.Clear();
        _structure.SetInfiniteState(true);
        var group = _structure.NewGroup();
        group.SetGroupPrimitivesAspect(_aspect);
        group.AddPrimitiveArray(triangles);
        if (!_structure.IsDisplayed())
            _structure.Display();
    }

    static Graphic3d_AspectFillArea3d CreateCatcherAspect()
    {
        var material = new Graphic3d_MaterialAspect(Graphic3d_NameOfMaterial.Plastified);
        // 设置透明率使 OCCT 将该平面归入透明混合通道（开启深度测试、关闭深度写入，且自动不参与阴影深度预通道）。
        material.SetTransparency(0.5f);

        var aspect = new Graphic3d_AspectFillArea3d();
        aspect.SetInteriorStyle(Aspect_InteriorStyle.SOLID);
        aspect.SetDrawEdges(false);
        aspect.SetSuppressBackFaces(true);
        aspect.SetShadingModel(Graphic3d_TypeOfShadingModel.DEFAULT);
        aspect.SetFrontMaterial(material);
        aspect.SetBackMaterial(material);
        aspect.SetAlphaMode(Graphic3d_AlphaMode.Blend);

        var shader = RealisticRenderStyle.GetShadowCatcherShaderProgram();
        if (shader.IsDone())
            aspect.SetShaderProgram(shader);

        return aspect;
    }
}
