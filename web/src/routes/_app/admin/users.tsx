import { zodResolver } from "@hookform/resolvers/zod";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { useTranslation } from "react-i18next";
import { z } from "zod";
import { useMe } from "@/api/auth";
import { api, call, type Schemas } from "@/api/client";
import { Field } from "@/components/field";
import { HelpButton } from "@/help/help-button";
import { isCancelled, useStepUp } from "@/components/step-up";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select } from "@/components/ui/input";
import { SortableTh } from "@/components/ui/sortable-th";
import { Table, Td, Th } from "@/components/ui/table";
import { nextSort, sortRows, type SortState } from "@/lib/sort";
import { applyServerErrors, formatDateTime } from "@/lib/forms";

type UserColumn = "name" | "email" | "role" | "status" | "twoFactor" | "lastLogin";

/** The value a user is sorted by: roles by rank (Admin first), status active → locked → inactive, 2FA set up first. */
function userValue(u: Schemas["UserSummary"], column: UserColumn): string | number | null {
  switch (column) {
    case "name":
      return u.displayName;
    case "email":
      return u.email;
    case "role":
      return ROLES.indexOf(u.role as (typeof ROLES)[number]);
    case "status":
      return !u.isActive ? 2 : u.isLockedOut ? 1 : 0;
    case "twoFactor":
      return u.mfaEnrolled ? 0 : 1;
    case "lastLogin":
      return u.lastLoginAt; // never signed in: last
  }
}

export const Route = createFileRoute("/_app/admin/users")({ component: UsersPage });

const ROLES = ["Admin", "Recruiter", "HiringManager"] as const;

function UsersPage() {
  const { t } = useTranslation();
  const { data: me } = useMe();
  const queryClient = useQueryClient();
  const stepUp = useStepUp();
  const [error, setError] = useState<string | null>(null);
  const users = useQuery({ queryKey: ["admin", "users"], queryFn: () => call(() => api.GET("/api/admin/users")) });
  // The whole list is loaded (no paging), so it is sorted here.
  const [sort, setSort] = useState<SortState<UserColumn>>({ by: "name", dir: "asc" });
  const onSort = (column: UserColumn) => setSort((s) => nextSort(s, column, (c) => (c === "lastLogin" ? "desc" : "asc")));
  const header = (column: UserColumn, label: string) => <SortableTh column={column} label={label} sort={sort} onSort={onSort} />;
  const rows = sortRows(users.data ?? [], (u) => userValue(u, sort.by), sort.dir);
  const invites = useQuery({ queryKey: ["admin", "invites"], queryFn: () => call(() => api.GET("/api/admin/invites")) });
  const refresh = () => queryClient.invalidateQueries({ queryKey: ["admin"] });

  const act = useMutation({
    mutationFn: (fn: () => Promise<unknown>) => stepUp(fn),
    onSuccess: refresh,
    onError: (e) => {
      if (!isCancelled(e)) setError(e.message);
    },
  });
  const run = (fn: () => Promise<unknown>) => {
    setError(null);
    act.mutate(fn);
  };
  const path = (id: string) => ({ params: { path: { id } } });

  return (
    <div className="flex flex-col gap-6">
      <h1 className="flex items-center gap-2 text-2xl font-semibold">
        {t("admin.users.title")} <HelpButton topic="users.roles" label={t("admin.users.roleHelp")} />
      </h1>
      <InviteForm onInvited={refresh} />
      {error && <Alert>{error}</Alert>}
      <Card data-help-scope>
        <CardContent className="pt-5">
          <div className="mb-2 flex items-center gap-1 text-sm text-muted-foreground">
            <HelpButton topic="users.manage" label={t("admin.users.manageHelp")} /> {t("admin.users.manageHelp")}
          </div>
          {users.isError && <Alert>{users.error.message}</Alert>}
          <Table data-testid="users-table">
            <thead>
              <tr>
                {header("name", t("common.displayName"))}
                {header("email", t("common.email"))}
                {header("role", t("admin.users.role"))}
                {header("status", t("admin.users.status"))}
                {header("twoFactor", t("admin.users.twoFactor"))}
                {header("lastLogin", t("admin.users.lastLogin"))}
                <Th />
              </tr>
            </thead>
            <tbody>
              {rows.map((u: Schemas["UserSummary"]) => {
                const self = u.id === me?.id;
                return (
                  <tr key={u.id}>
                    <Td>
                      {u.displayName} {self && <span className="text-xs text-muted-foreground">({t("admin.users.you")})</span>}
                    </Td>
                    <Td className="break-all">{u.email}</Td>
                    <Td>
                      <Select
                        aria-label={t("admin.users.role")}
                        value={u.role}
                        disabled={act.isPending}
                        onChange={(e) => {
                          const role = e.target.value;
                          run(() => call(() => api.PUT("/api/admin/users/{id}/role", { ...path(u.id), body: { role } })));
                        }}
                      >
                        {ROLES.map((r) => (
                          <option key={r} value={r}>
                            {t(`admin.roles.${r}`)}
                          </option>
                        ))}
                      </Select>
                    </Td>
                    <Td>
                      <div className="flex flex-wrap gap-1">
                        <Badge variant={u.isActive ? "healthy" : "neutral"}>{u.isActive ? t("admin.users.active") : t("admin.users.inactive")}</Badge>
                        {u.isLockedOut && <Badge variant="unhealthy">{t("admin.users.locked")}</Badge>}
                      </div>
                    </Td>
                    <Td>
                      <Badge variant={u.mfaEnrolled ? "healthy" : "degraded"}>{u.mfaEnrolled ? t("admin.users.enrolled") : t("admin.users.notEnrolled")}</Badge>
                    </Td>
                    <Td>{formatDateTime(u.lastLoginAt, me?.timeZone)}</Td>
                    <Td>
                      {!self && (
                        <div className="flex flex-wrap gap-1">
                          {u.isLockedOut && (
                            <Button size="sm" variant="outline" onClick={() => run(() => call(() => api.POST("/api/admin/users/{id}/unlock", path(u.id))))}>
                              {t("admin.users.unlock")}
                            </Button>
                          )}
                          <Button
                            size="sm"
                            variant="outline"
                            onClick={() => {
                              if (window.confirm(t("admin.users.confirmReset2fa", { name: u.displayName })))
                                run(() => call(() => api.POST("/api/admin/users/{id}/reset-2fa", path(u.id))));
                            }}
                          >
                            {t("admin.users.reset2fa")}
                          </Button>
                          {u.isActive ? (
                            <Button
                              size="sm"
                              variant="danger"
                              onClick={() => {
                                if (window.confirm(t("admin.users.confirmDeactivate", { name: u.displayName })))
                                  run(() => call(() => api.POST("/api/admin/users/{id}/deactivate", path(u.id))));
                              }}
                            >
                              {t("admin.users.deactivate")}
                            </Button>
                          ) : (
                            <Button size="sm" variant="outline" onClick={() => run(() => call(() => api.POST("/api/admin/users/{id}/activate", path(u.id))))}>
                              {t("admin.users.activate")}
                            </Button>
                          )}
                        </div>
                      )}
                    </Td>
                  </tr>
                );
              })}
            </tbody>
          </Table>
        </CardContent>
      </Card>

      {(invites.data?.length ?? 0) > 0 && (
        <Card>
          <CardHeader>
            <CardTitle className="flex items-center gap-1">
              {t("admin.users.pending")} <HelpButton topic="users.pending" label={t("admin.users.pending")} />
            </CardTitle>
          </CardHeader>
          <CardContent>
            <Table>
              <thead>
                <tr>
                  <Th>{t("common.email")}</Th>
                  <Th>{t("admin.users.role")}</Th>
                  <Th>{t("admin.users.expires")}</Th>
                  <Th />
                </tr>
              </thead>
              <tbody>
                {invites.data!.map((i) => (
                  <tr key={i.id}>
                    <Td>{i.email}</Td>
                    <Td>{t(`admin.roles.${i.role}`, { defaultValue: i.role })}</Td>
                    <Td>{formatDateTime(i.expiresAt, me?.timeZone)}</Td>
                    <Td>
                      <Button size="sm" variant="outline" onClick={() => run(() => call(() => api.DELETE("/api/admin/invites/{id}", path(i.id))))}>
                        {t("admin.users.revoke")}
                      </Button>
                    </Td>
                  </tr>
                ))}
              </tbody>
            </Table>
          </CardContent>
        </Card>
      )}
    </div>
  );
}

