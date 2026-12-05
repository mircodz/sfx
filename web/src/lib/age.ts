import { clock, duration } from "./format";

/** How old the data in an answer is, when sfx ui answered from what it had already read. */
export type Age = { loadedAt: Date; refreshing: boolean };

/** From X-Sfx-Loaded-At (ISO 8601, UTC) and X-Sfx-Refreshing: 1, which sfx ui sends when an answer has cached data. */
export function readAge(headers: Headers): Age | undefined {
    const loadedAt = new Date(headers.get("X-Sfx-Loaded-At") ?? "");
    return Number.isNaN(loadedAt.getTime()) ? undefined : { loadedAt, refreshing: headers.get("X-Sfx-Refreshing") === "1" };
}

const ages = new WeakMap<object, Age>();

/** Ties an answer's age to its data, for whoever shows the data. */
export function dated<T>(data: T, age: Age | undefined): T {
    if (age && typeof data === "object" && data !== null) ages.set(data, age);
    return data;
}

export const ageOf = (data: unknown) => (typeof data === "object" && data !== null ? ages.get(data) : undefined);

/** "Updated 14:02:05" when loaded at `at`; "Updated 2 min ago · refreshing" once what sfx ui answered with is a minute old. */
export function updated(at: Date, age?: Age, now = new Date()) {
    const minutes = age ? Math.floor((now.getTime() - age.loadedAt.getTime()) / 60_000) : 0;
    if (!age || minutes < 1) return `Updated ${clock(at)}`;
    return `Updated ${minutes < 60 ? `${minutes} min` : duration(minutes * 60)} ago${age.refreshing ? " · refreshing" : ""}`;
}
