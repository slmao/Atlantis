// Static-guarded offline compiler evaluating pure-data TypeScript rule scripts into canonical Tidefront patch JSON (Spec 0357 R1 / ADR 0391 D1).
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import type { CompiledRulePatch } from "./rule_builder.ts";

const ALLOWED_IMPORTS = new Set(["./rule_builder.ts", "atlantis/rule_builder"]);

const FORBIDDEN_PATTERNS: ReadonlyArray<{ code: string; regex: RegExp; label: string }> = [
  { code: "TS_FORBIDDEN_IMPORT", regex: /\brequire\s*\(/, label: "CommonJS require()" },
  { code: "TS_FORBIDDEN_IMPORT", regex: /\bimport\s*\(/, label: "dynamic import()" },
  { code: "TS_FORBIDDEN_API", regex: /\beval\s*\(/, label: "eval()" },
  { code: "TS_FORBIDDEN_API", regex: /\bnew\s+Function\b|\bFunction\s*\(/, label: "Function constructor" },
  { code: "TS_FORBIDDEN_API", regex: /\bprocess\b/, label: "process global" },
  { code: "TS_FORBIDDEN_API", regex: /\bglobalThis\b|\bglobal\b/, label: "globalThis/global" },
  { code: "TS_FORBIDDEN_API", regex: /\bfetch\s*\(|\bXMLHttpRequest\b|\bWebSocket\b/, label: "network API" },
  { code: "TS_FORBIDDEN_API", regex: /\bchild_process\b|\bnode:fs\b|\bnode:net\b|\bnode:http\b|\bnode:os\b|\bnode:vm\b/, label: "Node builtin module" },
  { code: "TS_FORBIDDEN_API", regex: /\b__dirname\b|\b__filename\b|\bimport\.meta\b/, label: "filesystem/module meta access" },
  { code: "TS_FORBIDDEN_API", regex: /\bDeno\b|\bBun\b/, label: "runtime escape global" },
];

function stripCommentsAndValidate(source: string): { ok: true; rewritten: string } | { ok: false; code: string; message: string } {
  const withoutComments = source
    .replace(/\/\*[\s\S]*?\*\//g, " ")
    .replace(/\/\/[^\n]*/g, " ");

  const importRe = /\b(?:import|export)\s+(?:[^'"]*?\s+from\s+)?["']([^"']+)["']/g;
  let m: RegExpExecArray | null;
  while ((m = importRe.exec(withoutComments)) !== null) {
    const spec = m[1];
    if (!ALLOWED_IMPORTS.has(spec)) {
      return { ok: false, code: "TS_FORBIDDEN_IMPORT", message: `Import '${spec}' is forbidden; only './rule_builder.ts' or 'atlantis/rule_builder' is allowed.` };
    }
  }

  for (const rule of FORBIDDEN_PATTERNS) {
    if (rule.regex.test(withoutComments)) {
      return { ok: false, code: rule.code, message: `Forbidden construct detected: ${rule.label}.` };
    }
  }

  const builderHref = pathToFileURL(path.join(path.dirname(fileURLToPath(import.meta.url)), "rule_builder.ts")).href;
  const rewritten = source.replace(
    /from\s+["'](?:\.\/rule_builder\.ts|atlantis\/rule_builder)["']/g,
    `from ${JSON.stringify(builderHref)}`,
  );
  return { ok: true, rewritten };
}

function validateCompiledPatch(patch: unknown, expectedBaseVersion: number): CompiledRulePatch {
  if (!patch || typeof patch !== "object") throw new Error("Rule module default export must return a CompiledRulePatch object.");
  const obj = patch as Record<string, unknown>;
  if (obj.schema !== "atlantis.ts_rule_patch/1") throw new Error(`Expected schema 'atlantis.ts_rule_patch/1', got '${String(obj.schema)}'.`);
  if (obj.baseVersion !== expectedBaseVersion) throw new Error(`Compiled baseVersion=${String(obj.baseVersion)} != expected ${expectedBaseVersion}.`);
  if (!obj.wavePatch && !obj.scenePatch) throw new Error("Compiled patch has neither wavePatch nor scenePatch.");
  return obj as unknown as CompiledRulePatch;
}

async function main(): Promise<number> {
  const args = process.argv.slice(2);
  let scriptPath = "";
  let baseVersion = 1;
  for (let i = 0; i + 1 < args.length; i += 2) {
    if (args[i] === "--script") scriptPath = args[i + 1];
    else if (args[i] === "--base-version") baseVersion = Number(args[i + 1]);
  }
  if (!scriptPath || !Number.isInteger(baseVersion) || baseVersion < 1) {
    process.stdout.write(JSON.stringify({ ok: false, code: "TS_USAGE_ERROR", message: "usage: compile_rule.ts --script <file.ts> --base-version <int>" }) + "\n");
    return 2;
  }

  const rawSource = fs.readFileSync(scriptPath, "utf8");
  const checked = stripCommentsAndValidate(rawSource);
  if (!checked.ok) {
    process.stdout.write(JSON.stringify({ ok: false, code: checked.code, message: checked.message }) + "\n");
    return 1;
  }

  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "atlantis_ts_rule_"));
  const tmpFile = path.join(tmpDir, "rule_entry.ts");
  try {
    fs.writeFileSync(tmpFile, checked.rewritten, "utf8");
    const mod = await import(pathToFileURL(tmpFile).href);
    const entry = mod.default;
    if (typeof entry !== "function") {
      process.stdout.write(JSON.stringify({ ok: false, code: "TS_MISSING_DEFAULT_EXPORT", message: "Rule script must default-export a function (baseVersion: number) => CompiledRulePatch." }) + "\n");
      return 1;
    }
    const rawPatch = entry(baseVersion);
    const validated = validateCompiledPatch(rawPatch, baseVersion);
    process.stdout.write(JSON.stringify({ ok: true, code: "OK", data: validated }) + "\n");
    return 0;
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    process.stdout.write(JSON.stringify({ ok: false, code: "TS_COMPILE_OR_EXEC_FAILED", message: msg }) + "\n");
    return 1;
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
}

process.exitCode = await main();
