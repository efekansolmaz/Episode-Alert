import { describe, expect, it } from "vitest";
import {
  buildCalendarSearchParams,
  DEFAULT_CALENDAR_URL_STATE,
  hasActiveCalendarFilters,
  isValidCalendarDateKey,
  parseCalendarSearchParams,
  resetCalendarFilters,
  type CalendarUrlState,
} from "@/features/calendar/calendarUrlState";

describe("calendarUrlState", () => {
  describe("isValidCalendarDateKey", () => {
    it("accepts valid calendar dates and year boundaries", () => {
      expect(isValidCalendarDateKey("1970-01-01")).toBe(true);
      expect(isValidCalendarDateKey("2026-12-25")).toBe(true);
      expect(isValidCalendarDateKey("2100-12-31")).toBe(true);
    });

    it("validates leap-year dates strictly", () => {
      expect(isValidCalendarDateKey("2024-02-29")).toBe(true);
      expect(isValidCalendarDateKey("2000-02-29")).toBe(true);
      expect(isValidCalendarDateKey("2026-02-29")).toBe(false);
      expect(isValidCalendarDateKey("2100-02-29")).toBe(false);
      expect(isValidCalendarDateKey("1900-02-29")).toBe(false);
    });

    it("rejects out-of-range years, impossible calendar days, and malformed values", () => {
      expect(isValidCalendarDateKey("1969-12-31")).toBe(false);
      expect(isValidCalendarDateKey("2101-01-01")).toBe(false);
      expect(isValidCalendarDateKey("2026-02-31")).toBe(false);
      expect(isValidCalendarDateKey("2026-04-31")).toBe(false);
      expect(isValidCalendarDateKey("2026-13-01")).toBe(false);
      expect(isValidCalendarDateKey("2026-00-10")).toBe(false);
      expect(isValidCalendarDateKey("2026-1-5")).toBe(false);
      expect(isValidCalendarDateKey(" 2026-12-25")).toBe(false);
      expect(isValidCalendarDateKey("2026-12-25 ")).toBe(false);
      expect(isValidCalendarDateKey("2026-12-25T12:00:00Z")).toBe(false);
      expect(isValidCalendarDateKey("")).toBe(false);
      expect(isValidCalendarDateKey(null)).toBe(false);
      expect(isValidCalendarDateKey(undefined)).toBe(false);
    });
  });

  describe("parseCalendarSearchParams", () => {
    it("returns defaults for empty query parameters", () => {
      expect(parseCalendarSearchParams(new URLSearchParams())).toEqual(DEFAULT_CALENDAR_URL_STATE);
    });

    it("parses and normalizes all valid parameters including UUID and non-GUID platform tokens", () => {
      const uuid = "123e4567-e89b-12d3-a456-426614174000";
      const parsed = parseCalendarSearchParams(
        new URLSearchParams({
          view: "WEEK",
          date: "2024-02-29",
          country: "tr",
          type: "ANIME",
          platform: "plat-us-hulu",
          status: "AIRED_CONFIRMED",
          followedOnly: "FALSE",
          includeOriginal: "False",
        }),
      );

      expect(parsed).toEqual({
        view: "week",
        date: "2024-02-29",
        country: "TR",
        type: "anime",
        platform: "plat-us-hulu",
        status: "aired_confirmed",
        followedOnly: false,
        includeOriginal: false,
        myServices: false,
      });

      const withUuid = parseCalendarSearchParams(new URLSearchParams({ platform: uuid, view: "agenda" }));
      expect(withUuid.platform).toBe(uuid);
      expect(withUuid.view).toBe("agenda");

      const withUnderscoreAndCaps = parseCalendarSearchParams(
        new URLSearchParams({ platform: "platform_1-A" }),
      );
      expect(withUnderscoreAndCaps.platform).toBe("platform_1-A");
    });

    it("falls back cleanly for invalid views, dates, countries, types, statuses, and platforms", () => {
      const invalidCases = [
        new URLSearchParams({
          view: "year",
          date: "2026-02-29",
          country: "USA",
          type: "movie",
          platform: "tmdb:8",
          status: "cancelled",
        }),
        new URLSearchParams({
          date: "1969-12-31",
          country: "12",
          platform: "<script>",
        }),
        new URLSearchParams({
          date: "2101-01-01",
          country: "T",
          platform: "has space",
        }),
        new URLSearchParams({
          date: "2026-02-31",
          platform: "a".repeat(65),
        }),
      ];

      for (const params of invalidCases) {
        expect(parseCalendarSearchParams(params)).toEqual(DEFAULT_CALENDAR_URL_STATE);
      }

      expect(parseCalendarSearchParams(new URLSearchParams({ platform: "a".repeat(64) })).platform).toBe(
        "a".repeat(64),
      );
    });

    it("treats only case-insensitive 'false' as false for boolean params", () => {
      expect(parseCalendarSearchParams(new URLSearchParams({ followedOnly: "false" })).followedOnly).toBe(
        false,
      );
      expect(
        parseCalendarSearchParams(new URLSearchParams({ includeOriginal: " FALSE " })).includeOriginal,
      ).toBe(false);

      for (const truthy of ["true", "1", "0", "maybe", ""]) {
        const parsed = parseCalendarSearchParams(
          new URLSearchParams({ followedOnly: truthy, includeOriginal: truthy }),
        );
        expect(parsed.followedOnly).toBe(true);
        expect(parsed.includeOriginal).toBe(true);
      }
    });
  });

  describe("buildCalendarSearchParams", () => {
    it("omits default values, matching todayKey, and matching defaultCountry", () => {
      expect(buildCalendarSearchParams(DEFAULT_CALENDAR_URL_STATE).toString()).toBe("");

      const matchingDefaults: CalendarUrlState = {
        ...DEFAULT_CALENDAR_URL_STATE,
        date: "2026-12-25",
        country: "us",
      };
      expect(
        buildCalendarSearchParams(matchingDefaults, {
          todayKey: "2026-12-25",
          defaultCountry: "US",
        }).toString(),
      ).toBe("");
    });

    it("parses myServices=1 and myServices=true as true and rejects other values", () => {
      expect(parseCalendarSearchParams(new URLSearchParams({ myServices: "1" })).myServices).toBe(true);
      expect(parseCalendarSearchParams(new URLSearchParams({ myServices: " TRUE " })).myServices).toBe(true);

      for (const falsy of ["0", "false", "yes", "abc", ""]) {
        expect(parseCalendarSearchParams(new URLSearchParams({ myServices: falsy })).myServices).toBe(false);
      }
    });

    it("serializes all non-default parameters canonically", () => {
      const params = buildCalendarSearchParams(
        {
          view: "agenda",
          date: "2027-01-15",
          country: "gb",
          type: "tv",
          platform: "plat_1-GB",
          status: "delayed",
          followedOnly: false,
          includeOriginal: false,
          myServices: true,
        },
        { todayKey: "2026-12-25", defaultCountry: "US" },
      );

      expect(Object.fromEntries(params.entries())).toEqual({
        view: "agenda",
        date: "2027-01-15",
        country: "GB",
        type: "tv",
        platform: "plat_1-GB",
        status: "delayed",
        followedOnly: "false",
        includeOriginal: "false",
        myServices: "1",
      });
    });

    it("defensively omits malformed values passed directly", () => {
      const params = buildCalendarSearchParams({
        view: "invalid" as CalendarUrlState["view"],
        date: "2026-02-29",
        country: "INVALID",
        type: "movie" as CalendarUrlState["type"],
        platform: "bad/token",
        status: "bogus" as CalendarUrlState["status"],
        followedOnly: true,
        includeOriginal: true,
        myServices: false,
      });

      expect(params.toString()).toBe("");
    });
  });

  describe("round-trip behavior", () => {
    it("round-trips valid states losslessly across views and filter combinations", () => {
      const states: CalendarUrlState[] = [
        DEFAULT_CALENDAR_URL_STATE,
        {
          view: "month",
          date: "2027-03-01",
          country: "TR",
          type: "tv",
          platform: "plat-tr-blutv",
          status: "scheduled",
          followedOnly: true,
          includeOriginal: false,
          myServices: true,
        },
        {
          view: "week",
          date: "2024-02-29",
          country: "JP",
          type: "anime",
          platform: "123e4567-e89b-12d3-a456-426614174000",
          status: "unknown",
          followedOnly: false,
          includeOriginal: true,
          myServices: false,
        },
        {
          view: "agenda",
          date: "2028-06-15",
          country: "",
          type: "",
          platform: "",
          status: "aired_confirmed",
          followedOnly: false,
          includeOriginal: false,
          myServices: true,
        },
      ];

      for (const state of states) {
        expect(parseCalendarSearchParams(buildCalendarSearchParams(state))).toEqual(state);
      }
    });
  });

  describe("hasActiveCalendarFilters", () => {
    it("ignores view and date and matches defaultCountry case-insensitively", () => {
      expect(hasActiveCalendarFilters(DEFAULT_CALENDAR_URL_STATE, "US")).toBe(false);
      expect(
        hasActiveCalendarFilters(
          {
            ...DEFAULT_CALENDAR_URL_STATE,
            view: "agenda",
            date: "2027-05-01",
            country: "us",
          },
          "US",
        ),
      ).toBe(false);
    });

    it("detects each filter field independently", () => {
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, country: "TR" }, "US")).toBe(true);
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, country: "TR" })).toBe(true);
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, type: "anime" }, "US")).toBe(true);
      expect(
        hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, platform: "plat-us-hulu" }, "US"),
      ).toBe(true);
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, status: "delayed" }, "US")).toBe(true);
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, followedOnly: false }, "US")).toBe(
        true,
      );
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, includeOriginal: false }, "US")).toBe(
        true,
      );
      expect(hasActiveCalendarFilters({ ...DEFAULT_CALENDAR_URL_STATE, myServices: true }, "US")).toBe(true);
    });
  });

  describe("resetCalendarFilters", () => {
    it("resets all filter fields to defaults while preserving view and date", () => {
      const state: CalendarUrlState = {
        view: "week",
        date: "2027-01-15",
        country: "TR",
        type: "anime",
        platform: "plat-tr-blutv",
        status: "delayed",
        followedOnly: false,
        includeOriginal: false,
        myServices: true,
      };

      expect(resetCalendarFilters(state)).toEqual({
        ...DEFAULT_CALENDAR_URL_STATE,
        view: "week",
        date: "2027-01-15",
      });
    });
  });
});
