import { unstable_doesMiddlewareMatch } from "next/experimental/testing/server";
import { describe, expect, it, vi } from "vitest";
import nextConfig from "../next.config";

vi.mock("@/auth", () => ({ auth: (handler: unknown) => handler }));

describe("auth proxy matcher", () => {
  it("guards the activity APIs", async () => {
    const { config } = await import("./proxy");
    expect(unstable_doesMiddlewareMatch({ config, nextConfig, url: "/api/activities" })).toBe(true);
    expect(unstable_doesMiddlewareMatch({ config, nextConfig, url: "/api/activities/1" })).toBe(true);
  });

  it("protects /ride and paths below it, but not /rides or /rider", async () => {
    const { default: proxy } = await import("./proxy");
    const handler = proxy as unknown as (request: { auth: null; nextUrl: URL; url: string }) => Response;
    const status = (path: string) => {
      const url = new URL(path, "http://localhost");
      return handler({ auth: null, nextUrl: url, url: url.toString() }).status;
    };
    expect(status("/ride")).toBe(307);
    expect(status("/ride/devices")).toBe(307);
    expect(status("/rides")).toBe(200);
    expect(status("/rider")).toBe(200);
  });
});
