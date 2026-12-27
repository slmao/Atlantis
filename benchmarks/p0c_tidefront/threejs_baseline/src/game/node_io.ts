import { readFileSync } from "node:fs";
import {
  parseComponents,
  parseProtection,
  parseReplayPressTicks,
  parseSceneLayout,
  parseWavesStrict,
  type ComponentsDocument,
  type ProtectionDocument,
  type SceneLayoutDocument,
  type WaveSchedule,
} from "./level.ts";

// Node filesystem wrappers kept separate so core simulation/scene modules stay browser-compatible.
export function loadWavesStrict(path: string): WaveSchedule {
  return parseWavesStrict(readFileSync(path, "utf8"));
}

export function loadSceneLayout(path: string): SceneLayoutDocument {
  return parseSceneLayout(readFileSync(path, "utf8"));
}

export function loadComponents(path: string): ComponentsDocument {
  return parseComponents(readFileSync(path, "utf8"));
}

export function loadProtection(path: string): ProtectionDocument {
  return parseProtection(readFileSync(path, "utf8"));
}

export function loadReplayPressTicks(path: string): Set<number> {
  return parseReplayPressTicks(readFileSync(path, "utf8"));
}
