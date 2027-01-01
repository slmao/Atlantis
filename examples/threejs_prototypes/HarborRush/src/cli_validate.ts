// CLI static validator for HarborRush: npm run validate.
import { buildHarborRushPrototype } from "./prototype.js";

const { prototype, scene } = buildHarborRushPrototype();
const report = prototype.validate(scene);
console.log(JSON.stringify(report, null, 2));
if (!report.ok) process.exit(1);
