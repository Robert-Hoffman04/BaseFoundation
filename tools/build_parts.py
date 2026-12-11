#!/usr/bin/env python3
"""Generates BaseFoundation's 20m mega-grid foundation part models (.mu) and deck textures (.png).

Uses mu.py from ../VolumetricAsteroids/tools/vendor/io_object_mu (not part of this repo).
Coordinates in mu.py follow Blender's convention (Z up); mu.py converts them to Unity's (Y up, Z forward).
"""
import math, os, struct, sys, zlib

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MU_DIR = os.path.join(os.path.dirname(REPO), "VolumetricAsteroids", "tools", "vendor", "io_object_mu")
sys.path.insert(0, MU_DIR)
import mu  # noqa: E402

PARTS_OUT = os.path.join(REPO, "GameData", "BaseFoundation", "Parts")


def make_obj(name, pos=(0.0, 0.0, 0.0)):
    o = mu.MuObject()
    o.transform = mu.MuTransform()
    o.transform.name = name
    o.transform.localPosition = pos
    o.transform.localRotation = (1.0, 0.0, 0.0, 0.0)
    o.transform.localScale = (1.0, 1.0, 1.0)
    o.tag_and_layer = mu.MuTagLayer()
    o.tag_and_layer.tag = "Untagged"
    o.tag_and_layer.layer = 0
    return o


class MeshBuilder:
    def __init__(self):
        self.verts, self.uvs, self.normals, self.tris = [], [], [], []

    def quad(self, p0, p1, p2, p3, uv0, uv1, uv2, uv3, n):
        i = len(self.verts)
        for p, uv in ((p0, uv0), (p1, uv1), (p2, uv2), (p3, uv3)):
            self.verts.append(p)
            self.uvs.append(uv)
            self.normals.append(n)
        self.tris.append((i, i + 1, i + 2))
        self.tris.append((i, i + 2, i + 3))

    def tri(self, p0, p1, p2, uv0, uv1, uv2, n):
        i = len(self.verts)
        for p, uv in ((p0, uv0), (p1, uv1), (p2, uv2)):
            self.verts.append(p)
            self.uvs.append(uv)
            self.normals.append(n)
        self.tris.append((i, i + 1, i + 2))

    def build(self):
        m = mu.MuMesh()
        m.verts = self.verts
        m.uvs = self.uvs
        m.normals = self.normals
        m.submeshes = [self.tris]
        return m


def add_beveled_deck(b, w, d, h, bevel=0.35):
    """Rectangular foundation deck (Blender coords: X=width, Y=depth, Z=height), centered at origin."""
    hx, hy, hz = w * 0.5, d * 0.5, h * 0.5
    bx, by = hx - bevel, hy - bevel
    # Top face (UV mapped to top half of texture: v in [0.5, 1.0])
    b.quad((-hx, -hy, hz), (hx, -hy, hz), (hx, hy, hz), (-hx, hy, hz),
           (0, 0.5), (1, 0.5), (1, 1), (0, 1), (0, 0, 1))
    # Bottom face (beveled inward slightly, UV in bottom half [0.0, 0.45])
    b.quad((-bx, by, -hz), (bx, by, -hz), (bx, -by, -hz), (-bx, -by, -hz),
           (0, 0), (1, 0), (1, 0.4), (0, 0.4), (0, 0, -1))
    # 4 sides (hazard band + structural skirt: v in [0.0, 0.5])
    sides = [
        ((-hx, -hy, hz), (-bx, -by, -hz), (bx, -by, -hz), (hx, -hy, hz), (0, -1, 0)),
        ((hx, -hy, hz), (bx, -by, -hz), (bx, by, -hz), (hx, hy, hz), (1, 0, 0)),
        ((hx, hy, hz), (bx, by, -hz), (-bx, by, -hz), (-hx, hy, hz), (0, 1, 0)),
        ((-hx, hy, hz), (-bx, by, -hz), (-bx, -by, -hz), (-hx, -hy, hz), (-1, 0, 0)),
    ]
    for p0, p1, p2, p3, n in sides:
        b.quad(p0, p1, p2, p3, (0, 0.5), (0, 0), (1, 0), (1, 0.5), n)


