import type { ReactNode } from "react";
import { Button, IconButton } from "./Button";
import "./Notice.css";

export function Notice({ tone, children, onDismiss, onRetry }: { tone: "success" | "danger" | "warning" | "neutral"; children: ReactNode; onDismiss?: () => void; onRetry?: () => void }) {
    return (
        <div className={`notice tone-${tone}`} role={tone === "danger" ? "alert" : "status"}>
            <span className="notice-text">{children}</span>
            {onRetry && <Button onClick={onRetry}>Try again</Button>}
            {onDismiss && <IconButton icon="x" label="Dismiss" className="notice-dismiss" onClick={onDismiss} />}
        </div>
    );
}
