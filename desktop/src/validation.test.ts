import { describe, expect, it } from "vitest";
import { DEFAULTS, pickSettings, SETTINGS_KEYS, type Settings } from "./types";
import {
  CHARS_PER_MB,
  formatNumeric,
  megabytesToChars,
  normalizeSettings,
  numericToSetting,
  parseNumeric,
  parseRetention,
  settingToNumeric,
  settingsEqual,
} from "./validation";

describe("parseNumeric", () => {
  it("accepts integer fields at both boundaries and trims surrounding spaces", () => {
    expect(parseNumeric("jpegQuality", " 40 ")).toEqual({ ok: true, value: 40 });
    expect(parseNumeric("jpegQuality", "100")).toEqual({ ok: true, value: 100 });
    expect(parseNumeric("maxImageDimension", "0")).toEqual({ ok: true, value: 0 });
    expect(parseNumeric("maxImageDimension", "16384")).toEqual({ ok: true, value: 16384 });
  });

  it("rejects non-integer, negative and out-of-range integers", () => {
    for (const raw of ["", "  ", "90.0", "90.5", "-1", "1e2", "abc", "39", "101", "１００"]) {
      expect(parseNumeric("jpegQuality", raw).ok, raw).toBe(false);
    }
    expect(parseNumeric("maxImageDimension", "16385").ok).toBe(false);
    expect(parseNumeric("maxImageDimension", "-1").ok).toBe(false);
  });

  it("uses the V2 default ranges for auto-pack and chunk settings", () => {
    expect(DEFAULTS.maxAutoPackMegabytes).toBe(50);
    expect(DEFAULTS.chunkThresholdMegabytes).toBe(25);
    expect(DEFAULTS.chunkPayloadChars).toBe(5 * 1024 * 1024);
    expect(parseNumeric("maxAutoPackMegabytes", "1")).toEqual({ ok: true, value: 1 });
    expect(parseNumeric("maxAutoPackMegabytes", "1024")).toEqual({ ok: true, value: 1024 });
    for (const raw of ["0", "1025", "1.5", "abc"]) {
      expect(parseNumeric("maxAutoPackMegabytes", raw).ok, raw).toBe(false);
    }
  });

  it("allows up to two decimal places for chunkPayloadMb only", () => {
    expect(parseNumeric("chunkPayloadMb", "1")).toEqual({ ok: true, value: 1 });
    expect(parseNumeric("chunkPayloadMb", "2.25")).toEqual({ ok: true, value: 2.25 });
    expect(parseNumeric("chunkPayloadMb", "20.00")).toEqual({ ok: true, value: 20 });
    for (const raw of ["0.99", "20.01", "2.255", "2.2.2", ".5", "1,5", "-2", "1e1"]) {
      expect(parseNumeric("chunkPayloadMb", raw).ok, raw).toBe(false);
    }
    expect(parseNumeric("chunkPayloadMb", "2.256")).toMatchObject({ ok: false, message: expect.stringContaining("最多保留 2 位小数") });
  });
});

describe("numeric setting conversion", () => {
  it("converts MiB-like UI values to integer character counts using 1,048,576", () => {
    expect(CHARS_PER_MB).toBe(1048576);
    expect(megabytesToChars(3)).toBe(3145728);
    expect(numericToSetting("chunkPayloadMb", 2.25)).toEqual({ key: "chunkPayloadChars", value: 2359296 });
    expect(numericToSetting("chunkPayloadMb", 1.333)).toEqual({ key: "chunkPayloadChars", value: Math.round(1.333 * 1048576) });
    expect(numericToSetting("jpegQuality", 88)).toEqual({ key: "jpegQuality", value: 88 });
    expect(numericToSetting("maxImageDimension", 4096)).toEqual({ key: "maxImageDimension", value: 4096 });
    expect(numericToSetting("maxAutoPackMegabytes", 25)).toEqual({ key: "maxAutoPackMegabytes", value: 25 });
    expect(numericToSetting("chunkThresholdMegabytes", 8)).toEqual({ key: "chunkThresholdMegabytes", value: 8 });
  });

  it("renders persisted values back to the bounded UI representation", () => {
    expect(settingToNumeric("chunkPayloadMb", { ...DEFAULTS, chunkPayloadChars: 2359296 })).toBe(2.25);
    expect(settingToNumeric("chunkPayloadMb", { ...DEFAULTS, chunkPayloadChars: 3145728 })).toBe(3);
    expect(settingToNumeric("chunkPayloadMb", DEFAULTS)).toBe(5);
    expect(settingToNumeric("chunkThresholdMegabytes", DEFAULTS)).toBe(25);
    expect(settingToNumeric("maxAutoPackMegabytes", DEFAULTS)).toBe(50);
    expect(settingToNumeric("jpegQuality", DEFAULTS)).toBe(90);
    expect(formatNumeric("chunkPayloadMb", 2.25)).toBe("2.25");
    expect(formatNumeric("chunkPayloadMb", 2)).toBe("2");
    expect(formatNumeric("jpegQuality", 89.6)).toBe("90");
    expect(formatNumeric("chunkPayloadMb", Number.NaN)).toBe("");
  });
});

