import { useEffect, useSyncExternalStore } from "react";
import type { Age } from "./age";

/** When a page's data was loaded, and how old sfx ui said it was. */
export type Updated = { at?: Date; age?: Age };

/** The current page's refresh, shown in the top bar. */
export type PageRefresh = Updated & { reload: () => void };

let current: PageRefresh | null = null;
const listeners = new Set<() => void>();

function set(next: PageRefresh | null) {
    current = next;
    for (const l of listeners) l();
}

/** A page offers its refresh to the top bar while it's shown. */
export function useOfferRefresh(reload: (() => void) | undefined, updated: Updated | undefined) {
    const at = updated?.at;
    const age = updated?.age;
    useEffect(() => {
        if (!reload) return;
        set({ reload, at, age });
        return () => {
            if (current?.reload === reload) set(null);
        };
    }, [reload, at, age]);
}

export function usePageRefresh(): PageRefresh | null {
    return useSyncExternalStore(
        (l) => {
            listeners.add(l);
            return () => listeners.delete(l);
        },
        () => current,
    );
}
