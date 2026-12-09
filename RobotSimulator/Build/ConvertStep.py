import argparse
from concurrent.futures import ProcessPoolExecutor
import io
import math
from pathlib import Path
import struct
import sys
import tempfile


def parse_args():
    parser = argparse.ArgumentParser(description="将 STEP 的 BREP、XDE 原色与 32³ 局部体素 AO 转换为 .cad v2 显示缓存")
    parser.add_argument("--site-dir", type=Path, help="开发端 Python 依赖目录")
    parser.add_argument("--job", type=Path, required=True, help="UTF-8 清单，每行 源STEP|目标CAD")
    parser.add_argument("--workers", type=int, default=1, help="并行进程数（默认 1，批量预生成可设 4~8）")
    return parser.parse_args()


AO_GRID = 32
AO_PAD_VOXELS = 2.0
AO_INNER_VOXELS = AO_GRID - 2.0 * AO_PAD_VOXELS
AO_MAX_STEPS = 10


def _build_ray_table():
    """预计算 26 邻域方向步长、天光权重及短/中程距离衰减表。"""
    rays = []
    sky_weight_sum = 0.0
    for dz in (-1, 0, 1):
        for dy in (-1, 0, 1):
            for dx in (-1, 0, 1):
                if dx == 0 and dy == 0 and dz == 0:
                    continue
                step_len = math.sqrt(dx * dx + dy * dy + dz * dz)
                max_steps = max(2, int(AO_MAX_STEPS / step_len))
                short_w = [math.exp(-0.34 * (k * step_len - 1.0)) for k in range(1, max_steps + 1)]
                broad_w = [math.exp(-0.14 * (k * step_len - 1.0)) for k in range(1, max_steps + 1)]
                sky_w = max(0.0, dz / step_len)
                sky_decay = [math.exp(-0.12 * (k * step_len - 1.0)) for k in range(1, max_steps + 1)]
                sky_weight_sum += sky_w
                rays.append((dx, dy, dz, max_steps, short_w, broad_w, sky_w, sky_decay))
    return rays, sky_weight_sum


AO_RAYS, AO_SKY_WEIGHT_SUM = _build_ray_table()


def _init_occt(site_dir):
    if site_dir and str(site_dir) not in sys.path:
        sys.path.insert(0, str(site_dir))

    import brotli
    from OCP.BinTools import BinTools, BinTools_FormatVersion_VERSION_4
    from OCP.Bnd import Bnd_Box
    from OCP.BRep import BRep_Builder, BRep_Tool
    from OCP.BRepBndLib import BRepBndLib
    from OCP.BRepMesh import BRepMesh_IncrementalMesh
    from OCP.BRepTools import BRepTools_ReShape
    from OCP.IFSelect import IFSelect_RetDone
    from OCP.Quantity import Quantity_TypeOfColor
    from OCP.STEPCAFControl import STEPCAFControl_Reader
    from OCP.TCollection import TCollection_ExtendedString
    from OCP.TDocStd import TDocStd_Document
    from OCP.TopAbs import TopAbs_FACE
    from OCP.TopExp import TopExp
    from OCP.TopLoc import TopLoc_Location
    from OCP.TopoDS import TopoDS, TopoDS_Compound, TopoDS_Iterator
    from OCP.XCAFApp import XCAFApp_Application
    from OCP.XCAFDoc import XCAFDoc_DocumentTool, XCAFDoc_ShapeTool
    from OCP.XCAFPrs import XCAFPrs
    from OCP.collections import (
        IndexedDataMap_TopoDS_Shape_XCAFPrs_Style_TopTools_ShapeMapHasher,
        IndexedMap_TopoDS_Shape_TopTools_ShapeMapHasher,
        Sequence_TDF_Label,
    )

    return {
        "brotli": brotli,
        "BinTools": BinTools,
        "BinTools_FormatVersion_VERSION_4": BinTools_FormatVersion_VERSION_4,
        "Bnd_Box": Bnd_Box,
        "BRep_Builder": BRep_Builder,
        "BRep_Tool": BRep_Tool,
        "BRepBndLib": BRepBndLib,
        "BRepMesh_IncrementalMesh": BRepMesh_IncrementalMesh,
        "BRepTools_ReShape": BRepTools_ReShape,
        "IFSelect_RetDone": IFSelect_RetDone,
        "Quantity_TypeOfColor": Quantity_TypeOfColor,
        "STEPCAFControl_Reader": STEPCAFControl_Reader,
        "TCollection_ExtendedString": TCollection_ExtendedString,
        "TDocStd_Document": TDocStd_Document,
        "TopAbs_FACE": TopAbs_FACE,
        "TopExp": TopExp,
        "TopLoc_Location": TopLoc_Location,
        "TopoDS": TopoDS,
        "TopoDS_Compound": TopoDS_Compound,
        "TopoDS_Iterator": TopoDS_Iterator,
        "XCAFApp_Application": XCAFApp_Application,
        "XCAFDoc_DocumentTool": XCAFDoc_DocumentTool,
        "XCAFDoc_ShapeTool": XCAFDoc_ShapeTool,
        "XCAFPrs": XCAFPrs,
        "StyleMap": IndexedDataMap_TopoDS_Shape_XCAFPrs_Style_TopTools_ShapeMapHasher,
        "ShapeMap": IndexedMap_TopoDS_Shape_TopTools_ShapeMapHasher,
        "LabelSeq": Sequence_TDF_Label,
    }


