import type { TrainerStatus } from "../../engine/types";
import type { TargetPowerResult } from "../Trainer";
import type { TrainerDiagnostics } from "./WebBluetoothTrainer";

// Pass/fail evaluation for the hardware test script (docs/hardware-testing.md,
// steps 1-10) from what the diagnostics page has observed. Pure, so the rules
// are tested and the page only renders them.

export type CheckState = "pass" | "fail" | "waiting" | "manual";

export interface CheckResult {
  step: number;
  title: string;
  state: CheckState;
  detail: string;
}

// One "Set N W" press and how the trainer followed it.
export interface TargetTest {
  watts: number;
  sentAtMs: number;
  // The connection session the target was set in; a reconnect starts a new one.
  sessionId: number;
  result: TargetPowerResult | null;
  // Time from the write to the control point response.
  latencyMs: number | null;
  // First moment power entered the band and then stayed there.
  settledAtMs: number | null;
  inBandSinceMs: number | null;
  // First power reading after the write, which sets the step's direction.
  startWatts: number | null;
  // Furthest power went past the target in the step's direction.
  overshootWatts: number;
}

export interface LiveReading {
  atMs: number;
  powerWatts?: number;
  cadenceRpm?: number;
  // Notifications per second over the last RATE_WINDOW_MS; undefined until
  // this connection's notifications span that window.
  rateHz?: number;
  // Mean power over the last AGREEMENT_WINDOW_MS.
  averagePowerWatts?: number;
  // Lowest power and cadence over the last AGREEMENT_WINDOW_MS, each over the
  // notifications that carry it; undefined when fewer than
  // PEDALING_MIN_SAMPLES do. Row 4 needs the rider pedaling throughout.
  minPowerWatts?: number;
  minCadenceRpm?: number;
}

export interface PowerSample {
  atMs: number;
  powerWatts?: number;
  cadenceRpm?: number;
}

// A characteristic's notifications in the last RATE_WINDOW_MS, and when the
// first one on this connection arrived.
export interface RecentHistory {
  sinceMs: number;
  samples: PowerSample[];
}

// The first window in which row 4 passed, kept so the row stays passed after
// the rider stops pedaling.
export interface LiveDataProof {
  atMs: number;
  detail: string;
}

export interface DiagnosticSnapshot {
  nowMs: number;
  trainerStatus: TrainerStatus | null;
  deviceName: string | null;
  diagnostics: TrainerDiagnostics | null;
  indoorBikeData: LiveReading | null;
  cyclingPower: LiveReading | null;
  heartRate: { status: TrainerStatus; connectedAtMs: number | null; firstSampleAtMs: number | null; bpm: number | null } | null;
  targetTests: TargetTest[];
  liveProof: LiveDataProof | null;
  // The current connection session (see TargetTest.sessionId).
  sessionId: number;
  gaveUp: boolean;
  ergOn: boolean;
  lastReconnectMs: number | null;
  controlLostEvents: number;
  machineStatusEvents: number;
}

export const RATE_WINDOW_MS = 5000;
export const FRESH_MS = 2000;
// Cycling Power agrees with Indoor Bike Data when their averages over this
// window differ by at most POWER_AGREEMENT_WATTS or POWER_AGREEMENT_FRACTION of
// the Indoor Bike Data power, whichever is larger. Averaging keeps samples that
// arrive at different moments from flapping the result.
export const AGREEMENT_WINDOW_MS = 3000;
export const POWER_AGREEMENT_WATTS = 5;
export const POWER_AGREEMENT_FRACTION = 0.03;
// Power within this fraction of the target counts as following it...
export const SETTLE_BAND = 0.05;
// ...once it has stayed there this long.
export const SETTLE_HOLD_MS = 2000;
export const RESPONSE_LIMIT_MS = 1000;
// The plan expects about 3 s; allow some margin before calling it a fail.
export const SETTLE_LIMIT_MS = 6000;
// Row 4 needs at least this many notifications with power, and this many with
// cadence, in the agreement window, every one above zero.
export const PEDALING_MIN_SAMPLES = 2;

