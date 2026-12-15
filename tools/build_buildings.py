#!/usr/bin/env python3
"""Generates BaseFoundation's building models (.mu) and their shared procedural textures (.png).

Output: GameData/BaseFoundation/Parts/Buildings/Assets/. Uses mu.py from
../VolumetricAsteroids/tools/vendor/io_object_mu (not part of this repo) and numpy.
Coordinates follow Blender's convention (Z up, Y = Unity forward); mu.py converts to Unity's.
Every building has its origin at the centre of its footprint on the floor (the deck top).
"""
import math, os, struct, sys, zlib
from contextlib import contextmanager

import numpy as np

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(REPO), "VolumetricAsteroids", "tools", "vendor", "io_object_mu"))
import mu  # noqa: E402

OUT = os.path.join(REPO, "GameData", "BaseFoundation", "Parts", "Buildings", "Assets")


# ----------------------------------------------------------------------------------------------- vector helpers
def add(a, b): return (a[0] + b[0], a[1] + b[1], a[2] + b[2])
def sub(a, b): return (a[0] - b[0], a[1] - b[1], a[2] - b[2])
def mul(a, s): return (a[0] * s, a[1] * s, a[2] * s)
def dot(a, b): return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
def cross(a, b): return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])
def norm(a):
    l = math.sqrt(dot(a, a))
    return (a[0] / l, a[1] / l, a[2] / l) if l > 1e-9 else (0.0, 0.0, 1.0)


def rot_z(a):
    c, s = math.cos(a), math.sin(a)
    return ((c, -s, 0), (s, c, 0), (0, 0, 1))


def rot_x(a):
    c, s = math.cos(a), math.sin(a)
    return ((1, 0, 0), (0, c, -s), (0, s, c))


def rot_y(a):
    c, s = math.cos(a), math.sin(a)
    return ((c, 0, s), (0, 1, 0), (-s, 0, c))


def mat_mul(A, B):
    return tuple(tuple(sum(A[i][k] * B[k][j] for k in range(3)) for j in range(3)) for i in range(3))


def apply(R, v): return (dot(R[0], v), dot(R[1], v), dot(R[2], v))


IDENT = ((1, 0, 0), (0, 1, 0), (0, 0, 1))


# ----------------------------------------------------------------------------------------------- model builder
class Model:
    """Geometry grouped by material, plus box colliders. All geometry passes through the current transform."""

    def __init__(self, name):
        self.name = name
        self.parts = {}  # material -> (verts, uvs, normals, tris)
        self.colliders = []  # (center, size) in model coords
        self.empties = []  # (name, pos, quaternion wxyz)
        self.R, self.t = IDENT, (0.0, 0.0, 0.0)
        self.meta = {}  # material -> per-triangle (primitive group id, expectation), for validate()
        self.ngroups, self.cur = 0, (0, "flat")
        self.gname = {0: "raw quad"}

    @contextmanager
    def group(self, expect):
        """Tag the triangles emitted inside with a fresh primitive id. expect: "out" (closed convex solid, faces point
        away from its centroid), "in" (seen from inside) or "flat" (open sheet: only the winding is checked)."""
        old = self.cur
        self.ngroups += 1
        self.cur = (self.ngroups, expect)
        yield
        self.cur = old

    @contextmanager
    def xform(self, R=IDENT, t=(0, 0, 0)):
        oR, ot = self.R, self.t
        self.R = mat_mul(oR, R)
        self.t = add(ot, apply(oR, t))
        yield
        self.R, self.t = oR, ot

    def _buf(self, mat):
        if mat not in self.parts:
            self.parts[mat] = ([], [], [], [])
        return self.parts[mat]

    def poly(self, mat, pts, uvs, ns):
        """Convex polygon, CCW seen from outside (fan triangulated)."""
        v, u, n, t = self._buf(mat)
        i = len(v)
        for p, uv, nn in zip(pts, uvs, ns):
            v.append(add(apply(self.R, p), self.t))
            u.append(uv)
            n.append(norm(apply(self.R, nn)))
        meta = self.meta.setdefault(mat, [])
        for k in range(1, len(pts) - 1):
            t.append((i, i + k, i + k + 1))
            meta.append(self.cur)

    def quad(self, mat, p0, p1, p2, p3, tile=4.0, uv=None, n=None, ns=None, uoff=0.0, voff=0.0):
        """Flat quad CCW from outside; UVs planar in metres / tile unless given."""
        if n is None:
            n = norm(cross(sub(p1, p0), sub(p3, p0)))
        if uv is None:
            e1 = norm(sub(p1, p0))
            e2 = norm(cross(n, e1))
            uv = [((dot(sub(p, p0), e1)) / tile + uoff, (dot(sub(p, p0), e2)) / tile + voff) for p in (p0, p1, p2, p3)]
        self.poly(mat, [p0, p1, p2, p3], uv, ns or [n] * 4)

    def collider(self, c, size):
        self.colliders.append((add(apply(self.R, c), self.t), tuple(abs(x) for x in apply(self.R, size))))

    def empty(self, name, pos, q=(1.0, 0.0, 0.0, 0.0)):
        self.empties.append((name, add(apply(self.R, pos), self.t), q))


# ----------------------------------------------------------------------------------------------- primitives
def prim(expect):
    """Runs a primitive inside its own validation group (lathe: "in" when inside=True)."""
    def wrap(fn):
        def f(m, *a, **k):
            e = expect
            if expect == "lathe":
                # only a closed profile (ends on the axis) or a plain cylinder wall bounds a convex region; other
                # profiles (dishes, fan cowls) are open sheets whose normals come from the profile direction
                prof = a[1]
                convex = (prof[0][0] < 1e-6 and prof[-1][0] < 1e-6) or len({r for r, _ in prof}) == 1
                e = ("in" if k.get("inside") else "out") if convex else "flat"
            import inspect
            caller = inspect.stack()[1]
            with m.group(e):
                m.gname[m.ngroups] = f"{fn.__name__}@{caller.function}:{caller.lineno}"
                return fn(m, *a, **k)
        f.__name__ = fn.__name__
        return f
    return wrap


