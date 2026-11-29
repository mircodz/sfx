import { useState } from "react";
import type { FormEvent } from "react";
import { lowerFirst } from "../lib/format";
import type { Action } from "../lib/types";
import { Button } from "../ui/Button";
import { Field } from "../ui/Form";
import { Dialog } from "../ui/Overlay";
import { Notice } from "../ui/Notice";
import { ActionInputField, defaultInputs } from "./inputs";
import { canConfirm } from "./confirm";
import { errorText, subject, useRun } from "./run";

/** For actions without a form; destructive ones need the name typed, and Enter only runs them once it matches. */
export function ConfirmAction({ action, onClose }: { action: Action; onClose: () => void }) {
    const run = useRun();
    const [inputs, setInputs] = useState(() => defaultInputs(action.inputs));
    const [confirm, setConfirm] = useState("");
    const [running, setRunning] = useState(false);
    const [error, setError] = useState<string | null>(null);
    const destructive = action.risk === "destructive";
    const typed = destructive && !!action.confirmText;
    const confirmed = canConfirm(action, confirm);

    const submit = async (e: FormEvent) => {
        e.preventDefault();
        if (!confirmed || running) return;
        setRunning(true);
        setError(null);
        try {
            await run(action, inputs, confirm);
            onClose();
        } catch (err) {
            setError(errorText(err));
            setRunning(false);
        }
    };

    return (
        <Dialog
            title={`${action.title} ${lowerFirst(subject(action.target))}`}
            onClose={onClose}
            onCancel={() => !running}
            footer={
                <>
                    <Button type="submit" form="confirm-form" variant={destructive ? "danger-filled" : "primary"} disabled={!confirmed || running}>
                        {running ? "Working…" : action.title}
                    </Button>
                    {/* Focus starts here, not on the action: the Enter that opened the dialog mustn't run it. */}
                    <Button onClick={onClose} disabled={running} data-autofocus={typed ? undefined : true}>
                        Cancel
                    </Button>
                </>
            }
        >
            <form id="confirm-form" className="confirm-form" onSubmit={submit}>
                {action.warning && <p className="confirm-effect">{action.warning}</p>}
                {action.inputs.map((input) => (
                    <ActionInputField
                        key={input.name}
                        input={input}
                        target={action.target}
                        value={inputs[input.name] ?? ""}
                        onChange={(v) => setInputs((s) => ({ ...s, [input.name]: v }))}
                    />
                ))}
                {typed && <TypeToConfirm text={action.confirmText!} value={confirm} onChange={setConfirm} />}
                {error && <Notice tone="danger">{error}</Notice>}
            </form>
        </Dialog>
    );
}

export function TypeToConfirm({ text, value, onChange }: { text: string; value: string; onChange: (value: string) => void }) {
    return (
        <Field
            label={
                <>
                    Type <span className="mono">{text}</span> to confirm.
                </>
            }
        >
            {(id) => <input id={id} data-autofocus autoFocus value={value} onChange={(e) => onChange(e.target.value)} spellCheck={false} autoComplete="off" />}
        </Field>
    );
}
