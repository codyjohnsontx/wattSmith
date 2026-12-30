import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { exportTestFixtures } from "@/lib/workout/exportFixtures";
import { buildEngineReplays } from "./engineReplays";

// The desktop app's C# tests read these files. If this fails, the engine or the
// scripts changed: run `npm run generate:engine-replays` and port the change.
const fixtureDir = join(process.cwd(), "desktop", "fixtures");
const read = (...parts: string[]) => readFileSync(join(fixtureDir, ...parts), "utf8").replace(/\r\n/g, "\n");

describe("engine replays for the desktop app", () => {
  const replays = buildEngineReplays();

  it("has one committed file per scripted ride", () => {
    expect(readdirSync(join(fixtureDir, "ride-engine")).sort()).toEqual([...replays.keys()].sort());
  });

  it.each([...replays])("%s is up to date", (fileName, content) => {
    expect(read("ride-engine", fileName) === content, "run npm run generate:engine-replays").toBe(true);
  });

  it("export fixture workouts are up to date", () => {
    expect(JSON.parse(read("export-workouts.json"))).toEqual(exportTestFixtures);
  });
});