@prim("out")
def box(m, mat, x0, x1, y0, y1, z0, z1, tile=4.0, top=True, bottom=False, sides=True, col=False):
    if top:
        m.quad(mat, (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1), tile, uoff=x0 / tile, voff=y0 / tile)
    if bottom:
        m.quad(mat, (x0, y1, z0), (x1, y1, z0), (x1, y0, z0), (x0, y0, z0), tile)
    if sides:
        m.quad(mat, (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1), tile, uoff=x0 / tile, voff=z0 / tile)
        m.quad(mat, (x1, y0, z0), (x1, y1, z0), (x1, y1, z1), (x1, y0, z1), tile, uoff=y0 / tile, voff=z0 / tile)
        m.quad(mat, (x1, y1, z0), (x0, y1, z0), (x0, y1, z1), (x1, y1, z1), tile, uoff=-x1 / tile, voff=z0 / tile)
        m.quad(mat, (x0, y1, z0), (x0, y0, z0), (x0, y0, z1), (x0, y1, z1), tile, uoff=-y1 / tile, voff=z0 / tile)
    if col:
        m.collider(((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2), (x1 - x0, y1 - y0, z1 - z0))


@prim("out")
def beam(m, mat, p0, p1, w, h=None, tile=2.0, caps=True):
    """Rectangular bar from p0 to p1 (w across, h up-ish)."""
    h = h or w
    d = sub(p1, p0)
    L = math.sqrt(dot(d, d))
    if L < 1e-6:
        return
    a = norm(d)
    ref = (0, 0, 1) if abs(a[2]) < 0.9 else (1, 0, 0)
    s = norm(cross(a, ref))
    u = cross(s, a)
    hs, hu = mul(s, w / 2), mul(u, h / 2)
    c = [add(add(p, mul(hs, sx)), mul(hu, sy)) for p in (p0, p1) for sx, sy in ((-1, -1), (1, -1), (1, 1), (-1, 1))]
    # c[0..3] at p0 ring, c[4..7] at p1 ring
    for k in range(4):
        k2 = (k + 1) % 4
        n = norm(sub(add(c[k], c[k2]), mul(p0, 2)))
        # the (s, u) ring runs clockwise seen from p1, so each side goes k -> k+4 -> k2+4 -> k2 to face outward
        m.quad(mat, c[k], c[k + 4], c[k2 + 4], c[k2], uv=[(0, 0), (0, L / tile), (w / tile, L / tile), (w / tile, 0)], n=n)
    if caps:
        m.quad(mat, c[0], c[1], c[2], c[3], tile, n=mul(a, -1))
        m.quad(mat, c[7], c[6], c[5], c[4], tile, n=a)


@prim("lathe")
def lathe(m, mat, prof, segs=32, cx=0.0, cy=0.0, a0=0.0, a1=2 * math.pi, tile=4.0, inside=False, smooth=True, vscale=None):
    """Surface of revolution about the vertical axis. prof: [(r, z), ...] bottom to top."""
    # Arc length along profile for V
    vs = [0.0]
    for i in range(1, len(prof)):
        vs.append(vs[-1] + math.hypot(prof[i][0] - prof[i - 1][0], prof[i][1] - prof[i - 1][1]))
    rmax = max(r for r, _ in prof)
    for k in range(segs):
        b0 = a0 + (a1 - a0) * k / segs
        b1 = a0 + (a1 - a0) * (k + 1) / segs
        for i in range(len(prof) - 1):
            (r0, z0), (r1, z1) = prof[i], prof[i + 1]
            # profile normal (outward) in (r, z): perpendicular of (dr, dz)
            dr, dz = r1 - r0, z1 - z0
            ln = math.hypot(dr, dz) or 1.0
            nr, nz = dz / ln, -dr / ln
            P = lambda r, z, b: (cx + r * math.cos(b), cy + r * math.sin(b), z)
            Nn = lambda b: (nr * math.cos(b), nr * math.sin(b), nz)
            pts = [P(r0, z0, b0), P(r0, z0, b1), P(r1, z1, b1), P(r1, z1, b0)]
            if (r0 < 1e-6 and r1 < 1e-6):
                continue
            uu0, uu1 = b0 * rmax / tile, b1 * rmax / tile
            vv0, vv1 = vs[i] / tile, vs[i + 1] / tile
            if vscale is not None:
                vv0, vv1 = vs[i] / vs[-1] * vscale, vs[i + 1] / vs[-1] * vscale
            uvs = [(uu0, vv0), (uu1, vv0), (uu1, vv1), (uu0, vv1)]
            ns = [Nn(b0), Nn(b1), Nn(b1), Nn(b0)] if smooth else [Nn((b0 + b1) / 2)] * 4
            if not inside:
                if r1 < 1e-6:
                    m.poly(mat, pts[:3], uvs[:3], ns[:3])
                elif r0 < 1e-6:
                    m.poly(mat, [pts[0], pts[2], pts[3]], [uvs[0], uvs[2], uvs[3]], [ns[0], ns[2], ns[3]])
                else:
                    m.poly(mat, pts, uvs, ns)
            else:
                ri = [pts[3], pts[2], pts[1], pts[0]]
                m.poly(mat, ri, [uvs[3], uvs[2], uvs[1], uvs[0]], [mul(x, -1) for x in (ns[3], ns[2], ns[1], ns[0])])


@prim("flat")
def disc(m, mat, r, z, segs=32, cx=0.0, cy=0.0, up=True, tile=4.0):
    for k in range(segs):
        b0, b1 = 2 * math.pi * k / segs, 2 * math.pi * (k + 1) / segs
        p0 = (cx + r * math.cos(b0), cy + r * math.sin(b0), z)
        p1 = (cx + r * math.cos(b1), cy + r * math.sin(b1), z)
        c = (cx, cy, z)
        uv = lambda p: ((p[0]) / tile, (p[1]) / tile)
        if up:
            m.poly(mat, [c, p0, p1], [uv(c), uv(p0), uv(p1)], [(0, 0, 1)] * 3)
        else:
            m.poly(mat, [c, p1, p0], [uv(c), uv(p1), uv(p0)], [(0, 0, -1)] * 3)


def cylinder(m, mat, r, z0, z1, segs=24, cx=0.0, cy=0.0, top=True, bottom=False, tile=4.0, capmat=None):
    lathe(m, mat, [(r, z0), (r, z1)], segs, cx, cy, tile=tile)
    if top:
        disc(m, capmat or mat, r, z1, segs, cx, cy, True, tile)
    if bottom:
        disc(m, capmat or mat, r, z0, segs, cx, cy, False, tile)


def pipe(m, mat, p0, p1, r, segs=10):
    """Round pipe between two points."""
    d = sub(p1, p0)
    L = math.sqrt(dot(d, d))
    a = norm(d)
    ref = (0, 0, 1) if abs(a[2]) < 0.9 else (1, 0, 0)
    s = norm(cross(a, ref))
    u = cross(a, s)
    # proper rotation (det +1, no mirroring) whose Z = a, X = s, Y = u
    R = ((s[0], u[0], a[0]), (s[1], u[1], a[1]), (s[2], u[2], a[2]))
    with m.xform(R, p0):
        lathe(m, mat, [(r, 0), (r, L)], segs, tile=2.0)


def ring_rail(m, mat, r, z, segs=32, posts=16, cx=0.0, cy=0.0, h=1.1):
    """Circular railing: posts + top and mid rails."""
    for k in range(segs):
        b0, b1 = 2 * math.pi * k / segs, 2 * math.pi * (k + 1) / segs
        for zz in (z + h, z + h * 0.5):
            beam(m, mat, (cx + r * math.cos(b0), cy + r * math.sin(b0), zz), (cx + r * math.cos(b1), cy + r * math.sin(b1), zz), 0.07, caps=False)
    for k in range(posts):
        b = 2 * math.pi * k / posts
        beam(m, mat, (cx + r * math.cos(b), cy + r * math.sin(b), z), (cx + r * math.cos(b), cy + r * math.sin(b), z + h), 0.08)


def railing(m, mat, p0, p1, h=1.1, spacing=1.5):
    """Straight railing along p0->p1 at their height."""
    d = sub(p1, p0)
    L = math.sqrt(dot(d, d))
    n = max(1, int(round(L / spacing)))
    for zz in (h, h * 0.5):
        beam(m, mat, add(p0, (0, 0, zz)), add(p1, (0, 0, zz)), 0.07)
    for i in range(n + 1):
        p = add(p0, mul(d, i / n))
        beam(m, mat, p, add(p, (0, 0, h)), 0.08)
    beam(m, "hazard", add(p0, (0, 0, 0.0)), add(p1, (0, 0, 0.0)), 0.15, 0.12)  # toe board


@prim("flat")
def window_band(m, x0, y0, x1, y1, z0, z1, pane=1.6, out=0.04, frame=True):
    """Windows on a vertical wall from (x0,y0) to (x1,y1) (wall's outside is to the right of travel direction),
    as a glass strip just proud of the wall plus a metal frame and sill."""
    d = (x1 - x0, y1 - y0, 0)
    L = math.hypot(d[0], d[1])
    a = norm(d)
    n = (a[1], -a[0], 0)  # outward
    o = mul(n, out)
    p0 = add((x0, y0, z0), o)
    p1 = add((x1, y1, z0), o)
    panes = max(1, round(L / pane))
    m.quad("window", p0, p1, add(p1, (0, 0, z1 - z0)), add(p0, (0, 0, z1 - z0)),
           uv=[(0, 0), (panes / 4.0, 0), (panes / 4.0, 1), (0, 1)], n=n)
    if frame:
        f = mul(n, out + 0.08)
        q0, q1 = add((x0, y0, 0), f), add((x1, y1, 0), f)
        beam(m, "metal", add(q0, (0, 0, z1)), add(q1, (0, 0, z1)), 0.18, 0.18)
        beam(m, "metal", add(q0, (0, 0, z0)), add(q1, (0, 0, z0)), 0.22, 0.14)
        for i in range(panes + 1):
            q = add(q0, mul(sub(q1, q0), i / panes))
            beam(m, "metal", add(q, (0, 0, z0)), add(q, (0, 0, z1)), 0.1 if 0 < i < panes else 0.18, 0.1)


@prim("flat")
def decal(m, mat, x0, y0, x1, y1, z0, z1, out=0.05, urep=1.0, vrep=1.0):
    """Flat textured panel (door, sign, solar) on a vertical wall, outside to the right of travel direction."""
    a = norm((x1 - x0, y1 - y0, 0))
    n = (a[1], -a[0], 0)
    o = mul(n, out)
    p0, p1 = add((x0, y0, z0), o), add((x1, y1, z0), o)
    m.quad(mat, p0, p1, add(p1, (0, 0, z1 - z0)), add(p0, (0, 0, z1 - z0)),
           uv=[(0, 0), (urep, 0), (urep, vrep), (0, vrep)], n=n)


def door_frame(m, x0, y0, x1, y1, z0, z1, out=0.05, w=0.35):
    a = norm((x1 - x0, y1 - y0, 0))
    n = (a[1], -a[0], 0)
    o = mul(n, out + w / 2 - SINK)  # back face buried in the wall, off the wall plane
    p0, p1 = add((x0, y0, z0), o), add((x1, y1, z0), o)
    beam(m, "hazard", p0, add(p0, (0, 0, z1 - z0)), w, w)
    beam(m, "hazard", p1, add(p1, (0, 0, z1 - z0)), w, w)
    beam(m, "hazard", add(p0, (0, 0, z1 - z0)), add(p1, (0, 0, z1 - z0)), w, w)


def lamp(m, p, r=0.25):
    lathe(m, "lamp", [(0.0, p[2] - r), (r * 0.8, p[2] - r * 0.6), (r, p[2]), (r * 0.8, p[2] + r * 0.6), (0.0, p[2] + r)], 10, p[0], p[1])


def truss_mast(m, mat, x, y, z0, z1, half0, half1, bays, w=0.18):
    """Square lattice tower (tapered) with diagonal bracing."""
    def corner(i, z):
        t = (z - z0) / (z1 - z0)
        h = half0 + (half1 - half0) * t
        sx, sy = ((-1, -1), (1, -1), (1, 1), (-1, 1))[i]
        return (x + sx * h, y + sy * h, z)
    zs = [z0 + (z1 - z0) * k / bays for k in range(bays + 1)]
    for i in range(4):
        beam(m, mat, corner(i, z0), corner(i, z1), w * 1.5)
    for k in range(bays):
        za, zb = zs[k], zs[k + 1]
        for i in range(4):
            j = (i + 1) % 4
            beam(m, mat, corner(i, zb), corner(j, zb), w)
            if k % 2 == 0:
                beam(m, mat, corner(i, za), corner(j, zb), w * 0.8)
            else:
                beam(m, mat, corner(j, za), corner(i, zb), w * 0.8)
    for i in range(4):
        beam(m, mat, corner(i, z0), corner((i + 1) % 4, z0), w)


SINK = 0.03  # offset that keeps overlapping coplanar surfaces apart (must exceed ZGAP)


def vestibule(m, side, x_wall, z_floor=0.0, w=4.0, h=3.6, reach=10.0):
    """Airlock porch from the wall at |x| = x_wall out to |x| = reach (the corridor door node) on side +1/-1."""
    s = side
    x_wall = abs(x_wall)
    xa, xb = sorted((s * x_wall, s * reach))
    # the shell and its base start SINK below the floor so the base top clears the plinth top by a real gap (no
    # z-fighting where they overlap) without opening a slit under the shell
    box(m, "panel", xa, xb, -w / 2, w / 2, z_floor - SINK, z_floor + h, tile=2.0, col=True)
    box(m, "metal", xa - 0.0, xb, -w / 2 - 0.15, w / 2 + 0.15, z_floor + h, z_floor + h + 0.3, tile=2.0)
    # base: the building's plinth carried out under the porch, its top SINK below the plinth top
    box(m, "concrete", xa, xb, -w / 2 - 0.1, w / 2 + 0.1, 0.0, z_floor - SINK, tile=4.0)
    xe = s * reach
    # hatch on the outer face (outward normal = s*X); its sill is the plinth top, level with the corridor floor
    if s > 0:
        decal(m, "hatch", xe, -1.1, xe, 1.1, z_floor + 0.05, z_floor + 2.55, out=0.03)
        door_frame(m, xe, -1.25, xe, 1.25, z_floor, z_floor + 2.7, out=0.0, w=0.22)
    else:
        decal(m, "hatch", xe, 1.1, xe, -1.1, z_floor + 0.05, z_floor + 2.55, out=0.03)
        door_frame(m, xe, 1.25, xe, -1.25, z_floor, z_floor + 2.7, out=0.0, w=0.22)
    # porthole windows on the vestibule sides
    xm = (xa + xb) / 2
    window_band(m, xm - 0.6, -w / 2, xm + 0.6, -w / 2, z_floor + 1.6, z_floor + 2.6, pane=1.2)
    window_band(m, xm + 0.6, w / 2, xm - 0.6, w / 2, z_floor + 1.6, z_floor + 2.6, pane=1.2)
    lamp(m, (xe, 0.0, z_floor + h + 0.55), 0.18)


def roof_unit(m, x, y, z, sx=2.4, sy=1.6, sz=1.2):
    """HVAC box with fan grilles."""
    box(m, "panel", x - sx / 2, x + sx / 2, y - sy / 2, y + sy / 2, z, z + sz, tile=2.0)
    fr = min(0.5, sx / 4 - 0.05)  # fans never overlap
    for fx in (-sx / 4, sx / 4):
        lathe(m, "metal", [(fr, z + sz), (fr, z + sz + 0.18), (fr - 0.08, z + sz + 0.18), (0.0, z + sz + 0.08)], 16, x + fx, y)
    box(m, "metal", x - sx / 2 - 0.05, x + sx / 2 + 0.05, y - sy / 2 - 0.05, y + sy / 2 + 0.05, z, z + 0.15, tile=2.0, top=False)


# ----------------------------------------------------------------------------------------------- validation
ZGAP = 0.02  # same-facing surfaces closer than this that overlap would z-fight at building scale


def _tri_overlap_2d(A, B, shrink=0.01):
    """Separating-axis test for two 2D triangles (3x2 arrays); True when they overlap by more than `shrink` metres."""
    for T in (A, B):
        for i in range(3):
            e = T[(i + 1) % 3] - T[i]
            ax = np.array([-e[1], e[0]])
            l = np.linalg.norm(ax)
            if l < 1e-9:
                return False
            ax /= l
            pa, pb = A @ ax, B @ ax
            if pa.max() - shrink <= pb.min() or pb.max() - shrink <= pa.min():
                return False
    return True


def validate(model):
    """Fails generation on (1) triangles whose winding disagrees with their stored normal, (2) faces of a closed solid
    pointing into it (or out of an "in" lathe), (3) same-facing triangles of different primitives that overlap
    within ZGAP of each other's plane (z-fighting)."""
    errs = []
    V, N, F, G, E, M = [], [], [], [], [], []
    for mat, (verts, _, normals, tris) in model.parts.items():
        verts, normals = np.array(verts), np.array(normals)
        for (a, b, c), (gid, exp) in zip(tris, model.meta[mat]):
            V.append(verts[[a, b, c]]); N.append(normals[[a, b, c]].sum(0)); G.append(gid); E.append(exp); M.append(mat)
    V, N, G = np.array(V), np.array(N), np.array(G)
    fn = np.cross(V[:, 1] - V[:, 0], V[:, 2] - V[:, 0])
    area = np.linalg.norm(fn, axis=1)
    ok = area > 1e-10
    fn[ok] /= area[ok][:, None]
    N /= np.maximum(np.linalg.norm(N, axis=1), 1e-12)[:, None]
    for i in np.nonzero(ok & ((fn * N).sum(1) < 0.5))[0]:
        errs.append(f"winding vs normal: {M[i]} group {G[i]} tri at {V[i].mean(0).round(2)}")
    cen = V.mean(1)
    for gid in np.unique(G):
        idx = np.nonzero((G == gid) & ok)[0]
        exp = E[idx[0]] if len(idx) else "flat"
        if exp == "flat":
            continue
        gc = V[idx].reshape(-1, 3).mean(0)
        d = cen[idx] - gc
        dl = np.linalg.norm(d, axis=1)
        sgn = 1 if exp == "out" else -1
        bad = idx[(sgn * (fn[idx] * d).sum(1) < -0.02 * np.maximum(dl, 1e-6)) & (dl > 1e-4)]
        for i in bad:
            errs.append(f"faces {'into' if exp == 'out' else 'out of'} its solid: {M[i]} group {gid} tri at {cen[i].round(2)}")
    # z-fighting: bucket by quantised normal, then compare plane offsets within ZGAP
    beam = np.array([model.gname.get(g, "").startswith("beam@") for g in G])
    big = np.nonzero(ok & (area > 1e-4))[0]
    key = {}
    for i in big:
        key.setdefault(tuple(np.round(fn[i] * 50).astype(int)), []).append(i)
    zf = set()
    for ids in key.values():
        ids = np.array(ids)
        n0 = fn[ids].mean(0); n0 /= np.linalg.norm(n0)
        off = cen[ids] @ n0
        order = ids[np.argsort(off)]
        offs = np.sort(off)
        u = np.cross(n0, [0, 0, 1] if abs(n0[2]) < 0.9 else [1, 0, 0]); u /= np.linalg.norm(u)
        w = np.cross(n0, u)
        P = {}
        lo = cen[order]
        mn, mx = V[order].min(1), V[order].max(1)
        j0 = 0
        for a in range(len(order)):
            while offs[a] - offs[j0] > ZGAP:
                j0 += 1
            for b in range(j0, a):
                i, k = order[a], order[b]
                if G[i] == G[k] or (M[i] == M[k] and beam[i] and beam[k]):  # same-material bar joints (truss, rails) are one surface
                    continue
                if (mn[a] > mx[b] + 0.01).any() or (mn[b] > mx[a] + 0.01).any():
                    continue
                if _tri_overlap_2d(V[i] @ np.array([u, w]).T, V[k] @ np.array([u, w]).T):
                    pair = (min(G[i], G[k]), max(G[i], G[k]))
                    if pair not in zf:
                        zf.add(pair)
                        errs.append(f"z-fight: {M[i]} {model.gname.get(G[i])} vs {M[k]} {model.gname.get(G[k])} at {cen[i].round(2)} n {n0.round(2)}, gap {abs(offs[a] - offs[b]):.3f} m")
    if errs:
        import collections
        print(model.name, collections.Counter(e.split(":")[0] + " " + e.split(":")[1].split()[0] for e in errs))
        if os.environ.get("BF_NOFAIL"):
            print("  " + "\n  ".join(errs[:40])); return
        raise SystemExit(f"{model.name}: {len(errs)} geometry errors\n  " + "\n  ".join(errs[:25]))


# ----------------------------------------------------------------------------------------------- textures
TEX = 256


def write_png(path, img):
    img = np.clip(img, 0, 255).astype(np.uint8)
    h, w = img.shape[:2]
    ch = img.shape[2]
    raw = b"".join(b"\0" + img[y].tobytes() for y in range(h))
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xffffffff)
    ctype = 6 if ch == 4 else 2
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, ctype, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


rng = np.random.default_rng(1234)


def noise(scale=8, amp=1.0):
    """Tileable value noise (bilinear upsample of a random grid)."""
    g = rng.random((scale, scale))
    y, x = np.mgrid[0:TEX, 0:TEX] / TEX * scale
    x0, y0 = np.floor(x).astype(int), np.floor(y).astype(int)
    fx, fy = x - x0, y - y0
    fx, fy = fx * fx * (3 - 2 * fx), fy * fy * (3 - 2 * fy)
    x1, y1 = (x0 + 1) % scale, (y0 + 1) % scale
    v = (g[y0 % scale, x0 % scale] * (1 - fx) + g[y0 % scale, x1] * fx) * (1 - fy) + (g[y1, x0 % scale] * (1 - fx) + g[y1, x1] * fx) * fy
    return (v - 0.5) * amp


def grime():
    return noise(4, 1.0) * 0.6 + noise(16, 1.0) * 0.3 + noise(64, 1.0) * 0.15


def rgb(c, shade):
    return np.stack([c[0] * shade, c[1] * shade, c[2] * shade], axis=-1)


