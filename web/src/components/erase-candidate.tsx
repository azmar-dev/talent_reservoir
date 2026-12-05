import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import { Field } from "@/components/field";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { applyServerErrors } from "@/lib/forms";

/** Kept in step with Erasure.BackupRetentionMonths on the server (doc 09 §4). */
export const BACKUP_RETENTION_MONTHS = 12;
const REASONS = ["CandidateRequest", "NoLongerNeeded", "ReceivedInError", "Other"] as const;
type Form = { code: string; reason: string };

/**
 * Admin only: "Erase candidate" (doc 06 §8), the one hard delete. The admin types the candidate's code and picks a
 * reason, then confirms with password and authenticator code (step-up).
 */
export function EraseCandidate({ id, code }: { id: string; code: string }) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const stepUp = useStepUp();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const form = useForm<Form>({ defaultValues: { code: "", reason: "" } });
  const typed = form.watch("code");
  const reason = form.watch("reason");
  const erase = useMutation({
    mutationFn: (v: Form) =>
      stepUp(() => call(() => api.POST("/api/admin/candidates/{id}/erase", { params: { path: { id } }, body: v }))),
    onMutate: () => setMessage(null),
    onSuccess: () => {
      queryClient.removeQueries({ queryKey: ["candidates"] });
      void queryClient.invalidateQueries();
      void navigate({ to: "/candidates" });
    },
    onError: (e) => {
      if (isCancelled(e)) return;
      setMessage(applyServerErrors(e, form.setError, ["code", "reason"]));
    },
  });
  const errors = form.formState.errors;

  return (
    <Card className="border-danger/40" data-testid="erase-candidate">
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("candidates.erase.title")} <HelpButton topic="candidate.erase" label={t("candidates.erase.title")} />
        </CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <p className="text-sm text-muted-foreground">{t("candidates.erase.intro")}</p>
        {!open ? (
          <div>
            <Button variant="outline" onClick={() => setOpen(true)} data-testid="erase-open">
              {t("candidates.erase.open")}
            </Button>
          </div>
        ) : (
          <form className="flex flex-col gap-3" onSubmit={form.handleSubmit((v) => erase.mutate(v))} noValidate>
            <Alert>{t("candidates.erase.warning", { months: BACKUP_RETENTION_MONTHS })}</Alert>
            <Field help="candidate.erase-reason" label={t("candidates.erase.reason")} error={errors.reason?.message}>
              <Select {...form.register("reason")} data-testid="erase-reason">
                <option value="">{t("candidates.erase.chooseReason")}</option>
                {REASONS.map((r) => (
                  <option key={r} value={r}>
                    {t(`candidates.erase.reasons.${r}`)}
                  </option>
                ))}
              </Select>
            </Field>
            <Field help="candidate.erase-code" label={t("candidates.erase.typeCode", { code })} error={errors.code?.message}>
              <Input {...form.register("code")} autoComplete="off" spellCheck={false} data-testid="erase-code" />
            </Field>
            {message && <Alert>{message}</Alert>}
            <div className="flex gap-2">
              <Button
                type="submit"
                variant="danger"
                disabled={erase.isPending || !reason || typed.trim().toUpperCase() !== code.toUpperCase()}
                data-testid="erase-confirm"
              >
                {t("candidates.erase.confirm")}
              </Button>
              <Button variant="ghost" onClick={() => setOpen(false)}>
                {t("common.cancel")}
              </Button>
            </div>
          </form>
        )}
      </CardContent>
    </Card>
  );
}
