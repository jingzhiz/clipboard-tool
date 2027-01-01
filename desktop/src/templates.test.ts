import { describe, expect, it } from "vitest";
import { receiverPageHtml } from "./templates";

describe("receiver settings template", () => {
  it("orders the receive card as paste, preview, executable writeback, safety", () => {
    const html = receiverPageHtml();
    const order = [
      'id="auto-restore-label"',
      'data-testid="paste-preview"',
      'data-testid="toggle-allowExecutablePaste"',
      'data-testid="safety-box"',
    ];
    const positions = order.map((marker) => html.indexOf(marker));
    expect(positions.every((position) => position >= 0)).toBe(true);
    expect(positions).toEqual([...positions].sort((a, b) => a - b));
  });
});
