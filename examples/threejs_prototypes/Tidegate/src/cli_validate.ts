// CLI static validator for Tidegate: npm run validate.
import { buildTidegatePrototype } from "./prototype.js";

const { prototype, scene } = buildTidegatePrototype();
const report = prototype.validate(scene);
console.log(JSON.stringify(report, null, 2));
if (!report.ok) process.exit(1);
