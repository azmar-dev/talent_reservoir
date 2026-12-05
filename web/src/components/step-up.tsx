import { useMutation, useQueryClient } from "@tanstack/react-query";
import { createContext, use, useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { useTranslation } from "react-i18next";
import { api, ApiError, call } from "@/api/client";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

type Runner = <T>(action: () => Promise<T>) => Promise<T>;
const StepUpContext = createContext<Runner | null>(null);

/**
 * Wraps sensitive actions (doc 06 §5 🔒): if the API answers "step_up_required", asks for password +
 * authenticator code, then runs the action again once.
 */
export function useStepUp(): Runner {
  const ctx = use(StepUpContext);
  if (!ctx) throw new Error("useStepUp must be used inside <StepUpProvider>");
  return ctx;
}

export function StepUpProvider({ children }: { children: ReactNode }) {
  const [pending, setPending] = useState<{ resolve: () => void; reject: (e: unknown) => void } | null>(null);
  // One dialog for all actions that hit step-up at the same time: they all wait on the same answer.
  const waiting = useRef<Promise<void> | null>(null);

  const run: Runner = useCallback(async (action) => {
    try {
      return await action();
    } catch (e) {
      if (!(e instanceof ApiError && e.code === "step_up_required")) throw e;
      waiting.current ??= new Promise<void>((resolve, reject) => setPending({ resolve, reject })).finally(() => {
        waiting.current = null;
      });
      await waiting.current;
      return await action();
    }
  }, []);

  return (
    <StepUpContext value={run}>
      {children}
      {pending && (
        <StepUpDialog
          onDone={() => {
            pending.resolve();
            setPending(null);
          }}
          onCancel={() => {
            pending.reject(new ApiError(403, "step_up_cancelled", ""));
            setPending(null);
          }}
        />
      )}
    </StepUpContext>
  );
}

function StepUpDialog({ onDone, onCancel }: { onDone: () => void; onCancel: () => void }) {
  const { t } = useTranslation();
  const ref = useRef<HTMLDialogElement>(null);
  const queryClient = useQueryClient();
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  useEffect(() => ref.current?.showModal(), []);
  const confirm = useMutation({
    mutationFn: () => call(() => api.POST("/api/auth/step-up", { body: { password, code: code.replace(/\s/g, "") } })),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ["me"] });
      onDone();
    },
    onError: () => setCode(""),
  });

  return (
    <dialog
      ref={ref}
      onCancel={(e) => {
        e.preventDefault();
        onCancel();
      }}
      className="m-auto w-full max-w-sm rounded-lg border border-border p-0 shadow-lg backdrop:bg-black/40"
      aria-labelledby="step-up-title"
    >
      <form
        className="flex flex-col gap-4 p-6"
        onSubmit={(e) => {
          e.preventDefault();
          confirm.mutate();
        }}
      >
        <h2 id="step-up-title" className="text-lg font-semibold">
          {t("auth.stepUp.title")}
        </h2>
        <p className="text-sm text-muted-foreground">{t("auth.stepUp.intro")}</p>
        {confirm.isError && <Alert>{confirm.error.message}</Alert>}
        <Field help="account.stepUp" label={t("common.password")}>
          <Input type="password" autoComplete="current-password" value={password} onChange={(e) => setPassword(e.target.value)} autoFocus required />
        </Field>
        <Field help="account.stepUp" label={t("common.code")}>
          <Input inputMode="numeric" autoComplete="one-time-code" maxLength={7} value={code} onChange={(e) => setCode(e.target.value)} required />
        </Field>
        <div className="flex justify-end gap-2">
          <Button variant="outline" onClick={onCancel}>
            {t("common.cancel")}
          </Button>
          <Button type="submit" disabled={confirm.isPending || !password || code.replace(/\s/g, "").length !== 6}>
            {t("auth.stepUp.submit")}
          </Button>
        </div>
      </form>
    </dialog>
  );
}

/** True when an error only means the user closed the step-up dialog. */
export const isCancelled = (e: unknown) => e instanceof ApiError && e.code === "step_up_cancelled";