// Adds one notification to a characteristic's recent history and summarizes it.
export function addRecentSample(
  history: RecentHistory | null,
  sample: PowerSample,
): Omit<LiveReading, "atMs" | "powerWatts" | "cadenceRpm"> & { history: RecentHistory } {
  const sinceMs = history?.sinceMs ?? sample.atMs;
  const samples = [...(history?.samples ?? []).filter((h) => sample.atMs - h.atMs < RATE_WINDOW_MS), sample];
  const window = samples.filter((h) => sample.atMs - h.atMs < AGREEMENT_WINDOW_MS);
  const powers = window.flatMap((h) => (h.powerWatts !== undefined ? [h.powerWatts] : []));
  const cadences = window.flatMap((h) => (h.cadenceRpm !== undefined ? [h.cadenceRpm] : []));
  const lowest = (values: number[]) => (values.length >= PEDALING_MIN_SAMPLES ? Math.min(...values) : undefined);
  return {
    history: { sinceMs, samples },
    rateHz: sample.atMs - sinceMs >= RATE_WINDOW_MS ? samples.length / (RATE_WINDOW_MS / 1000) : undefined,
    averagePowerWatts: powers.length ? powers.reduce((sum, w) => sum + w, 0) / powers.length : undefined,
    minPowerWatts: lowest(powers),
    minCadenceRpm: lowest(cadences),
  };
}

// Pedaling throughout the agreement window: power and cadence above zero in
// every notification that carries them.
export function isPedaling(reading: LiveReading): boolean {
  return (reading.minPowerWatts ?? 0) > 0 && (reading.minCadenceRpm ?? 0) > 0;
}

export function newTargetTest(watts: number, sentAtMs: number, sessionId = 0): TargetTest {
  return { watts, sentAtMs, sessionId, result: null, latencyMs: null, settledAtMs: null, inBandSinceMs: null, startWatts: null, overshootWatts: 0 };
}

// Folds one power reading into the latest target test. Overshoot is tracked
// only for the settling window, so a later sprint does not count. It is
// measured in the step's direction: above the target when stepping up, below
// it when stepping down, so the old power on a downward step does not count.
export function trackTargetPower(test: TargetTest, powerWatts: number, atMs: number): TargetTest {
  if (test.result?.status !== "applied" || atMs - test.sentAtMs > SETTLE_LIMIT_MS * 2) return test;
  const startWatts = test.startWatts ?? powerWatts;
  const past = startWatts <= test.watts ? powerWatts - test.watts : test.watts - powerWatts;
  const overshootWatts = Math.max(test.overshootWatts, past);
  if (test.settledAtMs !== null) return { ...test, startWatts, overshootWatts };
  const inBand = Math.abs(powerWatts - test.watts) <= Math.max(3, test.watts * SETTLE_BAND);
  const inBandSinceMs = inBand ? (test.inBandSinceMs ?? atMs) : null;
  const settledAtMs = inBandSinceMs !== null && atMs - inBandSinceMs >= SETTLE_HOLD_MS ? inBandSinceMs : null;
  return { ...test, inBandSinceMs, settledAtMs, startWatts, overshootWatts };
}

export type TargetVerdict = { state: CheckState; summary: string };

export function judgeTargetTest(test: TargetTest, nowMs: number): TargetVerdict {
  const { result } = test;
  if (!result) return { state: "waiting", summary: "waiting for the control point response" };
  if (result.status !== "applied") {
    const reason = result.status === "rejected" ? result.reason : result.status;
    return { state: "fail", summary: `not applied: ${reason}` };
  }
  const latency = test.latencyMs === null ? "" : `response ${Math.round(test.latencyMs)} ms`;
  if (test.latencyMs !== null && test.latencyMs > RESPONSE_LIMIT_MS) {
    return { state: "fail", summary: `${latency}, over the ${RESPONSE_LIMIT_MS} ms limit` };
  }
  if (test.settledAtMs !== null) {
    const settle = (test.settledAtMs - test.sentAtMs) / 1000;
    const overshoot = Math.round(test.overshootWatts);
    const summary = `${latency}, settled in ${settle.toFixed(1)} s, overshoot ${overshoot} W`;
    return { state: settle * 1000 <= SETTLE_LIMIT_MS ? "pass" : "fail", summary };
  }
  if (nowMs - test.sentAtMs > SETTLE_LIMIT_MS * 2) {
    return { state: "fail", summary: `${latency}, power did not settle within ${(SETTLE_LIMIT_MS * 2) / 1000} s` };
  }
  return { state: "waiting", summary: `${latency}, keep pedaling steadily while power settles` };
}