def add_octagon_pad(b, flat_to_flat, h, bevel=0.5):
    """Octagonal landing pad (flat-to-flat = 30 m), Z in [-h/2, +h/2]."""
    hz = h * 0.5
    r_top = (flat_to_flat * 0.5) / math.cos(math.pi / 8.0)
    r_bot = r_top - bevel
    pts_top = []
    pts_bot = []
    for k in range(8):
        ang = (k + 0.5) * (math.pi / 4.0)
        pts_top.append((r_top * math.cos(ang), r_top * math.sin(ang), hz))
        pts_bot.append((r_bot * math.cos(ang), r_bot * math.sin(ang), -hz))
    # Top fan (mapped to [0,1] x [0.5,1.0])
    for k in range(8):
        p1, p2 = pts_top[k], pts_top[(k + 1) % 8]
        uv1 = (0.5 + p1[0] / (2 * r_top), 0.75 + p1[1] / (4 * r_top))
        uv2 = (0.5 + p2[0] / (2 * r_top), 0.75 + p2[1] / (4 * r_top))
        b.tri((0, 0, hz), p1, p2, (0.5, 0.75), uv1, uv2, (0, 0, 1))
    # Bottom fan
    for k in range(8):
        p1, p2 = pts_bot[(k + 1) % 8], pts_bot[k]
        b.tri((0, 0, -hz), p1, p2, (0.5, 0.2), (0, 0), (1, 0), (0, 0, -1))
    # 8 sides
    for k in range(8):
        k2 = (k + 1) % 8
        ang = (k + 1) * (math.pi / 4.0)
        n = (math.cos(ang), math.sin(ang), 0.0)
        b.quad(pts_top[k], pts_bot[k], pts_bot[k2], pts_top[k2],
               (0, 0.5), (0, 0), (1, 0), (1, 0.5), n)


def add_polygon_deck(b, pts_2d, h, bevel=0.35):
    """Arbitrary convex 2D polygon deck (CCW points in XY) extruded to Z in [-h/2, +h/2] with beveled bottom."""
    hz = h * 0.5
    cx = sum(p[0] for p in pts_2d) / len(pts_2d)
    cy = sum(p[1] for p in pts_2d) / len(pts_2d)
    minx = min(p[0] for p in pts_2d); maxx = max(p[0] for p in pts_2d)
    miny = min(p[1] for p in pts_2d); maxy = max(p[1] for p in pts_2d)
    spanx = max(1e-3, maxx - minx); spany = max(1e-3, maxy - miny)

    top = [(x, y, hz) for x, y in pts_2d]
    bot = []
    for x, y in pts_2d:
        dx, dy = x - cx, y - cy
        l = math.hypot(dx, dy)
        s = max(0.2, (l - bevel) / l) if l > 1e-4 else 1.0
        bot.append((cx + dx * s, cy + dy * s, -hz))

    def uv_top(p):
        return ((p[0] - minx) / spanx, 0.5 + 0.5 * (p[1] - miny) / spany)

    c_top = (cx, cy, hz)
    c_bot = (cx, cy, -hz)
    n_pts = len(pts_2d)
    for k in range(n_pts):
        k2 = (k + 1) % n_pts
        b.tri(c_top, top[k], top[k2], uv_top(c_top), uv_top(top[k]), uv_top(top[k2]), (0, 0, 1))
        b.tri(c_bot, bot[k2], bot[k], (0.5, 0.2), (0, 0), (1, 0), (0, 0, -1))
        ex, ey = pts_2d[k2][0] - pts_2d[k][0], pts_2d[k2][1] - pts_2d[k][1]
        el = max(1e-5, math.hypot(ex, ey))
        # Outward normal for CCW polygon is (ey, -ex, 0)
        n = (ey / el, -ex / el, 0.0)
        b.quad(top[k], bot[k], bot[k2], top[k2], (0, 0.5), (0, 0), (1, 0), (1, 0.5), n)


