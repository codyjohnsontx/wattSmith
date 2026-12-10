import { describe, expect, it } from "vitest";
import {
  addRecentSample,
  describeTrainerMode,
  evaluateChecks,
  judgeTargetTest,
  newTargetTest,
  nextLiveProof,
  nextStep,
  STEP_INSTRUCTIONS,
  trackTargetPower,
} from "./diagnosticChecks";
import type { DiagnosticSnapshot, LiveReading, RecentHistory, TargetTest, TrainerModeInput } from "./diagnosticChecks";
import type { TrainerDiagnostics } from "./WebBluetoothTrainer";

const diagnostics: TrainerDiagnostics = {
  services: [{ uuid: "x", label: "fitnessMachine (0x1826)", characteristics: [] }],
  deviceInformation: { firmware: "4.2.0" },
  feature: {
    machineRaw: 0x4002,
    targetRaw: 0x2008,
    machine: { cadence: true, powerMeasurement: true } as never,
    target: { power: true } as never,
  },
  cyclingPowerFeature: null,
  powerRange: { minWatts: 0, maxWatts: 2000, incrementWatts: 1 },
  hasFtms: true,
  hasCyclingPower: true,
  hasWahooCharacteristic: true,
  controlPath: "ftms",
  controlState: "granted",
  reconnectCount: 0,
  postReconnectTarget: null,
  awaitingPostReconnectTarget: false,
  targetWatts: null,
  targetResult: null,
  retryOnPedaling: false,
};

const base: DiagnosticSnapshot = {
  nowMs: 100_000,
  trainerStatus: "connected",
  deviceName: "KICKR CORE 1234",
  diagnostics,
  indoorBikeData: { atMs: 99_500, powerWatts: 152, cadenceRpm: 88, rateHz: 1, averagePowerWatts: 152, minPowerWatts: 148, minCadenceRpm: 86 },
  cyclingPower: { atMs: 99_600, powerWatts: 150, cadenceRpm: 88, rateHz: 1, averagePowerWatts: 150 },
  heartRate: null,
  targetTests: [],
  liveProof: null,
  sessionId: 0,
  gaveUp: false,
  ergOn: true,
  lastReconnectMs: null,
  controlLostEvents: 0,
  machineStatusEvents: 0,
};

const step = (snapshot: DiagnosticSnapshot, n: number) => evaluateChecks(snapshot).find((c) => c.step === n)!;

// A passing test at `watts`, sent at `sentAtMs` in `sessionId`.
function passing(watts: number, sentAtMs: number, sessionId = 1): TargetTest {
  let test: TargetTest = {
    ...newTargetTest(watts, sentAtMs, sessionId),
    result: { status: "applied", watts, clamped: false },
    latencyMs: 80,
  };
  for (let i = 1; i <= 4; i += 1) test = trackTargetPower(test, watts, sentAtMs + i * 1000);
  return test;
}

// A test whose power trace is `watts[i]` at one sample per second after a
// response that arrived in 80 ms.
function followed(target: number, watts: number[]): TargetTest {
  let test: TargetTest = { ...newTargetTest(target, 0), result: { status: "applied", watts: target, clamped: false }, latencyMs: 80 };
  watts.forEach((w, i) => (test = trackTargetPower(test, w, (i + 1) * 1000)));
  return test;
}

describe("target tracking", () => {
  it("settles once power stays in the band and records overshoot", () => {
    const test = followed(150, [90, 130, 148, 156, 151, 150, 149]);
    expect(test.settledAtMs).toBe(3000);
    expect(judgeTargetTest(test, 8000)).toEqual({ state: "pass", summary: "response 80 ms, settled in 3.0 s, overshoot 6 W" });
  });

  it("measures overshoot in the direction of a downward step", () => {
    const smooth = followed(100, [176, 140, 118, 104, 101, 100, 100]);
    expect(judgeTargetTest(smooth, 8000).summary).toBe("response 80 ms, settled in 4.0 s, overshoot 0 W");
    const dipped = followed(30, [90, 50, 24, 29, 31, 30, 30]);
    expect(judgeTargetTest(dipped, 8000).summary).toMatch(/overshoot 6 W$/);
  });

  it("restarts the hold when power leaves the band", () => {
    const test = followed(250, [200, 245, 230, 248, 252, 250]);
    expect(test.settledAtMs).toBe(4000);
  });

  it("fails a rejected target, a slow response and a trainer that never follows", () => {
    const rejected = { ...newTargetTest(150, 0), result: { status: "rejected", reason: "controlNotPermitted" } } as TargetTest;
    expect(judgeTargetTest(rejected, 1000)).toEqual({ state: "fail", summary: "not applied: controlNotPermitted" });
    expect(judgeTargetTest({ ...followed(150, []), latencyMs: 1500 }, 2000).state).toBe("fail");
    const stuck = followed(250, Array(14).fill(180));
    expect(judgeTargetTest(stuck, 13_000).state).toBe("fail");
    expect(judgeTargetTest(followed(250, [180]), 2000).state).toBe("waiting");
  });
});

