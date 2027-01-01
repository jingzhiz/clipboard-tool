import { describe, expect, it } from "vitest";
import { describeMissing, normalizeMissing } from "./progress";

describe("describeMissing", () => {
  it("returns an empty string when nothing is missing", () => {
    expect(describeMissing([])).toBe("");
  });

  it("lists up to five block numbers verbatim", () => {
    expect(describeMissing([2])).toBe("第 2 块");
    expect(describeMissing([1, 3, 5, 8, 13])).toBe("第 1、3、5、8、13 块");
  });

  it("summarises the remainder after the first five", () => {
    expect(describeMissing([1, 2, 3, 4, 5, 6])).toBe("第 1、2、3、4、5 等 6 块");
    expect(describeMissing([4, 11, 13, 14, 16, 17])).toBe("第 4、11、13、14、16 等 6 块");
  });
});

describe("normalizeMissing", () => {
  it("returns an empty array for non-arrays or empty input", () => {
    expect(normalizeMissing(null)).toEqual([]);
    expect(normalizeMissing(undefined)).toEqual([]);
    expect(normalizeMissing("1,2")).toEqual([]);
    expect(normalizeMissing({ length: 1 })).toEqual([]);
    expect(normalizeMissing([])).toEqual([]);
  });

  it("keeps positive integers, floors fractional values, deduplicates and sorts ascending", () => {
    expect(normalizeMissing([3, 1, 2, 1, 3])).toEqual([1, 2, 3]);
    expect(normalizeMissing([2.9, "10", 1.2, 2])).toEqual([1, 2, 10]);
    expect(normalizeMissing(["7"])).toEqual([7]);
  });

  it("drops zero, negatives, NaN, infinities and non-numeric entries", () => {
    expect(normalizeMissing([0, -1, -0.5, Number.NaN, Infinity, -Infinity, "x", null, undefined, 2])).toEqual([2]);
  });
});
