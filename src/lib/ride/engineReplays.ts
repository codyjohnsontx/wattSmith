import type { Workout, WorkoutStep } from "@/lib/workout/types";
import { createRideState, reduce } from "./engine/reducer";
import { buildTimeline } from "./engine/timeline";
import type { EngineOptions, RideCommand, RideEvent, RideState, TrainerStatus } from "./engine/types";

// Golden replays: scripted rides run through this engine and written to
// desktop/fixtures/ride-engine, one file per ride. The desktop app's C# engine
// must give the same state and trainer commands after every event, and the same
// recorded rows. Write them with `npm run generate:engine-replays`;
// engineReplays.test.ts fails when the committed files are out of date.

interface ReplayScript {
  name: string;
  description: string;
  workout: Workout;
  ftp: number;
  options?: Partial<EngineOptions>;
  events: RideEvent[];
}

const FTP = 200;

function workout(id: string, blocks: WorkoutStep[]): Workout {
  return {
    id,
    name: id,
    description: "",
    ftp: 250,
    blocks,
    createdAt: "2026-01-01T00:00:00.000Z",
    updatedAt: "2026-01-01T00:00:00.000Z",
  };
}

function steady(id: string, durationSeconds: number, targetPercentFTP: number): WorkoutStep {
  return { id, type: "steady", label: id, targetMode: "single", durationSeconds, targetPercentFTP };
}

function ramp(id: string, durationSeconds: number, startPercentFTP: number, endPercentFTP: number): WorkoutStep {
  return { id, type: "steady", label: id, targetMode: "ramp", durationSeconds, startPercentFTP, endPercentFTP };
}

function freeRide(id: string, durationSeconds: number): WorkoutStep {
  return { ...steady(id, durationSeconds, 60), ergEnabled: false };
}

const at = {
  command: (nowMs: number, command: RideCommand): RideEvent => ({ type: "command", nowMs, command }),
  status: (nowMs: number, status: TrainerStatus): RideEvent => ({ type: "trainerStatus", nowMs, status }),
  bias: (nowMs: number, percent: number): RideEvent => ({ type: "ftpBias", nowMs, percent }),
  erg: (nowMs: number, enabled: boolean): RideEvent => ({ type: "ergMode", nowMs, enabled }),
};

interface RideShape {
  endMs: number;
  // Uneven tick times with fractions, as a real timer gives them.
  jitter?: boolean;
  // Power and cadence each second; null sends no trainer sample.
  rider?: (nowMs: number) => { power?: number; cadence?: number } | null;
  heartRate?: boolean;
  // No ticks or samples between these times (a sleeping computer).
  silent?: [fromMs: number, toMs: number];
}

const pedaling = (nowMs: number) => ({ power: 120 + ((nowMs / 1000) * 37) % 90, cadence: 84 + ((nowMs / 1000) * 5) % 9 });

// Connects at 0, starts at 0, then ticks every 250 ms or so with a trainer
// sample each second, merged with `extra` in time order.
function ride(extra: RideEvent[], { endMs, jitter, rider = pedaling, heartRate, silent }: RideShape): RideEvent[] {
  const timed: RideEvent[] = [];
  const isSilent = (nowMs: number) => silent !== undefined && nowMs > silent[0] && nowMs < silent[1];
  for (let i = 1; i * 250 <= endMs; i += 1) {
    const nowMs = i * 250 + (jitter ? ((i * 7919) % 97) * 0.7 : 0);
    if (!isSilent(nowMs)) timed.push({ type: "tick", nowMs });
    if (i % 4 !== 2 || isSilent(nowMs)) continue;
    const sample = rider(i * 250);
    if (sample) timed.push({ type: "sample", nowMs: nowMs + 20, ...sample, source: "trainer" });
    if (heartRate) timed.push({ type: "sample", nowMs: nowMs + 60, heartRate: 110 + (i % 40), source: "heartRateMonitor" });
  }
  // The sort is stable: at one time the tick comes first, then `extra` in order.
  const events = [...timed, ...extra].sort((a, b) => a.nowMs - b.nowMs);
  return [at.status(0, "connecting"), at.status(0, "connected"), at.command(0, "start"), ...events];
}

