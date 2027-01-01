import { DEFAULTS, SETTINGS_KEYS, type Settings, type RetentionDays } from "./types";

/** 1 MiB in bytes (PRD: 界面按 MB 输入，落盘时 ×1,048,576). */
export const CHARS_PER_MB = 1048576;

export interface NumericSpec {
  min: number;
  max: number;
  integer: boolean;
  /** maximum digits after the decimal point (non-integer fields only) */
  decimals: number;
  inputmode: "numeric" | "decimal";
  step: string;
  /** unit for messages */
  unit: string;
}

/**
 * Editable numeric fields. `chunkPayloadMb` is the UI-facing MB proxy for the
 * persisted `chunkPayloadChars` value (chunkPayloadChars = round(mb * 1048576)).
 */
export const NUMERIC_SPECS = {
  jpegQuality: { min: 40, max: 100, integer: true, decimals: 0, inputmode: "numeric", step: "1", unit: "%" },
  maxImageDimension: { min: 0, max: 16384, integer: true, decimals: 0, inputmode: "numeric", step: "64", unit: "px" },
  maxAutoPackMegabytes: { min: 1, max: 1024, integer: true, decimals: 0, inputmode: "numeric", step: "1", unit: "MB" },
  chunkThresholdMegabytes: { min: 1, max: 100, integer: true, decimals: 0, inputmode: "numeric", step: "1", unit: "MB" },
  chunkPayloadMb: { min: 1, max: 20, integer: false, decimals: 2, inputmode: "decimal", step: "0.1", unit: "MB" },
} as const satisfies Record<string, NumericSpec>;

export type NumericField = keyof typeof NUMERIC_SPECS;

export type ParsedNumber =
  | { ok: true; value: number }
  | { ok: false; message: string };

export function parseNumeric(field: NumericField, raw: string): ParsedNumber {
  const spec: NumericSpec = NUMERIC_SPECS[field];
  const text = String(raw ?? "").trim();
  if (text === "") {
    return { ok: false, message: `请输入${spec.integer ? "整数" : "数值"}（${spec.min}–${spec.max}${spec.unit === "%" ? "%" : " " + spec.unit}）` };
  }
  const range = `${spec.min}–${spec.max}${spec.unit === "%" ? "%" : " " + spec.unit}`;
  if (spec.integer) {
    if (!/^\d+$/.test(text)) {
      return { ok: false, message: `请输入 ${spec.min}–${spec.max} 之间的整数` };
    }
  } else {
    const m = /^(\d+)(?:\.(\d+))?$/.exec(text);
    if (!m) {
      return { ok: false, message: `请输入数字（${range}）` };
    }
    if ((m[2] ?? "").length > spec.decimals) {
      return { ok: false, message: `最多保留 ${spec.decimals} 位小数` };
    }
  }
  const value = Number(text);
  if (!Number.isFinite(value)) {
    return { ok: false, message: `请输入数字（${range}）` };
  }
  if (value < spec.min || value > spec.max) {
    return { ok: false, message: `超出范围：请输入 ${range}` };
  }
  return { ok: true, value };
}

/** UI value (numbers) → persisted setting value. */
export function numericToSetting(field: NumericField, value: number): { key: keyof Settings; value: number } {
  switch (field) {
    case "jpegQuality":
      return { key: "jpegQuality", value };
    case "maxImageDimension":
      return { key: "maxImageDimension", value };
    case "maxAutoPackMegabytes":
      return { key: "maxAutoPackMegabytes", value };
    case "chunkThresholdMegabytes":
      return { key: "chunkThresholdMegabytes", value };
    case "chunkPayloadMb":
      return { key: "chunkPayloadChars", value: Math.round(value * CHARS_PER_MB) };
  }
}

/** Persisted setting value → number shown in the input. */
export function settingToNumeric(field: NumericField, s: Pick<Settings, "jpegQuality" | "maxImageDimension" | "maxAutoPackMegabytes" | "chunkThresholdMegabytes" | "chunkPayloadChars">): number {
  switch (field) {
    case "jpegQuality":
      return s.jpegQuality;
    case "maxImageDimension":
      return s.maxImageDimension;
    case "maxAutoPackMegabytes":
      return s.maxAutoPackMegabytes;
    case "chunkThresholdMegabytes":
      return s.chunkThresholdMegabytes;
    case "chunkPayloadMb":
      return Math.round((s.chunkPayloadChars / CHARS_PER_MB) * 100) / 100;
  }
}

