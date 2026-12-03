import type * as React from "react";
import { cn } from "@/lib/utils";

export function Table({ className, ...props }: React.ComponentProps<"table">) {
  return (
    <div className="w-full overflow-x-auto">
      <table className={cn("w-full text-sm", className)} {...props} />
    </div>
  );
}
export const Th = ({ className, ...props }: React.ComponentProps<"th">) => (
  <th className={cn("border-b border-border px-3 py-2 text-start font-medium text-muted-foreground", className)} {...props} />
);
export const Td = ({ className, ...props }: React.ComponentProps<"td">) => (
  <td className={cn("border-b border-border px-3 py-2 align-top", className)} {...props} />
);
