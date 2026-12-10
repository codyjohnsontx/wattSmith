// @vitest-environment jsdom
import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { TrainerDiagnostics } from "./TrainerDiagnostics";

describe("TrainerDiagnostics browser support", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("explains that the browser has no Web Bluetooth and offers the simulated trainer", async () => {
    render(<TrainerDiagnostics fake={false} />);
    expect(await screen.findByRole("heading", { name: "This browser cannot talk to a trainer" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Preview this page with a simulated trainer" })).toHaveAttribute(
      "href",
      "/ride/devices?device=fake",
    );
  });

  it("explains the secure context requirement", async () => {
    vi.stubGlobal("isSecureContext", false);
    render(<TrainerDiagnostics fake={false} />);
    expect(await screen.findByRole("heading", { name: "This page needs a secure connection" })).toBeInTheDocument();
  });

  it("shows the full page with the simulated trainer", () => {
    render(<TrainerDiagnostics fake />);
    expect(screen.getByRole("button", { name: "Connect trainer" })).toBeEnabled();
    expect(screen.getByText(/Simulated trainer: no Bluetooth is used/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Set 150 W" })).toBeDisabled();
  });
});

describe("TrainerDiagnostics step 8", () => {
  afterEach(() => vi.useRealTimers());

  async function advance(ms: number) {
    await act(async () => {
      await vi.advanceTimersByTimeAsync(ms);
    });
  }

  it("keeps step 8 failed after the automatic reconnect gave up and the rider pressed Reconnect", async () => {
    vi.useFakeTimers();
    render(<TrainerDiagnostics fake />);
    fireEvent.click(screen.getByRole("button", { name: "Connect trainer" }));
    await advance(2000);
    fireEvent.click(screen.getByRole("button", { name: "Set 150 W" }));
    await advance(3000);
    fireEvent.click(screen.getByRole("button", { name: "Unplug simulated trainer" }));
    await advance(61_000);
    expect(screen.getByText("Gave up reconnecting after 60 s.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Plug it back in" }));
    fireEvent.click(screen.getByRole("button", { name: "Reconnect" }));
    await advance(3000);
    expect(screen.queryByText("Gave up reconnecting after 60 s.")).not.toBeInTheDocument();
    expect(screen.getByText(/Reconnected to .* without the chooser/)).toBeInTheDocument();
    const row = screen.getByText("8. Unplug and reconnect").closest("li")!;
    expect(row).toHaveTextContent("Fail");
    expect(row).toHaveTextContent("The automatic reconnect gave up after 60 s.");
    expect(row).not.toHaveTextContent("Set a target");
    fireEvent.click(screen.getByRole("button", { name: "Disconnect trainer" }));
    await advance(500);
    expect(screen.queryByText("Gave up reconnecting after 60 s.")).not.toBeInTheDocument();
    expect(screen.getByText("8. Unplug and reconnect").closest("li")).toHaveTextContent("Fail");
  });

  it("keeps the Reconnect button after a Reconnect press that fails", async () => {
    vi.useFakeTimers();
    render(<TrainerDiagnostics fake />);
    fireEvent.click(screen.getByRole("button", { name: "Connect trainer" }));
    await advance(2000);
    fireEvent.click(screen.getByRole("button", { name: "Unplug simulated trainer" }));
    await advance(61_000);
    fireEvent.click(screen.getByRole("button", { name: "Reconnect" }));
    await advance(11_000);
    expect(screen.getByText(/Could not reconnect/)).toBeInTheDocument();
    expect(screen.getByText("Gave up reconnecting after 60 s.")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Plug it back in" }));
    fireEvent.click(screen.getByRole("button", { name: "Reconnect" }));
    await advance(3000);
    expect(screen.getByText(/Reconnected to .* without the chooser/)).toBeInTheDocument();
    expect(screen.queryByText("Gave up reconnecting after 60 s.")).not.toBeInTheDocument();
  });

  it("does not ask for a target after the rider disconnects while reconnecting and connects again", async () => {
    vi.useFakeTimers();
    render(<TrainerDiagnostics fake />);
    fireEvent.click(screen.getByRole("button", { name: "Connect trainer" }));
    await advance(2000);
    fireEvent.click(screen.getByRole("button", { name: "Set 150 W" }));
    await advance(3000);
    fireEvent.click(screen.getByRole("button", { name: "Unplug simulated trainer" }));
    await advance(2000);
    expect(screen.getByText(/the link dropped/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Disconnect trainer" }));
    await advance(500);
    fireEvent.click(screen.getByRole("button", { name: "Plug it back in" }));
    fireEvent.click(screen.getByRole("button", { name: "Connect trainer" }));
    await advance(3000);
    const row = screen.getByText("8. Unplug and reconnect").closest("li")!;
    expect(row).toHaveTextContent("This connection was not an automatic reconnect.");
    expect(row).not.toHaveTextContent("Set a target");
    expect(row).not.toHaveTextContent("without the chooser");
  });
});
