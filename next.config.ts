import type { NextConfig } from "next";

const nextConfig: NextConfig = {
  allowedDevOrigins: ["127.0.0.1"],
  devIndicators: false,
  // Off on purpose: with it on, `next dev` appends an upgrade-reminder block
  // to the tracked AGENTS.md and an agent-run `next build` stops once on a new
  // advisory. Upgrades stay a reviewed change, not a prompt to an agent.
  experimental: { agentUpgrade: false },
};

export default nextConfig;
