import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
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
/** SecurityRisk also blocks the senders of the erased emails in Talent Reservoir (ADR 0028); the mailbox is not changed. */
const REASONS = ["CandidateRequest", "NoLongerNeeded", "ReceivedInError", "Other", "SecurityRisk"] as const;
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
  const [block, setBlock] = useState<string[]>([]);
  const erase = useMutation({
    mutationFn: (v: Form) =>
      stepUp(() => call(() => api.POST("/api/admin/candidates/{id}/erase", { params: { path: { id } }, body: { ...v, block: v.reason === "SecurityRisk" ? block : null } }))),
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
            {reason === "SecurityRisk" && <SenderPicker ids={[id]} value={block} onChange={setBlock} />}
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

type ManyForm = { confirm: string; reason: string };

/**
 * Admin only: erase the selected candidates (Unassigned, the candidates list). The same erase as on a candidate's
 * page, for each; the Admin types the number of candidates and confirms with password and authenticator code.
 */
export function EraseCandidates({ ids, onDone, onCancel }: { ids: string[]; onDone: (r: { erased: number; blockedSenders: number }) => void; onCancel: () => void }) {
  const { t } = useTranslation();
  const [message, setMessage] = useState<string | null>(null);
  const stepUp = useStepUp();
  const queryClient = useQueryClient();
  const form = useForm<ManyForm>({ defaultValues: { confirm: "", reason: "" } });
  const reason = form.watch("reason");
  const typed = form.watch("confirm");
  const [block, setBlock] = useState<string[]>([]);
  const erase = useMutation({
    mutationFn: (v: ManyForm) =>
      stepUp(() => call(() => api.POST("/api/admin/candidates/erase-bulk", { body: { ids, ...v, block: v.reason === "SecurityRisk" ? block : null } }))),
    onMutate: () => setMessage(null),
    onSuccess: (r) => {
      queryClient.removeQueries({ queryKey: ["candidates"] });
      void queryClient.invalidateQueries();
      // The search index follows within seconds: look again once it has.
      window.setTimeout(() => void queryClient.invalidateQueries({ queryKey: ["candidates"] }), 3000);
      onDone({ erased: Number(r.erased), blockedSenders: Number(r.blockedSenders) });
    },
    onError: (e) => {
      if (isCancelled(e)) return;
      setMessage(applyServerErrors(e, form.setError, ["confirm", "reason"]));
    },
  });
  const errors = form.formState.errors;
  return (
    <form
      className="flex flex-col gap-3 rounded-md border border-danger/40 p-3"
      onSubmit={form.handleSubmit((v) => erase.mutate(v))}
      noValidate
      data-testid="erase-many"
      data-help-scope
    >
      <div className="flex items-center gap-1 font-medium">
        {t("candidates.erase.manyTitle", { count: ids.length })} <HelpButton topic="candidate.erase-many" label={t("candidates.erase.manyTitle", { count: ids.length })} />
      </div>
      <Alert>{t("candidates.erase.warning", { months: BACKUP_RETENTION_MONTHS })}</Alert>
      <Field help="candidate.erase-reason" label={t("candidates.erase.reason")} error={errors.reason?.message}>
        <Select {...form.register("reason")} data-testid="erase-many-reason">
          <option value="">{t("candidates.erase.chooseReason")}</option>
          {REASONS.map((r) => (
            <option key={r} value={r}>
              {t(`candidates.erase.reasons.${r}`)}
            </option>
          ))}
        </Select>
      </Field>
      {reason === "SecurityRisk" && <SenderPicker ids={ids} value={block} onChange={setBlock} />}
      <Field help="candidate.erase-count" label={t("candidates.erase.typeCount", { count: ids.length })} error={errors.confirm?.message}>
        <Input {...form.register("confirm")} inputMode="numeric" autoComplete="off" className="w-32" data-testid="erase-many-count" />
      </Field>
      {message && <Alert>{message}</Alert>}
      <div className="flex gap-2">
        <Button type="submit" variant="danger" disabled={erase.isPending || !reason || typed.trim() !== String(ids.length)} data-testid="erase-many-confirm">
          {t("candidates.erase.confirmMany", { count: ids.length })}
        </Button>
        <Button variant="ghost" onClick={onCancel}>
          {t("common.cancel")}
        </Button>
      </div>
    </form>
  );
}

/**
 * Security risk (ADR 0028): the senders these candidates' emails came from, to tick for blocking. Nothing is ticked
 * at first: a forwarding colleague or a job board can be among them. Your own mailboxes' domains are not listed.
 */
function SenderPicker({ ids, value, onChange }: { ids: string[]; value: string[]; onChange: (v: string[]) => void }) {
  const { t } = useTranslation();
  const senders = useQuery({
    queryKey: ["erase-senders", ids],
    queryFn: () => call(() => api.POST("/api/admin/candidates/erase-senders", { body: { ids } })),
  });
  const toggle = (address: string) => onChange(value.includes(address) ? value.filter((a) => a !== address) : [...value, address]);
  return (
    <fieldset className="flex flex-col gap-2 rounded-md border border-border p-3 text-sm" data-testid="erase-senders">
      <legend className="flex items-center gap-1 px-1 font-medium">
        {t("candidates.erase.blockTitle")} <HelpButton topic="candidate.erase-block" label={t("candidates.erase.blockTitle")} />
      </legend>
      <p className="text-muted-foreground">{t("candidates.erase.blocksSenders")}</p>
      {senders.isError && <Alert>{senders.error.message}</Alert>}
      {senders.isSuccess && senders.data.length === 0 && <p className="text-muted-foreground">{t("candidates.erase.noSenders")}</p>}
      {(senders.data ?? []).map((s) => (
        <label key={s.address} className="flex items-start gap-2">
          <input type="checkbox" className="mt-1" checked={value.includes(s.address)} onChange={() => toggle(s.address)} />
          <span className="min-w-0">
            <span className="break-all font-mono">{s.address}</span>
            <span className="block text-xs text-muted-foreground">
              {s.subject || t("admin.blocked.noSubject")}
              {s.files.length > 0 && ` · ${s.files.join(", ")}`}
            </span>
          </span>
        </label>
      ))}
    </fieldset>
  );
}