describe("evaluateChecks", () => {
  it("passes the automatic steps on a healthy FTMS trainer", () => {
    const snapshot: DiagnosticSnapshot = {
      ...base,
      targetTests: [passing(150, 1000, 0), passing(250, 6000, 0)],
    };
    const states = Object.fromEntries(evaluateChecks(snapshot).map((c) => [c.step, c.state]));
    expect(states).toEqual({ 1: "pass", 2: "pass", 3: "pass", 4: "pass", 5: "pass", 6: "manual", 7: "manual", 8: "manual", 9: "waiting", 10: "manual" });
    expect(step(snapshot, 4).detail).toBe("152 W at 88 rpm, 1.0 updates/s; Cycling Power 150 W vs 152 W over 3 s (2 W apart, limit 5 W)");
    expect(step(snapshot, 10).detail).toContain("Firmware: 4.2.0");
  });

  it("fails services and feature on a trainer without FTMS", () => {
    const snapshot = { ...base, diagnostics: { ...diagnostics, hasFtms: false, feature: null } };
    expect(step(snapshot, 2).state).toBe("fail");
    expect(step(snapshot, 3)).toMatchObject({ state: "fail", detail: expect.stringContaining("not readable") });
  });

  it("waits for live data and fails a slow notification rate", () => {
    expect(step({ ...base, indoorBikeData: null }, 4).state).toBe("waiting");
    expect(step({ ...base, indoorBikeData: { ...base.indoorBikeData!, atMs: 90_000 } }, 4).state).toBe("waiting");
    expect(step({ ...base, indoorBikeData: { ...base.indoorBikeData!, rateHz: 0.4 } }, 4).state).toBe("fail");
  });

  it("passes step 4 only when Cycling Power agrees within 5 W or 3 percent", () => {
    const withPower = (ibdWatts: number, cpsWatts: number): DiagnosticSnapshot => ({
      ...base,
      indoorBikeData: { ...base.indoorBikeData!, averagePowerWatts: ibdWatts },
      cyclingPower: { ...base.cyclingPower!, averagePowerWatts: cpsWatts },
    });
    expect(step(withPower(152, 157), 4).state).toBe("pass");
    expect(step(withPower(300, 309), 4).state).toBe("pass");
    expect(step(withPower(152, 160), 4)).toMatchObject({ state: "fail", detail: expect.stringContaining("8 W apart, limit 5 W") });
    expect(step(withPower(300, 310), 4).state).toBe("fail");
    expect(step({ ...withPower(152, 150), indoorBikeData: { ...base.indoorBikeData!, rateHz: 0.4 } }, 4).state).toBe("fail");
  });

  it("never passes step 4 without Cycling Power", () => {
    const noCps = { ...base, diagnostics: { ...diagnostics, hasCyclingPower: false }, cyclingPower: null };
    expect(step(noCps, 4)).toMatchObject({ state: "fail", detail: expect.stringContaining("Cycling Power not available") });
    expect(step({ ...base, cyclingPower: null }, 4)).toMatchObject({ state: "waiting", detail: expect.stringContaining("waiting for Cycling Power") });
    expect(step({ ...base, cyclingPower: { ...base.cyclingPower!, atMs: 90_000 } }, 4).state).toBe("waiting");
  });

  it("averages power over 3 s and counts notifications over 5 s", () => {
    let history: RecentHistory | null = null;
    let summary: ReturnType<typeof addRecentSample> | undefined;
    for (const [atMs, powerWatts] of [[0, 400], [1000, 100], [2000, 200], [3000, 300], [4000, undefined], [5000, 200]] as const) {
      summary = addRecentSample(history, { atMs, powerWatts });
      history = summary.history;
    }
    // Notifications at 1000-5000 are inside the 5 s window: 5 in 5 s.
    expect(summary!.rateHz).toBe(1);
    // 300 and 200 are the powers inside the 3 s window ending at 5000.
    expect(summary!.averagePowerWatts).toBe(250);
    expect(addRecentSample(history, { atMs: 9000 }).averagePowerWatts).toBeUndefined();
  });

  const feed = (history: RecentHistory | null, times: number[]) => {
    let summary: ReturnType<typeof addRecentSample> | undefined;
    for (const atMs of times) {
      summary = addRecentSample(history, { atMs, powerWatts: 150, cadenceRpm: 90 });
      history = summary.history;
    }
    return summary!;
  };

  it("measures the rate only once a connection's notifications span 5 s, as after the step 8 reconnect", () => {
    // A healthy 1 Hz trainer right after connecting (the page starts a new
    // history on every connect): one notification is not 0.2 updates/s.
    expect(feed(null, [0]).rateHz).toBeUndefined();
    expect(feed(null, [0, 1000, 2000, 3000, 4000]).rateHz).toBeUndefined();
    expect(feed(null, [0, 1000, 2000, 3000, 4000, 5000]).rateHz).toBe(1);
    // A gap on the same connection counts against the rate.
    const before = feed(null, [0, 1000, 2000, 3000, 4000, 5000]).history;
    expect(feed(before, [15_000]).rateHz).toBeCloseTo(0.2);
    // A trainer at one notification every 2 s, under the 0.8 minimum.
    expect(feed(null, [0, 2000, 4000, 6000]).rateHz).toBeCloseTo(0.6);

    const warmingUp: LiveReading = { ...base.indoorBikeData!, rateHz: undefined };
    expect(step({ ...base, indoorBikeData: warmingUp }, 4)).toMatchObject({ state: "waiting", detail: expect.stringContaining("measuring updates/s") });
    const proof = nextLiveProof(base);
    expect(step({ ...base, nowMs: 130_000, liveProof: proof, indoorBikeData: { ...warmingUp, atMs: 129_500 }, cyclingPower: { ...base.cyclingPower!, atMs: 129_600 } }, 4).state).toBe("pass");
  });

  it("fails step 4 on a 0.4 Hz Indoor Bike Data stream, even after an earlier pass", () => {
    // One notification every 2.5 s: under the documented 0.8 updates/s minimum.
    const times = Array.from({ length: 6 }, (_, i) => 87_000 + i * 2500);
    const slow = feed(null, times);
    expect(slow.rateHz).toBeCloseTo(0.4);
    const reading: LiveReading = { ...slow, atMs: 99_500, powerWatts: 150, cadenceRpm: 90 };
    const snapshot = { ...base, indoorBikeData: reading };
    expect(step(snapshot, 4)).toMatchObject({ state: "fail", detail: expect.stringContaining("under the 0.8 updates/s minimum") });
    expect(step({ ...snapshot, liveProof: nextLiveProof(base) }, 4).state).toBe("fail");
  });

  it("does not pass step 4 at rest, the KICKR CORE run of 2026-12-09", () => {
    // What the KICKR sent after the ride: 0 W at 0 rpm, once a second, with
    // Cycling Power also at 0 W. That agrees trivially and used to pass.
    const rest: LiveReading = { atMs: 99_500, powerWatts: 0, cadenceRpm: 0, rateHz: 1, averagePowerWatts: 0, minPowerWatts: 0, minCadenceRpm: 0 };
    const atRest = { ...base, indoorBikeData: rest, cyclingPower: { ...base.cyclingPower!, powerWatts: 0, averagePowerWatts: 0 } };
    expect(step(atRest, 4)).toMatchObject({ state: "waiting", detail: expect.stringContaining("Pedal: power and cadence must stay above zero") });
    expect(nextLiveProof(atRest)).toBeNull();
  });

  it("needs pedaling throughout the window, not just at its end", () => {
    const ibd = base.indoorBikeData!;
    expect(step({ ...base, indoorBikeData: { ...ibd, minCadenceRpm: 0 } }, 4).state).toBe("waiting");
    expect(step({ ...base, indoorBikeData: { ...ibd, minPowerWatts: 0 } }, 4).state).toBe("waiting");
    expect(step({ ...base, indoorBikeData: { ...ibd, minCadenceRpm: undefined } }, 4).state).toBe("waiting");
    expect(step({ ...base, indoorBikeData: { ...ibd, minPowerWatts: undefined } }, 4).state).toBe("waiting");
  });

  it("keeps a step 4 pass after the rider stops, until a window fails", () => {
    const proof = nextLiveProof(base);
    expect(proof).toEqual({ atMs: 100_000, detail: step(base, 4).detail });
    // The first pass is kept: a later passing window does not replace it.
    expect(nextLiveProof({ ...base, nowMs: 120_000, liveProof: proof })).toBe(proof);

    const stopped: LiveReading = { ...base.indoorBikeData!, atMs: 129_500, powerWatts: 0, cadenceRpm: 0, minPowerWatts: 0, minCadenceRpm: 0 };
    const later = { ...base, nowMs: 130_000, indoorBikeData: stopped, cyclingPower: { ...base.cyclingPower!, atMs: 129_600 }, liveProof: proof };
    expect(step(later, 4)).toMatchObject({ state: "pass", detail: expect.stringContaining("Passed at 100.0 s: 152 W at 88 rpm") });

    // Disconnected later: the proof still stands.
    expect(step({ ...later, trainerStatus: "disconnected" }, 4).state).toBe("pass");

    // A failing window overrides the kept pass.
    const disagree = { ...base, liveProof: proof, cyclingPower: { ...base.cyclingPower!, averagePowerWatts: 120 } };
    expect(step(disagree, 4).state).toBe("fail");
    expect(step({ ...later, indoorBikeData: { ...stopped, rateHz: 0.4 } }, 4).state).toBe("fail");
  });

  it("tracks the lowest power and cadence over the 3 s window", () => {
    let history: RecentHistory | null = null;
    let summary: ReturnType<typeof addRecentSample> | undefined;
    for (const [atMs, powerWatts, cadenceRpm] of [[0, 0, 0], [1000, 140, 80], [2000, 160, 90], [3000, 150, 85]] as const) {
      summary = addRecentSample(history, { atMs, powerWatts, cadenceRpm });
      history = summary.history;
    }
    // The 0 at t=0 is outside the 3 s window ending at t=3000.
    expect(summary).toMatchObject({ minPowerWatts: 140, minCadenceRpm: 80 });
    // One notification is not enough to call it pedaling throughout.
    expect(addRecentSample(null, { atMs: 0, powerWatts: 150, cadenceRpm: 90 })).toMatchObject({ minPowerWatts: undefined, minCadenceRpm: undefined });
  });

  it("sees pedaling when a trainer splits Indoor Bike Data across notifications", () => {
    // FTMS lets a trainer send power and cadence in separate notifications
    // (the More Data bit), like the power-only 41 00 fb ff spec vector.
    let history: RecentHistory | null = null;
    let summary: ReturnType<typeof addRecentSample> | undefined;
    for (const [atMs, powerWatts, cadenceRpm] of [[0, 150, undefined], [500, undefined, 88], [1000, 155, undefined], [1500, undefined, 90]] as const) {
      summary = addRecentSample(history, { atMs, powerWatts, cadenceRpm });
      history = summary.history;
    }
    expect(summary).toMatchObject({ minPowerWatts: 150, minCadenceRpm: 88 });
  });

  it("tracks the reconnect step", () => {
    expect(step({ ...base, trainerStatus: "reconnecting" }, 8).state).toBe("waiting");
    const recovered = { ...base, diagnostics: { ...diagnostics, reconnectCount: 1, awaitingPostReconnectTarget: true }, lastReconnectMs: 12_400 };
    expect(step(recovered, 8)).toEqual({
      step: 8,
      title: "Unplug and reconnect",
      state: "waiting",
      detail: "Recovered 1 time(s) without the chooser, last in 12.4 s. Set a target to prove control came back too.",
    });
    expect(step({ ...base, trainerStatus: "disconnected", gaveUp: true }, 8).state).toBe("fail");
  });

  it("judges the heart rate strap on time to first reading", () => {
    const hr = { status: "connected" as const, connectedAtMs: 90_000, firstSampleAtMs: 91_500, bpm: 120 };
    expect(step({ ...base, heartRate: hr }, 9).state).toBe("pass");
    expect(step({ ...base, heartRate: { ...hr, firstSampleAtMs: null } }, 9).state).toBe("fail");
    expect(step({ ...base, heartRate: { ...hr, connectedAtMs: 98_000, firstSampleAtMs: null } }, 9).state).toBe("waiting");
  });
});