const fresh = (reading: LiveReading | null, nowMs: number) => reading !== null && nowMs - reading.atMs <= FRESH_MS;

function powerAgreement(d: TrainerDiagnostics | null, ibd: LiveReading, cps: LiveReading | null, nowMs: number): TargetVerdict {
  if (d && !d.hasCyclingPower) return { state: "fail", summary: "Cycling Power not available" };
  if (!fresh(cps, nowMs) || cps?.averagePowerWatts === undefined || ibd.averagePowerWatts === undefined) {
    return { state: "waiting", summary: "waiting for Cycling Power" };
  }
  const gap = Math.abs(cps.averagePowerWatts - ibd.averagePowerWatts);
  const limit = Math.max(POWER_AGREEMENT_WATTS, ibd.averagePowerWatts * POWER_AGREEMENT_FRACTION);
  return {
    state: gap <= limit ? "pass" : "fail",
    summary: `Cycling Power ${Math.round(cps.averagePowerWatts)} W vs ${Math.round(ibd.averagePowerWatts)} W over ${AGREEMENT_WINDOW_MS / 1000} s (${Math.round(gap)} W apart, limit ${Math.round(limit)} W)`,
  };
}

export function evaluateChecks(s: DiagnosticSnapshot): CheckResult[] {
  const d = s.diagnostics;
  const connected = s.trainerStatus === "connected";
  const results: CheckResult[] = [];

  results.push({
    step: 1,
    title: "Connect the trainer",
    state: connected || s.trainerStatus === "reconnecting" ? "pass" : "waiting",
    detail: !s.deviceName
      ? "Press Connect trainer and pick the KICKR in the chooser."
      : connected
        ? `Connected to "${s.deviceName}"`
        : `Picked "${s.deviceName}"; the link is ${s.trainerStatus ?? "disconnected"}.`,
  });

  if (!d || d.services.length === 0) {
    results.push({ step: 2, title: "Services found", state: "waiting", detail: "Connect first." });
    results.push({ step: 3, title: "Feature and power range", state: "waiting", detail: "Connect first." });
  } else {
    const wahoo = d.hasWahooCharacteristic ? "Wahoo characteristic a026e005 present" : "Wahoo characteristic not exposed";
    results.push({
      step: 2,
      title: "Services found",
      state: d.hasFtms && d.hasCyclingPower ? "pass" : "fail",
      detail: `Fitness Machine ${d.hasFtms ? "yes" : "NO"}, Cycling Power ${d.hasCyclingPower ? "yes" : "NO"}; ${wahoo}.`,
    });
    const range = d.powerRange;
    const feature = d.feature;
    const featureOk = feature !== null && feature.machine.powerMeasurement && feature.machine.cadence && feature.target.power;
    results.push({
      step: 3,
      title: "Feature and power range",
      state: feature && range ? (featureOk ? "pass" : "fail") : "fail",
      detail: [
        feature
          ? `power ${feature.machine.powerMeasurement ? "yes" : "no"}, cadence ${feature.machine.cadence ? "yes" : "no"}, power target ${feature.target.power ? "yes" : "no"}`
          : "Fitness Machine Feature not readable",
        range ? `range ${range.minWatts}-${range.maxWatts} W in ${range.incrementWatts} W steps` : "Supported Power Range not readable",
      ].join("; "),
    });
  }

  results.push(evaluateLiveDataWithProof(s));

  results.push(evaluateTargetOrder(s));

  results.push({
    step: 6,
    title: "ERG holds after a 15 s stop",
    state: "manual",
    detail: "Stop pedaling 15 s at 150 W, then pedal. Note whether resistance returns at 150 W without pressing anything.",
  });

  results.push({
    step: 7,
    title: "Idle 60 s",
    state: "manual",
    detail: `Wait 60 s without pedaling. Fitness Machine Status events so far: ${s.machineStatusEvents}; the link is ${s.trainerStatus ?? "not connected"}.`,
  });

  results.push(evaluateReconnect(s));

  const hr = s.heartRate;
  results.push({
    step: 9,
    title: "Heart rate strap",
    state: !hr
      ? "waiting"
      : hr.firstSampleAtMs !== null && hr.connectedAtMs !== null
        ? hr.firstSampleAtMs - hr.connectedAtMs <= 5000
          ? "pass"
          : "fail"
        : hr.connectedAtMs !== null && s.nowMs - hr.connectedAtMs > 5000
          ? "fail"
          : "waiting",
    detail: !hr
      ? "Press Connect heart rate."
      : hr.firstSampleAtMs !== null && hr.connectedAtMs !== null
        ? `First reading ${((hr.firstSampleAtMs - hr.connectedAtMs) / 1000).toFixed(1)} s after connecting; now ${hr.bpm ?? "-"} bpm (${hr.status}).`
        : `Strap ${hr.status}; waiting for the first reading.`,
  });

  results.push({
    step: 10,
    title: "Wahoo app alongside",
    state: "manual",
    detail: `Open the Wahoo app while connected. Control lost events: ${s.controlLostEvents}. Firmware: ${d?.deviceInformation.firmware ?? "unknown"}.`,
  });

  return results;
}

