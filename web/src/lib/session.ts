import { createContext, useContext, useEffect, useRef } from "react";
import { follow, onSwitch, seeNotices, show } from "./connection";
import type { Resource } from "./resource";
import type { Session } from "./types";

/** The connected cluster's session, for views that adapt to it (e.g. no events without an event store). */
export const SessionContext = createContext<Session | undefined>(undefined);

export const useSession = () => useContext(SessionContext);

/** True until the session says otherwise, so nothing flickers away on load. */
export const useEventsAvailable = () => useSession()?.eventStore ?? true;

export const useRepairsAvailable = () => useSession()?.repairManager ?? true;

/**
 * Follows a switch made in another tab, or one this tab's contexts page stopped waiting for: once an answer says sfx ui
 * is on another connection, loads its session, reloads everything and says so, opening the overview if it's another
 * cluster. Shows the connection's notices that are new since the tab loaded.
 */
export function useFollowSwitches(session: Resource<Session>, bump: () => void, notify: (text: string, ok: boolean) => void) {
    const reload = session.reload;
    useEffect(() => onSwitch(reload), [reload]);

    const shown = useRef<Session | undefined>(undefined);
    const seen = useRef<number | undefined>(undefined);
    useEffect(() => {
        const next = session.data;
        if (!next) return;
        const before = shown.current;
        shown.current = next;
        show(next.id);
        const fresh = seen.current === undefined ? [] : next.notices.filter((n) => n.id > (seen.current ?? 0));
        seen.current = Math.max(seen.current ?? 0, ...next.notices.map((n) => n.id));
        seeNotices(seen.current);
        if (fresh.length > 0) notify(fresh.map((n) => n.text).join(" "), !fresh.some((n) => n.error));
        if (!before || before.id === next.id) return;
        bump();
        const followed = follow(before, next);
        if (!followed) return;
        notify(followed.notice, true);
        if (followed.overview) location.hash = "#/";
    }, [session.data, bump, notify]);
}