function InviteForm({ onInvited }: { onInvited: () => void }) {
  const { t } = useTranslation();
  const stepUp = useStepUp();
  const [sent, setSent] = useState<string | null>(null);
  const [formError, setFormError] = useState<string | null>(null);
  const schema = z.object({ email: z.email(t("validation.email")), displayName: z.string().max(120), role: z.enum(ROLES) });
  type Values = z.infer<typeof schema>;
  const form = useForm<Values>({ resolver: zodResolver(schema), defaultValues: { email: "", displayName: "", role: "Recruiter" } });
  const invite = useMutation({
    mutationFn: (v: Values) => stepUp(() => call(() => api.POST("/api/admin/invites", { body: { email: v.email, role: v.role, displayName: v.displayName || null } }))),
    onSuccess: (_, v) => {
      setSent(v.email);
      form.reset();
      onInvited();
    },
    onError: (e) => {
      if (!isCancelled(e)) setFormError(applyServerErrors(e, form.setError, ["email", "role", "displayName"]));
    },
  });
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-1">
          {t("admin.users.invite")} <HelpButton topic="users.invite" label={t("admin.users.invite")} />
        </CardTitle>
      </CardHeader>
      <CardContent>
        <form
          className="grid gap-4 md:grid-cols-[2fr_2fr_1fr_auto] md:items-end"
          noValidate
          onSubmit={form.handleSubmit((v) => {
            setSent(null);
            setFormError(null);
            invite.mutate(v);
          })}
        >
          <Field help="users.email" label={t("common.email")} error={form.formState.errors.email?.message}>
            <Input type="email" autoComplete="off" {...form.register("email")} />
          </Field>
          <Field help="users.displayName" label={t("common.displayName")} error={form.formState.errors.displayName?.message}>
            <Input autoComplete="off" {...form.register("displayName")} />
          </Field>
          <Field help="users.role" label={t("admin.users.role")}>
            <Select {...form.register("role")}>
              {ROLES.map((r) => (
                <option key={r} value={r}>
                  {t(`admin.roles.${r}`)}
                </option>
              ))}
            </Select>
          </Field>
          <Button type="submit" disabled={invite.isPending}>
            {t("admin.users.inviteSubmit")}
          </Button>
        </form>
        {sent && (
          <Alert variant="success" className="mt-4">
            {t("admin.users.invited", { email: sent })}
          </Alert>
        )}
        {formError && (
          <Alert className="mt-4">
            {formError}
          </Alert>
        )}
      </CardContent>
    </Card>
  );
}
