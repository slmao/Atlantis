#!/usr/bin/env python3
"""Spec 0379: CPU model of conservative-voxel-shell inflation for cosine BOM-DDA (stdlib only).

Cosine rays from surfels on the two upper spheres of pbr_material_demo hit (a) analytic spheres and (b) the
conservative voxel shell (every cell the surface touches); voxel hits carry the radiance at the surface point nearest
the cell centre, as a surface-cache record does. Prints E_vox / E_ana (nz-weighted); see
docs/architecture/gi_reference_known_limitations.md (KL-1).
"""
from __future__ import annotations

import argparse
import math
import random

R = 1.0
SPHERES = [(-1.3, 1.3, 0.0), (1.3, 1.3, 0.0), (-1.3, -1.3, 0.0), (1.3, -1.3, 0.0)]
LIT = [True, True, False, False]  # lower spheres are pure metal: no diffuse radiance
DIR_PROP = (0.49552038, 0.47942555, -0.72430014)
DIR_LUM, PL_LUM = 2.0 * (0.2126 + 0.7152 * 0.95 + 0.0722 * 0.9), 8.0 * (0.2126 * 0.3 + 0.7152 * 0.5 + 0.0722)
PL_POS, PL_RANGE = (2.0, 2.0, 3.0), 8.0


def _dot(a, b): return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
def _sub(a, b): return (a[0] - b[0], a[1] - b[1], a[2] - b[2])
def _add(a, b): return (a[0] + b[0], a[1] + b[1], a[2] + b[2])
def _mul(a, s): return (a[0] * s, a[1] * s, a[2] * s)
def _norm(a): l = math.sqrt(_dot(a, a)); return (a[0] / l, a[1] / l, a[2] / l)
def _cross(a, b): return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])


def _radiance(p, n):
    e = DIR_LUM * max(0.0, _dot(n, _mul(DIR_PROP, -1.0)))
    d = _sub(PL_POS, p)
    dist = math.sqrt(_dot(d, d))
    att = max(0.0, 1.0 - (dist / PL_RANGE) ** 2) ** 2 / max(dist * dist, 1e-3)
    return e + PL_LUM * att * max(0.0, _dot(n, _mul(d, 1.0 / dist)))


class VoxelShell:
    def __init__(self, resolution: int, half_extent: float) -> None:
        self.n, self.he = resolution, half_extent
        self.h = 2.0 * half_extent / resolution

    def occupied(self, v) -> int:
        c = [-self.he + (v[i] + 0.5) * self.h for i in range(3)]
        hx = 0.5 * self.h
        for i, s in enumerate(SPHERES):
            d = [abs(c[k] - s[k]) for k in range(3)]
            if max(d) > R + self.h:
                continue
            lo = math.sqrt(sum(max(x - hx, 0.0) ** 2 for x in d))
            hi = math.sqrt(sum((x + hx) ** 2 for x in d))
            if lo <= R <= hi:
                return i
        return -1

    def safe_origin(self, p, n):
        """Mirrors computeSurfelSafeOrigin: first clear offset among 0.35/0.70/1.05/1.45 h along the geometric normal."""
        h = self.h * sum(abs(c) for c in n)
        cap = max(1.5 * self.h, 0.5 * h)
        offs = [min(k * h, cap) for k in (0.35, 0.70, 1.05, 1.45)]

        def occ(o):
            v = [int((_add(p, _mul(n, o))[i] + self.he) / self.h) for i in range(3)]
            return all(0 <= c < self.n for c in v) and self.occupied(v) >= 0

        o = [occ(x) for x in offs]
        chosen = min(0.5 * h, cap)
        if not o[1] and not o[2]: chosen = offs[2]
        elif not o[1]: chosen = offs[1]
        elif not o[0]: chosen = offs[0]
        elif not o[2]: chosen = offs[2]
        elif not o[3]: chosen = offs[3]
        return _add(p, _mul(n, chosen))

    def trace(self, o, d):
        """Amanatides-Woo traversal; returns (sphere, voxel) of the first occupied cell or None."""
        inv = [1.0 / d[i] if abs(d[i]) > 1e-7 else 1e20 for i in range(3)]
        t0 = [(-self.he - o[i]) * inv[i] for i in range(3)]
        t1 = [(self.he - o[i]) * inv[i] for i in range(3)]
        te = max(0.0, max(min(a, b) for a, b in zip(t0, t1)))
        tx = min(max(a, b) for a, b in zip(t0, t1))
        if tx <= te:
            return None
        v = [max(0, min(self.n - 1, int((o[i] + d[i] * (te + 1e-4) + self.he) / self.h))) for i in range(3)]
        st = [1 if d[i] >= 0 else -1 for i in range(3)]
        tmax = [((-self.he + (v[i] + (st[i] > 0)) * self.h) - o[i]) * inv[i] if abs(d[i]) > 1e-7 else 1e30 for i in range(3)]
        td = [abs(self.h * inv[i]) for i in range(3)]
        for _ in range(4000):
            s = self.occupied(v)
            if s >= 0:
                return s, tuple(v)
            ax = 0 if (tmax[0] < tmax[1] and tmax[0] < tmax[2]) else (1 if tmax[1] < tmax[2] else 2)
            tc = tmax[ax]
            tmax[ax] += td[ax]
            v[ax] += st[ax]
            if v[ax] < 0 or v[ax] >= self.n or tc > tx:
                return None
        return None


