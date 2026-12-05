import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useDeferredValue, useState } from "react";
import { useTranslation } from "react-i18next";
import { api, call, type Schemas } from "@/api/client";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { HelpButton } from "@/help/help-button";
import { Input, Select } from "@/components/ui/input";
import { Table, Td, Th } from "@/components/ui/table";

/**
 * Admin → Settings (doc 08). Skills & synonyms: merging one skill into another makes it a synonym everywhere
 * (profiles, scoring and search synonyms, ADR 0012). File lifecycle and allowed networks come with Phase 11.
 */
export const Route = createFileRoute("/_app/admin/settings")({ component: SettingsPage });

type SkillRow = Schemas["SkillRow"];

function SettingsPage() {
  const { t } = useTranslation();
  const [q, setQ] = useState("");
  const query = useDeferredValue(q.trim());
  const skills = useQuery({
    queryKey: ["admin", "skills", query],
    queryFn: () => call(() => api.GET("/api/admin/skills", { params: { query: { q: query || undefined } } })),
  });
  const rows = skills.data ?? [];
  const byId = new Map(rows.map((s) => [s.id, s]));

  return (
    <div className="flex flex-col gap-6">
      <h1 className="text-2xl font-semibold">{t("settings.title")}</h1>
      <Card data-help-scope>
        <CardHeader>
          <CardTitle className="flex items-center gap-1">
            {t("settings.skills.title")} <HelpButton topic="settings.skills" label={t("settings.skills.title")} />
          </CardTitle>
          <p className="text-sm text-muted-foreground">{t("settings.skills.intro")}</p>
        </CardHeader>
        <CardContent className="flex flex-col gap-3">
          <Input className="max-w-sm" value={q} onChange={(e) => setQ(e.target.value)} placeholder={t("settings.skills.search")} aria-label={t("settings.skills.search")} />
          {skills.isError && <Alert>{t("common.error")}</Alert>}
          <Table>
            <thead>
              <tr>
                <Th>{t("settings.skills.name")}</Th>
                <Th className="text-end">{t("settings.skills.candidates")}</Th>
                <Th>{t("settings.skills.mergeInto")}</Th>
              </tr>
            </thead>
            <tbody>
              {rows.map((s) => (
                <SkillLine key={s.id} skill={s} canonical={s.canonicalId ? byId.get(s.canonicalId) : undefined} options={rows.filter((o) => o.id !== s.id && !o.canonicalId)} />
              ))}
            </tbody>
          </Table>
          {skills.data && rows.length === 0 && <p className="text-sm text-muted-foreground">{t("settings.skills.none")}</p>}
        </CardContent>
      </Card>
      <Card>
        <CardHeader>
          <CardTitle className="flex items-center gap-1">
            {t("settings.later.title")} <HelpButton topic="settings.later" label={t("settings.later.title")} />
          </CardTitle>
        </CardHeader>
        <CardContent>
          <p className="text-sm text-muted-foreground">{t("settings.later.body")}</p>
        </CardContent>
      </Card>
    </div>
  );
}

function SkillLine({ skill, canonical, options }: { skill: SkillRow; canonical?: SkillRow; options: SkillRow[] }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const [into, setInto] = useState("");
  const merge = useMutation({
    mutationFn: () => call(() => api.POST("/api/admin/skills/merge", { body: { fromId: skill.id, intoId: into } })),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ["admin", "skills"] }),
  });
  return (
    <tr>
      <Td>
        {skill.name}
        {skill.canonicalId && <Badge className="ms-2">{t("settings.skills.synonymOf", { name: canonical?.name ?? "…" })}</Badge>}
      </Td>
      <Td className="text-end tabular-nums">{String(skill.candidates)}</Td>
      <Td>
        {!skill.canonicalId && (
          <form
            className="flex items-center gap-2"
            onSubmit={(e) => {
              e.preventDefault();
              if (into && window.confirm(t("settings.skills.confirm", { from: skill.name, into: options.find((o) => o.id === into)?.name ?? "" }))) merge.mutate();
            }}
          >
            <Select className="h-8 w-48" value={into} onChange={(e) => setInto(e.target.value)} aria-label={t("settings.skills.mergeIntoOf", { name: skill.name })}>
              <option value="">—</option>
              {options.map((o) => (
                <option key={o.id} value={o.id}>
                  {o.name}
                </option>
              ))}
            </Select>
            <Button size="sm" variant="outline" type="submit" disabled={!into || merge.isPending}>
              {t("settings.skills.merge")}
            </Button>
            {merge.isError && <span role="alert" className="text-xs text-danger">{merge.error.message}</span>}
          </form>
        )}
      </Td>
    </tr>
  );
}