const scripts: ReplayScript[] = [
  {
    name: "steps",
    description: "Steady steps, a range target and a repeat ridden to the end, with the 10 s re-send and heart rate.",
    workout: workout("steps", [
      { ...steady("warmup", 12, 50), type: "warmup" },
      {
        id: "set",
        type: "repeat",
        label: "Set",
        repeatCount: 2,
        children: [steady("on", 6, 112.5), { ...steady("off", 4, 55), type: "recovery" }],
      },
      { id: "range", type: "steady", label: "Range", targetMode: "range", durationSeconds: 8, minPercentFTP: 83, maxPercentFTP: 90 },
    ]),
    ftp: 203,
    events: ride([], { endMs: 41_000, heartRate: true }),
  },
  {
    name: "ramp",
    description: "Ramps up and down on uneven fractional timestamps: 1 W writes, some held back by the write interval.",
    workout: workout("ramp", [ramp("up", 20, 50, 97), ramp("down", 9, 97, 40), steady("hold", 5, 61)]),
    ftp: FTP,
    events: ride([], { endMs: 35_000, jitter: true }),
  },
  {
    name: "free-ride",
    description: "A free-ride block entered by riding, paused and left by riding; then ERG switched off and on, also while paused.",
    workout: workout("free-ride", [steady("before", 5, 70), freeRide("free", 10), steady("after", 20, 90)]),
    ftp: FTP,
    events: ride(
      [
        at.command(8_000, "pause"),
        at.command(10_500, "resume"),
        at.erg(20_000, false),
        at.erg(23_000, true),
        at.erg(25_100, false),
        at.command(26_000, "pause"),
        at.erg(27_000, true),
        at.command(28_000, "resume"),
      ],
      { endMs: 40_000 },
    ),
  },
  {
    name: "pause-resume",
    description: "Pauses on and inside a second, pedaling while paused, ignored commands, a computer that sleeps for 30 s, then stop.",
    workout: workout("pause-resume", [steady("a", 15, 75), ramp("b", 30, 75, 100)]),
    ftp: FTP,
    events: ride(
      [
        at.command(3_000, "resume"),
        at.command(4_000, "pause"),
        at.command(5_200, "pause"),
        at.command(7_000, "resume"),
        at.command(9_430, "pause"),
        at.command(12_610, "resume"),
        at.command(50_000, "stop"),
        at.command(50_500, "resume"),
      ],
      { endMs: 51_000, silent: [15_000, 45_000] },
    ),
  },
  {
    name: "auto-pause",
    description: "The rider stops: automatic pause after 5 s at zero cadence, resumed by pedaling; the second one is made manual and needs resume.",
    workout: workout("auto-pause", [steady("a", 20, 80), steady("b", 20, 60)]),
    ftp: FTP,
    events: ride([at.command(26_000, "pause"), at.command(31_000, "resume")], {
      endMs: 45_000,
      rider: (nowMs) =>
        (nowMs > 4_000 && nowMs < 13_000) || (nowMs > 18_000 && nowMs < 28_000) ? { power: 0, cadence: 0 } : pedaling(nowMs),
    }),
  },
  {
    name: "skip-back-extend",
    description: "Skip, back to the block start and to the block before, extend inside a ramp and on a block start, then skip past the end.",
    workout: workout("skip-back-extend", [steady("a", 20, 50), ramp("b", 23, 50, 97), steady("c", 20, 120)]),
    ftp: FTP,
    options: { extendMs: 7_000 },
    events: ride(
      [
        at.command(3_000, "skip"),
        at.command(8_300, "back"),
        at.command(10_000, "back"),
        at.command(12_000, "skip"),
        at.command(19_250, "extend"),
        at.command(27_000, "skip"),
        at.command(27_000, "extend"),
        at.command(32_000, "pause"),
        at.command(33_000, "back"),
        at.command(34_000, "resume"),
        at.command(37_000, "skip"),
        at.command(38_000, "skip"),
      ],
      { endMs: 39_000 },
    ),
  },
  {
    name: "bias",
    description: "FTP bias changes on a steady block, on a ramp and while paused, rounded and held to 50-150 %.",
    workout: workout("bias", [steady("a", 10, 77), ramp("b", 20, 60, 110)]),
    ftp: 187,
    events: ride(
      [
        at.bias(2_000, 105),
        at.bias(4_100, 97.4),
        at.bias(6_000, 400),
        at.bias(7_000, 10),
        at.bias(8_000, 102.5),
        at.bias(15_030, 110),
        at.command(18_000, "pause"),
        at.bias(19_000, 90),
        at.command(20_000, "resume"),
      ],
      { endMs: 33_000, jitter: true },
    ),
  },
  {
    name: "trainer-drop",
    description: "The trainer drops and returns: the ride resumes by itself, but not when the rider paused first or during the drop. Ends with discard.",
    workout: workout("trainer-drop", [steady("a", 12, 65), ramp("b", 30, 65, 95)]),
    ftp: FTP,
    events: ride(
      [
        at.status(5_000, "reconnecting"),
        at.command(6_000, "resume"),
        at.status(9_100, "connected"),
        at.command(14_000, "pause"),
        at.status(15_000, "reconnecting"),
        at.status(16_000, "connected"),
        at.command(17_000, "resume"),
        at.status(20_000, "disconnected"),
        at.command(21_000, "pause"),
        at.status(22_000, "connecting"),
        at.status(22_500, "connected"),
        at.command(24_000, "resume"),
        at.command(28_000, "discard"),
        at.command(28_500, "start"),
      ],
      { endMs: 29_000 },
    ),
  },
  {
    name: "options",
    description: "Options away from their defaults: lead time, a slower write interval, a larger step, no automatic pause.",
    workout: workout("options", [steady("a", 8, 50), ramp("b", 16, 50, 90), freeRide("c", 6), steady("d", 8, 75)]),
    ftp: FTP,
    options: {
      ergLeadTimeMs: 1_500,
      ergMinIntervalMs: 1_000,
      ergMinDeltaWatts: 3,
      ergResendMs: 4_000,
      autoPause: false,
      pauseTargetWatts: 80,
    },
    events: ride([at.command(33_000, "pause"), at.command(34_000, "resume")], {
      endMs: 40_000,
      rider: (nowMs) => (nowMs < 20_000 ? { power: 0, cadence: 0 } : { power: 140 }),
    }),
  },
];