def _sphere_t(o, d, c):
    oc = _sub(o, c)
    b = _dot(oc, d)
    disc = b * b - (_dot(oc, oc) - R * R)
    if disc < 0:
        return None
    t = -b - math.sqrt(disc)
    return t if t > 1e-5 else None


def _cos_dir(n, rng):
    up = (0.0, 1.0, 0.0) if abs(n[1]) < 0.999 else (1.0, 0.0, 0.0)
    t = _norm(_cross(up, n))
    b = _cross(n, t)
    u1, u2 = rng.random(), rng.random()
    r, ph = math.sqrt(u1), 2.0 * math.pi * u2
    return _norm(_add(_add(_mul(t, r * math.cos(ph)), _mul(b, r * math.sin(ph))), _mul(n, math.sqrt(max(0.0, 1.0 - u1)))))


def shell_bias(resolution: int = 96, half_extent: float = 3.08, surfels: int = 24, rays: int = 600,
               seed: int = 7) -> dict[int, float]:
    """Returns {sphere_index: nz-weighted E_vox / E_ana} for the two upper spheres."""
    shell = VoxelShell(resolution, half_extent)
    rng = random.Random(seed)
    out: dict[int, float] = {}
    for src in (0, 1):
        num = den = 0.0
        for _ in range(surfels):
            while True:
                nx, ny = rng.uniform(-1, 1), rng.uniform(-1, 1)
                if nx * nx + ny * ny < 0.98:
                    break
            n = (nx, ny, math.sqrt(1 - nx * nx - ny * ny))
            origin = shell.safe_origin(_add(SPHERES[src], n), n)
            e_ana = e_vox = 0.0
            for _ in range(rays):
                d = _cos_dir(n, rng)
                best = None
                for i, c in enumerate(SPHERES):
                    t = _sphere_t(origin, d, c)
                    if t is not None and (best is None or t < best[0]):
                        best = (t, i)
                if best and LIT[best[1]] and best[1] != src:
                    hp = _add(origin, _mul(d, best[0]))
                    e_ana += _radiance(hp, _norm(_sub(hp, SPHERES[best[1]])))
                hit = shell.trace(origin, d)
                if hit and hit[0] != src and LIT[hit[0]]:
                    c = [-shell.he + (hit[1][k] + 0.5) * shell.h for k in range(3)]
                    nrm = _norm(_sub(tuple(c), SPHERES[hit[0]]))
                    e_vox += _radiance(_add(SPHERES[hit[0]], _mul(nrm, R)), nrm)
            num += n[2] * e_vox / rays
            den += n[2] * e_ana / rays
        out[src] = num / den if den > 0 else float("nan")
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--resolution", type=int, default=96)
    ap.add_argument("--half-extent", type=float, default=3.08)
    ap.add_argument("--surfels", type=int, default=24)
    ap.add_argument("--rays", type=int, default=600)
    ap.add_argument("--seed", type=int, default=7)
    a = ap.parse_args()
    r = shell_bias(a.resolution, a.half_extent, a.surfels, a.rays, a.seed)
    print(f"resolution={a.resolution} E_vox/E_ana sid0={r[0]:.3f} sid1={r[1]:.3f}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
