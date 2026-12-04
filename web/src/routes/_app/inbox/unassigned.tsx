import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link, redirect } from "@tanstack/react-router";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { assignApplication, inboxQuery, type InboxRow } from "@/api/candidates";
import { jobsQuery } from "@/api/jobs";
import { ShortDate } from "@/components/candidate-bits";
import { Alert } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";

/** Doc 08 /inbox/unassigned: CVs whose email named no job; a Recruiter or Admin assigns each one. */
export const Route = createFileRoute("/_app/inbox/unassigned")({
  beforeLoad: ({ context }) => {
    if (context.me.role !== "Admin" && context.me.role !== "Recruiter") throw redirect({ to: "/" });
  },
  component: InboxPage,
});

function InboxPage() {
  const { t } = useTranslation();
  const inbox = useQuery(inboxQuery());
  const jobs = useQuery(jobsQuery("Open", ""));

  return (
    <div className="flex flex-col gap-4">
      <div>
        <h1 className="text-2xl font-semibold">{t("inbox.title")}</h1>
        <p className="mt-1 text-sm text-muted-foreground">{t("inbox.intro")}</p>
      </div>
      {inbox.isError && <Alert>{t("common.error")}</Alert>}
      {inbox.data?.length === 0 && <p className="rounded-md border border-dashed border-border p-6 text-center text-sm text-muted-foreground">{t("inbox.empty")}</p>}
      {!!inbox.data?.length && (
        <Table>
          <thead>
            <tr>
              <Th>{t("inbox.candidate")}</Th>
              <Th>{t("inbox.subject")}</Th>
              <Th>{t("inbox.received")}</Th>
              <Th>{t("inbox.assign")}</Th>
            </tr>
          </thead>
          <tbody>
            {inbox.data.map((row) => (
              <Row key={row.applicationId} row={row} jobs={jobs.data ?? []} />
            ))}
          </tbody>
        </Table>
      )}
    </div>
  );
}

function Row({ row, jobs }: { row: InboxRow; jobs: { id: string; title: string; code: string }[] }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [jobId, setJobId] = useState("");
  const assign = useMutation({
    mutationFn: () => assignApplication(row.applicationId, jobId),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ["inbox"] });
      await queryClient.invalidateQueries({ queryKey: ["dashboard"] });
      await queryClient.invalidateQueries({ queryKey: ["candidates", row.candidateId] });
      await queryClient.invalidateQueries({ queryKey: ["jobs", "applicants", jobId] });
    },
  });
  return (
    <tr data-testid="inbox-row">
      <Td>
        <Link to="/candidates/$candidateId" params={{ candidateId: row.candidateId }} className="font-medium hover:underline">
          {row.candidateName ?? t("candidates.unnamed")}
        </Link>{" "}
        <span className="font-mono text-xs text-muted-foreground">{row.candidateCode}</span>
        {row.headline && <div className="text-xs text-muted-foreground">{row.headline}</div>}
      </Td>
      <Td className="max-w-72 truncate" title={row.subject ?? ""}>
        {row.subject ?? "—"}
        <div className="text-xs text-muted-foreground">{row.sourceName}</div>
      </Td>
      <Td className="whitespace-nowrap">
        <ShortDate iso={row.receivedAt} />
      </Td>
      <Td>
        <form
          className="flex items-center gap-2"
          onSubmit={(e) => {
            e.preventDefault();
            if (jobId) assign.mutate();
          }}
        >
          <Select className="h-8 w-56" value={jobId} onChange={(e) => setJobId(e.target.value)} aria-label={t("inbox.pickJobFor", { name: row.candidateName ?? row.candidateCode })}>
            <option value="">{t("candidates.pickJob")}</option>
            {jobs.map((j) => (
              <option key={j.id} value={j.id}>
                {j.title} · {j.code}
              </option>
            ))}
          </Select>
          <Button size="sm" type="submit" disabled={!jobId || assign.isPending}>
            {t("inbox.assign")}
          </Button>
        </form>
        {assign.isError && <span role="alert" className="text-xs text-danger">{assign.error.message}</span>}
      </Td>
    </tr>
  );
}