// Step 4 right now, from the last few seconds only.
export function evaluateLiveData(s: DiagnosticSnapshot): CheckResult {
  const title = "Live power and cadence";
  const ibd = s.indoorBikeData;
  const cps = s.cyclingPower;
  if (s.trainerStatus !== "connected") return { step: 4, title, state: "waiting", detail: "Connect, then pedal." };
  if (!fresh(ibd, s.nowMs) || ibd?.powerWatts === undefined || ibd.cadenceRpm === undefined) {
    return { step: 4, title, state: "waiting", detail: "Pedal: waiting for Indoor Bike Data with power and cadence." };
  }
  const rate = ibd.rateHz === undefined ? "measuring updates/s" : `${ibd.rateHz.toFixed(1)} updates/s`;
  const now = `${ibd.powerWatts} W at ${Math.round(ibd.cadenceRpm)} rpm, ${rate}`;
  if (ibd.rateHz !== undefined && ibd.rateHz < 0.8) return { step: 4, title, state: "fail", detail: `${now}; under the 0.8 updates/s minimum` };
  if (!isPedaling(ibd)) {
    return {
      step: 4,
      title,
      state: "waiting",
      detail: `${now}. Pedal: power and cadence must stay above zero for ${AGREEMENT_WINDOW_MS / 1000} s.`,
    };
  }
  if (ibd.rateHz === undefined) {
    return { step: 4, title, state: "waiting", detail: `${now}. Keep pedaling while the update rate is measured over ${RATE_WINDOW_MS / 1000} s.` };
  }
  const agreement = powerAgreement(s.diagnostics, ibd, cps, s.nowMs);
  return { step: 4, title, state: agreement.state, detail: `${now}; ${agreement.summary}` };
}

// Step 4 as the checklist shows it: a pass is kept once proven, so stopping
// does not undo it, but a failing window still shows as a fail.
function evaluateLiveDataWithProof(s: DiagnosticSnapshot): CheckResult {
  const live = evaluateLiveData(s);
  if (live.state !== "waiting" || !s.liveProof) return live;
  return { ...live, state: "pass", detail: `Passed at ${(s.liveProof.atMs / 1000).toFixed(1)} s: ${s.liveProof.detail}` };
}

// The proof to keep after this snapshot: the first passing window wins.
export function nextLiveProof(s: DiagnosticSnapshot): LiveDataProof | null {
  if (s.liveProof) return s.liveProof;
  const live = evaluateLiveData(s);
  return live.state === "pass" ? { atMs: s.nowMs, detail: live.detail } : null;
}

