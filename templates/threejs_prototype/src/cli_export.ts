// CLI offline exporter: npm run export-bundle [-- --out <dir>] (deterministic normalized bundle + v2 golden traces).
import { buildStarterPrototype } from "./prototype.js";

let outDir = "dist/bundle";
for (let i = 2; i < process.argv.length; ++i) {
  if (process.argv[i] === "--out" && i + 1 < process.argv.length) outDir = process.argv[++i];
}

const { prototype, scene } = buildStarterPrototype();
const report = await prototype.exportBundle(outDir, scene);
console.log(JSON.stringify(report, null, 2));
