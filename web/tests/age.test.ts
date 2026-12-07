import { expect, test } from "bun:test";
import { ageOf, dated, readAge, updated } from "../src/lib/age";
import { clock } from "../src/lib/format";

test("an answer with cached data says when it was read and whether it's read again", () => {
    const headers = new Headers({ "X-Sfx-Loaded-At": "2026-01-01T10:00:00.000Z", "X-Sfx-Refreshing": "1" });

    expect(readAge(headers)).toEqual({ loadedAt: new Date(Date.UTC(2026, 0, 1, 10)), refreshing: true });
    expect(readAge(new Headers({ "X-Sfx-Loaded-At": "2026-01-01T10:00:00.000Z" }))?.refreshing).toBe(false);
    expect(readAge(new Headers())).toBeUndefined();
    expect(readAge(new Headers({ "X-Sfx-Loaded-At": "soon" }))).toBeUndefined();
});

test("an answer's age stays with its data", () => {
    const age = { loadedAt: new Date(), refreshing: false };
    const data = dated({ nodes: 3 }, age);

    expect(ageOf(data)).toBe(age);
    expect(ageOf({ nodes: 3 })).toBeUndefined();
    expect(dated("text", age)).toBe("text");
});

test("updated shows the time loaded until what sfx ui answered with is a minute old", () => {
    const now = new Date(Date.UTC(2026, 0, 1, 12));
    const ago = (seconds: number, refreshing = false) => ({ loadedAt: new Date(now.getTime() - seconds * 1000), refreshing });

    expect(updated(now, undefined, now)).toBe(`Updated ${clock(now)}`);
    expect(updated(now, ago(59, true), now)).toBe(`Updated ${clock(now)}`);
    expect(updated(now, ago(60), now)).toBe("Updated 1 min ago");
    expect(updated(now, ago(150, true), now)).toBe("Updated 2 min ago · refreshing");
    expect(updated(now, ago(3_900), now)).toBe("Updated 1h 5m ago");
});