// What the trainer is doing with resistance, in words.
export interface TrainerModeInput {
  status: TrainerStatus | null;
  controlPath: TrainerDiagnostics["controlPath"] | null;
  controlState: TrainerDiagnostics["controlState"] | null;
  ergOn: boolean;
  targetWatts: number | null;
  // The trainer's answer to its latest write of targetWatts; null while it
  // waits for one.
  targetResult: TargetPowerResult | null;
  retryOnPedaling: boolean;
}

export interface TrainerMode {
  label: string;
  detail: string;
  tone: "idle" | "warn" | "active";
}

export function describeTrainerMode(m: TrainerModeInput): TrainerMode {
  if (m.status !== "connected" || m.controlPath === null) {
    return { label: "Not connected", detail: "Connect the trainer first.", tone: "idle" };
  }
  if (m.controlPath === "none") {
    return { label: "Read only", detail: "The trainer has no control point: power and cadence only, no ERG.", tone: "warn" };
  }
  if (m.controlPath === "ftms" && m.controlState !== "granted") {
    const why = m.controlState === "lost" || m.controlState === "denied" ? "Another app has control" : "Control is not granted yet";
    return { label: "No control", detail: `${why}, so the page cannot set resistance.`, tone: "warn" };
  }
  if (!m.ergOn) {
    const remembered = m.targetWatts === null ? "" : ` ${m.targetWatts} W is sent when ERG is turned on.`;
    return {
      label: "Simulation, flat road (ERG off)",
      detail: `Resistance follows speed like a flat road, so power follows your effort.${remembered}`,
      tone: "warn",
    };
  }
  if (m.targetWatts === null) {
    return {
      label: "No target set",
      detail: "The trainer uses its own resistance, so power follows your effort and is not held. Pedal first, then press Set 150 W to start ERG.",
      tone: "warn",
    };
  }
  if (m.targetResult === null) {
    return {
      label: `${m.targetWatts} W sent, waiting for the trainer`,
      detail: "Power follows your effort until the trainer accepts the target.",
      tone: "warn",
    };
  }
  if (m.targetResult.status !== "applied") {
    const reason = m.targetResult.status === "rejected" ? m.targetResult.reason : m.targetResult.status;
    const next = m.retryOnPedaling ? "It is sent again once you pedal." : "Press Set again.";
    return {
      label: `${m.targetWatts} W requested, not accepted: ${reason}`,
      detail: `The trainer is not holding this target, so power follows your effort. ${next}`,
      tone: "warn",
    };
  }
  return { label: `ERG ${m.targetWatts} W`, detail: `The trainer holds ${m.targetWatts} W whatever your cadence.`, tone: "active" };
}

// What to do for each step of docs/hardware-testing.md, in the page's words.
export const STEP_INSTRUCTIONS: Record<number, string> = {
  1: "Press Connect trainer and pick the KICKR in the chooser.",
  2: "Check Services and characteristics: Fitness Machine (0x1826) and Cycling Power (0x1818) must be listed.",
  3: "Check the Devices panel: firmware, power range and control should be reported.",
  4: "Pedal at a steady cadence. Power and cadence must stay above zero for 3 s, with Cycling Power agreeing with Indoor Bike Data.",
  5: "Keep a steady cadence. Press Set 150 W and wait for it to settle, then press Set 250 W.",
  6: "At 150 W, stop pedaling for 15 s, then pedal again. Note whether resistance comes back at 150 W by itself.",
  7: "Stop pedaling and wait 60 s. Note whether the link stays connected.",
  8: "Set 150 W, then unplug the trainer's power for 10 s and plug it back in.",
  9: "Press Connect heart rate and pick the strap. Disconnect it and connect it again.",
  10: "Open the Wahoo app on your phone while this page is connected. Note whether this page loses control.",
};

export interface NextStep {
  check: CheckResult;
  instruction: string;
}

// The first step that has not passed and that the rider has not marked done
// or skipped; null once every step is through.
export function nextStep(checks: CheckResult[], acknowledged: ReadonlySet<number>): NextStep | null {
  const check = checks.find((c) => c.state !== "pass" && !acknowledged.has(c.step));
  return check ? { check, instruction: STEP_INSTRUCTIONS[check.step] ?? check.detail } : null;
}