// Reproductions from the second-opinion review of PR 20 (Codex, finding 5).
describe("checklist rows prove what they claim", () => {
  it("step 5 needs 150 W before 250 W, not the reverse", () => {
    const reversed = { ...base, sessionId: 1, targetTests: [passing(250, 1000), passing(150, 5000)] };
    expect(step(reversed, 5).state).toBe("waiting");
    expect(step(reversed, 5).detail).toContain("Set 150 W first, then 250 W");
    const ordered = { ...base, sessionId: 1, targetTests: [passing(250, 1000), passing(150, 5000), passing(250, 10_000)] };
    expect(step(ordered, 5).state).toBe("pass");
  });

  it("step 5 does not combine tests from different connection sessions", () => {
    const split = { ...base, sessionId: 2, targetTests: [passing(150, 1000, 1), passing(250, 20_000, 2)] };
    expect(step(split, 5).state).toBe("waiting");
    // A pair within one earlier session stays proven after a reconnect.
    const earlier = { ...base, sessionId: 2, targetTests: [passing(150, 1000, 1), passing(250, 6000, 1)] };
    expect(step(earlier, 5).state).toBe("pass");
  });

  it("step 8 needs a successful target after the reconnect", () => {
    const reconnected = {
      ...base,
      diagnostics: { ...diagnostics, reconnectCount: 1, awaitingPostReconnectTarget: true },
      lastReconnectMs: 12_400,
      targetTests: [],
    };
    expect(step(reconnected, 8).state).toBe("waiting");
    expect(step(reconnected, 8).detail).toContain("Set a target");
    const refused = {
      ...reconnected,
      diagnostics: {
        ...reconnected.diagnostics,
        postReconnectTarget: { watts: 150, result: { status: "rejected" as const, reason: "controlNotPermitted" as const } },
      },
    };
    expect(step(refused, 8).state).toBe("fail");
    const proven = {
      ...reconnected,
      diagnostics: {
        ...reconnected.diagnostics,
        postReconnectTarget: { watts: 150, result: { status: "applied" as const, watts: 150, clamped: false } },
      },
    };
    expect(step(proven, 8)).toMatchObject({ state: "pass", detail: expect.stringContaining("150 W accepted after reconnecting") });
    const chooserConnect = { ...base, diagnostics: { ...diagnostics, reconnectCount: 1 } };
    expect(step(chooserConnect, 8).state).toBe("manual");
    expect(step(chooserConnect, 8).detail).not.toContain("Set a target");
    expect(step(chooserConnect, 8).detail).not.toContain("without the chooser");
    const ergOff = { ...reconnected, ergOn: false, diagnostics: { ...reconnected.diagnostics, targetWatts: 150 } };
    expect(step(ergOff, 8).state).toBe("waiting");
    expect(step(ergOff, 8).detail).toContain("Turn ERG on");
    expect(step(ergOff, 8).detail).not.toContain("Set a target");
    const manualAfterGiveUp = { ...proven, trainerStatus: "connected" as const, gaveUp: true };
    expect(step(manualAfterGiveUp, 8).state).toBe("fail");
    expect(step(manualAfterGiveUp, 8).detail).not.toContain("Set a target");
  });

  it("passes the connect step once connected, including while reconnecting", () => {
    expect(step(base, 1).state).toBe("pass");
    expect(step({ ...base, trainerStatus: "reconnecting" }, 1).state).toBe("pass");
    expect(step({ ...base, trainerStatus: "connecting" }, 1).state).toBe("waiting");
    expect(step({ ...base, trainerStatus: "disconnected" }, 1).state).toBe("waiting");
  });
});

