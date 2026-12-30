import { mkdirSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { buildEngineReplays } from "../src/lib/ride/engineReplays";
import { exportTestFixtures } from "../src/lib/workout/exportFixtures";

// Writes what the desktop app's C# tests compare against: the golden replays of
// the ride engine, and the workouts behind docs/export-fixtures.
const fixtureDir = join(process.cwd(), "desktop", "fixtures");
const replayDir = join(fixtureDir, "ride-engine");

rmSync(replayDir, { recursive: true, force: true });
mkdirSync(replayDir, { recursive: true });
for (const [fileName, content] of buildEngineReplays()) {
  writeFileSync(join(replayDir, fileName), content);
  console.log(`Wrote ${join(replayDir, fileName)}`);
}

const workoutsFile = join(fixtureDir, "export-workouts.json");
writeFileSync(workoutsFile, `${JSON.stringify(exportTestFixtures, null, 2)}\n`);
console.log(`Wrote ${workoutsFile}`);