def open_step(occt, source):
    reader = occt["STEPCAFControl_Reader"]()
    reader.SetColorMode(True)
    # 流式入口由 Python 打开中文路径，OCCT 只接收 STEP 的内容。
    if reader.ReadStream(source.name, io.BytesIO(source.read_bytes())) != occt["IFSelect_RetDone"]:
        raise ValueError("无法读取 STEP")
    reader.ChangeReader().SetSystemLengthUnit(1.0)
    document = occt["TDocStd_Document"](occt["TCollection_ExtendedString"]("BinXCAF"))
    occt["XCAFApp_Application"].GetApplication_s().InitDocument(document)
    if not reader.Transfer(document):
        raise ValueError("无法导入 STEP 装配")
    return document


def face_map(occt, shape):
    faces = occt["ShapeMap"]()
    occt["TopExp"].MapShapes_s(shape, occt["TopAbs_FACE"], faces)
    return faces


def surface_colors(occt, shape, root, faces):
    styles = occt["StyleMap"]()
    occt["XCAFPrs"].CollectStyleSettings_s(root, occt["TopLoc_Location"](), styles)
    colors = {}
    toc_srgb = occt["Quantity_TypeOfColor"].Quantity_TOC_sRGB
    topabs_face = occt["TopAbs_FACE"]
    iter_cls = occt["TopoDS_Iterator"]

    def visit(node, inherited):
        index = styles.FindIndex(node)
        if index:
            style = styles.FindFromIndex(index)
            material = style.Material()
            color = (style.GetColorSurfRGBA() if style.IsSetColorSurf()
                     else material.BaseColor() if material is not None and not material.IsEmpty() else None)
            if color is not None:
                rgb = color.GetRGB().Values(toc_srgb)
                inherited = bytes(round(max(0.0, min(1.0, value)) * 255) for value in rgb)

        if node.ShapeType() == topabs_face:
            colors[faces.FindIndex(node)] = inherited
            return

        children = iter_cls(node)
        while children.More():
            visit(children.Value(), inherited)
            children.Next()

    # .cad 沿用逐面 RGB。未指定样式的面以默认白色显示。
    visit(shape, b"\xff\xff\xff")
    return colors


def bounds(occt, shape):
    box = occt["Bnd_Box"]()
    occt["BRepBndLib"].Add_s(shape, box, False)
    return box


def remove_reference_faces(occt, shape, faces):
    if not bounds(occt, shape).IsOpen():
        return shape, 0
    change = occt["BRepTools_ReShape"]()
    removed = 0
    for index in range(1, faces.Extent() + 1):
        face = faces.FindKey(index)
        if bounds(occt, face).IsOpen():
            change.Remove(face)
            removed += 1
    # 保留未修改面的拓扑标识，因此颜色仍可按原 1-based 面号查找。
    return change.Apply(shape) if removed else shape, removed


