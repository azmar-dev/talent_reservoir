import { useState } from "react";
import { clearFragment, readFragment } from "@/api/auth";

/** Reads the single-use link parameters from the URL fragment once, then removes them from the address bar. */
export function useLinkParams(): Record<string, string> {
  const [params] = useState(() => {
    const p = readFragment();
    clearFragment();
    return p;
  });
  return params;
}
