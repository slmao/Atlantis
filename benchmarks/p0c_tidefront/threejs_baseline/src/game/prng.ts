// Exact 64-bit SplitMix64 isolated PRNG matching TidefrontLevel.NextIsolatedRoll bit-for-bit.
const MASK64 = 0xFFFFFFFFFFFFFFFFn;

export function nextIsolatedRoll(baseSeed: bigint, domain: string, logicalId: string, stepIndex: number): bigint {
  let h = (baseSeed ^ 0x9E3779B97F4A7C15n) & MASK64;
  h = mixString(h, domain);
  h = mixString(h, logicalId);
  h = (h ^ ((BigInt(stepIndex >>> 0) * 0xBF58476D1CE4E5B9n) & MASK64)) & MASK64;
  return splitMix64(h);
}

function mixString(seed: bigint, text: string): bigint {
  let h = seed;
  for (let i = 0; i < text.length; ++i) {
    h = ((h ^ BigInt(text.charCodeAt(i))) * 0x100000001B3n) & MASK64;
  }
  return h;
}

function splitMix64(z: bigint): bigint {
  z = (z + 0x9E3779B97F4A7C15n) & MASK64;
  z = ((z ^ (z >> 30n)) * 0xBF58476D1CE4E5B9n) & MASK64;
  z = ((z ^ (z >> 27n)) * 0x94D049BB133111EBn) & MASK64;
  return (z ^ (z >> 31n)) & MASK64;
}