/** Stable text form for an input (no trailing zeros; at most 2 decimals for MB). */
export function formatNumeric(field: NumericField, value: number): string {
  const spec: NumericSpec = NUMERIC_SPECS[field];
  if (!Number.isFinite(value)) return "";
  if (spec.integer) return String(Math.round(value));
  const rounded = Math.round(value * 100) / 100;
  return String(rounded);
}

/** MB (numeric or numeric string) → whole characters, used for the rule preview. */
export function megabytesToChars(mb: number): number {
  return Math.round(mb * CHARS_PER_MB);
}

export function parseRetention(raw: string | number): RetentionDays | null {
  const n = typeof raw === "number" ? raw : Number(raw);
  return n === 3 || n === 7 || n === 30 ? n : null;
}

function clampInt(v: unknown, min: number, max: number, fallback: number): number {
  if (typeof v !== "number" || !Number.isFinite(v)) return fallback;
  return Math.min(max, Math.max(min, Math.round(v)));
}

function boolOr(v: unknown, fallback: boolean): boolean {
  return typeof v === "boolean" ? v : fallback;
}

/**
 * Defensive mock-side normalisation mirroring the backend's documented clamps
 * (40–100 / 0–16384 / 1–1024 / 1–100 / 10000–20971520 / 200–5000). The real backend
 * always stays the source of truth.
 */
export function normalizeSettings(raw: Partial<Settings> | null | undefined): Settings {
  const r: Partial<Settings> = raw && typeof raw === "object" ? raw : {};
  const enc = r.imageEncoding;
  const retention = parseRetention(r.receiveRetentionDays as number);
  return {
    mode: r.mode === "sender" || r.mode === "receiver" ? r.mode : DEFAULTS.mode,
    autoPackFiles: boolOr(r.autoPackFiles, DEFAULTS.autoPackFiles),
    autoPackImages: boolOr(r.autoPackImages, DEFAULTS.autoPackImages),
    imageEncoding: enc === "auto" || enc === "png" || enc === "jpeg" ? enc : DEFAULTS.imageEncoding,
    jpegQuality: clampInt(r.jpegQuality, 40, 100, DEFAULTS.jpegQuality),
    maxImageDimension: clampInt(r.maxImageDimension, 0, 16384, DEFAULTS.maxImageDimension),
    maxAutoPackMegabytes: clampInt(r.maxAutoPackMegabytes, 1, 1024, DEFAULTS.maxAutoPackMegabytes),
    chunkingEnabled: boolOr(r.chunkingEnabled, DEFAULTS.chunkingEnabled),
    chunkThresholdMegabytes: clampInt(r.chunkThresholdMegabytes, 1, 100, DEFAULTS.chunkThresholdMegabytes),
    chunkPayloadChars: clampInt(r.chunkPayloadChars, 10000, 20971520, DEFAULTS.chunkPayloadChars),
    chunkIntervalMs: clampInt(r.chunkIntervalMs, 200, 5000, DEFAULTS.chunkIntervalMs),
    textOnlyClipboardWrite: boolOr(r.textOnlyClipboardWrite, DEFAULTS.textOnlyClipboardWrite),
    restoreNativeAfterSend: boolOr(r.restoreNativeAfterSend, DEFAULTS.restoreNativeAfterSend),
    autoRestoreOnReceive: boolOr(r.autoRestoreOnReceive, DEFAULTS.autoRestoreOnReceive),
    allowExecutablePaste: boolOr(r.allowExecutablePaste, DEFAULTS.allowExecutablePaste),
    receiveRetentionDays: retention ?? DEFAULTS.receiveRetentionDays,
    autoStart: boolOr(r.autoStart, DEFAULTS.autoStart),
  };
}

export function settingsEqual(a: Settings, b: Settings): boolean {
  for (const key of SETTINGS_KEYS) {
    if (a[key] !== b[key]) return false;
  }
  return true;
}
