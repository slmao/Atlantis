// CLI static validator: npm run validate (exits 0 on clean pass, 1 on schema/unsupported errors).
import { buildStarterPrototype } from "./prototype.js";

const { prototype, scene } = buildStarterPrototype();
const report = prototype.validate(scene);
console.log(JSON.stringify(report, null, 2));
if (!report.ok) process.exit(1);
