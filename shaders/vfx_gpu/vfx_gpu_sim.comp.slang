// Spec 0291 R4 / ADR 0328 D2:
// GPU Compute high-density particle simulator (up to 65,536 particles/emitter) with deterministic
// PCG spawn ring, gravity/buoyancy/drag, 3D analytic curl noise, vortex swirl/pull,
// analytic plane collision, and live screen-space depth-buffer collision with 4-tap normal reconstruction.

#include "../deferred_opaque_probe/camera.slang"

struct VfxGpuSimPush {
    uint emitterIndex;
    uint slotOffset;
    uint slotCapacity;
    uint resetAll;
};

[[vk::push_constant]]
ConstantBuffer<VfxGpuSimPush> push;

struct VfxGpuEmitterParamsGpu {
    uint4 meta0;                 // capacity, spawnBegin, spawnCount, seed
    uint4 meta1;                 // tickIndex, flags (b0=world,b1=reset,b2=stretched,b3=depthValid,b4=flipbookBlend), shapes/col, lifeMin|lifeMax<<16
    float4 emitterPosScale;      // worldPos.xyz, emitterScale
    float4 emitterNormalAndDt;   // worldNormal.xyz, dtSeconds
    float4 localOffsetRadius;    // localOffset.xyz, shapeRadius
    float4 coneSpeedTilt;        // coneAngleRad, speedMin, speedMax, tiltMinRad
    float4 tiltSizeRot;          // tiltMaxRad, sizeMin, sizeMax, rotMinRad
    float4 rotAngStretch;        // rotMaxRad, angVelMin, angVelMax, stretchFactor
    float4 stretchBuoyDragHdr;   // stretchMinLen, buoyancy, drag, hdrIntensity
    float4 baseColorRgba;        // pre-tinted linear rgb + base alpha
    float4 gravityAndTime;       // gravity.xyz, elapsedSeconds
    float4 turbulenceAndVortex;  // turbStrength, turbFreq, turbScroll, vortexStrength
    float4 vortexAndPlane;       // vortexPull, planeY, bounce, friction
    float4 collisionAndFlip;     // colRadius, depthThickness, flipCols, flipRows
    float4 depthExtentAndFlipFps;// depthW, depthH, flipFps, softFadeMeters
    float4 sizeLut[4];           // 16 sizeOverLife samples
    float4 colorLut[16];         // 16 colorOverLife RGBA samples
};

struct VfxGpuParticleStateGpu {
    float4 posAge;         // world/local pos.xyz, ageSeconds (< 0 = dead)
    float4 velLife;        // velocity.xyz, lifeSeconds
    float4 sizeRotAngRand; // baseSize, rotation, angularVelocity, rand01
    float4 misc;           // bounceCount, spawnIdBits, 0, 0
};

struct VfxParticleInstanceGpu {
    float4 centerWidth;
    float4 axisOrAngleHeight;
    float4 rgbAlpha;
    float4 uvRect;
    float4 nextUvAndParams;
};

[[vk::binding(1, 0)]]
Sampler2D<float> sceneDepth;

[[vk::binding(2, 0)]]
StructuredBuffer<VfxGpuEmitterParamsGpu> emitterParams;

[[vk::binding(3, 0)]]
RWStructuredBuffer<VfxGpuParticleStateGpu> particleStates;

[[vk::binding(4, 0)]]
RWStructuredBuffer<VfxParticleInstanceGpu> renderInstances;

// Spec 0292 R2 / ADR 0329 D1: 5 uints per emitter matching VkDrawIndexedIndirectCommand (20 B).
// [emitterIndex*5 + 1] is atomically incremented per live visible particle for zero-dead-slot indirect draw.
[[vk::binding(5, 0)]]
RWStructuredBuffer<uint> indirectCommands;