describe("trainer mode", () => {
  const connected: TrainerModeInput = { status: "connected", controlPath: "ftms", controlState: "granted", ergOn: true, targetWatts: null, targetResult: null, retryOnPedaling: false };
  const applied = (watts: number) => ({ status: "applied" as const, watts, clamped: false });

  it("says when no target is set, as in the KICKR CORE run of 2026-12-09", () => {
    expect(describeTrainerMode(connected)).toMatchObject({ label: "No target set", tone: "warn", detail: expect.stringContaining("Pedal first, then press Set 150 W") });
  });

  it("names ERG, simulation, missing control and read-only trainers", () => {
    expect(describeTrainerMode({ ...connected, targetWatts: 150, targetResult: applied(150) })).toMatchObject({ label: "ERG 150 W", tone: "active" });
    expect(describeTrainerMode({ ...connected, ergOn: false, targetWatts: 150 })).toMatchObject({
      label: "Simulation, flat road (ERG off)",
      detail: expect.stringContaining("150 W is sent when ERG is turned on"),
    });
    expect(describeTrainerMode({ ...connected, controlState: "lost" })).toMatchObject({ label: "No control", detail: expect.stringContaining("Another app") });
    expect(describeTrainerMode({ ...connected, controlPath: "none" }).label).toBe("Read only");
    expect(describeTrainerMode({ ...connected, controlPath: "wahoo", controlState: "none", targetWatts: 200, targetResult: applied(200) }).label).toBe("ERG 200 W");
    expect(describeTrainerMode({ ...connected, status: "reconnecting" }).label).toBe("Not connected");
  });

  it("does not claim ERG for a target the trainer refused", () => {
    // A KICKR refuses targets with "operation failed" while the flywheel is stopped.
    const refused = { ...connected, targetWatts: 150, targetResult: { status: "rejected" as const, reason: "operationFailed" as const } };
    expect(describeTrainerMode(refused)).toMatchObject({ label: "150 W requested, not accepted: operationFailed", tone: "warn" });
    expect(describeTrainerMode({ ...connected, targetWatts: 150, targetResult: { status: "timeout" } })).toMatchObject({ tone: "warn" });
    expect(describeTrainerMode(refused).detail).toContain("Press Set again.");
    expect(describeTrainerMode({ ...refused, retryOnPedaling: true }).detail).toContain("It is sent again once you pedal.");
  });

  it("does not claim ERG while the trainer has not answered", () => {
    expect(describeTrainerMode({ ...connected, targetWatts: 250 })).toMatchObject({ label: "250 W sent, waiting for the trainer", tone: "warn" });
  });
});

