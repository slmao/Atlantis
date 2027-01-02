// CLI offline exporter for Tidegate: npm run export-bundle [-- --out <dir>].
import { buildTidegatePrototype } from "./prototype.js";

let outDir = ".";
for (let i = 2; i < process.argv.length; ++i) {
  if (process.argv[i] === "--out" && i + 1 < process.argv.length) outDir = process.argv[++i];
}

const { prototype, scene } = buildTidegatePrototype();
const report = await prototype.exportBundle(outDir, scene);
console.log(JSON.stringify(report, null, 2));