// Step 5: a passing 150 W test followed by a later passing 250 W test, both in
// one connection session. A proven pair stays proven after a later reconnect.
function evaluateTargetOrder(s: DiagnosticSnapshot): CheckResult {
  const title = "Trainer follows 150 W then 250 W";
  const passes = (test: TargetTest) => judgeTargetTest(test, s.nowMs).state === "pass";
  for (const first of s.targetTests) {
    if (first.watts !== 150 || !passes(first)) continue;
    const second = s.targetTests.find(
      (test) => test.watts === 250 && test.sessionId === first.sessionId && test.sentAtMs > first.sentAtMs && passes(test),
    );
    if (second) {
      const summary = (test: TargetTest) => judgeTargetTest(test, s.nowMs).summary;
      return { step: 5, title, state: "pass", detail: `150 W: ${summary(first)} | then 250 W: ${summary(second)}` };
    }
  }

  const current = s.targetTests.filter((test) => test.sessionId === s.sessionId);
  const latest = (watts: number) => [...current].reverse().find((test) => test.watts === watts);
  const verdicts = [150, 250].map((watts) => {
    const test = latest(watts);
    return { watts, test, verdict: test ? judgeTargetTest(test, s.nowMs) : null };
  });
  const detail = verdicts.map((v) => `${v.watts} W: ${v.verdict ? `${v.verdict.state}, ${v.verdict.summary}` : "not set yet"}`);
  const [low, high] = verdicts;
  if (high.verdict?.state === "pass" && (!low.test || low.test.sentAtMs > high.test!.sentAtMs || low.verdict?.state !== "pass")) {
    detail.push("Set 150 W first, then 250 W");
  }
  const state: CheckState = verdicts.some((v) => v.verdict?.state === "fail") ? "fail" : "waiting";
  return { step: 5, title, state, detail: detail.join(" | ") };
}

// Step 8: the link came back without the chooser AND a Set Target Power
// succeeded afterwards, so control came back too, not just the link.
function evaluateReconnect(s: DiagnosticSnapshot): CheckResult {
  const title = "Unplug and reconnect";
  const d = s.diagnostics;
  if (s.gaveUp) {
    return {
      step: 8,
      title,
      state: "fail",
      detail: "The automatic reconnect gave up after 60 s. To retry, reconnect, then unplug the trainer for 10 s and let it come back by itself.",
    };
  }
  if (s.trainerStatus === "reconnecting") {
    return { step: 8, title, state: "waiting", detail: "Reconnecting: plug the trainer back in." };
  }
  if (!d || d.reconnectCount === 0 || s.trainerStatus !== "connected") {
    return { step: 8, title, state: "manual", detail: "Set 150 W, then unplug the trainer for 10 s and plug it back in." };
  }
  const recovered = `Recovered ${d.reconnectCount} time(s) without the chooser${
    s.lastReconnectMs !== null ? `, last in ${(s.lastReconnectMs / 1000).toFixed(1)} s` : ""
  }`;
  const target = d.postReconnectTarget;
  if (!target && !d.awaitingPostReconnectTarget) {
    return {
      step: 8,
      title,
      state: "manual",
      detail: "This connection was not an automatic reconnect. Set 150 W, then unplug the trainer for 10 s and let it come back by itself.",
    };
  }
  if (!target && !s.ergOn) {
    const send = d.targetWatts === null ? "set a target" : `send ${d.targetWatts} W`;
    return { step: 8, title, state: "waiting", detail: `${recovered}. Turn ERG on and ${send} to prove control came back too.` };
  }
  if (!target) {
    return { step: 8, title, state: "waiting", detail: `${recovered}. Set a target to prove control came back too.` };
  }
  if (target.result.status === "applied") {
    return { step: 8, title, state: "pass", detail: `${recovered}; ${target.watts} W accepted after reconnecting.` };
  }
  const reason = target.result.status === "rejected" ? target.result.reason : target.result.status;
  return { step: 8, title, state: "fail", detail: `${recovered}, but Set Target Power ${target.watts} W after reconnecting failed: ${reason}.` };
}