describe("next step", () => {
  it("starts at connecting and walks from the first step that has not passed", () => {
    const disconnected = evaluateChecks({ ...base, trainerStatus: null, deviceName: null, diagnostics: null, indoorBikeData: null, cyclingPower: null });
    expect(nextStep(disconnected, new Set())).toEqual({ check: expect.objectContaining({ step: 1 }), instruction: STEP_INSTRUCTIONS[1] });

    const atRest = evaluateChecks({ ...base, indoorBikeData: { ...base.indoorBikeData!, minPowerWatts: 0, minCadenceRpm: 0 } });
    expect(nextStep(atRest, new Set())?.check.step).toBe(4);
    expect(nextStep(evaluateChecks(base), new Set())?.check.step).toBe(5);
  });

  it("moves past steps the rider marked done or skipped, and ends after step 10", () => {
    const checks = evaluateChecks({ ...base, targetTests: [passing(150, 1000, 0), passing(250, 6000, 0)] });
    expect(nextStep(checks, new Set())?.check.step).toBe(6);
    expect(nextStep(checks, new Set([6, 7]))?.check.step).toBe(8);
    expect(nextStep(checks, new Set([6, 7, 8, 9, 10]))).toBeNull();
  });

  it("shows a failed step first", () => {
    const checks = evaluateChecks({ ...base, diagnostics: { ...diagnostics, hasFtms: false, feature: null } });
    expect(nextStep(checks, new Set())?.check).toMatchObject({ step: 2, state: "fail" });
  });
});