// The rows only grow (or are renumbered by "extend"), so each step carries
// their count and the file ends with the rows themselves.
function comparable({ recorder, ...state }: RideState): Record<string, unknown> {
  return { ...state, rowCount: recorder.rows.length, bucket: recorder.bucket };
}

function changedFields(before: Record<string, unknown>, after: Record<string, unknown>): Record<string, unknown> {
  return Object.fromEntries(
    Object.entries(after).filter(([key, value]) => JSON.stringify(value) !== JSON.stringify(before[key])),
  );
}

function runScript({ name, description, workout, ftp, options = {}, events }: ReplayScript): string {
  let state = createRideState({ timeline: buildTimeline(workout, ftp), ftp, options });
  const initial = comparable(state);
  const steps = events.map((event) => {
    const before = comparable(state);
    state = reduce(state, event);
    return { event, changed: changedFields(before, comparable(state)) };
  });

  // One line per event and per row, so a change in the engine reads as a diff.
  const lines = (items: unknown[]) => `[\n${items.map((item) => `    ${JSON.stringify(item)}`).join(",\n")}\n  ]`;
  const fields = {
    description: JSON.stringify(`Generated by npm run generate:engine-replays; do not edit. ${name}: ${description}`),
    ftp: JSON.stringify(ftp),
    options: JSON.stringify(options),
    workout: JSON.stringify(workout),
    initial: JSON.stringify(initial),
    steps: lines(steps),
    rows: lines(state.recorder.rows),
  };
  return `{\n${Object.entries(fields).map(([key, json]) => `  "${key}": ${json}`).join(",\n")}\n}\n`;
}

// File name to file content for every replay.
export function buildEngineReplays(): Map<string, string> {
  return new Map(scripts.map((script) => [`${script.name}.json`, runScript(script)]));
}