def tex_panel():
    """Off-white cladding, 2x2 m panels on a 4 m tile, recessed seams, rivets, light weathering."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    shade = 1.0 + grime() * 0.12
    # per-panel tone variation
    tone = np.array([[1.0, 0.96], [0.97, 1.02]])
    shade *= tone[(y // 128) % 2, (x // 128) % 2]
    seam = ((x % 128) < 3) | ((y % 128) < 3)
    shade = np.where(seam, 0.62, shade)
    edge = ((x % 128) == 3) | ((y % 128) == 3)
    shade = np.where(edge, shade * 1.08, shade)
    rivet = ((x % 128 - 10) % 24 < 3) & (((y % 128) - 9) % 110 < 3) | (((y % 128 - 10) % 24) < 3) & (((x % 128) - 9) % 110 < 3)
    shade = np.where(rivet & ~seam, shade * 0.82, shade)
    # streaks below seams
    streak = np.exp(-((y % 128) / 40.0)) * (noise(32, 1.0) > 0.15) * 0.08
    shade -= streak
    return rgb((226, 228, 230), shade)


def tex_metal():
    y, x = np.mgrid[0:TEX, 0:TEX]
    shade = 1.0 + grime() * 0.25 + noise(128, 1.0) * 0.05
    groove = (y % 32) < 2
    shade = np.where(groove, 0.7, shade)
    return rgb((92, 96, 104), shade)


def tex_ribbed():
    """Corrugated wall cladding (vertical ribs), mid grey-blue."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    rib = 0.85 + 0.2 * np.cos((x % 32) / 32.0 * 2 * np.pi)
    shade = rib * (1.0 + grime() * 0.15)
    shade = np.where((y % 128) < 2, 0.6, shade)
    return rgb((150, 160, 172), shade)


def tex_accent():
    y, x = np.mgrid[0:TEX, 0:TEX]
    shade = 1.0 + grime() * 0.15
    shade = np.where((y % 128) < 2, 0.7, shade)
    return rgb((222, 112, 32), shade)


