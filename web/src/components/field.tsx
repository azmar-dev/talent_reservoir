import { useId, type ReactElement, cloneElement } from "react";
import { Label } from "@/components/ui/label";
import { HelpButton } from "@/help/help-button";

/**
 * Label + control + hint/error, wired with ids for accessibility. `help` ("<page>.<field>") adds the "?" that
 * opens the help sidebar at this field (Phase 9b); a test fails when a Field has none.
 */
export function Field({
  label,
  error,
  hint,
  help,
  children,
}: {
  label: string;
  error?: string;
  hint?: string;
  help: string | null;
  children: ReactElement<Record<string, unknown>>;
}) {
  const id = useId();
  const describedBy = error ? `${id}-error` : hint ? `${id}-hint` : undefined;
  return (
    <div className="flex flex-col gap-1.5">
      <div className="flex items-center gap-1">
        <Label htmlFor={id}>{label}</Label>
        {help && <HelpButton topic={help} label={label} />}
      </div>
      {cloneElement(children, { id, "aria-invalid": error ? true : undefined, "aria-describedby": describedBy })}
      {error ? (
        <p id={`${id}-error`} className="text-xs text-danger">
          {error}
        </p>
      ) : hint ? (
        <p id={`${id}-hint`} className="text-xs text-muted-foreground">
          {hint}
        </p>
      ) : null}
    </div>
  );
}