def bake_voxel_ao(occt, faces, shape_box):
    """
    混合体素化（小面直接盒标记 + 大面自适应三角形重心光栅化）+ 26 向整数步进射线追踪：
    仅对空体素追踪（外露平面校准至 1.0，凹角与孔洞自然压暗），实体体素继承相邻空体素值后再做单遍 3D 轻柔平滑。
    """
    g = AO_GRID
    g2 = g * g
    total = g * g * g

    cmin = shape_box.CornerMin()
    cmax = shape_box.CornerMax()
    raw_min_x, raw_min_y, raw_min_z = cmin.X(), cmin.Y(), cmin.Z()
    raw_max_x, raw_max_y, raw_max_z = cmax.X(), cmax.Y(), cmax.Z()
    span_x = max(raw_max_x - raw_min_x, 1.0)
    span_y = max(raw_max_y - raw_min_y, 1.0)
    span_z = max(raw_max_z - raw_min_z, 1.0)

    step_x = span_x / AO_INNER_VOXELS
    step_y = span_y / AO_INNER_VOXELS
    step_z = span_z / AO_INNER_VOXELS

    min_x = raw_min_x - AO_PAD_VOXELS * step_x
    min_y = raw_min_y - AO_PAD_VOXELS * step_y
    min_z = raw_min_z - AO_PAD_VOXELS * step_z
    max_x = raw_max_x + AO_PAD_VOXELS * step_x
    max_y = raw_max_y + AO_PAD_VOXELS * step_y
    max_z = raw_max_z + AO_PAD_VOXELS * step_z

    inv_x = 1.0 / step_x
    inv_y = 1.0 / step_y
    inv_z = 1.0 / step_z

    occ = bytearray(total)
    bnd_cls = occt["Bnd_Box"]
    add_box = occt["BRepBndLib"].Add_s
    to_face = getattr(occt["TopoDS"], "Face_s", occt["TopoDS"].Face)
    tri_fn = occt["BRep_Tool"].Triangulation_s
    loc_cls = occt["TopLoc_Location"]

    for f_idx in range(1, faces.Extent() + 1):
        face = to_face(faces.FindKey(f_idx))
        fbox = bnd_cls()
        add_box(face, fbox, False)
        if fbox.IsVoid() or fbox.IsOpen():
            continue

        fcmin = fbox.CornerMin()
        fcmax = fbox.CornerMax()
        fx0, fy0, fz0 = fcmin.X(), fcmin.Y(), fcmin.Z()
        fx1, fy1, fz1 = fcmax.X(), fcmax.Y(), fcmax.Z()
        ix0 = max(0, min(g - 1, int((fx0 - min_x) * inv_x)))
        ix1 = max(0, min(g - 1, int((fx1 - min_x) * inv_x)))
        iy0 = max(0, min(g - 1, int((fy0 - min_y) * inv_y)))
        iy1 = max(0, min(g - 1, int((fy1 - min_y) * inv_y)))
        iz0 = max(0, min(g - 1, int((fz0 - min_z) * inv_z)))
        iz1 = max(0, min(g - 1, int((fz1 - min_z) * inv_z)))

        # 小面（圆角、螺纹、倒角）跨度不超过 1 体素，直接标记避免 Python 三角循环开销。
        if (ix1 - ix0) <= 1 and (iy1 - iy0) <= 1 and (iz1 - iz0) <= 1:
            for zz in range(iz0, iz1 + 1):
                zb = zz * g2
                for yy in range(iy0, iy1 + 1):
                    yb = zb + yy * g
                    for xx in range(ix0, ix1 + 1):
                        occ[yb + xx] = 1
            continue

        loc = loc_cls()
        tri = tri_fn(face, loc)
        if tri is None:
            for zz in range(iz0, iz1 + 1):
                zb = zz * g2
                for yy in range(iy0, iy1 + 1):
                    yb = zb + yy * g
                    for xx in range(ix0, ix1 + 1):
                        occ[yb + xx] = 1
            continue

        nb_nodes = tri.NbNodes()
        use_trsf = not loc.IsIdentity()
        trsf = loc.Transformation() if use_trsf else None
        pts = [None] * (nb_nodes + 1)
        for ni in range(1, nb_nodes + 1):
            p = tri.Node(ni)
            if use_trsf:
                p = p.Transformed(trsf)
            pts[ni] = ((p.X() - min_x) * inv_x, (p.Y() - min_y) * inv_y, (p.Z() - min_z) * inv_z)

        nb_tris = tri.NbTriangles()
        for ti in range(1, nb_tris + 1):
            n1, n2, n3 = tri.Triangle(ti).Get()
            ax, ay, az = pts[n1]
            bx, by, bz = pts[n2]
            cx, cy, cz = pts[n3]

            e1 = max(abs(bx - ax), abs(by - ay), abs(bz - az))
            e2 = max(abs(cx - ax), abs(cy - ay), abs(cz - az))
            e3 = max(abs(cx - bx), abs(cy - by), abs(cz - bz))
            span = max(e1, e2, e3)

            if span <= 0.75:
                for px, py, pz in ((ax, ay, az), (bx, by, bz), (cx, cy, cz)):
                    vx = int(px)
                    vy = int(py)
                    vz = int(pz)
                    if 0 <= vx < g and 0 <= vy < g and 0 <= vz < g:
                        occ[vz * g2 + vy * g + vx] = 1
                continue

            steps = min(int(span * 1.45) + 1, 24)
            inv_s = 1.0 / steps
            dx1 = (bx - ax) * inv_s
            dy1 = (by - ay) * inv_s
            dz1 = (bz - az) * inv_s
            dx2 = (cx - ax) * inv_s
            dy2 = (cy - ay) * inv_s
            dz2 = (cz - az) * inv_s
            for ia in range(steps + 1):
                sx = ax + dx1 * ia
                sy = ay + dy1 * ia
                sz = az + dz1 * ia
                rem = steps - ia
                for ib in range(rem + 1):
                    vx = int(sx + dx2 * ib)
                    vy = int(sy + dy2 * ib)
                    vz = int(sz + dz2 * ib)
                    if 0 <= vx < g and 0 <= vy < g and 0 <= vz < g:
                        occ[vz * g2 + vy * g + vx] = 1

    # 26 向射线追踪：仅在空体素上求值，并对平面半空间做解析标定（外露平面严格回归 1.0）。
    ao_r = [1.0] * total
    ao_g = [1.0] * total
    ao_b = [1.0] * total

    inv_rays = 1.0 / len(AO_RAYS)
    inv_sky = 1.0 / AO_SKY_WEIGHT_SUM
    rays = AO_RAYS
    # 标定系数对应理想无限平面相邻空体素的解析开阔度，避免外露平板整体发灰。
    inv_cal_short = 1.0 / 0.70
    inv_cal_broad = 1.0 / 0.67
    inv_cal_sky = 1.0 / 0.88

    for z in range(1, g - 1):
        zb = z * g2
        for y in range(1, g - 1):
            yb = zb + y * g
            for x in range(1, g - 1):
                idx = yb + x
                if occ[idx]:
                    continue

                short_occ = 0.0
                broad_occ = 0.0
                sky_occ = 0.0

                for dx, dy, dz, max_steps, short_w, broad_w, sky_w, sky_decay in rays:
                    cx = x
                    cy = y
                    cz = z
                    for k in range(max_steps):
                        cx += dx
                        cy += dy
                        cz += dz
                        if cx < 0 or cx >= g or cy < 0 or cy >= g or cz < 0 or cz >= g:
                            break
                        if occ[cz * g2 + cy * g + cx]:
                            short_occ += short_w[k]
                            broad_occ += broad_w[k]
                            if sky_w > 0.0:
                                sky_occ += sky_w * sky_decay[k]
                            break

                r_val = (1.0 - short_occ * inv_rays) * inv_cal_short
                g_val = (1.0 - broad_occ * inv_rays) * inv_cal_broad
                b_val = (1.0 - sky_occ * inv_sky) * inv_cal_sky
                ao_r[idx] = 1.0 if r_val > 1.0 else (0.18 if r_val < 0.18 else r_val)
                ao_g[idx] = 1.0 if g_val > 1.0 else (0.18 if g_val < 0.18 else g_val)
                ao_b[idx] = 1.0 if b_val > 1.0 else (0.18 if b_val < 0.18 else b_val)

    # 实体表面体素继承其紧邻空体素均值，防止三线性插值把内部死黑渗出到外露平板上。
    offsets_6 = (-1, 1, -g, g, -g2, g2)
    offsets_26 = [
        dz * g2 + dy * g + dx
        for dz in (-1, 0, 1)
        for dy in (-1, 0, 1)
        for dx in (-1, 0, 1)
        if not (dx == 0 and dy == 0 and dz == 0)
    ]

    for z in range(1, g - 1):
        zb = z * g2
        for y in range(1, g - 1):
            yb = zb + y * g
            for x in range(1, g - 1):
                idx = yb + x
                if not occ[idx]:
                    continue

                sr = sg = sb = 0.0
                cnt = 0
                for ofs in offsets_6:
                    n = idx + ofs
                    if not occ[n]:
                        sr += ao_r[n]
                        sg += ao_g[n]
                        sb += ao_b[n]
                        cnt += 1
                if cnt == 0:
                    for ofs in offsets_26:
                        n = idx + ofs
                        if not occ[n]:
                            sr += ao_r[n]
                            sg += ao_g[n]
                            sb += ao_b[n]
                            cnt += 1
                if cnt > 0:
                    inv_c = 1.0 / cnt
                    ao_r[idx] = sr * inv_c
                    ao_g[idx] = sg * inv_c
                    ao_b[idx] = sb * inv_c
                else:
                    ao_r[idx] = 0.30
                    ao_g[idx] = 0.30
                    ao_b[idx] = 0.30

    # 单遍可分离 3D 轻柔平滑 [0.15, 0.70, 0.15]，消除离散体素阶梯感同时保留孔洞对比度。
    def smooth_channel(src):
        tmp = list(src)
        for z in range(g):
            zb = z * g2
            for y in range(g):
                yb = zb + y * g
                for x in range(1, g - 1):
                    i = yb + x
                    tmp[i] = 0.15 * src[i - 1] + 0.70 * src[i] + 0.15 * src[i + 1]
        tmp2 = list(tmp)
        for z in range(g):
            zb = z * g2
            for y in range(1, g - 1):
                yb = zb + y * g
                for x in range(g):
                    i = yb + x
                    tmp2[i] = 0.15 * tmp[i - g] + 0.70 * tmp[i] + 0.15 * tmp[i + g]
        out = list(tmp2)
        for z in range(1, g - 1):
            zb = z * g2
            for y in range(g):
                yb = zb + y * g
                for x in range(g):
                    i = yb + x
                    out[i] = 0.15 * tmp2[i - g2] + 0.70 * tmp2[i] + 0.15 * tmp2[i + g2]
        return out

    ao_r = smooth_channel(ao_r)
    ao_g = smooth_channel(ao_g)
    ao_b = smooth_channel(ao_b)

    voxels = bytearray(total * 3)
    for i in range(total):
        base = i * 3
        voxels[base] = max(0, min(255, int(round(ao_r[i] * 255.0))))
        voxels[base + 1] = max(0, min(255, int(round(ao_g[i] * 255.0))))
        voxels[base + 2] = max(0, min(255, int(round(ao_b[i] * 255.0))))

    return (min_x, min_y, min_z, max_x, max_y, max_z), bytes(voxels)


