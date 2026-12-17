/** Which help page belongs to a route (the header's Help button opens it). */
const ROUTES: [RegExp, string][] = [
  [/^\/$/, "dashboard"],
  [/^\/candidates\/?$/, "candidates"],
  [/^\/candidates\/[^/]+/, "candidate"],
  [/^\/jobs\/?$/, "jobs"],
  [/^\/jobs\/new/, "job"],
  [/^\/jobs\/[^/]+/, "job"],
  [/^\/inbox\/unassigned/, "inbox"],
  [/^\/admin\/users/, "users"],
  [/^\/admin\/sources/, "sources"],
  [/^\/admin\/email/, "email"],
  [/^\/admin\/blocked-senders/, "blocked"],
  [/^\/admin\/pipeline/, "pipeline"],
  [/^\/admin\/backlog/, "backlog"],
  [/^\/admin\/ai/, "ai"],
  [/^\/admin\/social/, "social"],
  [/^\/admin\/storage/, "storage"],
  [/^\/admin\/settings/, "settings"],
  [/^\/admin\/organization/, "organization"],
  [/^\/admin\/companies/, "companies"],
  [/^\/admin\/audit/, "audit"],
  [/^\/me/, "me"],
  [/^\/(login|accept-invite|setup-2fa|forgot-password|reset-password|confirm-email|lock-account)(\/|$)/, "account"],
];

export function helpPageFor(pathname: string): string | null {
  return ROUTES.find(([re]) => re.test(pathname))?.[1] ?? null;
}
