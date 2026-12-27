// Float32 TRS, Vulkan look-at/projection, and frustum overlap matching TidefrontLevel.cs bit-for-bit.
export type Vec3 = [number, number, number];
export type Mat4 = Float32Array; // 16-element row-vector matrix matching System.Numerics.Matrix4x4.

export interface Transform3 {
  position: Vec3;
  rotation: Vec3;
  scale: Vec3;
}

export const f32 = Math.fround;

export function mul4(a: Mat4, b: Mat4): Mat4 {
  const o = new Float32Array(16);
  for (let r = 0; r < 4; ++r) {
    const r4 = r * 4;
    const a0 = a[r4], a1 = a[r4 + 1], a2 = a[r4 + 2], a3 = a[r4 + 3];
    for (let c = 0; c < 4; ++c) {
      o[r4 + c] = f32(
        f32(f32(a0 * b[c]) + f32(a1 * b[4 + c])) +
        f32(f32(a2 * b[8 + c]) + f32(a3 * b[12 + c]))
      );
    }
  }
  return o;
}

export function composeTrs(t: Transform3): Mat4 {
  const s = new Float32Array([
    f32(t.scale[0]), 0, 0, 0,
    0, f32(t.scale[1]), 0, 0,
    0, 0, f32(t.scale[2]), 0,
    0, 0, 0, 1,
  ]);
  const cz = f32(Math.cos(f32(t.rotation[2]))), sz = f32(Math.sin(f32(t.rotation[2])));
  const rz = new Float32Array([
    cz, sz, 0, 0,
    f32(-sz), cz, 0, 0,
    0, 0, 1, 0,
    0, 0, 0, 1,
  ]);
  const cx = f32(Math.cos(f32(t.rotation[0]))), sx = f32(Math.sin(f32(t.rotation[0])));
  const rx = new Float32Array([
    1, 0, 0, 0,
    0, cx, sx, 0,
    0, f32(-sx), cx, 0,
    0, 0, 0, 1,
  ]);
  const cy = f32(Math.cos(f32(t.rotation[1]))), sy = f32(Math.sin(f32(t.rotation[1])));
  const ry = new Float32Array([
    cy, 0, f32(-sy), 0,
    0, 1, 0, 0,
    sy, 0, cy, 0,
    0, 0, 0, 1,
  ]);
  const tr = new Float32Array([
    1, 0, 0, 0,
    0, 1, 0, 0,
    0, 0, 1, 0,
    f32(t.position[0]), f32(t.position[1]), f32(t.position[2]), 1,
  ]);
  return mul4(mul4(s, mul4(mul4(rz, rx), ry)), tr);
}

export function buildBaselineViewProjection(
  camera: Transform3,
  fovYRadians = f32(1.04719758),
  aspect = f32(16 / 9),
  nearZ = f32(0.5),
  farZ = f32(140.0),
): Mat4 {
  const camWorld = composeTrs(camera);
  const nx = f32(-camWorld[8]), ny = f32(-camWorld[9]), nz = f32(-camWorld[10]);
  const fLen = f32(Math.sqrt(f32(f32(nx * nx) + f32(f32(ny * ny) + f32(nz * nz)))));
  if (!Number.isFinite(fLen) || fLen < 1e-6) throw new Error("[TF007] Degenerate camera forward vector.");
  const fx = f32(nx / fLen), fy = f32(ny / fLen), fz = f32(nz / fLen);
  const ex = camWorld[12], ey = camWorld[13], ez = camWorld[14];

  // Cross(forward, UnitY)
  const rx = f32(-fz), ry = f32(0), rz = f32(fx);
  const rLen = f32(Math.sqrt(f32(f32(rx * rx) + f32(f32(ry * ry) + f32(rz * rz)))));
  if (!Number.isFinite(rLen) || rLen < 1e-6) throw new Error("[TF008] Degenerate camera basis.");
  const sx = f32(rx / rLen), sy = f32(ry / rLen), sz = f32(rz / rLen);

  // u = Cross(s, forward)
  const ux = f32(f32(sy * fz) - f32(sz * fy));
  const uy = f32(f32(sz * fx) - f32(sx * fz));
  const uz = f32(f32(sx * fy) - f32(sy * fx));

  const dotSE = f32(f32(sx * ex) + f32(f32(sy * ey) + f32(sz * ez)));
  const dotUE = f32(f32(ux * ex) + f32(f32(uy * ey) + f32(uz * ez)));
  const dotFE = f32(f32(fx * ex) + f32(f32(fy * ey) + f32(fz * ez)));

  const view = new Float32Array([
    sx, ux, f32(-fx), 0,
    sy, uy, f32(-fy), 0,
    sz, uz, f32(-fz), 0,
    f32(-dotSE), f32(-dotUE), dotFE, 1,
  ]);

  const f = f32(1.0 / f32(Math.tan(f32(fovYRadians * 0.5))));
  const denom = f32(nearZ - farZ);
  const proj = new Float32Array([
    f32(f / aspect), 0, 0, 0,
    0, f32(-f), 0, 0,
    0, 0, f32(farZ / denom), -1,
    0, 0, f32(f32(nearZ * farZ) / denom), 0,
  ]);
  return mul4(view, proj);
}

