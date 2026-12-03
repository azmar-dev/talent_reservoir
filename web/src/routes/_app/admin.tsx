import { createFileRoute, Outlet, redirect } from "@tanstack/react-router";

/** The API enforces the Admin policy; this only keeps non-admins out of pages they cannot use. */
export const Route = createFileRoute("/_app/admin")({
  beforeLoad: ({ context }) => {
    if (context.me.role !== "Admin") throw redirect({ to: "/" });
  },
  component: Outlet,
});