def save_package(occt, target, palette, indices, brep, ao_bounds, ao_voxels):
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=target.parent, suffix=".tmp", delete=False) as output:
            temporary = Path(output.name)
            compressor = occt["brotli"].Compressor(quality=5)
            for chunk in (
                struct.pack("<4i", 0x44334748, 2, len(indices), len(palette)),
                b"".join(palette),
                struct.pack(f"<{len(indices)}i", *indices),
                struct.pack("<i", brep.getbuffer().nbytes),
                brep.getbuffer(),
                struct.pack("<i6f", AO_GRID, *ao_bounds),
                ao_voxels,
            ):
                output.write(compressor.process(chunk))
            output.write(compressor.finish())
        temporary.replace(target)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def convert(occt, source, target):
    document = open_step(occt, source)
    tool = occt["XCAFDoc_DocumentTool"].ShapeTool_s(document.Main())
    labels = occt["LabelSeq"]()
    tool.GetFreeShapes(labels)

    scene = occt["TopoDS_Compound"]()
    builder = occt["BRep_Builder"]()
    builder.MakeCompound(scene)
    original = occt["ShapeMap"]()
    colors = {}
    for index in range(1, labels.Length() + 1):
        root = labels.Value(index)
        shape = occt["XCAFDoc_ShapeTool"].GetShape_s(root)
        if shape.IsNull():
            continue
        occt["TopExp"].MapShapes_s(shape, occt["TopAbs_FACE"], original)
        colors.update(surface_colors(occt, shape, root, original))
        builder.Add(scene, shape)

    scene, removed = remove_reference_faces(occt, scene, original)
    faces = face_map(occt, scene)
    box = bounds(occt, scene)
    if not faces.Extent() or box.IsVoid() or box.IsOpen():
        raise ValueError("STEP 不包含可显示的有限几何")

    palette = {}
    indices = []
    for index in range(1, faces.Extent() + 1):
        original_index = original.FindIndex(faces.FindKey(index))
        if original_index not in colors:
            raise ValueError(f"无法查找第 {index} 个面的 XDE 样式")
        color = colors[original_index]
        indices.append(palette.setdefault(color, len(palette)))

    if not occt["BRepMesh_IncrementalMesh"](scene, 0.35, False, 0.45, True).IsDone():
        raise ValueError("无法生成三角化")

    ao_bounds, ao_voxels = bake_voxel_ao(occt, faces, box)
    brep = io.BytesIO()
    # 格式 4 可由应用随附的 OCCT 7.9.2 读取，包含三角化和法向。
    occt["BinTools"].Write_s(scene, brep, True, True, occt["BinTools_FormatVersion_VERSION_4"])
    if not brep.getbuffer().nbytes:
        raise ValueError("无法写入 BREP")
    save_package(occt, target, palette, indices, brep, ao_bounds, ao_voxels)
    min_ao = min(ao_voxels)
    max_ao = max(ao_voxels)
    return (
        f"[模型缓存] {source.name}: {len(indices)} 面 / {len(palette)} 色 / "
        f"剔除 {removed} 个无限参考面 / 32³ AO [{min_ao}..{max_ao}]"
    )


