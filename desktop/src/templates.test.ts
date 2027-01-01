import { describe, expect, it } from "vitest";
import { appShellHtml, firstRunHtml, receiverPageHtml } from "./templates";
import { APP_VERSION } from "./version";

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

describe("visible application version", () => {
  it("is injected from the bundle version and shown on both entry pages", () => {
    expect(APP_VERSION).toMatch(/^\d+\.\d+\.\d+(?:[-+].*)?$/);
    for (const html of [appShellHtml(), firstRunHtml()]) {
      expect(html).toContain(`data-version="${APP_VERSION}"`);
      expect(html).toContain(`>v${APP_VERSION}</span>`);
    }
  });
});