uint pcgHash(uint v) {
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float rand01(uint seed, uint tag) {
    return float(pcgHash(seed ^ (tag * 0x9E3779B9u)) & 0x00FFFFFFu) / 16777216.0;
}

float sampleSizeLut(VfxGpuEmitterParamsGpu ep, float u) {
    float scaled = saturate(u) * 15.0;
    uint idx0 = min(uint(scaled), 15u);
    uint idx1 = min(idx0 + 1u, 15u);
    float frac = scaled - float(idx0);
    float v0 = ep.sizeLut[idx0 >> 2u][idx0 & 3u];
    float v1 = ep.sizeLut[idx1 >> 2u][idx1 & 3u];
    return lerp(v0, v1, frac);
}

float4 sampleColorLut(VfxGpuEmitterParamsGpu ep, float u) {
    float scaled = saturate(u) * 15.0;
    uint idx0 = min(uint(scaled), 15u);
    uint idx1 = min(idx0 + 1u, 15u);
    float frac = scaled - float(idx0);
    return lerp(ep.colorLut[idx0], ep.colorLut[idx1], frac);
}

float3 evaluateCurlNoise(float3 pos, float freq, float scrollTime) {
    float3 p = pos * freq + float3(scrollTime, scrollTime * 0.71, scrollTime * 0.53);
    float sx = sin(p.x * 1.7 + p.y * 1.3);
    float cx = cos(p.x * 1.7 + p.y * 1.3);
    float sy = sin(p.y * 1.9 + p.z * 1.1);
    float cy = cos(p.y * 1.9 + p.z * 1.1);
    float sz = sin(p.z * 1.5 + p.x * 1.4);
    float cz = cos(p.z * 1.5 + p.x * 1.4);
    float dPz_dy = 1.9 * cy;
    float dPy_dz = 1.1 * cy;
    float dPx_dz = 1.5 * cz;
    float dPz_dx = 1.4 * cz;
    float dPy_dx = 1.7 * cx;
    float dPx_dy = 1.3 * cx;
    return float3(dPz_dy - dPy_dz, dPx_dz - dPz_dx, dPy_dx - dPx_dy) * 0.5 +
           float3(sy - sz, sz - sx, sx - sy) * 0.35;
}

float linearViewDist(float ndcZ) {
    if (abs(camera.projection[3][3]) > 0.5) {
        return -(ndcZ - camera.projection[2][3]) / camera.projection[2][2];
    }
    return camera.projection[2][3] / (ndcZ + camera.projection[2][2]);
}

bool reconstructWorldPosFromDepth(int2 px, int2 extent, out float3 outWorld, out float outLinZ) {
    outWorld = float3(0.0, 0.0, 0.0);
    outLinZ = 0.0;
    if (px.x < 0 || px.y < 0 || px.x >= extent.x || px.y >= extent.y) return false;
    float hwDepth = sceneDepth.Load(int3(px, 0));
    if (hwDepth <= 0.0 || hwDepth >= 0.99999) return false;
    float linZ = linearViewDist(hwDepth);
    if (!isfinite(linZ) || linZ <= 0.01 || linZ > 50000.0) return false;
    float2 ndc = (float2(px) + 0.5) / float2(extent) * 2.0 - 1.0;
    float p00 = camera.projection[0][0];
    float p11 = camera.projection[1][1];
    if (abs(p00) < 1e-5 || abs(p11) < 1e-5) return false;
    float3 viewPos = float3(ndc.x * linZ / p00, ndc.y * linZ / p11, -linZ);
    outWorld = camera.cameraWorldPosition + mul(transpose((float3x3)camera.view), viewPos);
    outLinZ = linZ;
    return true;
}

float3 reconstructDepthNormal(int2 px, int2 extent, float3 centerWorld, float centerLinZ, float3 fallbackN) {
    float maxDz = max(0.08 * centerLinZ, 0.04);
    float3 pL, pR, pU, pD;
    float zL, zR, zU, zD;
    bool okL = reconstructWorldPosFromDepth(px + int2(-1, 0), extent, pL, zL) && abs(zL - centerLinZ) <= maxDz;
    bool okR = reconstructWorldPosFromDepth(px + int2(1, 0), extent, pR, zR) && abs(zR - centerLinZ) <= maxDz;
    bool okU = reconstructWorldPosFromDepth(px + int2(0, -1), extent, pU, zU) && abs(zU - centerLinZ) <= maxDz;
    bool okD = reconstructWorldPosFromDepth(px + int2(0, 1), extent, pD, zD) && abs(zD - centerLinZ) <= maxDz;
    if ((!okL && !okR) || (!okU && !okD)) return fallbackN;
    float3 dx = (okR && (!okL || abs(zR - centerLinZ) <= abs(zL - centerLinZ))) ? (pR - centerWorld) : (centerWorld - pL);
    float3 dy = (okD && (!okU || abs(zD - centerLinZ) <= abs(zU - centerLinZ))) ? (pD - centerWorld) : (centerWorld - pU);
    float3 n = cross(dx, dy);
    float len2 = dot(n, n);
    if (!isfinite(len2) || len2 < 1e-10) return fallbackN;
    n *= rsqrt(len2);
    float3 toCam = camera.cameraWorldPosition - centerWorld;
    if (dot(n, toCam) < 0.0) n = -n;
    return n;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    uint localSlot = tid.x;
    if (localSlot >= push.slotCapacity) return;

    uint globalSlot = push.slotOffset + localSlot;
    VfxGpuEmitterParamsGpu ep = emitterParams[push.emitterIndex];
    uint cap = max(ep.meta0.x, 1u);
    uint spawnBegin = ep.meta0.y;
    uint spawnCount = ep.meta0.z;
    uint baseSeed = ep.meta0.w;
    uint flags = ep.meta1.y;
    bool worldSpace = (flags & 1u) != 0u;
    bool resetFlag = (push.resetAll != 0u) || ((flags & 2u) != 0u);
    bool stretched = (flags & 4u) != 0u;
    bool depthValid = (flags & 8u) != 0u;
    bool flipbookBlend = (flags & 16u) != 0u;
    uint emitShape = ep.meta1.z & 0xFu;
    uint planeColMode = (ep.meta1.z >> 4u) & 0xFu;
    uint depthColMode = (ep.meta1.z >> 8u) & 0xFu;

    VfxGpuParticleStateGpu st = particleStates[globalSlot];
    if (resetFlag) {
        st.posAge = float4(0.0, 0.0, 0.0, -1.0);
        st.velLife = float4(0.0, 0.0, 0.0, 1.0);
        st.sizeRotAngRand = float4(0.0, 0.0, 0.0, 0.0);
        st.misc = float4(0.0, 0.0, 0.0, 0.0);
    }

    uint beginMod = spawnBegin % cap;
    uint distFromBegin = (localSlot + cap - beginMod) % cap;
    bool shouldSpawn = (spawnCount > 0u) && (distFromBegin < min(spawnCount, cap));

    float scale = max(ep.emitterPosScale.w, 1e-4);
    float3 emPos = ep.emitterPosScale.xyz;
    float3 emUp = normalize(length(ep.emitterNormalAndDt.xyz) > 1e-4 ? ep.emitterNormalAndDt.xyz : float3(0.0, 1.0, 0.0));
    float3 tangentRef = abs(emUp.y) < 0.9 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 emRight = normalize(cross(tangentRef, emUp));
    float3 emFwd = normalize(cross(emUp, emRight));

    float dt = max(ep.emitterNormalAndDt.w, 0.0);
    float stepDt = dt;
    if (shouldSpawn) {
        uint spawnOrd = spawnBegin + distFromBegin;
        uint pSeed = pcgHash(baseSeed ^ (spawnOrd * 2654435761u) ^ (localSlot * 2246822519u));
        stepDt = (dt > 0.02) ? (dt * rand01(pSeed, 12u)) : 0.0;
        float3 offset = ep.localOffsetRadius.xyz * scale;
        float radius = ep.localOffsetRadius.w * scale;
        if (emitShape == 1u && radius > 0.0) {
            float u = rand01(pSeed, 1u) * 2.0 - 1.0;
            float phi = rand01(pSeed, 2u) * 6.2831853;
            float rad = radius * pow(rand01(pSeed, 3u), 0.3333333);
            float s = sqrt(max(0.0, 1.0 - u * u));
            offset += (emRight * (s * cos(phi)) + emUp * u + emFwd * (s * sin(phi))) * rad;
        } else if (emitShape == 2u && radius > 0.0) {
            float phi = rand01(pSeed, 2u) * 6.2831853;
            float rad = radius * sqrt(rand01(pSeed, 3u));
            offset += (emRight * cos(phi) + emFwd * sin(phi)) * rad;
        }

        float azim = rand01(pSeed, 4u) * 6.2831853;
        float tilt = lerp(ep.coneSpeedTilt.w, ep.tiltSizeRot.x, rand01(pSeed, 5u));
        if (emitShape == 2u) {
            tilt = ep.coneSpeedTilt.x * sqrt(rand01(pSeed, 5u));
        }
        float stilt = sin(tilt);
        float ctilt = cos(tilt);
        float3 dir = normalize(emUp * ctilt + (emRight * cos(azim) + emFwd * sin(azim)) * stilt);
        float speed = lerp(ep.coneSpeedTilt.y, ep.coneSpeedTilt.z, rand01(pSeed, 6u)) * scale;

        uint lifeMinT = max(ep.meta1.w & 0xFFFFu, 1u);
        uint lifeMaxT = max(ep.meta1.w >> 16u, lifeMinT);
        float lifeTicks = lerp(float(lifeMinT), float(lifeMaxT), rand01(pSeed, 7u));
        float lifeSec = max(lifeTicks / 60.0, 1.0 / 60.0);

        float baseSize = lerp(ep.tiltSizeRot.y, ep.tiltSizeRot.z, rand01(pSeed, 8u)) * scale;
        float initRot = lerp(ep.tiltSizeRot.w, ep.rotAngStretch.x, rand01(pSeed, 9u));
        float angVel = lerp(ep.rotAngStretch.y, ep.rotAngStretch.z, rand01(pSeed, 10u));

        float3 initPos = worldSpace ? (emPos + offset) : offset;
        st.posAge = float4(initPos, 0.0);
        st.velLife = float4(dir * speed, lifeSec);
        st.sizeRotAngRand = float4(baseSize, initRot, angVel, rand01(pSeed, 11u));
        st.misc = float4(0.0, asfloat(pSeed), 0.0, 0.0);
    }

    float age = st.posAge.w;
    float life = max(st.velLife.w, 1e-4);

    if (age < 0.0) {
        particleStates[globalSlot] = st;
        return;
    }

    if (stepDt > 0.0) {
        age += stepDt;
        if (age >= life) {
            st.posAge.w = -1.0;
            particleStates[globalSlot] = st;
            return;
        }

        float3 prevPos = st.posAge.xyz;
        float3 pos = prevPos;
        float3 vel = st.velLife.xyz;
        float3 accel = ep.gravityAndTime.xyz + float3(0.0, ep.stretchBuoyDragHdr.y, 0.0);

        float turbStr = ep.turbulenceAndVortex.x;
        if (turbStr > 1e-5) {
            float3 wPosForNoise = worldSpace ? pos : (emPos + pos);
            accel += evaluateCurlNoise(wPosForNoise, max(ep.turbulenceAndVortex.y, 1e-3),
                                       ep.gravityAndTime.w * ep.turbulenceAndVortex.z) * turbStr;
        }

        float vortexSwirl = ep.turbulenceAndVortex.w;
        float vortexPull = ep.vortexAndPlane.x;
        if (abs(vortexSwirl) > 1e-5 || abs(vortexPull) > 1e-5) {
            float3 rel = worldSpace ? (pos - emPos) : pos;
            float3 radial = rel - emUp * dot(rel, emUp);
            float rLen = length(radial);
            if (rLen > 1e-4) {
                float3 rHat = radial / rLen;
                float3 tang = normalize(cross(emUp, rHat));
                accel += tang * vortexSwirl - rHat * vortexPull;
            }
        }

        vel += accel * stepDt;
        float drag = max(ep.stretchBuoyDragHdr.z, 0.0);
        if (drag > 1e-5) {
            vel *= exp(-drag * stepDt);
        }
        pos += vel * stepDt;

        // Analytic horizontal plane collision.
        float colRadius = max(ep.collisionAndFlip.x, 0.0);
        float planeY = ep.vortexAndPlane.y;
        float bounce = saturate(ep.vortexAndPlane.z);
        float friction = saturate(ep.vortexAndPlane.w);
        if (planeColMode != 0u) {
            float worldY = worldSpace ? pos.y : (emPos.y + pos.y);
            if (worldY <= planeY + colRadius && vel.y < 0.0) {
                if (planeColMode == 2u) {
                    st.posAge.w = -1.0;
                    particleStates[globalSlot] = st;
                    return;
                } else {
                    float corrY = planeY + colRadius;
                    pos.y = worldSpace ? corrY : (corrY - emPos.y);
                    float outVy = -vel.y * bounce;
                    vel.y = (outVy < 0.15) ? 0.0 : outVy;
                    vel.x *= (1.0 - friction);
                    vel.z *= (1.0 - friction);
                    st.misc.x += 1.0;
                }
            }
        }

        // Spec 0291 R4 / Spec 0323 R3: Swept screen-space depth-buffer collision with
        // foreground-occluder rejection, 4-tap normal reconstruction, perpendicular surface-plane
        // push-out, and 0.15 m/s rest-settle damping.
        if (depthValid && depthColMode != 0u) {
            int2 depthExt = int2(int(ep.depthExtentAndFlipFps.x), int(ep.depthExtentAndFlipFps.y));
            if (depthExt.x >= 4 && depthExt.y >= 4) {
                float thickness = max(ep.collisionAndFlip.y, 0.02);
                float3 prevWorldP = worldSpace ? prevPos : (emPos + prevPos);
                float3 worldP = worldSpace ? pos : (emPos + pos);

                bool startedOccluded = false;
                float4 prevClip = mul(camera.projection, mul(camera.view, float4(prevWorldP, 1.0)));
                if (prevClip.w > 0.05) {
                    float3 prevNdc = prevClip.xyz / prevClip.w;
                    if (abs(prevNdc.x) <= 0.99 && abs(prevNdc.y) <= 0.99 &&
                        prevNdc.z > 0.0 && prevNdc.z < 0.99999) {
                        float2 prevUv = prevNdc.xy * 0.5 + 0.5;
                        int2 prevPx = clamp(int2(prevUv * float2(depthExt)), int2(0, 0), depthExt - int2(1, 1));
                        float3 prevSurfWorld;
                        float prevSurfLinZ;
                        if (reconstructWorldPosFromDepth(prevPx, depthExt, prevSurfWorld, prevSurfLinZ)) {
                            float prevPartLinZ = linearViewDist(prevNdc.z);
                            if (prevPartLinZ - prevSurfLinZ > thickness) {
                                startedOccluded = true;
                            }
                        }
                    }
                }

                if (!startedOccluded) {
                    float stepDist = length(worldP - prevWorldP);
                    float sweepStride = max(0.5 * thickness, max(colRadius, 0.05));
                    uint subSteps = clamp(uint(ceil(stepDist / sweepStride)), 1u, 4u);
                    for (uint s = 1u; s <= subSteps; ++s) {
                        float t = float(s) / float(subSteps);
                        float3 probeWorldP = lerp(prevWorldP, worldP, t);
                        float4 clip = mul(camera.projection, mul(camera.view, float4(probeWorldP, 1.0)));
                        if (clip.w <= 0.05) continue;
                        float3 ndc = clip.xyz / clip.w;
                        if (abs(ndc.x) > 0.99 || abs(ndc.y) > 0.99 || ndc.z <= 0.0 || ndc.z >= 0.99999) continue;
                        float2 uv = ndc.xy * 0.5 + 0.5;
                        int2 px = clamp(int2(uv * float2(depthExt)), int2(0, 0), depthExt - int2(1, 1));
                        float3 surfWorld;
                        float surfLinZ;
                        if (!reconstructWorldPosFromDepth(px, depthExt, surfWorld, surfLinZ)) continue;
                        float partLinZ = linearViewDist(ndc.z);
                        float pen = partLinZ - surfLinZ;
                        if (pen > -colRadius && pen <= thickness) {
                            if (depthColMode == 2u) {
                                st.posAge.w = -1.0;
                                particleStates[globalSlot] = st;
                                return;
                            } else {
                                float3 toCamVec = camera.cameraWorldPosition - probeWorldP;
                                float toCamLen = length(toCamVec);
                                float3 toCam = (toCamLen > 1e-4) ? (toCamVec / toCamLen) : float3(0.0, 1.0, 0.0);
                                float velLen = length(vel);
                                float3 antiVel = (velLen > 1e-4) ? (-vel / velLen) : toCam;
                                float3 fallbackN = (dot(antiVel, toCam) > 0.05) ? antiVel : toCam;
                                float3 surfN = reconstructDepthNormal(px, depthExt, surfWorld, surfLinZ, fallbackN);
                                float vn = dot(vel, surfN);
                                if (vn < 0.0) {
                                    float3 vt = vel - surfN * vn;
                                    float outVn = -vn * bounce;
                                    if (outVn < 0.15) outVn = 0.0;
                                    vel = vt * (1.0 - friction) + surfN * outVn;
                                    float signedHeight = dot(probeWorldP - surfWorld, surfN);
                                    float pushDist = clamp(colRadius + 0.004 - signedHeight, 0.0, thickness + colRadius);
                                    float3 resolvedWorldP = probeWorldP + surfN * pushDist + vel * ((1.0 - t) * stepDt);
                                    pos = worldSpace ? resolvedWorldP : (resolvedWorldP - emPos);
                                    st.misc.x += 1.0;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        st.posAge = float4(pos, age);
        st.velLife.xyz = vel;
        st.sizeRotAngRand.y += st.sizeRotAngRand.z * stepDt;
    }

    particleStates[globalSlot] = st;

    // Emit 80 B VfxParticleInstance directly into GPU render SSBO (zero CPU readback!).
    float uLife = saturate(age / life);
    float sizeMul = sampleSizeLut(ep, uLife);
    float4 colMul = sampleColorLut(ep, uLife);
    float partSize = max(st.sizeRotAngRand.x * sizeMul, 0.0);
    float alpha = saturate(ep.baseColorRgba.a * colMul.a);
    if (partSize <= 1e-5 || alpha <= 1e-4) {
        return;
    }

    float3 worldCenter = worldSpace ? st.posAge.xyz : (emPos + st.posAge.xyz);
    float width = partSize;
    float height = partSize;
    float3 axisOrAngle = float3(st.sizeRotAngRand.y, 0.0, 0.0);
    if (stretched) {
        float speed = length(st.velLife.xyz);
        if (speed > 1e-4) {
            axisOrAngle = st.velLife.xyz / speed;
        } else {
            axisOrAngle = emUp;
        }
        width = max(partSize * (1.0 + speed * ep.rotAngStretch.w), ep.stretchBuoyDragHdr.x);
    }

    // Spec 0323 R2 / ADR 0357 D1: 3-branch Flipbook parity with CPU vfx_evaluator.cpp & Studio VfxCpuSimulator.
    uint uCols = max(uint(ep.collisionAndFlip.z + 0.5), 1u);
    uint uRows = max(uint(ep.collisionAndFlip.w + 0.5), 1u);
    uint totalFrames = uCols * uRows;
    uint f0 = 0u;
    uint f1 = 0u;
    float fBlend = 0.0;
    if (totalFrames > 1u) {
        if (ep.depthExtentAndFlipFps.z > 0.0) {
            float exact = max(age, 0.0) * ep.depthExtentAndFlipFps.z;
            float floored = floor(exact);
            f0 = uint(floored) % totalFrames;
            f1 = (f0 + 1u) % totalFrames;
            fBlend = flipbookBlend ? saturate(exact - floored) : 0.0;
        } else if (flipbookBlend) {
            float exact = uLife * float(totalFrames - 1u);
            float floored = floor(exact);
            f0 = min(totalFrames - 1u, uint(floored));
            f1 = min(totalFrames - 1u, f0 + 1u);
            fBlend = (f0 < f1) ? saturate(exact - floored) : 0.0;
        } else {
            f0 = min(totalFrames - 1u, uint(uLife * float(totalFrames)));
            f1 = f0;
            fBlend = 0.0;
        }
    }
    float2 uvScale = float2(1.0 / float(uCols), 1.0 / float(uRows));
    float2 uv0 = float2(float(f0 % uCols) * uvScale.x, float(f0 / uCols) * uvScale.y);
    float2 uv1 = float2(float(f1 % uCols) * uvScale.x, float(f1 / uCols) * uvScale.y);

    VfxParticleInstanceGpu inst;
    inst.centerWidth = float4(worldCenter, width);
    inst.axisOrAngleHeight = float4(axisOrAngle, height);
    inst.rgbAlpha = float4(ep.baseColorRgba.rgb * colMul.rgb * ep.stretchBuoyDragHdr.w, alpha);
    inst.uvRect = float4(uv0.x, uv0.y, uvScale.x, uvScale.y);
    inst.nextUvAndParams = float4(uv1.x, uv1.y, fBlend, ep.depthExtentAndFlipFps.w);
    uint compactIdx = 0u;
    InterlockedAdd(indirectCommands[push.emitterIndex * 5u + 1u], 1u, compactIdx);
    if (compactIdx < push.slotCapacity) {
        renderInstances[push.slotOffset + compactIdx] = inst;
    }
}