_WORKER_OCCT = None


def _worker_init(site_dir_str):
    global _WORKER_OCCT
    _WORKER_OCCT = _init_occt(Path(site_dir_str) if site_dir_str else None)


def _worker_convert(pair):
    source_str, target_str = pair
    return convert(_WORKER_OCCT, Path(source_str), Path(target_str))


def main():
    options = parse_args()
    pairs = []
    for line in options.job.read_text(encoding="utf-8-sig").splitlines():
        source, separator, target = line.partition("|")
        if not line.strip():
            continue
        if not separator or not source or not target:
            raise ValueError("模型转换清单必须按 源STEP|目标CAD 填写")
        pairs.append((source, target))

    if not pairs:
        return

    workers = max(1, min(options.workers, len(pairs)))
    if workers == 1:
        occt = _init_occt(options.site_dir)
        for source_str, target_str in pairs:
            try:
                print(convert(occt, Path(source_str), Path(target_str)), flush=True)
            except Exception as error:
                raise SystemExit(f"[模型缓存] {source_str}: {error}") from error
        return

    site_str = str(options.site_dir) if options.site_dir else ""
    with ProcessPoolExecutor(max_workers=workers, initializer=_worker_init, initargs=(site_str,)) as executor:
        futures = [(src, executor.submit(_worker_convert, (src, dst))) for src, dst in pairs]
        for src, future in futures:
            try:
                print(future.result(), flush=True)
            except Exception as error:
                raise SystemExit(f"[模型缓存] {src}: {error}") from error


if __name__ == "__main__":
    main()
