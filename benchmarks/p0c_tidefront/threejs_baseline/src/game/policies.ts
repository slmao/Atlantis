import { nextIsolatedRoll } from "./prng.ts";

export type TidefrontPolicyKind = "OpenLoopReplay" | "NoOp" | "Weak" | "Standard";

export const ALL_POLICIES: readonly TidefrontPolicyKind[] = [
  "OpenLoopReplay",
  "NoOp",
  "Weak",
  "Standard",
];

// Deterministic closed-loop player policies matching TidefrontPolicyController.cs identically.
export class TidefrontPolicyController {
  readonly kind: TidefrontPolicyKind;
  private readonly triggerThreshold: number;
  private readonly reactionDelayTicks: number;
  private pendingDelay = 0;

  constructor(kind: TidefrontPolicyKind) {
    this.kind = kind;
    if (kind === "Weak") {
      this.triggerThreshold = 4;
      this.reactionDelayTicks = 30;
    } else if (kind === "Standard") {
      this.triggerThreshold = 2;
      this.reactionDelayTicks = 10;
    } else {
      this.triggerThreshold = Number.MAX_SAFE_INTEGER;
      this.reactionDelayTicks = 0;
    }
  }

  reset(): void {
    this.pendingDelay = 0;
  }

  shouldTriggerBarrage(activeThreatCount: number, barrageReady: boolean, tick: number, rngSeed: bigint): boolean {
    if (this.kind === "OpenLoopReplay" || this.kind === "NoOp") return false;
    if (!barrageReady || activeThreatCount < this.triggerThreshold) {
      this.pendingDelay = 0;
      return false;
    }
    this.pendingDelay++;
    if (this.pendingDelay < this.reactionDelayTicks) return false;
    this.pendingDelay = 0;
    const roll = nextIsolatedRoll(rngSeed, "policy_decision", this.kind, tick);
    return (roll & 3n) !== 3n || activeThreatCount >= this.triggerThreshold + 1;
  }
}