describe("normalizeSettings / pickSettings", () => {
  it("keeps valid values and mirrors the backend clamps for bad numbers/booleans/enums", () => {
    expect(normalizeSettings({})).toEqual(DEFAULTS);
    const n = normalizeSettings({
      mode: "invalid" as Settings["mode"],
      autoPackFiles: "yes" as unknown as boolean,
      imageEncoding: "webp" as Settings["imageEncoding"],
      jpegQuality: 999,
      maxImageDimension: -4,
      maxAutoPackMegabytes: 0,
      chunkThresholdMegabytes: 101,
      chunkPayloadChars: 1,
      chunkIntervalMs: 99999,
      receiveRetentionDays: 7,
      autoStart: true,
    });
    expect(n.mode).toBe(DEFAULTS.mode);
    expect(n.autoPackFiles).toBe(DEFAULTS.autoPackFiles);
    expect(n.imageEncoding).toBe(DEFAULTS.imageEncoding);
    expect(n.jpegQuality).toBe(100);
    expect(n.maxImageDimension).toBe(0);
    expect(n.maxAutoPackMegabytes).toBe(1);
    expect(n.chunkThresholdMegabytes).toBe(100);
    expect(n.chunkPayloadChars).toBe(10000);
    expect(n.chunkIntervalMs).toBe(5000);
    expect(n.receiveRetentionDays).toBe(7);
    expect(n.autoStart).toBe(true);
    expect(normalizeSettings({ maxAutoPackMegabytes: 1025 }).maxAutoPackMegabytes).toBe(1024);
    expect(normalizeSettings({ maxAutoPackMegabytes: 1024 }).maxAutoPackMegabytes).toBe(1024);
  });

  it("rounds numeric fields and rejects unknown retention values", () => {
    expect(normalizeSettings({ jpegQuality: 77.6 }).jpegQuality).toBe(78);
    expect(normalizeSettings({ receiveRetentionDays: 9 as unknown as 3 }).receiveRetentionDays).toBe(3);
    expect(parseRetention(3)).toBe(3);
    expect(parseRetention("7")).toBe(7);
    expect(parseRetention(30)).toBe(30);
    expect(parseRetention("30.0")).toBe(30);
    expect(parseRetention("")).toBeNull();
    expect(parseRetention(14)).toBeNull();
  });

  it("pickSettings copies only the 17 known keys in canonical order", () => {
    expect(SETTINGS_KEYS).toHaveLength(17);
    const raw = { ...DEFAULTS, mode: "sender" as const, autoStart: true, unknown: "ignored" } as Partial<Settings> & { unknown: string };
    const picked = pickSettings(raw);
    expect(Object.keys(picked)).toEqual([...SETTINGS_KEYS]);
    expect(picked.mode).toBe("sender");
    expect(picked.autoStart).toBe(true);
    expect((picked as unknown as Record<string, unknown>).unknown).toBeUndefined();
    expect(picked).not.toBe(raw);
  });

  it("settingsEqual compares all 17 fields", () => {
    expect(settingsEqual({ ...DEFAULTS }, { ...DEFAULTS })).toBe(true);
    expect(settingsEqual({ ...DEFAULTS }, { ...DEFAULTS, jpegQuality: 91 })).toBe(false);
    expect(settingsEqual({ ...DEFAULTS }, { ...DEFAULTS, allowExecutablePaste: true })).toBe(false);
    expect(settingsEqual({ ...DEFAULTS }, { ...DEFAULTS, receiveRetentionDays: 30 })).toBe(false);
  });
});
