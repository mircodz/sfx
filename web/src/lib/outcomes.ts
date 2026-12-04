import type { Activity, Operation, Status } from "./types";

// "unknown": sfx stopped watching before the cluster was done, so how the change ended isn't known; not a failure.
const operationStatuses: Record<Operation["state"], Status> = { running: "In progress", done: "Done", failed: "Failed", unknown: "Unknown" };
const activityStatuses: Record<Activity["result"], Status> = { ok: "Done", failed: "Failed", unknown: "Unknown" };

export const operationStatus = (o: Operation) => operationStatuses[o.state];

export const activityStatus = (e: Activity) => activityStatuses[e.result];

/** What the top bar says when an operation ends. */
export function settledNotice(op: Operation): { text: string; tone: "success" | "danger" | "neutral" } {
    if (op.state === "done") return { text: `${op.title}: done.`, tone: "success" };
    const detail = op.detail?.replace(/\.$/, "");
    return op.state === "unknown"
        ? { text: `${op.title}: ${detail ?? "stopped watching"}.`, tone: "neutral" }
        : { text: `${op.title}: ${detail ?? "failed"}.`, tone: "danger" };
}
