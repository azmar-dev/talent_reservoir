import type * as React from "react";
import { cn } from "@/lib/utils";

export function Alert({ className, variant = "error", ...props }: React.ComponentProps<"div"> & { variant?: "error" | "info" | "success" }) {
  return (
    <div
      role={variant === "error" ? "alert" : "status"}
      className={cn(
        "rounded-md border px-3 py-2 text-sm",
        variant === "error" && "border-danger/40 bg-danger/10 text-danger",
        variant === "info" && "border-border bg-muted text-foreground",
        variant === "success" && "border-success/40 bg-success/10 text-success",
        className,
      )}
      {...props}
    />
  );
}
