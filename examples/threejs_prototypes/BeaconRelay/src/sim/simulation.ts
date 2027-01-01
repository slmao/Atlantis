// Pure-logic fixed-step BeaconRelay simulation decoupled from Three.js rendering (Spec 0367 R4).

export type PolicyName = "NoOp" | "BoostNorth" | "BoostSouth" | "AlternatingPulse";

export interface ScheduleItem {
  itemId: string;
  phaseId: string;
  subGroupId: string;
  atTick: number;
  kind: string;
  lane: number;
  maxHp: number;
  reward: number;
  maxDwellTicks: number;
}

export interface ScheduleDoc {
  tickRateHz: number;
  scheduleEndTick: number;
  tailObservationTicks: number;
  items: ScheduleItem[];
}

export interface ScenePositions {
  beaconCore: [number, number, number];
  shieldNorth: [number, number, number];
  shieldSouth: [number, number, number];
  pylonNorth: [number, number, number];
  pylonSouth: [number, number, number];
}

export interface ActiveDrone {
  itemId: string;
  lane: number;
  x: number;
  z: number;
  hp: number;
  reward: number;
  speedPerTick: number;
  active: boolean;
}

export interface SimCheckpointData {
  tick: number;
  counters: Record<string, number>;
  entities: Array<{ entityGuid: string; position: [number, number, number]; active: boolean }>;
}

export const ENTITY_GUIDS = {
  BEACON_CORE: "36700000-0000-4000-8000-000000000201",
  SHIELD_NORTH: "36700000-0000-4000-8000-000000000202",
  SHIELD_SOUTH: "36700000-0000-4000-8000-000000000203",
  PYLON_NORTH: "36700000-0000-4000-8000-000000000301",
  PYLON_SOUTH: "36700000-0000-4000-8000-000000000302",
} as const;

const LANE_Z = [-4.5, -1.5, 1.5, 4.5] as const;
const SPAWN_X = 10.5;
const CORE_X = -4.0;
const TOWER_FIRE_INTERVAL = 30;
const TOWER_DAMAGE = 12;
const OVERDRIVE_COOLDOWN = 90;
const OVERDRIVE_DAMAGE = 28;
const PYLON_RANGE_SQ = 6.5 * 6.5;

export class BeaconRelaySimulation {
  readonly schedule: ScheduleDoc;
  readonly positions: ScenePositions;
  readonly policy: PolicyName;
  tick = 0;
  activated = 0;
  cleared = 0;
  breached = 0;
  score = 0;
  coreIntegrity = 100;
  overdrivesFired = 0;
  private nextOverdriveTick = 60;
  private nextAlternatingNorth = true;
  readonly drones: ActiveDrone[] = [];

  constructor(schedule: ScheduleDoc, positions: ScenePositions, policy: PolicyName) {
    this.schedule = schedule;
    this.positions = positions;
    this.policy = policy;
  }

  stepTick(manualChannel?: "north" | "south"): void {
    this.tick += 1;

    // 1. Spawn scheduled drones deterministically in item order.
    for (const item of this.schedule.items) {
      if (item.atTick === this.tick) {
        const z = LANE_Z[item.lane] ?? 0.0;
        const speed = (SPAWN_X - CORE_X) / Math.max(1, item.maxDwellTicks);
        this.drones.push({
          itemId: item.itemId,
          lane: item.lane,
          x: SPAWN_X,
          z,
          hp: item.maxHp,
          reward: item.reward,
          speedPerTick: speed,
          active: true,
        });
        this.activated += 1;
      }
    }

    // 2. Policy or manual pylon overdrive pulse using actual scene pylon world coordinates.
    const channel = manualChannel ?? this.pickPolicyChannel();
    if (channel !== undefined && this.tick >= this.nextOverdriveTick) {
      const pylon = channel === "north" ? this.positions.pylonNorth : this.positions.pylonSouth;
      let hitAny = false;
      for (const d of this.drones) {
        if (!d.active) continue;
        const dx = d.x - pylon[0];
        const dz = d.z - pylon[2];
        if (dx * dx + dz * dz <= PYLON_RANGE_SQ) {
          d.hp -= OVERDRIVE_DAMAGE;
          hitAny = true;
        }
      }
      if (hitAny) {
        this.overdrivesFired += 1;
        this.nextOverdriveTick = this.tick + OVERDRIVE_COOLDOWN;
        if (this.policy === "AlternatingPulse") this.nextAlternatingNorth = !this.nextAlternatingNorth;
      }
    }

    // 3. Steady shield tower defense pulses every 30 ticks (north targets lanes 0-1 first, south targets lanes 2-3 first).
    if (this.tick % TOWER_FIRE_INTERVAL === 0) {
      this.fireTower(this.positions.shieldNorth, 0, 1);
      this.fireTower(this.positions.shieldSouth, 2, 3);
    }

    // 4. Resolve kills, movement, and core breaches.
    for (const d of this.drones) {
      if (!d.active) continue;
      if (d.hp <= 0) {
        d.active = false;
        this.cleared += 1;
        this.score += d.reward;
        continue;
      }
      d.x -= d.speedPerTick;
      if (d.x <= CORE_X) {
        d.active = false;
        this.breached += 1;
        this.coreIntegrity = Math.max(0, this.coreIntegrity - 10);
      }
    }
  }

  captureCheckpoint(): SimCheckpointData {
    return {
      tick: this.tick,
      counters: {
        activated: this.activated,
        breached: this.breached,
        cleared: this.cleared,
        coreIntegrity: this.coreIntegrity,
        overdrivesFired: this.overdrivesFired,
        score: this.score,
      },
      entities: [
        { entityGuid: ENTITY_GUIDS.BEACON_CORE, position: [...this.positions.beaconCore], active: this.coreIntegrity > 0 },
        { entityGuid: ENTITY_GUIDS.SHIELD_NORTH, position: [...this.positions.shieldNorth], active: true },
        { entityGuid: ENTITY_GUIDS.SHIELD_SOUTH, position: [...this.positions.shieldSouth], active: true },
        { entityGuid: ENTITY_GUIDS.PYLON_NORTH, position: [...this.positions.pylonNorth], active: true },
        { entityGuid: ENTITY_GUIDS.PYLON_SOUTH, position: [...this.positions.pylonSouth], active: true },
      ],
    };
  }

  private pickPolicyChannel(): "north" | "south" | undefined {
    if (this.policy === "NoOp") return undefined;
    if (this.policy === "BoostNorth") return "north";
    if (this.policy === "BoostSouth") return "south";
    return this.nextAlternatingNorth ? "north" : "south";
  }

  private fireTower(towerPos: [number, number, number], prefLaneA: number, prefLaneB: number): void {
    let best: ActiveDrone | undefined;
    let bestDistSq = Number.POSITIVE_INFINITY;
    for (const d of this.drones) {
      if (!d.active || d.hp <= 0) continue;
      if (d.lane !== prefLaneA && d.lane !== prefLaneB) continue;
      const dx = d.x - towerPos[0];
      const dz = d.z - towerPos[2];
      const distSq = dx * dx + dz * dz;
      if (distSq < bestDistSq) {
        bestDistSq = distSq;
        best = d;
      }
    }
    if (!best) {
      for (const d of this.drones) {
        if (!d.active || d.hp <= 0) continue;
        const dx = d.x - towerPos[0];
        const dz = d.z - towerPos[2];
        const distSq = dx * dx + dz * dz;
        if (distSq < bestDistSq) {
          bestDistSq = distSq;
          best = d;
        }
      }
    }
    if (best) best.hp -= TOWER_DAMAGE;
  }
}
