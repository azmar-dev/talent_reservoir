import { useQueryClient } from "@tanstack/react-query";
import { createFileRoute, redirect, useNavigate } from "@tanstack/react-router";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import { JobForm } from "@/components/job-form";
import { Card, CardContent } from "@/components/ui/card";

export const Route = createFileRoute("/_app/jobs/new")({
  beforeLoad: ({ context }) => {
    // Hiring managers can't create jobs (doc 06 §6); the server enforces this too.
    if (context.me.role !== "Admin" && context.me.role !== "Recruiter") throw redirect({ to: "/jobs" });
  },
  component: NewJobPage,
});

function NewJobPage() {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  return (
    <div className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold">{t("jobs.new")}</h1>
      <Card>
        <CardContent className="pt-5">
          <JobForm
            submitLabel={t("jobs.create")}
            onSubmit={async (body) => {
              const job = await call(() => api.POST("/api/jobs", { body }));
              queryClient.setQueryData(["jobs", "detail", job.id], job);
              await queryClient.invalidateQueries({ queryKey: ["jobs", "list"] });
              await navigate({ to: "/jobs/$jobId", params: { jobId: job.id } });
            }}
          />
        </CardContent>
      </Card>
    </div>
  );
}