def add_ramp(b, w, length, h):
    """Sloped rover ramp: high edge at Y = -length/2 (Z = +h/2 to -h/2), tapering down to Z = -h/2 at Y = +length/2."""
    hx, hy, hz = w * 0.5, length * 0.5, h * 0.5
    tip_z = -hz + 0.08
    # Sloped top deck
    slope_len = math.hypot(length, hz - tip_z)
    ny = (hz - tip_z) / slope_len
    nz = length / slope_len
    b.quad((-hx, -hy, hz), (hx, -hy, hz), (hx, hy, tip_z), (-hx, hy, tip_z),
           (0, 0.5), (1, 0.5), (1, 1), (0, 1), (0, ny, nz))
    # Bottom
    b.quad((-hx, hy, -hz), (hx, hy, -hz), (hx, -hy, -hz), (-hx, -hy, -hz),
           (0, 0), (1, 0), (1, 0.4), (0, 0.4), (0, 0, -1))
    # Back vertical face (connects to platform edge at Y = -hy)
    b.quad((-hx, -hy, hz), (-hx, -hy, -hz), (hx, -hy, -hz), (hx, -hy, hz),
           (0, 0.5), (0, 0), (1, 0), (1, 0.5), (0, -1, 0))
    # Front lip (at Y = +hy)
    b.quad((hx, hy, tip_z), (hx, hy, -hz), (-hx, hy, -hz), (-hx, hy, tip_z),
           (0, 0.5), (0, 0), (1, 0), (1, 0.5), (0, 1, 0))
    # Left & right side walls
    b.quad((-hx, hy, tip_z), (-hx, hy, -hz), (-hx, -hy, -hz), (-hx, -hy, hz),
           (0, 0.5), (0, 0), (1, 0), (1, 0.5), (-1, 0, 0))
    b.quad((hx, -hy, hz), (hx, -hy, -hz), (hx, hy, -hz), (hx, hy, tip_z),
           (0, 0.5), (0, 0), (1, 0), (1, 0.5), (1, 0, 0))