export function isAabbInFrustum(m: Mat4, center: Vec3, halfExtents: Vec3): boolean {
  const eps = f32(-0.0001);
  const minX = f32(center[0] - halfExtents[0]), maxX = f32(center[0] + halfExtents[0]);
  const minY = f32(center[1] - halfExtents[1]), maxY = f32(center[1] + halfExtents[1]);
  const minZ = f32(center[2] - halfExtents[2]), maxZ = f32(center[2] + halfExtents[2]);
  return planeOverlaps(m, 1, 0, 0, 1, minX, minY, minZ, maxX, maxY, maxZ, eps)
    && planeOverlaps(m, -1, 0, 0, 1, minX, minY, minZ, maxX, maxY, maxZ, eps)
    && planeOverlaps(m, 0, 1, 0, 1, minX, minY, minZ, maxX, maxY, maxZ, eps)
    && planeOverlaps(m, 0, -1, 0, 1, minX, minY, minZ, maxX, maxY, maxZ, eps)
    && planeOverlaps(m, 0, 0, 1, 0, minX, minY, minZ, maxX, maxY, maxZ, eps)
    && planeOverlaps(m, 0, 0, -1, 1, minX, minY, minZ, maxX, maxY, maxZ, eps);
}

function planeOverlaps(
  m: Mat4, px: number, py: number, pz: number, pw: number,
  minX: number, minY: number, minZ: number, maxX: number, maxY: number, maxZ: number, eps: number,
): boolean {
  let support = f32(f32(f32(px * m[12]) + f32(py * m[13])) + f32(f32(pz * m[14]) + f32(pw * m[15])));
  const cx = f32(f32(f32(px * m[0]) + f32(py * m[1])) + f32(f32(pz * m[2]) + f32(pw * m[3])));
  const cy = f32(f32(f32(px * m[4]) + f32(py * m[5])) + f32(f32(pz * m[6]) + f32(pw * m[7])));
  const cz = f32(f32(f32(px * m[8]) + f32(py * m[9])) + f32(f32(pz * m[10]) + f32(pw * m[11])));
  support = f32(support + f32(cx * (cx < 0 ? minX : maxX)));
  support = f32(support + f32(cy * (cy < 0 ? minY : maxY)));
  support = f32(support + f32(cz * (cz < 0 ? minZ : maxZ)));
  return support >= eps;
}

export function matrixEqualWithin(a: ArrayLike<number>, b: ArrayLike<number>, eps: number): { ok: boolean; idx: number; act: number; exp: number } {
  for (let i = 0; i < 16; ++i) {
    const av = f32(a[i]), bv = f32(b[i]);
    if (!Number.isFinite(av) || !Number.isFinite(bv) || Math.abs(av - bv) > eps) {
      return { ok: false, idx: i, act: av, exp: bv };
    }
  }
  return { ok: true, idx: -1, act: 0, exp: 0 };
}

// Formats float32 rounded to 5 decimals (banker's rounding, -0 normalized) matching C# MathF.Round(v, 5).ToString("F5").
export function formatFixed5(val: number): string {
  const fv = f32(val);
  const scaled = fv * 1e5;
  const floor = Math.floor(scaled);
  const diff = scaled - floor;
  let r: number;
  if (Math.abs(diff - 0.5) < 1e-9) {
    r = (floor % 2 === 0) ? floor : floor + 1;
  } else {
    r = Math.round(scaled);
  }
  let out = f32(r / 1e5);
  if (out === 0) out = 0;
  return out.toFixed(5);
}
