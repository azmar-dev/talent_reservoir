import { createFileRoute } from "@tanstack/react-router";
import { StatusPanel } from "@/components/status-panel";

// Phase 0: the home page shows system status. Phase 8 replaces it with the dashboard (doc 08).
export const Route = createFileRoute("/")({ component: () => <StatusPanel /> });