def write_png(path, w, h, pixel):
    raw = b"".join(b"\0" + bytes(c for x in range(w) for c in pixel(x, y)) for y in range(h))
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xffffffff)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def deck_texel(x, y, pad=False):
    """256x256 texture: top half (v in [0.5, 1]) is plated deck + hazard border; bottom half is dark girder skirt."""
    v = 1.0 - (y + 0.5) / 256.0
    u = (x + 0.5) / 256.0
    if v >= 0.5:
        dv = (v - 0.5) * 2.0  # [0, 1] across top deck
        if pad:
            dx, dy = u - 0.5, dv - 0.5
            r = math.hypot(dx, dy)
            if 0.36 < r < 0.42:
                return (225, 175, 25) if (x + y) // 8 % 2 else (40, 42, 46)
            if 0.16 < r < 0.20:
                return (220, 175, 35)
            if abs(dx) < 0.015 and r < 0.16 or abs(dy) < 0.015 and r < 0.16:
                return (220, 175, 35)
        else:
            # Perimeter yellow/black hazard trim
            edge = min(u, 1.0 - u, dv, 1.0 - dv)
            if edge < 0.045:
                return (225, 175, 25) if (x + y) // 8 % 2 else (38, 40, 44)
        # Industrial steel deck grid
        grid = (x % 32 == 0) or (y % 32 == 0)
        g = 86 if grid else (132 + (10 if (x // 32 + y // 32) % 2 else 0))
        return (g, g + 2, g + 6)
    else:
        # Side skirt: top hazard strip + dark structural ribs
        if v > 0.43:
            return (220, 170, 25) if (x + y) // 8 % 2 else (35, 37, 40)
        rib = (x % 16 < 3) or (y % 32 < 3)
        g = 52 if rib else 74
        return (g, g + 2, g + 5)


def write_part(name, builder, tex_name, pad_tex=False):
    out_dir = os.path.join(PARTS_OUT, name)
    os.makedirs(out_dir, exist_ok=True)
    m = mu.Mu(name)
    root = make_obj(name)
    mesh = builder.build()

    body = make_obj("deck")
    body.shared_mesh = mesh
    body.renderer = mu.MuRenderer()
    body.renderer.materials = [0]

    col = make_obj("collider")
    col.collider = mu.MuColliderMesh(True)
    col.collider.isTrigger = 0
    col.collider.convex = 1
    col.collider.mesh = mesh

    root.children = [body, col]

    mat = mu.MuMaterial()
    mat.name, mat.shaderName = name, "KSP/Diffuse"
    mat.colorProperties = {"_Color": (1.0, 1.0, 1.0, 1.0)}
    t = mu.MuMatTex()
    t.index, t.scale, t.offset = 0, (1.0, 1.0), (0.0, 0.0)
    mat.textureProperties = {"_MainTex": t}

    tex = mu.MuTexture()
    tex.name, tex.type = tex_name, 0

    m.obj, m.materials, m.textures = root, [mat], [tex]
    mu_path = os.path.join(out_dir, name + ".mu")
    m.write(mu_path)
    write_png(os.path.join(out_dir, tex_name), 256, 256, lambda x, y: deck_texel(x, y, pad=pad_tex))
    check = mu.Mu().read(mu_path)
    print(f"wrote {name}.mu: {len(mesh.verts)} verts, {len(mesh.submeshes[0])} tris, children={[c.transform.name for c in check.obj.children]}")


def main():
    # Uniform 1.5 m deck thickness across ALL 11 parts so every combination of sizes aligns 100% flush on top!
    H = 1.5

    # ---- 20m grid set ----
    b20 = MeshBuilder(); add_beveled_deck(b20, 20.0, 20.0, H)
    write_part("BF_Platform_20m", b20, "BF_Deck.png", pad_tex=False)

    b40 = MeshBuilder(); add_beveled_deck(b40, 40.0, 40.0, H)
    write_part("BF_Platform_40m", b40, "BF_Deck.png", pad_tex=False)

    bpad = MeshBuilder(); add_octagon_pad(bpad, 30.0, H)
    write_part("BF_LandingPad_30m", bpad, "BF_Pad.png", pad_tex=True)

    bramp = MeshBuilder(); add_ramp(bramp, 20.0, 20.0, H)
    write_part("BF_Ramp_20m", bramp, "BF_Deck.png", pad_tex=False)

    # ---- Double-size mega set (80m platform, 60m pad, 40m ramp) ----
    b80 = MeshBuilder(); add_beveled_deck(b80, 80.0, 80.0, H, bevel=0.5)
    write_part("BF_Platform_80m", b80, "BF_Deck.png", pad_tex=False)

    bpad60 = MeshBuilder(); add_octagon_pad(bpad60, 60.0, H, bevel=0.5)
    write_part("BF_LandingPad_60m", bpad60, "BF_Pad.png", pad_tex=True)

    bramp40 = MeshBuilder(); add_ramp(bramp40, 40.0, 40.0, H)
    write_part("BF_Ramp_40m", bramp40, "BF_Deck.png", pad_tex=False)

    # ---- Right-triangle corner decks (20m and 40m legs) ----
    btri20 = MeshBuilder(); add_polygon_deck(btri20, [(-10.0, -10.0), (10.0, -10.0), (-10.0, 10.0)], H)
    write_part("BF_Triangle_20m", btri20, "BF_Deck.png", pad_tex=False)

    btri40 = MeshBuilder(); add_polygon_deck(btri40, [(-20.0, -20.0), (20.0, -20.0), (-20.0, 20.0)], H, bevel=0.4)
    write_part("BF_Triangle_40m", btri40, "BF_Deck.png", pad_tex=False)

    # ---- Equilateral 60-degree triangle decks (20m and 40m sides, centered at centroid) ----
    h20 = 20.0 * math.sqrt(3.0) / 2.0
    bequi20 = MeshBuilder(); add_polygon_deck(bequi20, [(-10.0, -h20 / 3.0), (10.0, -h20 / 3.0), (0.0, 2.0 * h20 / 3.0)], H)
    write_part("BF_EquiTriangle_20m", bequi20, "BF_Deck.png", pad_tex=False)

    h40 = 40.0 * math.sqrt(3.0) / 2.0
    bequi40 = MeshBuilder(); add_polygon_deck(bequi40, [(-20.0, -h40 / 3.0), (20.0, -h40 / 3.0), (0.0, 2.0 * h40 / 3.0)], H, bevel=0.4)
    write_part("BF_EquiTriangle_40m", bequi40, "BF_Deck.png", pad_tex=False)


if __name__ == "__main__":
    main()