def tex_hazard():
    y, x = np.mgrid[0:TEX, 0:TEX]
    stripe = ((x + y) // 32) % 2 == 0
    base = np.where(stripe[..., None], np.array([232, 180, 30]), np.array([36, 38, 42]))
    return base * (1.0 + grime()[..., None] * 0.15)


def tex_window():
    """4 panes per tile horizontally, each with a frame; glass reflective dark blue with interior hints."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    px = x % 64
    frame = (px < 4) | (px > 59) | (y < 8) | (y > 247)
    mull = (np.abs(y - 150) < 2)
    grad = 0.55 + 0.6 * (y / TEX)  # sky reflection brighter at top (y=0 is top row in PNG -> v=1)
    refl = ((px + (TEX - y) * 0.6) % 90 < 18) * 0.25
    glass = rgb((48, 78, 112), grad + refl)
    img = np.where((frame | mull)[..., None], np.array([70, 74, 82]), glass)
    return img


def tex_window_emit():
    """Warm interior light, varying per pane (some dim, one with blinds)."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    pane = x // 64
    px = x % 64
    frame = (px < 4) | (px > 59) | (y < 8) | (y > 247) | (np.abs(y - 150) < 2)
    level = np.array([0.85, 0.45, 0.95, 0.65])[pane]
    blinds = (pane == 1) & (y < 120) & ((y % 8) < 5)
    e = np.where(frame, 0.0, level * (0.75 + 0.25 * (y / TEX)))
    e = np.where(blinds, 0.12, e)
    return rgb((255, 214, 150), e)


def tex_glass():
    """Greenhouse glazing: green-tinted panes, white mullion grid (8x8 panes per tile)."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    frame = ((x % 32) < 3) | ((y % 32) < 3)
    leaf = noise(32, 1.0) + noise(8, 1.0) * 0.5
    glass = rgb((70, 120, 92), 0.9 + leaf * 0.5 + 0.2 * (y / TEX))
    return np.where(frame[..., None], np.array([214, 220, 224]), glass)


def tex_glass_emit():
    y, x = np.mgrid[0:TEX, 0:TEX]
    frame = ((x % 32) < 3) | ((y % 32) < 3)
    leaf = noise(32, 1.0) + noise(8, 1.0) * 0.5
    e = np.where(frame, 0.0, 0.35 + leaf * 0.35)
    return rgb((150, 255, 170), e)


def tex_door():
    """Big roll-up / segmented door: horizontal slats, hazard band along the bottom, a centre seam."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    slat = 0.9 + 0.12 * np.cos((y % 16) / 16.0 * 2 * np.pi)
    shade = slat * (1.0 + grime() * 0.15)
    img = rgb((176, 182, 188), shade)
    band = y > 228
    haz = (((x + y) // 16) % 2 == 0)
    img = np.where((band & haz)[..., None], np.array([232, 180, 30]), img)
    img = np.where((band & ~haz)[..., None], np.array([36, 38, 42]), img)
    img = np.where((np.abs(x - 128) < 2)[..., None], np.array([60, 62, 66]), img)
    return img


def tex_hatch():
    """Personnel airlock hatch: grey door with round window, handle and warning stripes."""
    y, x = np.mgrid[0:TEX, 0:TEX]
    shade = 1.0 + grime() * 0.12
    img = rgb((140, 146, 154), shade)
    r = np.hypot(x - 128, y - 70)
    img = np.where((r < 34)[..., None], rgb((50, 80, 110), 1.0 + (y - 40) / 200.0), img)
    img = np.where(((r >= 34) & (r < 42))[..., None], np.array([70, 74, 82]), img)
    border = (x < 10) | (x > 245) | (y < 10) | (y > 245)
    img = np.where(border[..., None], np.array([70, 74, 82]), img)
    handle = (np.abs(x - 200) < 6) & (np.abs(y - 140) < 30)
    img = np.where(handle[..., None], np.array([220, 110, 30]), img)
    band = (y > 215) & (y < 240) & (((x + y) // 12) % 2 == 0)
    img = np.where(band[..., None], np.array([232, 180, 30]), img)
    return img


def tex_solar():
    y, x = np.mgrid[0:TEX, 0:TEX]
    cell = ((x % 32) < 2) | ((y % 32) < 2)
    bus = (x % 8) == 0
    img = rgb((28, 44, 96), 1.0 + noise(64, 1.0) * 0.15 + 0.25 * (y / TEX))
    img = np.where(bus[..., None], np.array([60, 72, 120]), img)
    img = np.where(cell[..., None], np.array([190, 196, 204]), img)
    return img


def tex_lamp():
    return np.full((16, 16, 3), 255.0)


def tex_radiator():
    y, x = np.mgrid[0:TEX, 0:TEX]
    fin = 0.8 + 0.25 * np.cos((x % 16) / 16.0 * 2 * np.pi)
    img = rgb((220, 222, 226), fin * (1.0 + grime() * 0.1))
    img = np.where(((y % 128) < 4)[..., None], np.array([90, 94, 100]), img)
    return img


def tex_concrete():
    y, x = np.mgrid[0:TEX, 0:TEX]
    shade = 1.0 + grime() * 0.2 + noise(128, 1.0) * 0.08
    shade = np.where(((y % 128) < 2) | ((x % 128) < 2), 0.75, shade)
    return rgb((168, 164, 156), shade)


TEXTURES = {
    "BF_B_Panel": tex_panel, "BF_B_Metal": tex_metal, "BF_B_Ribbed": tex_ribbed, "BF_B_Accent": tex_accent,
    "BF_B_Hazard": tex_hazard, "BF_B_Window": tex_window, "BF_B_WindowE": tex_window_emit, "BF_B_Glass": tex_glass,
    "BF_B_GlassE": tex_glass_emit, "BF_B_Door": tex_door, "BF_B_Hatch": tex_hatch, "BF_B_Solar": tex_solar,
    "BF_B_Lamp": tex_lamp, "BF_B_Radiator": tex_radiator, "BF_B_Concrete": tex_concrete,
}

# material name -> (shader, main texture, emissive texture or None, emissive colour)
MATERIALS = {
    "panel": ("KSP/Specular", "BF_B_Panel", None),
    "metal": ("KSP/Specular", "BF_B_Metal", None),
    "ribbed": ("KSP/Specular", "BF_B_Ribbed", None),
    "accent": ("KSP/Diffuse", "BF_B_Accent", None),
    "hazard": ("KSP/Diffuse", "BF_B_Hazard", None),
    "window": ("KSP/Emissive/Specular", "BF_B_Window", "BF_B_WindowE"),
    "glass": ("KSP/Emissive/Specular", "BF_B_Glass", "BF_B_GlassE"),
    "door": ("KSP/Diffuse", "BF_B_Door", None),
    "hatch": ("KSP/Diffuse", "BF_B_Hatch", None),
    "solar": ("KSP/Specular", "BF_B_Solar", None),
    "lamp": ("KSP/Emissive/Diffuse", "BF_B_Lamp", "BF_B_Lamp"),
    "radiator": ("KSP/Diffuse", "BF_B_Radiator", None),
    "concrete": ("KSP/Diffuse", "BF_B_Concrete", None),
}


def make_obj(name, pos=(0.0, 0.0, 0.0), rot=(1.0, 0.0, 0.0, 0.0)):
    o = mu.MuObject()
    o.transform = mu.MuTransform()
    o.transform.name = name
    o.transform.localPosition = pos
    o.transform.localRotation = rot
    o.transform.localScale = (1.0, 1.0, 1.0)
    o.tag_and_layer = mu.MuTagLayer()
    o.tag_and_layer.tag = "Untagged"
    o.tag_and_layer.layer = 0
    return o


def mesh_objects(model, mats, mat_index, tex_index, owner, prefix=""):
    """Child objects for a model's meshes, colliders and empties. Materials are appended to the shared mats list (one
    per material name, named after owner) and looked up through mat_index."""
    children = []
    for mat in sorted(model.parts):
        verts, uvs, normals, tris = model.parts[mat]
        shader, main, emit = MATERIALS[mat]
        if mat in mat_index:
            mi = mat_index[mat]
        else:
            mm = mu.MuMaterial()
            mm.name, mm.shaderName = owner + "_" + mat, shader
            mm.colorProperties = {"_Color": (1.0, 1.0, 1.0, 1.0)}
            if "Specular" in shader:
                mm.colorProperties["_SpecColor"] = (0.35, 0.35, 0.35, 1.0)
                mm.floatProperties3 = {"_Shininess": 0.35 if mat != "window" else 0.8}
            t = mu.MuMatTex(); t.index, t.scale, t.offset = tex_index[main], (1.0, 1.0), (0.0, 0.0)
            mm.textureProperties = {"_MainTex": t}
            if emit:
                e = mu.MuMatTex(); e.index, e.scale, e.offset = tex_index[emit], (1.0, 1.0), (0.0, 0.0)
                mm.textureProperties["_Emissive"] = e
                mm.colorProperties["_EmissiveColor"] = (1.0, 1.0, 1.0, 1.0)
            mats.append(mm)
            mi = mat_index[mat] = len(mats) - 1
        # Split into chunks below Unity's 65k-vertex limit (whole triangles kept together, verts are per-face anyway).
        chunk_tris, start = [], 0
        def flush(ts, idx):
            if not ts:
                return
            used = sorted({i for tr in ts for i in tr})
            remap = {o: n for n, o in enumerate(used)}
            mesh = mu.MuMesh()
            mesh.verts = [verts[i] for i in used]
            mesh.uvs = [uvs[i] for i in used]
            mesh.normals = [normals[i] for i in used]
            mesh.submeshes = [[(remap[a], remap[b], remap[c]) for a, b, c in ts]]
            o = make_obj(f"{prefix}{mat}{idx}")
            o.shared_mesh = mesh
            o.renderer = mu.MuRenderer()
            o.renderer.materials = [mi]
            children.append(o)
        cur, curv, idx = [], set(), 0
        for tr in tris:
            curv.update(tr)
            cur.append(tr)
            if len(curv) > 60000:
                flush(cur, idx); idx += 1; cur, curv = [], set()
        flush(cur, idx)
    for i, (c, s) in enumerate(model.colliders):
        o = make_obj(f"{prefix}col{i}")
        o.collider = mu.MuColliderBox(True)
        o.collider.isTrigger = 0
        o.collider.size = s
        o.collider.center = c
        children.append(o)
    for name, pos, q in model.empties:
        children.append(make_obj(name, pos, q))
    return children


def write_model(model):
    validate(model)
    m = mu.Mu(model.name)
    root = make_obj(model.name)
    tex_names = sorted({t for mat in model.parts for t in MATERIALS[mat][1:] if t})
    tex_index = {t: i for i, t in enumerate(tex_names)}
    mats = []
    children = mesh_objects(model, mats, {}, tex_index, model.name)
    root.children = children
    texs = []
    for tn in tex_names:
        tx = mu.MuTexture(); tx.name, tx.type = tn + ".png", 0
        texs.append(tx)
    m.obj, m.materials, m.textures = root, mats, texs
    path = os.path.join(OUT, model.name + ".mu")
    m.write(path)
    mu.Mu().read(path)
    nv = sum(len(p[0]) for p in model.parts.values())
    nt = sum(len(p[3]) for p in model.parts.values())
    print(f"wrote {model.name}.mu: {nv} verts, {nt} tris, {len(mats)} materials, {len(model.colliders)} colliders")


# ----------------------------------------------------------------------------------------------- buildings
def plinth(m, x0, x1, y0, y1, h=0.4):
    box(m, "concrete", x0, x1, y0, y1, 0.0, h, tile=4.0)


def parapet_rail(m, x0, x1, y0, y1, z):
    railing(m, "metal", (x0, y0, z), (x1, y0, z))
    railing(m, "metal", (x1, y0, z), (x1, y1, z))
    railing(m, "metal", (x1, y1, z), (x0, y1, z))
    railing(m, "metal", (x0, y1, z), (x0, y0, z))


def walls_with_windows(m, x0, x1, y0, y1, floors, z0=0.4, fh=3.6, mat="panel", skip=(), door_gap=0.0, vest_gap=0.0):
    """Rectangular block of `floors` storeys with window bands on every face (skipping faces in `skip`)."""
    zt = z0 + floors * fh
    box(m, mat, x0, x1, y0, y1, z0, zt, tile=4.0, col=True)
    faces = {
        "s": (x0 + 1.0, y0, x1 - 1.0, y0), "e": (x1, y0 + 1.0, x1, y1 - 1.0),
        "n": (x1 - 1.0, y1, x0 + 1.0, y1), "w": (x0, y1 - 1.0, x0, y0 + 1.0),
    }
    for f in range(floors):
        zb = z0 + f * fh
        for k, (a, b, c, d) in faces.items():
            if k in skip:
                continue
            if k == "s" and f == 0 and door_gap > 0:
                window_band(m, a, b, -door_gap, d, zb + 1.1, zb + 2.7)
                window_band(m, door_gap, b, c, d, zb + 1.1, zb + 2.7)
                continue
            if k in "ew" and f == 0 and vest_gap > 0:  # no windows behind the ground-floor vestibules
                sg = 1 if k == "e" else -1
                window_band(m, a, b, c, -sg * vest_gap, zb + 1.1, zb + 2.7)
                window_band(m, a, sg * vest_gap, c, d, zb + 1.1, zb + 2.7)
                continue
            window_band(m, a, b, c, d, zb + 1.1, zb + 2.7)
        # floor belt
        if f > 0:
            box(m, "metal", x0 - 0.12, x1 + 0.12, y0 - 0.12, y1 + 0.12, zb - 0.15, zb + 0.15, tile=2.0, top=False)
    # corner pilasters
    for cx, cy in ((x0, y0), (x1, y0), (x1, y1), (x0, y1)):
        box(m, "metal", cx - 0.3, cx + 0.3, cy - 0.3, cy + 0.3, z0, zt + 0.2, tile=2.0)
    # roof slab + coping
    box(m, "metal", x0 - 0.25, x1 + 0.25, y0 - 0.25, y1 + 0.25, zt, zt + 0.35, tile=4.0)
    return zt + 0.35


def build_habitat():
    m = Model("BF_Habitat")
    x0, x1, y0, y1 = -6.0, 6.0, -8.5, 8.5
    plinth(m, x0 - 0.5, x1 + 0.5, y0 - 0.5, y1 + 0.5)
    zr = walls_with_windows(m, x0, x1, y0, y1, 2, door_gap=1.8, vest_gap=2.4)
    # accent stripe band
    box(m, "accent", x0 - 0.06, x1 + 0.06, y0 - 0.06, y1 + 0.06, 0.4, 0.9, tile=4.0, top=False)
    # main entrance canopy on the south face
    box(m, "metal", -2.5, 2.5, y0 - 2.0, y0, 3.2, 3.45, tile=2.0, bottom=True, col=False)
    for px in (-2.3, 2.3):
        beam(m, "metal", (px, y0 - 1.85, 0.4), (px, y0 - 1.85, 3.2), 0.2)
    decal(m, "hatch", -1.2, y0, 1.2, y0, 0.45, 3.0, out=0.04)
    door_frame(m, -1.35, y0, 1.35, y0, 0.4, 3.1, out=0.0, w=0.25)
    lamp(m, (0, y0 - 1.9, 3.1), 0.16)
    # airlock vestibules to the corridor nodes
    vestibule(m, 1, x1, 0.4)
    vestibule(m, -1, -x1, 0.4)
    # roof: parapet railing, HVAC units, comms mast, solar skylights, beacon
    parapet_rail(m, x0, x1, y0, y1, zr)
    roof_unit(m, -3.0, -4.5, zr)
    roof_unit(m, -3.0, -1.5, zr)
    roof_unit(m, 3.2, 5.5, zr, 2.0, 2.0, 1.6)
    for k in range(3):
        y = -5.5 + k * 3.0
        with m.xform(rot_x(0.0), (2.5, y + 2.0, zr + 0.3)):
            box(m, "metal", -0.1, 2.6, -1.1, 1.1, 0.0, 0.25, tile=2.0)
            with m.xform(rot_y(-0.35), (0.0, 0, 0.3)):
                box(m, "metal", 0.0, 2.6, -1.0, 1.0, 0.0, 0.06, tile=2.0, top=False, bottom=True)
                m.quad("solar", (0.0, -1.0, 0.06), (2.6, -1.0, 0.06), (2.6, 1.0, 0.06), (0.0, 1.0, 0.06),
                       uv=[(0, 0), (2.6 / 2, 0), (2.6 / 2, 1), (0, 1)])
    beam(m, "metal", (-4.5, 6.5, zr), (-4.5, 6.5, zr + 6.0), 0.2)
    for z in (zr + 3.0, zr + 5.0):
        beam(m, "metal", (-5.3, 6.5, z), (-3.7, 6.5, z), 0.08)
    lamp(m, (-4.5, 6.5, zr + 6.2), 0.2)
    # access ladder on the north face
    for lx in (-0.4, 0.4):
        beam(m, "metal", (lx, y1 + 0.35, 0.4), (lx, y1 + 0.35, zr + 1.0), 0.08)
    z = 0.8
    while z < zr:
        beam(m, "metal", (-0.4, y1 + 0.35, z), (0.4, y1 + 0.35, z), 0.06)
        z += 0.35
    return m


def build_greenhouse():
    m = Model("BF_Greenhouse")
    R = 8.0
    # concrete ring foundation + metal knee wall
    lathe(m, "concrete", [(R + 0.6, 0.0), (R + 0.6, 0.4)], 48, tile=4.0)
    disc(m, "concrete", R + 0.6, 0.4, 48)
    lathe(m, "ribbed", [(R, 0.4), (R, 1.6)], 48, tile=4.0)
    lathe(m, "metal", [(R + 0.15, 1.6), (R + 0.15, 1.85), (R - 0.1, 1.85)], 48, tile=2.0)
    # glazed dome (slightly flattened)
    H = 6.5
    prof = []
    for i in range(13):
        a = (math.pi / 2) * i / 12
        prof.append((R * math.cos(a) * 0.985 if i < 12 else 0.0, 1.85 + H * math.sin(a)))
    lathe(m, "glass", prof, 48, tile=2.0, vscale=4.0)
    # meridian ribs + latitude rings
    for k in range(16):
        b = 2 * math.pi * k / 16
        pts = [(R * math.cos(a) * math.cos(b), R * math.cos(a) * math.sin(b), 1.85 + H * math.sin(a))
               for a in [(math.pi / 2) * i / 12 for i in range(12)]]
        for p, q in zip(pts, pts[1:]):
            beam(m, "metal", p, q, 0.16, caps=False)
    for i in (3, 6, 9):
        a = (math.pi / 2) * i / 12
        r, z = R * math.cos(a) + 0.05, 1.85 + H * math.sin(a)
        for k in range(32):
            b0, b1 = 2 * math.pi * k / 32, 2 * math.pi * (k + 1) / 32
            beam(m, "metal", (r * math.cos(b0), r * math.sin(b0), z), (r * math.cos(b1), r * math.sin(b1), z), 0.12, caps=False)
    # top vent cupola
    lathe(m, "metal", [(1.4, 1.85 + H - 0.3), (1.4, 1.85 + H + 0.5), (1.6, 1.85 + H + 0.6), (0.0, 1.85 + H + 1.1)], 24)
    lamp(m, (0, 0, 1.85 + H + 1.25), 0.2)
    m.collider((0, 0, 0.8), (2 * R, 2 * R, 1.6))
    m.collider((0, 0, 1.6 + H * 0.45), (2 * R * 0.88, 2 * R * 0.88, H * 0.9))
    m.collider((0, 0, 1.6 + H * 0.85), (R, R, H * 0.6))
    # airlocks on +/-X
    vestibule(m, 1, R - 0.5, 0.4)
    vestibule(m, -1, -(R - 0.5), 0.4)
    # water tanks + nutrient pipe on the south side
    for tx in (-3.0, 3.0):
        cylinder(m, "accent", 1.0, 0.4, 3.2, 20, tx, -R - 0.6)
        lathe(m, "metal", [(1.02, 3.2), (0.6, 3.6), (0.0, 3.7)], 20, tx, -R - 0.6)
        m.collider((tx, -R - 0.6, 1.8), (2.0, 2.0, 2.8))
    pipe(m, "metal", (-3.0, -R - 0.6, 2.8), (3.0, -R - 0.6, 2.8), 0.15)
    pipe(m, "metal", (0.0, -R - 0.5, 2.8), (0.0, -R + 0.3, 2.8), 0.15)  # starts inside the header, clear of its facets
    return m


def build_workshop():
    m = Model("BF_Workshop")
    x0, x1, y0, y1 = -7.5, 7.5, -9.0, 9.0
    wh = 7.0
    plinth(m, x0 - 0.4, x1 + 0.4, y0 - 0.4, y1 + 0.4)
    box(m, "ribbed", x0, x1, y0, y1, 0.4, wh, tile=4.0, top=False, col=True)
    # arched roof along Y
    Rr = (x1 - x0) / 2
    segs = 16
    for k in range(segs):
        a0, a1 = math.pi * k / segs, math.pi * (k + 1) / segs
        p = lambda a, y: (Rr * math.cos(a), y, wh + Rr * 0.45 * math.sin(a))
        n0 = norm((math.cos(a0) / Rr, 0, math.sin(a0) / (Rr * 0.45)))
        n1 = norm((math.cos(a1) / Rr, 0, math.sin(a1) / (Rr * 0.45)))
        m.quad("panel", p(a1, y0 - 0.3), p(a0, y0 - 0.3), p(a0, y1 + 0.3), p(a1, y1 + 0.3),
               uv=[(a1 * Rr / 4, 0), (a0 * Rr / 4, 0), (a0 * Rr / 4, (y1 - y0) / 4), (a1 * Rr / 4, (y1 - y0) / 4)],
               ns=[n1, n0, n0, n1])
        # gable ends
        for yy, flip in ((y0, False), (y1, True)):
            pa, pb = p(a0, yy), p(a1, yy)
            c = (0, yy, wh)
            if not flip:
                m.poly("ribbed", [c, pa, pb], [(0, 0), (pa[0] / 4, (pa[2] - wh) / 4), (pb[0] / 4, (pb[2] - wh) / 4)], [(0, -1, 0)] * 3)
            else:
                m.poly("ribbed", [c, pb, pa], [(0, 0), (pb[0] / 4, (pb[2] - wh) / 4), (pa[0] / 4, (pa[2] - wh) / 4)], [(0, 1, 0)] * 3)
    m.collider((0, 0, wh + Rr * 0.22), (x1 - x0, y1 - y0, Rr * 0.45))
    # roof ribs
    for yy in np.linspace(y0 - 0.3, y1 + 0.3, 7):
        pts = [(Rr * 1.01 * math.cos(math.pi * k / segs), yy, wh + 0.05 + Rr * 0.46 * math.sin(math.pi * k / segs)) for k in range(segs + 1)]
        for p_, q_ in zip(pts, pts[1:]):
            beam(m, "metal", p_, q_, 0.25, 0.2, caps=False)
    # skylight strip along the ridge
    m.quad("window", (-1.2, y0 + 1.0, wh + Rr * 0.45 + 0.08), (1.2, y0 + 1.0, wh + Rr * 0.45 + 0.08),
           (1.2, y1 - 1.0, wh + Rr * 0.45 + 0.08), (-1.2, y1 - 1.0, wh + Rr * 0.45 + 0.08), uv=[(0, 0), (0.25, 0), (0.25, 4), (0, 4)])
    # big hangar door on the south (-Y) face with hazard frame and track
    decal(m, "door", -5.5, y0, 5.5, y0, 0.4, 6.4, out=0.06)
    door_frame(m, -5.8, y0, 5.8, y0, 0.4, 6.7, out=0.0, w=0.45)
    box(m, "metal", -7.0, 7.0, y0 - 0.9, y0, 6.7, 7.2, tile=2.0, bottom=True)
    for lx in (-6.6, 6.6):
        lamp(m, (lx, y0 - 0.8, 6.4), 0.22)
    # clerestory windows on side walls
    window_band(m, x1, y0 + 1.5, x1, y1 - 1.5, 4.6, 6.2, pane=2.0)
    window_band(m, x0, y1 - 1.5, x0, y0 + 1.5, 4.6, 6.2, pane=2.0)
    # side buttresses
    for yy in (-6.0, -2.0, 2.0, 6.0):
        for sx in (x0, x1):
            box(m, "metal", sx - 0.25, sx + 0.25, yy - 0.25, yy + 0.25, 0.4, wh, tile=2.0)
    # vestibules
    vestibule(m, 1, x1, 0.4)
    vestibule(m, -1, -x0, 0.4)
    # roof vents + crane hoist beam projecting over the door
    for yy in (-3.0, 3.0):
        lathe(m, "metal", [(0.7, wh + Rr * 0.45 - 0.1), (0.7, wh + Rr * 0.45 + 0.8), (0.9, wh + Rr * 0.45 + 0.9), (0.0, wh + Rr * 0.45 + 1.3)], 16, 3.5, yy)
    beam(m, "accent", (0, y0 + 2.0, wh + Rr * 0.45 - 0.2), (0, y0 - 3.5, wh + Rr * 0.45 - 0.2), 0.5, 0.7)
    beam(m, "metal", (0, y0 - 3.2, wh + Rr * 0.45 - 0.55), (0, y0 - 3.2, wh - 1.0), 0.06)
    box(m, "hazard", -0.3, 0.3, y0 - 3.5, y0 - 2.9, wh - 1.3, wh - 1.0, tile=1.0)
    # tool crates outside
    for cx, cy in ((x1 - 1.0, y0 - 1.8), (x1 - 2.4, y0 - 1.6)):
        box(m, "accent", cx - 0.6, cx + 0.6, cy - 0.5, cy + 0.5, 0.0, 1.0, tile=1.0)
    return m


def build_silo():
    m = Model("BF_Silo")
    R, H = 6.5, 14.0
    lathe(m, "concrete", [(R + 1.2, 0.0), (R + 1.2, 0.6)], 48)
    disc(m, "concrete", R + 1.2, 0.6, 48)
    # skirt with legs
    for k in range(12):
        b = 2 * math.pi * k / 12
        beam(m, "metal", ((R - 0.2) * math.cos(b), (R - 0.2) * math.sin(b), 0.6), ((R - 0.2) * math.cos(b), (R - 0.2) * math.sin(b), 2.2), 0.5)
    lathe(m, "metal", [(R - 0.5, 1.2), (R - 0.5, 2.2)], 32)
    # tank body with domed top & bottom
    prof = [(0.0, 1.6), (R * 0.6, 1.8), (R * 0.92, 2.2), (R, 2.8), (R, 2.8 + H)]
    for i in range(1, 9):
        a = (math.pi / 2) * i / 8
        prof.append((R * math.cos(a) if i < 8 else 0.0, 2.8 + H + 3.0 * math.sin(a)))
    lathe(m, "panel", prof, 48, tile=4.0)
    # painted bands
    for z in (4.5, 2.8 + H - 1.2):
        lathe(m, "accent", [(R + 0.04, z), (R + 0.04, z + 0.8)], 48)
    for z in np.linspace(3.5, 2.8 + H - 0.5, 6):
        lathe(m, "metal", [(R + 0.02, z - 0.1), (R + 0.12, z - 0.05), (R + 0.12, z + 0.05), (R + 0.02, z + 0.1)], 48)
    m.collider((0, 0, 0.3 + (2.8 + H) / 2), (2 * R * 0.92, 2 * R * 0.92, 2.8 + H))
    m.collider((0, 0, 2.8 + H + 1.2), (R * 1.4, R * 1.4, 2.6))
    # caged ladder on +Y side
    ly = R + 0.6
    top = 2.8 + H + 1.6
    for lx in (-0.35, 0.35):
        beam(m, "metal", (lx, ly, 0.6), (lx, ly, top), 0.07)
    z = 1.0
    while z < top:
        beam(m, "metal", (-0.35, ly, z), (0.35, ly, z), 0.05)
        z += 0.35
    z = 3.0
    while z < top:
        pts = [(0.6 * math.cos(a), ly + 0.6 * math.sin(a) + 0.05, z) for a in np.linspace(0, math.pi, 7)]
        for p_, q_ in zip(pts, pts[1:]):
            beam(m, "metal", p_, q_, 0.05, caps=False)
        z += 1.2
    for a in np.linspace(0, math.pi, 5):
        beam(m, "metal", (0.6 * math.cos(a), ly + 0.6 * math.sin(a) + 0.05, 3.0), (0.6 * math.cos(a), ly + 0.6 * math.sin(a) + 0.05, top), 0.05)
    # top catwalk ring and railing
    zc = 2.8 + H + 1.6
    ring_rail(m, "metal", R * 0.72, zc, 32, 16)
    lathe(m, "metal", [(R * 0.4, zc - 0.05), (R * 0.75, zc - 0.05)], 32)
    disc(m, "metal", R * 0.75, zc, 32)
    # top hatch, vent and lights
    cylinder(m, "metal", 0.9, zc, zc + 0.8, 16, 0, 0)
    pipe(m, "metal", (1.8, -1.0, zc), (1.8, -1.0, zc + 2.0), 0.18)
    lamp(m, (1.8, -1.0, zc + 2.2), 0.18)
    # fill/drain manifold with pipes down the south side
    box(m, "metal", -1.5, 1.5, -R - 2.2, -R - 0.8, 0.6, 2.0, tile=2.0, col=True)
    for px in (-0.8, 0.0, 0.8):
        pipe(m, "accent", (px, -R - 1.2, 2.0), (px, -R - 1.2, 4.0), 0.16)
        pipe(m, "accent", (px, -R - 1.2, 4.0), (px, -R + 0.05, 4.0), 0.16)
    for vx in (-1.0, 1.0):
        lathe(m, "hazard", [(0.3, 2.0), (0.3, 2.3), (0.0, 2.35)], 12, vx, -R - 1.5)
    return m


def build_refinery():
    m = Model("BF_Refinery")
    plinth(m, -9.5, 9.5, -9.5, 9.5)
    # process hall
    x0, x1, y0, y1 = -8.5, 1.5, -8.0, 4.0
    box(m, "ribbed", x0, x1, y0, y1, 0.4, 7.0, col=True)
    box(m, "metal", x0 - 0.2, x1 + 0.2, y0 - 0.2, y1 + 0.2, 7.0, 7.3)
    window_band(m, x0 + 1.0, y0, -7.3, y0, 4.5, 6.0, pane=2.0)  # split around the door frame
    window_band(m, -1.7, y0, x1 - 1.0, y0, 4.5, 6.0, pane=2.0)
    decal(m, "door", -6.5, y0, -2.5, y0, 0.4, 4.4, out=0.05)
    door_frame(m, -6.7, y0, -2.3, y0, 0.4, 4.6, out=0.0, w=0.3)
    # radiator fins on roof (ModuleActiveRadiator)
    for k in range(5):
        xx = x0 + 1.2 + k * 1.8
        with m.xform(IDENT, (xx, (y0 + y1) / 2, 7.3)):
            box(m, "metal", -0.15, 0.15, -5.0, 5.0, 0.0, 0.4)
            box(m, "radiator", -0.04, 0.04, -4.8, 4.8, 0.4, 2.6, tile=4.0)
            beam(m, "accent", (0, -4.85, 2.6), (0, 4.85, 2.6), 0.14)
    # distillation columns with platforms
    for cx, cy, h, r in ((5.0, -4.0, 15.0, 1.6), (5.0, 3.5, 11.0, 1.3), (-4.0, 7.2, 8.0, 1.0)):
        lathe(m, "panel", [(r + 0.4, 0.4), (r + 0.4, 1.0), (r, 1.0), (r, h), (r * 0.7, h + 0.6), (0.0, h + 0.8)], 32, cx, cy)
        for z in np.arange(2.5, h, 2.5):
            lathe(m, "metal", [(r + 0.01, z), (r + 0.1, z + 0.05), (r + 0.1, z + 0.25), (r + 0.01, z + 0.3)], 32, cx, cy)
        zp = h * 0.62
        lathe(m, "metal", [(r, zp - 0.15), (r + 1.2, zp - 0.15), (r + 1.2, zp)], 32, cx, cy)
        disc(m, "metal", r + 1.2, zp, 32, cx, cy)
        ring_rail(m, "metal", r + 1.1, zp, 32, 10, cx, cy)
        m.collider((cx, cy, (h + 0.4) / 2), (2 * r, 2 * r, h - 0.4))
        lamp(m, (cx, cy, h + 1.0), 0.2)
    # pipe rack between hall and columns
    for py in (-6.0, -1.0, 2.0):
        for px in (2.3,):
            beam(m, "metal", (px, py, 0.4), (px, py, 5.5), 0.3)
    beam(m, "metal", (2.3, -6.0, 5.5), (2.3, 2.0, 5.5), 0.3)
    for k, z in enumerate((4.6, 5.0, 5.4)):
        pipe(m, ("accent", "metal", "hazard")[k], (x1, -2.0 + k * 0.6, z + 0.5), (5.0 - 1.6, -2.0 + k * 0.6, z + 0.5), 0.18)
    pipe(m, "accent", (5.0 - 1.6, -2.0, 5.1), (5.0 - 1.3, -2.0, 5.1), 0.18)
    pipe(m, "metal", (5.0, -4.0 + 1.6, 4.2), (5.0, 3.5 - 1.3, 4.2), 0.2)
    # exhaust stack
    lathe(m, "metal", [(0.7, 7.3), (0.55, 13.0), (0.62, 13.2), (0.62, 13.5)], 16, -7.0, 2.5)
    lathe(m, "metal", [(0.62, 13.5), (0.5, 13.5)], 16, -7.0, 2.5)
    lathe(m, "metal", [(0.5, 11.0), (0.5, 13.5)], 16, -7.0, 2.5, inside=True)
    lathe(m, "accent", [(0.6, 12.0), (0.6, 12.6)], 16, -7.0, 2.5)
    return m


def build_drill():
    m = Model("BF_DrillRig")
    # skid platform + gearbox housing, derrick lattice tower, drill string through the deck
    plinth(m, -6.0, 6.0, -6.0, 6.0, 0.5)
    box(m, "metal", -5.5, 5.5, -5.5, 5.5, 0.5, 1.5, col=True)
    box(m, "hazard", -5.55, 5.55, -5.55, 5.55, 1.2, 1.5, top=False)
    parapet_rail(m, -5.4, 5.4, -5.4, 5.4, 1.5)
    # power / gearbox house on the south side of the rig floor
    box(m, "accent", -4.8, -0.8, -5.0, -2.5, 1.5, 4.5, tile=2.0, col=True)
    box(m, "metal", -5.0, -0.6, -5.2, -2.3, 4.5, 4.7)
    window_band(m, -4.3, -5.0, -1.3, -5.0, 3.0, 4.0, pane=1.5)
    roof_unit(m, -2.8, -3.75, 4.7, 2.0, 1.4, 0.8)
    # derrick
    truss_mast(m, "accent", 0, 0, 1.5, 22.0, 3.2, 0.9, 8, 0.22)
    m.collider((0, 0, 11.75), (3.0, 3.0, 20.5))
    # crown block + sheaves
    box(m, "metal", -1.3, 1.3, -1.3, 1.3, 22.0, 23.0, col=False)
    for sx in (-0.65, 0.65):
        with m.xform(rot_x(math.pi / 2), (sx, 0.0, 23.4)):
            lathe(m, "metal", [(0.6, -0.15), (0.6, 0.15)], 20)
            disc(m, "metal", 0.6, 0.15, 20)
            disc(m, "metal", 0.6, -0.15, 20, up=False)
    lamp(m, (0, 0, 23.9), 0.22)
    # traveling block, kelly and drill string reaching below the deck
    box(m, "hazard", -0.7, 0.7, -0.5, 0.5, 13.0, 15.0)
    pipe(m, "metal", (0, 0, 15.0), (0, 0, 22.0), 0.06)
    pipe(m, "metal", (0.35, 0, 15.0), (0.35, 0, 22.0), 0.04)
    cylinder(m, "metal", 0.45, 1.5, 13.0, 16, 0, 0, top=False)
    box(m, "metal", -1.2, 1.2, -1.2, 1.2, 1.5, 2.6)  # rotary table
    cylinder(m, "metal", 0.38, -11.0, 1.5, 16, 0, 0, top=False)
    lathe(m, "accent", [(0.0, -12.2), (0.5, -11.4), (0.55, -11.0), (0.4, -10.8)], 16)  # bit
    for k in range(3):
        with m.xform(rot_z(2 * math.pi * k / 3), (0, 0, 0)):
            beam(m, "metal", (0.0, 0.2, -12.0), (0.0, 0.55, -11.2), 0.15)
    # casing collar under the deck
    cylinder(m, "metal", 0.8, -2.4, 0.0, 20, 0, 0, top=False, bottom=True)
    # mud tank + pipe
    cylinder(m, "panel", 1.1, 1.5, 3.8, 20, 3.4, 3.4)
    lathe(m, "metal", [(1.12, 3.8), (0.0, 4.2)], 20, 3.4, 3.4)
    pipe(m, "metal", (3.4, 2.3, 3.0), (0.6, 0.3, 3.0), 0.12)
    # ImpactTransform: just under a 1.5 m deck, +Z (Unity forward) pointing down (Blender +Y rotated onto -Z), so the
    # harvester's ground raycast starts above the terrain whatever height the deck stands at.
    s = math.sqrt(0.5)
    m.empty("ImpactTransform", (0.0, 0.0, -1.6), (s, -s, 0.0, 0.0))
    return m


def build_power():
    m = Model("BF_PowerStation")
    plinth(m, -9.5, 9.5, -9.5, 9.5)
    # reactor containment dome
    cx, cy, R = -4.0, 3.5, 4.2
    lathe(m, "concrete", [(R, 0.4), (R, 6.0)], 40, cx, cy)
    prof = [(R * math.cos(a) if i < 10 else 0.0, 6.0 + R * 0.8 * math.sin(a)) for i, a in enumerate(np.linspace(0, math.pi / 2, 11))]
    lathe(m, "panel", prof, 40, cx, cy)
    lathe(m, "accent", [(R + 0.03, 5.2), (R + 0.03, 5.8)], 40, cx, cy)
    m.collider((cx, cy, 3.2), (2 * R * 0.95, 2 * R * 0.95, 5.6))
    m.collider((cx, cy, 6.0 + R * 0.35), (2 * R * 0.7, 2 * R * 0.7, R * 0.7))
    decal(m, "hatch", cx - 1.0, cy - R - 0.05, cx + 1.0, cy - R - 0.05, 0.4, 2.8, out=0.05)
    lamp(m, (cx, cy, 6.0 + R * 0.8 + 0.2), 0.25)
    # hyperboloid cooling tower
    tx, ty = 4.8, 4.5
    prof = [(3.6 - 1.3 * (1 - ((z - 9.0) / 9.0) ** 2), 0.4 + z) for z in np.linspace(0, 14, 15)]
    lathe(m, "concrete", prof, 40, tx, ty)
    lathe(m, "metal", prof, 40, tx, ty, inside=True)
    lathe(m, "accent", [(prof[-1][0] + 0.02, prof[-1][1] - 1.0), (prof[-1][0] + 0.02, prof[-1][1])], 40, tx, ty)
    disc(m, "metal", prof[-3][0], prof[-3][1], 40, tx, ty)
    for k in range(12):
        b = 2 * math.pi * k / 12
        beam(m, "concrete", (tx + 3.7 * math.cos(b), ty + 3.7 * math.sin(b), 0.4), (tx + 3.5 * math.cos(b + 0.25), ty + 3.5 * math.sin(b + 0.25), 1.6), 0.35)
    m.collider((tx, ty, 0.4 + 7.0), (5.0, 5.0, 14.0))
    # turbine hall with battery bank annex
    x0, x1, y0, y1 = -9.0, 2.0, -9.0, -2.0
    box(m, "ribbed", x0, x1, y0, y1, 0.4, 5.5, col=True)
    box(m, "metal", x0 - 0.2, x1 + 0.2, y0 - 0.2, y1 + 0.2, 5.5, 5.8)
    window_band(m, x0 + 1.0, y0, -3.3, y0, 3.4, 4.8, pane=2.0)  # stops short of the door frame
    decal(m, "door", -2.5, y0, 0.5, y0, 0.4, 3.4, out=0.05)
    door_frame(m, -2.7, y0, 0.7, y0, 0.4, 3.6, out=0.0, w=0.3)
    for xx in (-7.0, -4.5):
        roof_unit(m, xx, -5.5, 5.8)
    # battery racks (cabinets) along the east side
    for k in range(4):
        yy = -8.0 + k * 2.0
        box(m, "panel", 3.0, 8.5, yy - 0.75, yy + 0.75, 0.4, 2.8, tile=2.0, col=(k == 0))
        box(m, "accent", 2.97, 8.53, yy - 0.78, yy + 0.78, 2.5, 2.83, tile=2.0)
        for j in range(5):
            decal(m, "radiator", 3.2 + j * 1.05, yy - 0.75, 4.0 + j * 1.05, yy - 0.75, 0.7, 2.2, out=0.02, urep=0.2, vrep=0.4)
    m.collider((5.75, -5.0, 1.6), (5.5, 7.5, 2.4))
    # radiator panel array on the roof of the hall
    for k in range(4):
        xx = x0 + 1.5 + k * 2.6
        box(m, "metal", xx - 0.1, xx + 0.1, -8.4, -2.6, 5.8, 6.1)
        box(m, "radiator", xx - 0.03, xx + 0.03, -8.2, -2.8, 6.1, 7.9, tile=4.0)
    # transmission pylon + cable runs to the hall
    truss_mast(m, "metal", 8.5, 0.5, 0.4, 12.0, 0.8, 0.35, 5, 0.12)
    for sx in (-1.6, 1.6):
        beam(m, "metal", (8.5 + sx, 0.5, 11.0), (8.5, 0.5, 11.0), 0.15)
        lathe(m, "accent", [(0.12, 10.2), (0.18, 10.4), (0.12, 10.6), (0.18, 10.8), (0.12, 11.0)], 10, 8.5 + sx, 0.5)
    pipe(m, "metal", (cx + R, cy - 1.0, 2.0), (tx - 3.0, ty - 1.0, 2.0), 0.35)
    pipe(m, "metal", (cx + 1.0, cy - R, 1.6), (cx + 1.0, y1, 1.6), 0.3)
    return m


def build_lab():
    m = Model("BF_ResearchLab")
    x0, x1, y0, y1 = -6.0, 6.0, -8.0, 8.0
    plinth(m, x0 - 0.5, x1 + 0.5, y0 - 0.5, y1 + 0.5)
    zr = walls_with_windows(m, x0, x1, y0, y1, 2, vest_gap=2.4)
    box(m, "accent", x0 - 0.06, x1 + 0.06, y0 - 0.06, y1 + 0.06, 7.25, 7.6, tile=4.0, top=False)
    # glazed lobby on the south
    box(m, "metal", -3.0, 3.0, y0 - 3.0, y0, 0.4, 0.6)
    window_band(m, -3.0, y0 - 3.0, 3.0, y0 - 3.0, 0.6, 3.25, pane=1.5)
    window_band(m, 3.0, y0 - 3.0, 3.0, y0, 0.6, 3.25, pane=1.5)
    window_band(m, -3.0, y0, -3.0, y0 - 3.0, 0.6, 3.25, pane=1.5)
    box(m, "metal", -3.2, 3.2, y0 - 3.2, y0, 3.4, 3.8, bottom=True)
    m.collider((0, y0 - 1.5, 2.1), (6.0, 3.0, 3.4))
    # observatory dome with slit on the roof
    ox, oy, R = 1.5, 3.0, 3.2
    lathe(m, "ribbed", [(R, zr), (R, zr + 1.4)], 32, ox, oy)
    prof = [(R * math.cos(a) if i < 8 else 0.0, zr + 1.4 + R * math.sin(a)) for i, a in enumerate(np.linspace(0, math.pi / 2, 9))]
    lathe(m, "panel", prof, 32, ox, oy, a0=0.35, a1=2 * math.pi - 0.35)
    lathe(m, "metal", prof, 8, ox, oy, a0=-0.35, a1=0.35, inside=False, tile=1.0)
    for sgn in (-1, 1):
        b = sgn * 0.35
        pts = [(ox + r * 1.01 * math.cos(b), oy + r * 1.01 * math.sin(b), z) for r, z in prof]
        for p_, q_ in zip(pts, pts[1:]):
            beam(m, "accent", p_, q_, 0.2, caps=False)
    m.collider((ox, oy, zr + 1.4 + R * 0.4), (2 * R * 0.9, 2 * R * 0.9, 1.4 + R * 0.8))
    parapet_rail(m, x0, x1, y0, y1, zr)
    # sensor mast + small dish
    beam(m, "metal", (-4.0, -5.0, zr), (-4.0, -5.0, zr + 5.0), 0.18)
    for z in (zr + 2.0, zr + 3.5):
        beam(m, "metal", (-4.8, -5.0, z), (-3.2, -5.0, z), 0.08)
    with m.xform(mat_mul(rot_z(-0.8), rot_x(0.9)), (-4.0, -5.0, zr + 5.0)):
        lathe(m, "panel", [(0.0, 0.0), (0.6, 0.06), (1.0, 0.2), (1.3, 0.38)], 20)
        lathe(m, "panel", [(0.0, 0.0), (0.6, 0.06), (1.0, 0.2), (1.3, 0.38)], 20, inside=True)
        beam(m, "metal", (0, 0, 0), (0, 0, 1.2), 0.06)
    lamp(m, (-4.0, -5.0, zr + 5.2), 0.15)
    roof_unit(m, -3.0, 4.5, zr, 2.2, 1.6, 1.0)
    # sample racks/experiment pads outside on the north
    for k in range(3):
        xx = -3.0 + k * 3.0
        cylinder(m, "metal", 0.4, 0.4, 1.4, 12, xx, y1 + 1.4)
        lathe(m, "panel", [(0.7, 1.4), (0.7, 1.6), (0.0, 1.7)], 12, xx, y1 + 1.4)
    vestibule(m, 1, x1, 0.4)
    vestibule(m, -1, -x0, 0.4)
    return m


def build_comms():
    m = Model("BF_CommsTower")
    plinth(m, -6.0, 6.0, -6.0, 6.0, 0.5)
    H = 42.0
    truss_mast(m, "accent", 0, 0, 0.5, H, 3.5, 1.0, 14, 0.24)
    m.collider((0, 0, 0.5 + H / 2), (3.2, 3.2, H))
    # concrete anchor blocks at the legs
    for sx in (-1, 1):
        for sy in (-1, 1):
            box(m, "concrete", sx * 3.5 - 0.7, sx * 3.5 + 0.7, sy * 3.5 - 0.7, sy * 3.5 + 0.7, 0.5, 1.2)
    # service platforms
    for z, h in ((14.0, 2.75), (28.0, 1.9), (H, 1.0)):
        box(m, "metal", -h - 0.8, h + 0.8, -h - 0.8, h + 0.8, z - 0.15, z)
        parapet_rail(m, -h - 0.7, h + 0.7, -h - 0.7, h + 0.7, z)
    # dishes on the platforms
    for z, b, s in ((14.0, 0.3, 1.8), (28.0, 2.4, 1.4), (28.0, 4.3, 1.2)):
        with m.xform(rot_z(b), (0, 0, 0)):
            with m.xform(rot_x(1.25), (0.0, 3.2, z + 1.6)):
                prof = [(0.0, 0.0), (s * 0.45, 0.05 * s), (s * 0.8, 0.18 * s), (s, 0.3 * s)]
                lathe(m, "panel", prof, 24)
                lathe(m, "metal", prof, 24, inside=True)
                for k in range(3):
                    a = 2 * math.pi * k / 3
                    beam(m, "metal", (s * 0.9 * math.cos(a), s * 0.9 * math.sin(a), 0.27 * s), (0, 0, s * 0.8), 0.05)
                cylinder(m, "accent", 0.12, s * 0.75, s * 0.9, 10)
            beam(m, "metal", (0.0, 2.0, z), (0.0, 3.0, z + 1.4), 0.15)
    # mast top: whip antennas + beacons
    pipe(m, "metal", (0, 0, H), (0, 0, H + 7.0), 0.12)
    for k in range(4):
        a = math.pi / 4 + k * math.pi / 2
        pipe(m, "metal", (0.8 * math.cos(a), 0.8 * math.sin(a), H), (0.8 * math.cos(a), 0.8 * math.sin(a), H + 3.5), 0.05)
    for z in (H + 7.2, 28.5, 14.5):
        lamp(m, (0, 0, z) if z > H else (2.0, 2.0, z + 1.0), 0.25)
    # equipment shelter at the base
    box(m, "panel", 2.0, 5.5, -5.5, -2.5, 0.5, 3.3, tile=2.0, col=True)
    box(m, "metal", 1.9, 5.6, -5.6, -2.4, 3.3, 3.5)
    decal(m, "hatch", 2.6, -5.5, 4.0, -5.5, 0.5, 2.7, out=0.04)
    roof_unit(m, 3.75, -4.0, 3.5, 1.6, 1.0, 0.7)
    # cable tray from shelter up the tower
    beam(m, "metal", (2.0, -3.0, 3.0), (1.5, -1.5, 3.0), 0.2, 0.1)
    beam(m, "metal", (1.5, -1.5, 3.0), (1.05, -1.05, H), 0.2, 0.1)
    return m


def build_assembly():
    m = Model("BF_AssemblyBuilding")
    x0, x1, y0, y1 = -16.0, 16.0, -17.0, 17.0
    H = 34.0
    plinth(m, -19.5, 19.5, -19.5, 19.5, 0.5)
    box(m, "ribbed", x0, x1, y0, y1, 0.5, H, tile=4.0, col=True)
    # roof slab + parapet + edge stripe
    box(m, "metal", x0 - 0.4, x1 + 0.4, y0 - 0.4, y1 + 0.4, H, H + 0.8, tile=4.0)
    box(m, "accent", x0 - 0.45, x1 + 0.45, y0 - 0.45, y1 + 0.45, H - 1.6, H, tile=4.0, top=False)
    # vertical pilasters on all faces
    for k in np.linspace(x0, x1, 9):
        for yy in (y0, y1):
            box(m, "panel", k - 0.5, k + 0.5, yy - 0.4, yy + 0.4, 0.5, H - 1.6, tile=4.0)
    for k in np.linspace(y0, y1, 9)[1:-1]:  # the corners already have one
        for xx in (x0, x1):
            box(m, "panel", xx - 0.4, xx + 0.4, k - 0.5, k + 0.5, 0.5, H - 1.6, tile=4.0)
    # giant doors on the south and north faces: 4 vertical leaves each with hazard jambs
    for yy, sgn in ((y0, 1), (y1, -1)):
        xs = np.linspace(-11.0, 11.0, 5)
        for a, b in zip(xs, xs[1:]):
            if sgn > 0:
                decal(m, "door", a + 0.05, yy - 0.42, b - 0.05, yy - 0.42, 0.5, 28.5, out=0.02)
            else:
                decal(m, "door", -a - 0.05, yy + 0.42, -b + 0.05, yy + 0.42, 0.5, 28.5, out=0.02)
        door_frame(m, -11.5 * sgn, yy - 0.42 * sgn, 11.5 * sgn, yy - 0.42 * sgn, 0.5, 29.0, out=0.0, w=0.8)
        # door track header
        box(m, "metal", -13.0, 13.0, yy - 1.6 if sgn > 0 else yy, yy if sgn > 0 else yy + 1.6, 29.2, 30.6)
    # window bands high on the long faces
    window_band(m, x1 + 0.45, y0 + 2.0, x1 + 0.45, y1 - 2.0, 24.0, 27.0, pane=2.0, frame=False)
    window_band(m, x0 - 0.45, y1 - 2.0, x0 - 0.45, y0 + 2.0, 24.0, 27.0, pane=2.0, frame=False)
    # low office annexes along E and W
    for sx in (1, -1):
        a0, a1 = sorted((sx * x1, sx * (x1 + 3.5)))
        box(m, "panel", a0, a1, -12.0, 12.0, 0.5, 8.0, col=True)
        box(m, "metal", a0 - 0.2, a1 + 0.2, -12.2, 12.2, 8.0, 8.4)
        xe = sx * (x1 + 3.5)
        for z in (1.6, 5.0):
            if sx > 0:
                window_band(m, xe, -11.0, xe, 11.0, z, z + 1.6)
            else:
                window_band(m, xe, 11.0, xe, -11.0, z, z + 1.6)
        roof_unit(m, sx * (x1 + 1.75), -6.0, 8.4, 2.0, 1.6, 1.0)
        roof_unit(m, sx * (x1 + 1.75), 6.0, 8.4, 2.0, 1.6, 1.0)
    # roof: crane rails, beacons, comms mast, vents
    for yy in (-10.0, 10.0):
        beam(m, "accent", (x0 + 1.0, yy, H + 1.4), (x1 - 1.0, yy, H + 1.4), 0.6, 0.8)
        for xx in np.linspace(x0 + 1.0, x1 - 1.0, 6):
            beam(m, "metal", (xx, yy, H + 0.8), (xx, yy, H + 1.0), 0.6)
    for xx, yy in ((x0, y0), (x1, y0), (x1, y1), (x0, y1)):
        lamp(m, (xx * 0.97, yy * 0.97, H + 1.2), 0.35)
    for k in range(4):
        roof_unit(m, -10.0 + k * 6.5, 0.0, H + 0.8, 3.0, 2.0, 1.5)
    beam(m, "metal", (12.0, 13.0, H + 0.8), (12.0, 13.0, H + 9.0), 0.25)
    lamp(m, (12.0, 13.0, H + 9.3), 0.3)
    return m


def build_command():
    m = Model("BF_CommandCenter")
    x0, x1, y0, y1 = -7.0, 7.0, -7.0, 7.0
    plinth(m, x0 - 0.5, x1 + 0.5, y0 - 0.5, y1 + 0.5)
    zr = walls_with_windows(m, x0, x1, y0, y1, 2, door_gap=1.8, vest_gap=2.4)
    box(m, "accent", x0 - 0.06, x1 + 0.06, y0 - 0.06, y1 + 0.06, 0.4, 0.9, tile=4.0, top=False)
    # main entrance canopy on the south face
    box(m, "metal", -2.5, 2.5, y0 - 2.0, y0, 3.2, 3.45, tile=2.0, bottom=True)
    for px in (-2.3, 2.3):
        beam(m, "metal", (px, y0 - 1.85, 0.4), (px, y0 - 1.85, 3.2), 0.2)
    decal(m, "hatch", -1.2, y0, 1.2, y0, 0.45, 3.0, out=0.04)
    door_frame(m, -1.35, y0, 1.35, y0, 0.4, 3.1, out=0.0, w=0.25)
    lamp(m, (0, y0 - 1.9, 3.1), 0.16)
    vestibule(m, 1, x1, 0.4)
    vestibule(m, -1, -x0, 0.4)
    parapet_rail(m, x0, x1, y0, y1, zr)
    # control room: sill wall, then glazing that leans outward like a tower cab, under an overhanging roof
    hb, ht = 5.0, 6.0
    zb, zt = zr + 0.9, zr + 4.1
    box(m, "panel", -hb, hb, -hb, hb, zr, zb, tile=2.0)
    box(m, "accent", -hb - 0.06, hb + 0.06, -hb - 0.06, hb + 0.06, zb - 0.35, zb - 0.05, tile=2.0, top=False)
    m.collider((0, 0, (zr + zt) / 2), (2 * hb, 2 * hb, zt - zr))
    panes = 6
    for k in range(4):
        with m.xform(rot_z(k * math.pi / 2)):
            p0, p1, p2, p3 = (-hb, -hb, zb), (hb, -hb, zb), (ht, -ht, zt), (-ht, -ht, zt)
            n = norm(cross(sub(p1, p0), sub(p3, p0)))
            m.quad("glass", p0, p1, p2, p3, uv=[(0, 0), (panes / 4.0, 0), (panes / 4.0, 1), (0, 1)], n=n)
            o = mul(n, 0.1)
            for i in range(1, panes):
                t = i / panes
                beam(m, "metal", add(add(p0, mul(sub(p1, p0), t)), o), add(add(p3, mul(sub(p2, p3), t)), o), 0.12, 0.1)
            # corner post along the frustum edge
            beam(m, "metal", p1, p2, 0.22, 0.22)
    box(m, "metal", -ht - 0.4, ht + 0.4, -ht - 0.4, ht + 0.4, zt, zt + 0.45, tile=4.0, bottom=True)
    zc = zt + 0.45
    box(m, "accent", -ht - 0.46, ht + 0.46, -ht - 0.46, ht + 0.46, zt + 0.1, zt + 0.35, tile=2.0, top=False)
    # roof: lattice antenna mast with whips, a tracking dish on a pedestal, HVAC, beacons
    truss_mast(m, "accent", 3.6, 3.6, zc, zc + 9.0, 0.7, 0.3, 6, 0.12)
    pipe(m, "metal", (3.6, 3.6, zc + 9.0), (3.6, 3.6, zc + 13.0), 0.08)
    lamp(m, (3.6, 3.6, zc + 13.2), 0.2)
    for z in (zc + 4.0, zc + 7.0):
        beam(m, "metal", (2.4, 3.6, z), (4.8, 3.6, z), 0.08)
    cylinder(m, "metal", 0.35, zc, zc + 1.6, 12, -3.2, -3.2)
    with m.xform(mat_mul(rot_z(0.8), rot_x(0.75)), (-3.2, -3.2, zc + 2.1)):
        prof = [(0.0, 0.0), (0.9, 0.08), (1.6, 0.3), (2.1, 0.6)]
        lathe(m, "panel", prof, 24)
        lathe(m, "metal", prof, 24, inside=True)
        for k in range(3):
            a = 2 * math.pi * k / 3
            beam(m, "metal", (1.9 * math.cos(a), 1.9 * math.sin(a), 0.52), (0, 0, 1.7), 0.05)
        cylinder(m, "accent", 0.15, 1.6, 1.85, 10)
    box(m, "metal", -3.6, -2.8, -3.6, -2.8, zc + 1.6, zc + 2.0, tile=1.0)
    roof_unit(m, -3.0, 3.4, zc, 2.4, 1.6, 1.0)
    roof_unit(m, 3.2, -3.4, zc, 2.0, 1.6, 0.8)
    for sx in (-1, 1):
        lamp(m, (sx * ht, -ht - 0.2, zc + 0.25), 0.15)
    # access ladder on the north face up to the main roof
    for lx in (-0.4, 0.4):
        beam(m, "metal", (lx, y1 + 0.35, 0.4), (lx, y1 + 0.35, zr + 1.0), 0.08)
    z = 0.8
    while z < zr:
        beam(m, "metal", (-0.4, y1 + 0.35, z), (0.4, y1 + 0.35, z), 0.06)
        z += 0.35
    return m


def build_office():
    """Construction office: a site office block with drafting-room glazing, a plan-store annex and a roof tower crane."""
    m = Model("BF_ConstructionOffice")
    x0, x1, y0, y1 = -6.0, 6.0, -7.0, 7.0
    plinth(m, x0 - 0.5, x1 + 0.5, y0 - 0.5, y1 + 0.5)
    zr = walls_with_windows(m, x0, x1, y0, y1, 2, door_gap=1.8, vest_gap=2.4)
    # hazard band at the foot of the walls marks a works building
    box(m, "hazard", x0 - 0.06, x1 + 0.06, y0 - 0.06, y1 + 0.06, 0.4, 0.9, tile=4.0, top=False)
    # main entrance canopy on the south face
    box(m, "metal", -2.5, 2.5, y0 - 2.0, y0, 3.2, 3.45, tile=2.0, bottom=True)
    for px in (-2.3, 2.3):
        beam(m, "metal", (px, y0 - 1.85, 0.4), (px, y0 - 1.85, 3.2), 0.2)
    decal(m, "hatch", -1.2, y0, 1.2, y0, 0.45, 3.0, out=0.04)
    door_frame(m, -1.35, y0, 1.35, y0, 0.4, 3.1, out=0.0, w=0.25)
    lamp(m, (0, y0 - 1.9, 3.1), 0.16)
    # airlock vestibules to the corridor nodes (same heights as the Habitat: plinth top 0.4)
    vestibule(m, 1, x1, 0.4)
    vestibule(m, -1, x0, 0.4)
    # plan-store annex on the north face, one storey
    box(m, "ribbed", -3.5, 3.5, y1 - 0.5, y1 + 2.4, 0.4, 3.6, tile=2.0, col=True)
    box(m, "metal", -3.75, 3.75, y1 - 0.1, y1 + 2.65, 3.6, 3.85, tile=2.0, bottom=True)
    window_band(m, 3.5 - 0.8, y1 + 2.4, -3.5 + 0.8, y1 + 2.4, 1.5, 2.7)
    # roof: parapet, site cabin (drafting room), HVAC, tower crane
    parapet_rail(m, x0, x1, y0, y1, zr)
    cx0, cx1, cy0, cy1 = -5.0, -0.5, -6.0, -1.5
    zc = zr + 3.0
    box(m, "panel", cx0, cx1, cy0, cy1, zr, zc, tile=2.0, col=True)
    window_band(m, cx0 + 0.5, cy0, cx1 - 0.5, cy0, zr + 1.0, zr + 2.4)
    window_band(m, cx1, cy0 + 0.5, cx1, cy1 - 0.5, zr + 1.0, zr + 2.4)
    box(m, "metal", cx0 - 0.2, cx1 + 0.2, cy0 - 0.2, cy1 + 0.2, zc, zc + 0.25, tile=2.0, bottom=True)
    lamp(m, (cx0 + 0.3, cy0 - 0.25, zc + 0.45), 0.15)
    roof_unit(m, -3.0, 3.5, zr, 2.4, 1.6, 1.0)
    # tower crane on the north-east roof corner
    tx, ty = 3.2, 3.6
    zb = zr
    box(m, "concrete", tx - 1.3, tx + 1.3, ty - 1.3, ty + 1.3, zb, zb + 0.5, tile=2.0, col=True)
    zt = zb + 0.5 + 12.0
    truss_mast(m, "hazard", tx, ty, zb + 0.5, zt, 0.75, 0.75, 8, 0.14)
    # slewing ring and cab
    cylinder(m, "metal", 1.0, zt, zt + 0.4, 20, tx, ty, bottom=True)
    zs = zt + 0.4
    box(m, "accent", tx + 0.6, tx + 1.9, ty - 1.1, ty - 0.1, zs - 1.6, zs - 0.05, tile=1.0)
    window_band(m, tx + 1.9, ty - 1.0, tx + 1.9, ty - 0.2, zs - 1.4, zs - 0.4, pane=0.8)
    # jib (towards -X over the building, slewed 0.5 rad) and counter-jib
    with m.xform(rot_z(0.5), (tx, ty, zs)):
        L, Lc = 14.0, 6.0
        for yy in (-0.45, 0.45):
            beam(m, "hazard", (0.6, yy, 0.0), (-L, yy, 0.0), 0.14)
        beam(m, "hazard", (0.6, 0.0, 1.0), (-L, 0.0, 0.25), 0.12)
        n = 12
        for i in range(n + 1):
            x = 0.6 - (0.6 + L) * i / n
            ztop = 1.0 - 0.75 * i / n
            for yy in (-0.45, 0.45):
                beam(m, "hazard", (x, yy, 0.0), (x, 0.0, ztop), 0.06)
            beam(m, "hazard", (x, -0.45, 0.0), (x, 0.45, 0.0), 0.06)
        for yy in (-0.4, 0.4):
            beam(m, "metal", (0.6, yy, 0.0), (Lc, yy, 0.0), 0.16)
        box(m, "concrete", Lc - 2.2, Lc - 0.2, -0.8, 0.8, -0.9, -0.1, tile=1.0)  # counterweight
        # A-frame and pendant ties
        beam(m, "metal", (0.0, 0.0, 0.0), (0.0, 0.0, 3.0), 0.2)
        pipe(m, "metal", (0.0, 0.0, 3.0), (-L * 0.65, 0.0, 0.5), 0.04)
        pipe(m, "metal", (0.0, 0.0, 3.0), (Lc - 1.0, 0.0, 0.0), 0.04)
        lamp(m, (0.0, 0.0, 3.2), 0.2)
        # trolley, cable and hook block
        hx = -L * 0.7
        box(m, "metal", hx - 0.5, hx + 0.5, -0.55, 0.55, -0.35, -0.08, tile=1.0)
        pipe(m, "metal", (hx, 0.0, -0.35), (hx, 0.0, -6.0), 0.03)
        box(m, "accent", hx - 0.3, hx + 0.3, -0.25, 0.25, -6.7, -6.0, tile=1.0)
        lathe(m, "metal", [(0.0, -7.4), (0.18, -7.3), (0.12, -6.7)], 10, hx, 0.0)
    # access ladder on the east face up to the main roof (clear of the vestibule)
    for ly in (4.6, 5.4):
        beam(m, "metal", (x1 + 0.35, ly, 0.4), (x1 + 0.35, ly, zr + 1.0), 0.08)
    z = 0.8
    while z < zr:
        beam(m, "metal", (x1 + 0.35, 4.6, z), (x1 + 0.35, 5.4, z), 0.06)
        z += 0.35
    return m


def build_corridor(L):
    m = Model(f"BF_Corridor_{int(L)}m")
    h = L / 2
    W, Hc = 3.2, 3.2
    # octagonal-ish tube profile (in YZ), extruded along X
    prof = [(-1.6, 0.4), (1.6, 0.4), (1.6, 2.4), (1.0, 3.1), (-1.0, 3.1), (-1.6, 2.4)]  # floor = building plinth top
    n = len(prof)
    for i in range(n):
        a, b = prof[i], prof[(i + 1) % n]
        # outward normal of edge a->b, profile is CCW seen from +X (y right, z up): outward = (dz, -dy)
        ny, nz = (b[1] - a[1]), -(b[0] - a[0])
        ln = math.hypot(ny, nz)
        nn = (0, ny / ln, nz / ln)
        mat = "panel" if i != 0 else "metal"
        p0, p1, p2, p3 = (-h, a[0], a[1]), (-h, b[0], b[1]), (h, b[0], b[1]), (h, a[0], a[1])
        # orientation: want CCW from outside
        if dot(cross(sub(p1, p0), sub(p3, p0)), nn) < 0:
            p0, p1, p2, p3 = p3, p2, p1, p0
        m.quad(mat, p0, p1, p2, p3, tile=4.0, n=nn)
    m.collider((0, 0, 1.75), (L - 0.2, 3.2, 2.7))
    # end flanges (rings) and ribs every 2.5 m
    xs = list(np.arange(-h, h + 0.01, 2.5))
    for x in xs:
        wf = 0.35 if abs(abs(x) - h) < 1e-3 else 0.18
        for i in range(n):
            a, b = prof[i], prof[(i + 1) % n]
            s = 1.08
            beam(m, "metal" if wf < 0.3 else "accent", (x, a[0] * s, 1.75 + (a[1] - 1.75) * s), (x, b[0] * s, 1.75 + (b[1] - 1.75) * s), wf, 0.16)
    # end caps (hatch rings) — the face at each end
    for sx in (-1, 1):
        x = sx * h
        poly = [(x, y, z) for y, z in prof]
        if sx < 0:
            poly = poly[::-1]
        m.poly("metal", poly, [(p[1] / 4, p[2] / 4) for p in poly], [(sx, 0, 0)] * n)
        if sx > 0:
            decal(m, "hatch", x, -0.9, x, 0.9, 0.45, 2.75, out=0.02)
        else:
            decal(m, "hatch", x, 0.9, x, -0.9, 0.45, 2.75, out=0.02)
    # window strips along both sides
    window_band(m, -h + 1.0, -1.6, h - 1.0, -1.6, 1.5, 2.4, pane=1.25, frame=False)
    window_band(m, h - 1.0, 1.6, -h + 1.0, 1.6, 1.5, 2.4, pane=1.25, frame=False)
    # support legs to the deck + skids
    for x in np.arange(-h + 1.25, h, 5.0 if L > 12 else 3.75):
        for sy in (-1.2, 1.2):
            beam(m, "metal", (x, sy, 0.0), (x, sy, 0.4), 0.3)
        box(m, "concrete", x - 0.5, x + 0.5, -1.6, 1.6, 0.0, 0.15)
    # roof cable tray + lights
    beam(m, "metal", (-h + 0.5, 0.0, 3.2), (h - 0.5, 0.0, 3.2), 0.6, 0.12)
    for x in np.arange(-h + 2.5, h - 1.0, 5.0):
        lamp(m, (x, 0.0, 3.35), 0.12)
    return m

# ----------------------------------------------------------------------------------------------- construction rig
# BF_ConstructionRig: a folding mobile construction center. Unlike the buildings it is a hierarchy of hinged pieces
# (each a Model in its own pivot frame) driven by one legacy Animation clip for stock ModuleAnimateGeneric.
# Folded envelope (Blender coords, origin at the envelope centre): X +-1.1, Y +-0.9, Z +-1.0 (2.2 x 1.8 x 2.0 m).
RIG_ANIM = "BF_RigDeploy"
RIG_LEN = 5.0  # seconds
RIG_ENV = ((-1.1, 1.1), (-0.9, 0.9), (-1.0, 1.0))
BOOM_UP = math.radians(-55)  # about Y: raises the +X tip
LEG_OUT = math.radians(40)
JIB_RUN = 1.3
LEG_RUN = 0.8


class Piece:
    """A transform in the rig hierarchy. pos is in the parent's frame; anim(t) -> (angle about axis, offset) in it."""

    def __init__(self, name, pos, model, axis=(0, 1, 0), anim=None, children=()):
        self.name, self.pos, self.model, self.axis, self.anim = name, pos, model, axis, anim
        self.children = list(children)

    def local(self, t):
        a, off = self.anim(t) if self.anim else (0.0, (0, 0, 0))
        return axis_angle(self.axis, a), add(self.pos, off)


def axis_angle(ax, a):
    x, y, z = norm(ax)
    c, s, C = math.cos(a), math.sin(a), 1 - math.cos(a)
    return ((c + x * x * C, x * y * C - z * s, x * z * C + y * s),
            (y * x * C + z * s, c + y * y * C, y * z * C - x * s),
            (z * x * C - y * s, z * y * C + x * s, c + z * z * C))


def ease(t, t0, t1):
    u = min(1.0, max(0.0, (t - t0) / (t1 - t0)))
    return u * u * (3 - 2 * u)


def rig_chassis():
    m = Model("chassis")
    box(m, "panel", -0.95, 0.95, -0.8, 0.8, -0.85, 0.15, tile=2.0, bottom=True)
    box(m, "metal", -0.85, 0.85, -0.75, 0.75, -1.0, -0.85, tile=2.0, top=False, bottom=True)
    box(m, "metal", -0.9, 0.9, -0.75, 0.75, 0.15, 0.2, tile=2.0)
    decal(m, "hazard", -0.8, -0.8, 0.8, -0.8, -0.78, -0.6, out=0.03, urep=4.0)
    decal(m, "hazard", 0.8, 0.8, -0.8, 0.8, -0.78, -0.6, out=0.03, urep=4.0)
    decal(m, "hatch", -0.35, -0.8, 0.35, -0.8, -0.5, 0.05, out=0.03)
    decal(m, "solar", 0.75, 0.8, -0.75, 0.8, -0.5, 0.05, out=0.03, urep=2.0)
    for sx in (-1, 1):  # leg hinge plates on the end walls
        for sy in (-1, 1):
            x0, x1 = (0.95, 0.99) if sx > 0 else (-0.99, -0.95)
            box(m, "metal", x0, x1, sy * 0.55 - 0.14, sy * 0.55 + 0.14, -0.8, 0.12, tile=1.0)
    # crane turret, boom rest, mast hinge block and mast rest
    box(m, "metal", -0.95, -0.35, -0.65, -0.05, 0.2, 0.26, tile=1.0, bottom=False)
    cylinder(m, "accent", 0.26, 0.26, 0.45, 16, -0.65, -0.35)
    beam(m, "metal", (0.6, -0.35, 0.2), (0.6, -0.35, 0.44), 0.12)
    box(m, "metal", 0.8, 0.98, 0.38, 0.62, 0.2, 0.37, tile=1.0, bottom=False)
    beam(m, "metal", (-0.6, 0.5, 0.2), (-0.6, 0.5, 0.38), 0.1)
    for x in (-0.3, 0.3):
        lamp(m, (x, 0.12, 0.3), 0.1)
    m.collider((0, 0, -0.4), (2.0, 1.6, 1.2))
    return m


def rig_boom():
    m = Model("boom")  # hinge at the origin, folded along +X
    for y in (-0.12, 0.12):
        for z in (-0.12, 0.12):
            beam(m, "accent", (0.0, y, z), (1.55, y, z), 0.06)
    for k in range(5):
        x0, x1 = 0.1 + 0.29 * k, 0.1 + 0.29 * (k + 1)
        for y in (-0.12, 0.12):
            beam(m, "accent", (x0, y, -0.12), (x1, y, 0.12) if k % 2 == 0 else (x1, y, -0.12), 0.04)
    box(m, "metal", -0.12, 0.08, -0.17, 0.17, -0.17, 0.11, tile=1.0, bottom=True)
    return m


def rig_jib():
    m = Model("jib")  # slides along the boom's +X
    box(m, "hazard", 0.0, 1.4, -0.07, 0.07, -0.07, 0.07, tile=2.0, bottom=True)
    box(m, "metal", 1.4, 1.5, -0.09, 0.09, -0.09, 0.09, tile=1.0, bottom=True)
    return m


def rig_hook():
    m = Model("hook")  # hangs from the jib tip; counter-rotated so it stays vertical
    pipe(m, "metal", (0, 0, -0.09), (0, 0, -0.18), 0.015, 6)
    box(m, "hazard", -0.05, 0.05, -0.05, 0.05, -0.26, -0.18, tile=1.0, bottom=True)
    return m


def rig_mast():
    m = Model("mast")  # hinge at the origin, folded along -X, stands up along +Z
    pipe(m, "metal", (0.0, 0.0, 0.0), (-1.6, 0.0, 0.0), 0.06, 10)
    box(m, "accent", -1.78, -1.58, -0.1, 0.1, -0.1, 0.1, tile=1.0, bottom=True)
    lamp(m, (-1.86, 0.0, 0.0), 0.07)
    for sy in (-1, 1):
        beam(m, "metal", (-1.2, sy * 0.06, 0.0), (-1.2, sy * 0.36, 0.0), 0.03)
    with m.xform(IDENT, (-1.3, 0.0, 0.065)):  # dish faces local +Z = +X once the mast stands
        prof = [(0.0, 0.0), (0.12, 0.03), (0.22, 0.1)]
        lathe(m, "panel", prof, 16)
        lathe(m, "metal", prof, 16, inside=True)
        beam(m, "metal", (0.0, 0.0, 0.03), (0.0, 0.0, 0.2), 0.025)
    return m


def rig_leg(sx):
    m = Model("leg")  # hinge at the top; hangs down -Z against the end wall
    box(m, "metal", -0.04, 0.04, -0.08, 0.08, -0.95, 0.05, tile=1.0, bottom=True)
    decal(m, "hazard", sx * 0.04, -0.08 * sx, sx * 0.04, 0.08 * sx, -0.5, -0.3, out=0.025, urep=0.5)
    return m


def rig_leg_ext():
    m = Model("legext")
    box(m, "accent", -0.015, 0.015, -0.045, 0.045, -1.0, -0.2, tile=1.0)
    box(m, "metal", -0.05, 0.05, -0.12, 0.12, -1.05, -1.0, tile=1.0, bottom=True)
    return m


def build_rig():
    boom_a = lambda t: (BOOM_UP * ease(t, 2.0, 4.0), (0, 0, 0))
    hook = Piece("HookPivot", (1.45, 0.0, 0.0), rig_hook(), anim=lambda t: (-BOOM_UP * ease(t, 2.0, 4.0), (0, 0, 0)))
    jib = Piece("JibSlide", (0.2, 0.0, 0.0), rig_jib(), anim=lambda t: (0.0, (JIB_RUN * ease(t, 3.5, 5.0), 0, 0)), children=[hook])
    boom = Piece("BoomPivot", (-0.65, -0.35, 0.6), rig_boom(), anim=boom_a, children=[jib])
    mast = Piece("MastPivot", (0.9, 0.5, 0.45), rig_mast(), anim=lambda t: (math.pi / 2 * ease(t, 1.0, 3.5), (0, 0, 0)))
    kids = [boom, mast]
    i = 0
    for sx in (-1, 1):
        for sy in (-1, 1):
            ext = Piece(f"Leg{i}Ext", (0, 0, 0), rig_leg_ext(), anim=lambda t: (0.0, (0, 0, -LEG_RUN * ease(t, 1.5, 3.0))))
            kids.append(Piece(f"Leg{i}", (sx * 1.03, sy * 0.55, 0.1), rig_leg(sx),
                              anim=(lambda s: lambda t: (-s * LEG_OUT * ease(t, 0.0, 2.0), (0, 0, 0)))(sx), children=[ext]))
            i += 1
    return Piece("BF_ConstructionRig", (0, 0, 0), rig_chassis(), children=kids)


def pose(root, t):
    """The whole rig merged into one Model at animation time t (for validation and envelope measurement)."""
    out = Model(f"{root.name}@{t:g}s")
    def walk(p, R, tr):
        lr, lt = p.local(t)
        R2, t2 = mat_mul(R, lr), add(tr, apply(R, lt))
        base = out.ngroups
        for mat, (verts, uvs, normals, tris) in p.model.parts.items():
            v, u, n, ts = out._buf(mat)
            i0 = len(v)
            v.extend(add(apply(R2, x), t2) for x in verts)
            u.extend(uvs)
            n.extend(apply(R2, x) for x in normals)
            ts.extend((a + i0, b + i0, c + i0) for a, b, c in tris)
            out.meta.setdefault(mat, []).extend((g + base, e) for g, e in p.model.meta[mat])
        for g, nm in p.model.gname.items():
            out.gname[g + base] = f"{nm} in {p.name}"  # keeps the "beam@" prefix validate() keys on
        out.ngroups += p.model.ngroups + 1
        for c in p.children:
            walk(c, R2, t2)
    walk(root, IDENT, (0, 0, 0))
    return out


def bounds(model):
    v = np.array([x for p in model.parts.values() for x in p[0]])
    return v.min(0), v.max(0)


def _unity_quat(R):
    """Rotation matrix (Blender frame) -> Unity xyzw, matching mu.write_quaternion's conversion."""
    w = math.sqrt(max(0.0, 1 + R[0][0] + R[1][1] + R[2][2])) / 2
    x = math.copysign(math.sqrt(max(0.0, 1 + R[0][0] - R[1][1] - R[2][2])) / 2, R[2][1] - R[1][2])
    y = math.copysign(math.sqrt(max(0.0, 1 - R[0][0] + R[1][1] - R[2][2])) / 2, R[0][2] - R[2][0])
    z = math.copysign(math.sqrt(max(0.0, 1 - R[0][0] - R[1][1] + R[2][2])) / 2, R[1][0] - R[0][1])
    return (-x, -z, -y, w)


def _curves(p, path, n=41):
    ts = [RIG_LEN * k / (n - 1) for k in range(n)]
    vals = []
    for t in ts:
        R, pos = p.local(t)
        q = _unity_quat(R)
        vals.append((pos[0], pos[2], pos[1]) + q)  # Unity position swaps Y/Z
    props = ["m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z",
             "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w"]
    curves = []
    for j, prop in enumerate(props):
        cv = mu.MuCurve()
        cv.path, cv.property, cv.type, cv.wrapMode, cv.keys = path, prop, 0, (8, 8), []
        for k, t in enumerate(ts):
            a, b = max(0, k - 1), min(n - 1, k + 1)
            slope = (vals[b][j] - vals[a][j]) / (ts[b] - ts[a])
            key = mu.MuKey()
            key.time, key.value, key.tangent, key.tangentMode = t, vals[k][j], (slope, slope), 0
            cv.keys.append(key)
        curves.append(cv)
    return curves


def write_rig(root):
    folded, deployed = pose(root, 0.0), pose(root, RIG_LEN)
    def walk(p):
        validate(p.model)
        for c in p.children:
            walk(c)
    walk(root)
    validate(folded)
    validate(deployed)
    lo, hi = bounds(folded)
    for k in range(3):
        if lo[k] < RIG_ENV[k][0] - 1e-6 or hi[k] > RIG_ENV[k][1] + 1e-6:
            raise SystemExit(f"rig folded envelope {lo.round(3)}..{hi.round(3)} exceeds {RIG_ENV}")
    allm = [p.model for p in iter_pieces(root)]
    tex_names = sorted({t for mm in allm for mat in mm.parts for t in MATERIALS[mat][1:] if t})
    tex_index = {t: i for i, t in enumerate(tex_names)}
    mats, mat_index = [], {}
    curves = []
    def build(p, path, is_root):
        o = make_obj(p.name, p.pos if not is_root else (0.0, 0.0, 0.0))
        kids = mesh_objects(p.model, mats, mat_index, tex_index, root.name, prefix=p.name + "_")
        if p.anim:
            curves.extend(_curves(p, path))
        for c in p.children:
            kids.append(build(c, (path + "/" if path else "") + c.name, False))
        o.children = kids
        return o
    obj = build(root, "", True)
    clip = mu.MuClip()
    clip.name, clip.lbCenter, clip.lbSize, clip.wrapMode, clip.curves = RIG_ANIM, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0), 0, curves
    an = mu.MuAnimation()
    an.clips, an.clip, an.autoPlay = [clip], RIG_ANIM, 0
    obj.animation = an
    m = mu.Mu(root.name)
    texs = []
    for tn in tex_names:
        tx = mu.MuTexture(); tx.name, tx.type = tn + ".png", 0
        texs.append(tx)
    m.obj, m.materials, m.textures = obj, mats, texs
    path = os.path.join(OUT, root.name + ".mu")
    m.write(path)
    back = mu.Mu().read(path)
    assert back.obj.animation.clips[0].name == RIG_ANIM and len(back.obj.animation.clips[0].curves) == len(curves)
    dl, dh = bounds(deployed)
    print(f"wrote {root.name}.mu: {len(curves)} curves; folded {(hi - lo).round(2)} m "
          f"({lo.round(2)}..{hi.round(2)}), deployed {(dh - dl).round(2)} m ({dl.round(2)}..{dh.round(2)})")


def iter_pieces(p):
    yield p
    for c in p.children:
        yield from iter_pieces(c)



def main():
    os.makedirs(OUT, exist_ok=True)
    for name, fn in TEXTURES.items():
        write_png(os.path.join(OUT, name + ".png"), fn())
    for b in (build_habitat, build_greenhouse, build_workshop, build_silo, build_refinery, build_drill,
              build_power, build_lab, build_comms, build_assembly, build_command, build_office):
        write_model(b())
    write_model(build_corridor(10.0))
    write_model(build_corridor(20.0))
    write_rig(build_rig())


if __name__ == "__main__":
    main()
