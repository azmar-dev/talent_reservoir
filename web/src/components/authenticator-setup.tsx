import { useMutation } from "@tanstack/react-query";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { type Schemas } from "@/api/client";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

/** QR + manual key + code entry. Used for first enrolment and for moving to a new authenticator. */
export function AuthenticatorSetup({
  setup,
  confirm,
  onConfirmed,
}: {
  setup: Schemas["SetupResponse"];
  confirm: (code: string) => Promise<Schemas["RecoveryCodesResponse"]>;
  onConfirmed: (codes: string[]) => void;
}) {
  const { t } = useTranslation();
  const [code, setCode] = useState("");
  const [error, setError] = useState<string | null>(null);
  const verify = useMutation({
    mutationFn: () => confirm(code.replace(/\s/g, "")),
    onSuccess: (res) => onConfirmed(res.recoveryCodes),
    onError: (e) => {
      setError(e.message);
      setCode("");
    },
  });

  return (
    <form
      className="flex flex-col gap-4"
      onSubmit={(e) => {
        e.preventDefault();
        setError(null);
        verify.mutate();
      }}
    >
      <img src={setup.qrCodeDataUrl} alt={t("auth.setup.qrAlt")} className="mx-auto size-48 rounded-md border border-border bg-white p-2" />
      <div className="text-sm">
        <p className="text-muted-foreground">{t("auth.setup.manual")}</p>
        <code className="mt-1 block break-all rounded-md bg-muted px-2 py-1 font-mono text-sm" data-testid="totp-secret">
          {setup.secret}
        </code>
      </div>
      {error && <Alert>{error}</Alert>}
      <Field help="account.code" label={t("common.code")} hint={t("auth.setup.expires")}>
        <Input value={code} onChange={(e) => setCode(e.target.value)} inputMode="numeric" autoComplete="one-time-code" maxLength={7} required />
      </Field>
      <Button type="submit" disabled={verify.isPending || code.replace(/\s/g, "").length !== 6}>
        {t("auth.setup.submit")}
      </Button>
    </form>
  );
}

/** Shows new recovery codes once, with a download, and requires an acknowledgement. */
export function RecoveryCodes({ codes, email, onDone }: { codes: string[]; email: string; onDone: () => void }) {
  const { t } = useTranslation();
  const download = () => {
    const text = `${t("auth.recovery.fileHeader", { product: t("product.name"), email })}\n\n${codes.join("\n")}\n`;
    const url = URL.createObjectURL(new Blob([text], { type: "text/plain" }));
    const a = Object.assign(document.createElement("a"), { href: url, download: "recovery-codes.txt" });
    a.click();
    URL.revokeObjectURL(url);
  };
  return (
    <div className="flex flex-col gap-4">
      <h2 className="text-lg font-semibold">{t("auth.recovery.title")}</h2>
      <p className="text-sm text-muted-foreground">{t("auth.recovery.intro")}</p>
      <ul className="grid grid-cols-2 gap-2 rounded-md bg-muted p-3 font-mono text-sm" data-testid="recovery-codes">
        {codes.map((c) => (
          <li key={c}>{c}</li>
        ))}
      </ul>
      <div className="flex gap-2">
        <Button variant="outline" onClick={download}>
          {t("auth.recovery.download")}
        </Button>
        <Button onClick={onDone}>{t("auth.recovery.confirm")}</Button>
      </div>
    </div>
  );
}
