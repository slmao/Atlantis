// Word-masked ROMA bit-scan traversal (Spec 0260 / ADR 0297 D2-D3).

static const uint kTraceEscape = 0u;
static const uint kTraceHit = 1u;
static const uint kTraceOutside = 2u;
static const uint kTraceInvalid = 3u;

struct RomaTraceHit {
    uint status;
    float tWorld;
    float confidence;
};

RomaTraceHit traceRomaAxis(StructuredBuffer<uint> romaWords, RomaAxisGpu axis, uint axisIndex,
                           uint n, uint wpc, float3 origin, int signDir) {
    RomaTraceHit res;
    res.status = kTraceEscape;
    res.tWorld = 1e30;
    res.confidence = 1.0;

    float3 rel = origin - axis.centerAndHalf.xyz;
    float halfN = 0.5 * float(n);
    int x = int(floor(dot(rel, axis.uAndDu.xyz) / axis.uAndDu.w + halfN));
    int y = int(floor(dot(rel, axis.vAndDv.xyz) / axis.vAndDv.w + halfN));
    if (x < 0 || x >= int(n) || y < 0 || y >= int(n)) {
        res.status = kTraceOutside;
        return res;
    }

    float z = dot(rel, axis.wAndDw.xyz) / axis.wAndDw.w + halfN;
    int start = (signDir > 0) ? int(ceil(z - 0.5)) : int(floor(z - 0.5));
    if (signDir > 0) {
        if (start >= int(n)) return res;
        if (start < 0) start = 0;
    } else {
        if (start < 0) return res;
        if (start >= int(n)) start = int(n) - 1;
    }

    uint axisStride = n * n * wpc;
    uint colBase = axisIndex * axisStride + (uint(x) + n * uint(y)) * wpc;
    uint word = uint(start) >> 5u;
    uint bit = uint(start) & 31u;
    // Shift operands stay strictly within [0, 31] to prevent undefined 32-bit shifts.
    uint mask = (signDir > 0) ? (0xFFFFFFFFu << bit) : (0xFFFFFFFFu >> (31u - bit));

    [unroll]
    for (int step = 0; step < 4; ++step) {
        if (word >= wpc) break;
        uint q = romaWords[colBase + word] & mask;
        if (q != 0u) {
            uint localBit = (signDir > 0) ? firstbitlow(q) : firstbithigh(q);
            int hitIdx = int(word * 32u + localBit);
            res.status = kTraceHit;
            res.tWorld = max(0.0, float(signDir) * (float(hitIdx) + 0.5 - z) * axis.wAndDw.w);
            return res;
        }
        word = (signDir > 0) ? (word + 1u) : (word - 1u);
        mask = 0xFFFFFFFFu;
    }
    return res;
}
